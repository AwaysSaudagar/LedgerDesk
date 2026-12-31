using System.Data;
using System.Runtime.ExceptionServices;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Connections;
using LedgerDesk.Persistence.Execution;
using LedgerDesk.Persistence.Security;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LedgerDesk.Persistence.Transactions;

/// <summary>
/// Internal Persistence-only classification of tainted-connection pool-clearing outcomes
/// (<c>DEC-P101A-06.2</c>). Tracked separately from <see cref="UnitOfWorkTransactionOutcome"/>.
/// </summary>
internal enum PoolClearOutcome
{
    PoolClearNotRequired = 0,
    PoolClearSucceeded = 1,
    PoolClearPartiallySucceeded = 2,
    PoolClearFailed = 3,
    PoolClearOutcomeUnknown = 4
}

/// <summary>
/// Internal Persistence-only fault-injection seam for testing deterministic rollback, pool-isolation,
/// and disposal cleanup ordering without modifying production behavior.
/// </summary>
internal sealed record UnitOfWorkCleanupHooks(
    Func<SqliteTransaction, CancellationToken, Task>? RollbackTransactionAsync = null,
    Func<SqliteTransaction, ValueTask>? DisposeTransactionAsync = null,
    Func<SqliteConnection, ValueTask>? DisposeConnectionAsync = null,
    Action<SqliteConnection>? ClearConnectionPool = null);

/// <summary>
/// Hardened SQLite implementation of <see cref="IUnitOfWork"/> and <see cref="ISqliteTransactionContext"/>
/// enforcing native <c>BEGIN IMMEDIATE</c> write transactions, unified public/internal transaction
/// lifecycle states (<c>DEC-P101A-06</c> Option B), Option P1 provider-cleanup semantics, exact-once
/// transaction disposal, sanitized exception translation, and deterministic connection-before-lock disposal.
/// </summary>
public sealed partial class SqliteUnitOfWork : IUnitOfWork, ISqliteTransactionContext
{
    private enum UowState
    {
        NotStarted = 0,
        Active = 1,
        PreCommitCanceled = 2,
        CommitAttempted = 3,
        Committed = 4,
        CommitUncertain = 5,
        RolledBack = 6,
        RollbackFailed = 7,
        Disposed = 8
    }

    private readonly ISqliteConnectionFactory _connectionFactory;
    private readonly string? _legacyDatabasePath;
    private readonly bool _useExistingWriteOpen;
    private readonly IWorkspaceLock? _workspaceLock;
    private readonly IWorkspaceLockHandle? _workspaceLockHandle;
    private readonly bool _ownsLockHandle;
    private readonly ILogger<SqliteUnitOfWork> _logger;
    private readonly UnitOfWorkCleanupHooks? _cleanupHooks;

    private SqliteConnection? _connection;
    private SqliteTransaction? _transaction;
    private UowState _state = UowState.NotStarted;
    private UnitOfWorkTransactionOutcome _lastOutcome = UnitOfWorkTransactionOutcome.NotStarted;
    private PoolClearOutcome _lastPoolClearOutcome = PoolClearOutcome.PoolClearNotRequired;
    private bool _connectionTainted;
    private bool _transactionDisposeAttempted;
    private bool _poolClearAttempted;
    private int _disposed;

    /// <summary>
    /// Milestone 1 compatibility constructor targeting the workspace registry database.
    /// Runtime callers should prefer <see cref="IUnitOfWorkFactory"/> so workspace-lock
    /// coordination and schema-readiness verification are enforced.
    /// </summary>
    public SqliteUnitOfWork(ISqliteConnectionFactory connectionFactory)
        : this(connectionFactory, Guard.NotNull(connectionFactory).RegistryDatabasePath)
    {
    }

    /// <summary>
    /// Milestone 1 compatibility constructor targeting an explicit canonical database path.
    /// Runtime callers should prefer <see cref="IUnitOfWorkFactory"/>.
    /// </summary>
    public SqliteUnitOfWork(ISqliteConnectionFactory connectionFactory, string databasePath)
    {
        _connectionFactory = Guard.NotNull(connectionFactory);
        _legacyDatabasePath = Guard.NotNullOrWhiteSpace(databasePath);
        _useExistingWriteOpen = false;
        _logger = NullLogger<SqliteUnitOfWork>.Instance;
        _cleanupHooks = null;

        (DatabaseKind kind, string? companyId) = InferDatabaseTarget(
            _connectionFactory.WorkspaceRootDirectory,
            _legacyDatabasePath);
        DatabaseKind = kind;
        CompanyId = companyId;
    }

    /// <summary>
    /// Factory-created runtime constructor enforcing existing-database <c>ReadWrite</c> opens
    /// and workspace-lock ownership validation across the full unit-of-work lifetime.
    /// </summary>
    internal SqliteUnitOfWork(
        ISqliteConnectionFactory connectionFactory,
        DatabaseKind databaseKind,
        string? companyId,
        IWorkspaceLock workspaceLock,
        IWorkspaceLockHandle workspaceLockHandle,
        bool ownsLockHandle,
        ILogger<SqliteUnitOfWork>? logger = null,
        UnitOfWorkCleanupHooks? cleanupHooks = null)
    {
        _connectionFactory = Guard.NotNull(connectionFactory);
        DatabaseKind = databaseKind;
        CompanyId = databaseKind == DatabaseKind.Company
            ? WorkspacePathGuard.ValidateCompanyId(companyId ?? string.Empty)
            : null;
        _workspaceLock = Guard.NotNull(workspaceLock);
        _workspaceLockHandle = Guard.NotNull(workspaceLockHandle);
        _ownsLockHandle = ownsLockHandle;
        _useExistingWriteOpen = true;
        _logger = logger ?? NullLogger<SqliteUnitOfWork>.Instance;
        _cleanupHooks = cleanupHooks;
    }

    public DatabaseKind DatabaseKind { get; }

    public string? CompanyId { get; }

    public bool HasActiveTransaction => _state is UowState.Active or UowState.PreCommitCanceled;

    public bool IsCompleted => _state is UowState.Committed
        or UowState.CommitUncertain
        or UowState.RolledBack
        or UowState.RollbackFailed
        or UowState.Disposed;

    public UnitOfWorkTransactionOutcome LastTransactionOutcome => _lastOutcome;

    internal PoolClearOutcome LastPoolClearOutcome => _lastPoolClearOutcome;

    public SqliteConnection? ActiveConnection => _connection;

    public SqliteConnection Connection
    {
        get
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            return _connection ?? throw new InvalidOperationException(
                "No SQLite connection is currently open on this unit of work. Call BeginImmediateAsync first.");
        }
    }

    public SqliteTransaction? Transaction
    {
        get
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            return _transaction;
        }
    }

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public SqliteCommand CreateCommand(string parameterizedSql)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        string sql = Guard.NotNullOrWhiteSpace(parameterizedSql);

        SqliteConnection connection = Connection;
        SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = _transaction;
        return command;
    }

    public async Task BeginImmediateAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        if (_state == UowState.PreCommitCanceled)
        {
            throw new InvalidOperationException(
                "The current SQLite transaction was canceled prior to COMMIT and is pending rollback. Roll back or dispose this unit of work before starting a new transaction.");
        }

        if (_state is UowState.Active or UowState.CommitAttempted)
        {
            throw new InvalidOperationException("A SQLite transaction is already active on this unit of work.");
        }

        if (_connectionTainted || _state is UowState.CommitUncertain or UowState.RollbackFailed)
        {
            throw new InvalidOperationException(
                "This unit of work experienced a SQLite commit or rollback failure and cannot be reused. Dispose it and create a new unit of work.");
        }

        ValidateWorkspaceLockIfBound();
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            if (_connection is null)
            {
                _connection = _useExistingWriteOpen
                    ? DatabaseKind == DatabaseKind.Registry
                        ? await _connectionFactory.OpenExistingRegistryWriteConnectionAsync(cancellationToken).ConfigureAwait(false)
                        : await _connectionFactory.OpenExistingCompanyWriteConnectionAsync(CompanyId!, cancellationToken).ConfigureAwait(false)
                    : await _connectionFactory.OpenConnectionAsync(_legacyDatabasePath!, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();

            // Native Microsoft.Data.Sqlite BEGIN IMMEDIATE transaction (deferred: false) so
            // SqliteCommand.Transaction and future Dapper calls share a real SqliteTransaction.
            // Reset per-transaction cleanup flags ONLY when starting a new transaction on a healthy,
            // untainted unit of work (preserving M1 sequential reuse while forbidding tainted reuse).
            _transaction = _connection.BeginTransaction(IsolationLevel.Unspecified, deferred: false);
            _transactionDisposeAttempted = false;
            _poolClearAttempted = false;
            _lastPoolClearOutcome = PoolClearOutcome.PoolClearNotRequired;
            SetState(UowState.Active);
            LogTransactionStarted(_logger, DatabaseKind);
        }
        catch (SqliteException ex)
        {
            PersistenceException translated = SqliteExceptionTranslator.Translate(ex, DatabaseKind, "BeginImmediate");
            LogTransactionFailed(_logger, DatabaseKind, "BeginImmediate", translated.SqliteErrorCode, translated.SqliteExtendedErrorCode);
            throw translated;
        }
    }

    public async Task CommitAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        if (_state == UowState.PreCommitCanceled)
        {
            throw new InvalidOperationException(
                "Cannot commit a transaction in PreCommitCanceled state. Call RollbackAsync or dispose this unit of work.");
        }

        if (_state != UowState.Active || _transaction is null || _connection is null)
        {
            throw new InvalidOperationException("No active SQLite transaction to commit.");
        }

        ValidateWorkspaceLockIfBound();

        // Honor cancellation strictly BEFORE initiating COMMIT; if canceled, transition to
        // PreCommitCanceled leaving the transaction open for explicit rollback or disposal.
        if (cancellationToken.IsCancellationRequested)
        {
            SetState(UowState.PreCommitCanceled);
            throw new OperationCanceledException(
                "Transaction commit was canceled prior to COMMIT. The transaction remains open in PreCommitCanceled state and must be rolled back or disposed.",
                cancellationToken);
        }

        SqliteTransaction transaction = _transaction;
        SetState(UowState.CommitAttempted);

        // Phase A: Execute provider COMMIT (non-cancelable once initiated).
        // If COMMIT throws, disposal has NOT occurred yet (_transactionDisposeAttempted remains false).
        try
        {
            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            // Immediately record Committed (both internal _state and public LastTransactionOutcome)
            // BEFORE transaction disposal so post-COMMIT disposal failures can never downgrade Committed
            // or trigger LedgerDesk automatic rollback during DisposeAsync (Rev 9).
            SetState(UowState.Committed);
        }
        catch (Exception commitEx)
        {
            _connectionTainted = true;
            SetState(UowState.CommitUncertain);
            Exception translated = TranslateAndLogIfSqlite(commitEx, "Commit");
            ExceptionDispatchInfo.Capture(translated).Throw();
        }

        // Phase B: Dispose committed transaction strictly ONCE and detach _transaction unconditionally in finally.
        _transactionDisposeAttempted = true;
        try
        {
            await ExecuteTransactionDisposeAsync(transaction).ConfigureAwait(false);
            LogTransactionCommitted(_logger, DatabaseKind);
        }
        catch (Exception txDisposeEx)
        {
            // Preserve Committed (NEVER rewrite to CommitUncertain); mark connection tainted,
            // isolate pool before connection disposal, and never retry transaction disposal.
            _connectionTainted = true;

            Exception primaryFailure = TranslateAndLogIfSqlite(txDisposeEx, "CommitTransactionDispose");
            List<Exception> cleanupFailures = [];

            TryIsolateTaintedPoolOnce(_connection, cleanupFailures);
            await DisposeTaintedConnectionAsync(cleanupFailures).ConfigureAwait(false);

            ThrowPrimaryWithOptionalCleanupFailures(
                "CommitTransactionDispose",
                "SQLite transaction disposal failed after COMMIT and additional cleanup errors occurred.",
                primaryFailure,
                cleanupFailures);
        }
        finally
        {
            _transaction = null;
        }
    }

    public async Task RollbackAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        if (_state is not (UowState.Active or UowState.PreCommitCanceled) || _transaction is null)
        {
            return;
        }

        SqliteTransaction transaction = _transaction;

        // Phase A: Execute ROLLBACK (must survive an already-canceled caller token).
        try
        {
            await ExecuteTransactionRollbackAsync(transaction, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception rollbackEx)
        {
            _connectionTainted = true;
            SetState(UowState.RollbackFailed);

            Exception primaryFailure = TranslateAndLogIfSqlite(rollbackEx, "Rollback");
            List<Exception> cleanupFailures = [];

            // Path A: Rollback failed -> isolate tainted pool before connection disposal,
            // attempt transaction disposal strictly once (detaching _transaction in finally),
            // then always attempt connection disposal regardless of prior cleanup outcomes.
            TryIsolateTaintedPoolOnce(_connection, cleanupFailures);
            await DisposeTaintedTransactionAsync(transaction, cleanupFailures).ConfigureAwait(false);
            await DisposeTaintedConnectionAsync(cleanupFailures).ConfigureAwait(false);

            ThrowPrimaryWithOptionalCleanupFailures(
                "Rollback",
                "SQLite transaction rollback failed and additional cleanup errors occurred.",
                primaryFailure,
                cleanupFailures);
        }

        // Phase B: Rollback succeeded -> immediately record RolledBack BEFORE transaction disposal,
        // mark disposal attempted, and detach _transaction unconditionally in finally (Rev 9).
        SetState(UowState.RolledBack);
        _transactionDisposeAttempted = true;

        try
        {
            await ExecuteTransactionDisposeAsync(transaction).ConfigureAwait(false);
            LogTransactionRolledBack(_logger, DatabaseKind);
        }
        catch (Exception txDisposeEx)
        {
            // Preserve RolledBack; mark connection tainted, isolate pool before connection disposal,
            // and never attempt transaction disposal a second time.
            _connectionTainted = true;

            Exception primaryFailure = TranslateAndLogIfSqlite(txDisposeEx, "RollbackTransactionDispose");
            List<Exception> cleanupFailures = [];

            TryIsolateTaintedPoolOnce(_connection, cleanupFailures);
            await DisposeTaintedConnectionAsync(cleanupFailures).ConfigureAwait(false);

            ThrowPrimaryWithOptionalCleanupFailures(
                "RollbackTransactionDispose",
                "SQLite transaction disposal failed after rollback and connection cleanup also failed.",
                primaryFailure,
                cleanupFailures);
        }
        finally
        {
            _transaction = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        UowState stateBeforeDispose = _state;
        SqliteTransaction? transaction = _transaction;
        _transaction = null;
        bool txDisposeAlreadyAttempted = _transactionDisposeAttempted;
        SqliteConnection? connection = _connection;
        _connection = null;

        List<Exception> failures = [];

        // Step 1 (Mechanism B): LedgerDesk automatic rollback ONLY for proven pre-COMMIT active states.
        // Structurally unreachable for Committed, CommitAttempted, CommitUncertain, RolledBack, or RollbackFailed.
        if (transaction is not null
            && stateBeforeDispose is UowState.Active or UowState.PreCommitCanceled
            && connection is { State: ConnectionState.Open })
        {
            try
            {
                await ExecuteTransactionRollbackAsync(transaction, CancellationToken.None).ConfigureAwait(false);
                _lastOutcome = UnitOfWorkTransactionOutcome.RolledBack;
            }
            catch (SqliteException sqliteEx)
            {
                if (IsNoActiveTransactionError(sqliteEx))
                {
                    _lastOutcome = UnitOfWorkTransactionOutcome.RolledBack;
                }
                else
                {
                    _connectionTainted = true;
                    _lastOutcome = UnitOfWorkTransactionOutcome.RollbackFailed;
                    failures.Add(SqliteExceptionTranslator.Translate(sqliteEx, DatabaseKind, "DisposeRollback"));
                }
            }
            catch (Exception ex)
            {
                _connectionTainted = true;
                _lastOutcome = UnitOfWorkTransactionOutcome.RollbackFailed;
                failures.Add(ex);
            }
        }

        // Step 2: If connection is already tainted (e.g., CommitUncertain, RollbackFailed, or post-COMMIT taint),
        // perform pool isolation strictly once BEFORE transaction/connection disposal.
        if (_connectionTainted && connection is not null)
        {
            TryIsolateTaintedPoolOnce(connection, failures);
        }

        // Step 3 (Option P1): Dispose transaction strictly ONCE if not already attempted.
        // On CommitUncertain, Microsoft.Data.Sqlite may execute provider-internal ROLLBACK (Mechanism C)
        // strictly as cleanup; this never alters _lastOutcome (which remains CommitUncertain).
        if (transaction is not null && !txDisposeAlreadyAttempted)
        {
            _transactionDisposeAttempted = true;
            try
            {
                await ExecuteTransactionDisposeAsync(transaction).ConfigureAwait(false);
            }
            catch (SqliteException sqliteEx)
            {
                if (!IsNoActiveTransactionError(sqliteEx))
                {
                    _connectionTainted = true;
                    failures.Add(SqliteExceptionTranslator.Translate(sqliteEx, DatabaseKind, "DisposeTransaction"));
                }
            }
            catch (Exception ex)
            {
                _connectionTainted = true;
                failures.Add(ex);
            }
        }

        // Step 4: If newly tainted during Step 3, isolate pool strictly BEFORE connection disposal.
        if (_connectionTainted && connection is not null)
        {
            TryIsolateTaintedPoolOnce(connection, failures);
        }

        // Step 5: Connection disposal (always attempted strictly once before releasing workspace lock).
        if (connection is not null)
        {
            try
            {
                await ExecuteConnectionDisposeAsync(connection).ConfigureAwait(false);
            }
            catch (SqliteException sqliteEx)
            {
                failures.Add(SqliteExceptionTranslator.Translate(sqliteEx, DatabaseKind, "DisposeConnection"));
            }
            catch (Exception ex)
            {
                failures.Add(ex);
            }
        }

        // Step 6: Unconditionally transition to terminal Disposed state (preserving _lastOutcome!)
        // strictly BEFORE releasing the workspace lock.
        _state = UowState.Disposed;

        // Step 7: ALWAYS release owned workspace lock strictly AFTER connection cleanup,
        // strictly once (guarded by _disposed), never swallowing release failure.
        if (_ownsLockHandle && _workspaceLockHandle is not null)
        {
            try
            {
                await _workspaceLockHandle.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                failures.Add(ex);
            }
        }

        if (failures.Count == 1)
        {
            ExceptionDispatchInfo.Capture(failures[0]).Throw();
        }

        if (failures.Count > 1)
        {
            LogCleanupFailures(_logger, DatabaseKind, "Dispose", failures.Count);
            throw new AggregateException(
                "One or more failures occurred while disposing the SQLite unit of work.",
                failures);
        }
    }

    private void SetState(UowState nextState)
    {
        _state = nextState;
        _lastOutcome = nextState switch
        {
            UowState.NotStarted => UnitOfWorkTransactionOutcome.NotStarted,
            UowState.Active => UnitOfWorkTransactionOutcome.Active,
            UowState.PreCommitCanceled => UnitOfWorkTransactionOutcome.PreCommitCanceled,
            UowState.CommitAttempted => UnitOfWorkTransactionOutcome.CommitAttempted,
            UowState.Committed => UnitOfWorkTransactionOutcome.Committed,
            UowState.CommitUncertain => UnitOfWorkTransactionOutcome.CommitUncertain,
            UowState.RolledBack => UnitOfWorkTransactionOutcome.RolledBack,
            UowState.RollbackFailed => UnitOfWorkTransactionOutcome.RollbackFailed,
            UowState.Disposed => _lastOutcome,
            _ => _lastOutcome
        };
    }

    private void TryIsolateTaintedPoolOnce(SqliteConnection? connection, List<Exception> cleanupFailures)
    {
        if (_poolClearAttempted || connection is null)
        {
            return;
        }

        _poolClearAttempted = true;

        // DEC-P101A-06.2 Option Pool-C + Pool-A fallback:
        // Factory-created write connections use Pooling=false (no pool reuse possible, 0 ClearPool calls).
        // When a custom ISqliteConnectionFactory returns a pooled connection, execute strictly ONE
        // underlying SqliteConnection.ClearPool(connection) on the active connection's owning pool mode.
        if (!IsConnectionPooled(connection))
        {
            _lastPoolClearOutcome = PoolClearOutcome.PoolClearNotRequired;
            return;
        }

        try
        {
            if (_cleanupHooks?.ClearConnectionPool is not null)
            {
                _cleanupHooks.ClearConnectionPool(connection);
            }
            else
            {
                SqliteConnection.ClearPool(connection);
            }

            _lastPoolClearOutcome = PoolClearOutcome.PoolClearSucceeded;
        }
        catch (SqliteException sqliteEx)
        {
            _lastPoolClearOutcome = PoolClearOutcome.PoolClearFailed;
            PersistenceException translated = SqliteExceptionTranslator.Translate(sqliteEx, DatabaseKind, "PoolClear");
            LogPoolClearFailed(_logger, DatabaseKind, _lastPoolClearOutcome, translated.GetType().Name, translated.HResult);
            cleanupFailures.Add(translated);
        }
        catch (Exception ex)
        {
            _lastPoolClearOutcome = PoolClearOutcome.PoolClearFailed;
            LogPoolClearFailed(_logger, DatabaseKind, _lastPoolClearOutcome, ex.GetType().Name, ex.HResult);
            cleanupFailures.Add(ex);
        }
    }

    private static bool IsConnectionPooled(SqliteConnection connection)
    {
        try
        {
            string connectionString = connection.ConnectionString;
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                return true;
            }

            SqliteConnectionStringBuilder builder = new(connectionString);
            return builder.Pooling;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    private Task ExecuteTransactionRollbackAsync(SqliteTransaction transaction, CancellationToken cancellationToken) =>
        _cleanupHooks?.RollbackTransactionAsync is not null
            ? _cleanupHooks.RollbackTransactionAsync(transaction, cancellationToken)
            : transaction.RollbackAsync(cancellationToken);

    private ValueTask ExecuteTransactionDisposeAsync(SqliteTransaction transaction) =>
        _cleanupHooks?.DisposeTransactionAsync is not null
            ? _cleanupHooks.DisposeTransactionAsync(transaction)
            : transaction.DisposeAsync();

    private ValueTask ExecuteConnectionDisposeAsync(SqliteConnection connection) =>
        _cleanupHooks?.DisposeConnectionAsync is not null
            ? _cleanupHooks.DisposeConnectionAsync(connection)
            : connection.DisposeAsync();

    private Exception TranslateAndLogIfSqlite(Exception exception, string operationName)
    {
        if (exception is SqliteException sqliteEx)
        {
            PersistenceException translated = SqliteExceptionTranslator.Translate(sqliteEx, DatabaseKind, operationName);
            LogTransactionFailed(
                _logger,
                DatabaseKind,
                operationName,
                translated.SqliteErrorCode,
                translated.SqliteExtendedErrorCode);
            return translated;
        }

        return exception;
    }

    private async ValueTask DisposeTaintedTransactionAsync(SqliteTransaction transaction, List<Exception> cleanupFailures)
    {
        if (_transactionDisposeAttempted)
        {
            _transaction = null;
            return;
        }

        _transactionDisposeAttempted = true;
        try
        {
            await ExecuteTransactionDisposeAsync(transaction).ConfigureAwait(false);
        }
        catch (SqliteException sqliteEx)
        {
            if (!IsNoActiveTransactionError(sqliteEx))
            {
                cleanupFailures.Add(SqliteExceptionTranslator.Translate(sqliteEx, DatabaseKind, "RollbackTransactionCleanup"));
            }
        }
        catch (Exception ex)
        {
            cleanupFailures.Add(ex);
        }
        finally
        {
            _transaction = null;
        }
    }

    private async ValueTask DisposeTaintedConnectionAsync(List<Exception> cleanupFailures)
    {
        SqliteConnection? connection = _connection;
        _connection = null;

        if (connection is null)
        {
            return;
        }

        try
        {
            await ExecuteConnectionDisposeAsync(connection).ConfigureAwait(false);
        }
        catch (SqliteException sqliteEx)
        {
            cleanupFailures.Add(SqliteExceptionTranslator.Translate(sqliteEx, DatabaseKind, "RollbackConnectionCleanup"));
        }
        catch (Exception ex)
        {
            cleanupFailures.Add(ex);
        }
    }

    private void ThrowPrimaryWithOptionalCleanupFailures(
        string operationName,
        string aggregateMessage,
        Exception primaryFailure,
        List<Exception> cleanupFailures)
    {
        if (cleanupFailures.Count == 0)
        {
            ExceptionDispatchInfo.Capture(primaryFailure).Throw();
        }

        LogCleanupFailures(_logger, DatabaseKind, operationName, cleanupFailures.Count);
        throw new AggregateException(aggregateMessage, [primaryFailure, .. cleanupFailures]);
    }

    private static bool IsNoActiveTransactionError(SqliteException exception) =>
        exception.SqliteErrorCode == 1
        && exception.Message.Contains("no transaction is active", StringComparison.OrdinalIgnoreCase);

    private void ValidateWorkspaceLockIfBound()
    {
        if (_workspaceLock is null || _workspaceLockHandle is null)
        {
            return;
        }

        if (!_workspaceLockHandle.IsHeld || !_workspaceLock.OwnsActiveHandle(_workspaceLockHandle))
        {
            throw new WorkspaceLockUnavailableException(
                $"Workspace lock handle for '{_workspaceLockHandle.WorkspaceRootDirectory}' is no longer actively held.");
        }

        if (_workspaceLockHandle.WasAbandoned && !_workspaceLockHandle.IsAbandonedRecoveryCompleted)
        {
            throw new WorkspaceLockUnavailableException(
                $"Workspace lock for '{_workspaceLockHandle.WorkspaceRootDirectory}' was acquired from an abandoned OS mutex and has not completed crash recovery.");
        }
    }

    private static (DatabaseKind Kind, string? CompanyId) InferDatabaseTarget(
        string workspaceRootDirectory,
        string databasePath)
    {
        try
        {
            string fullRoot = Path.GetFullPath(workspaceRootDirectory);
            string fullPath = Path.GetFullPath(databasePath);
            string relative = Path.GetRelativePath(fullRoot, fullPath);
            string[] segments = relative.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);

            if (segments.Length == 3
                && string.Equals(segments[0], WorkspacePathGuard.CompaniesFolderName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(segments[2], WorkspacePathGuard.CompanyDatabaseFileName, StringComparison.OrdinalIgnoreCase))
            {
                return (DatabaseKind.Company, segments[1]);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // Fall back to Registry metadata for M1 path-only construction; path guard still validates on open.
        }

        return (DatabaseKind.Registry, null);
    }

    [LoggerMessage(
        EventId = 2001,
        Level = LogLevel.Debug,
        Message = "SQLite BEGIN IMMEDIATE transaction started. DatabaseKind={DatabaseKind}")]
    private static partial void LogTransactionStarted(ILogger logger, DatabaseKind databaseKind);

    [LoggerMessage(
        EventId = 2002,
        Level = LogLevel.Debug,
        Message = "SQLite transaction committed. DatabaseKind={DatabaseKind}")]
    private static partial void LogTransactionCommitted(ILogger logger, DatabaseKind databaseKind);

    [LoggerMessage(
        EventId = 2003,
        Level = LogLevel.Debug,
        Message = "SQLite transaction rolled back. DatabaseKind={DatabaseKind}")]
    private static partial void LogTransactionRolledBack(ILogger logger, DatabaseKind databaseKind);

    [LoggerMessage(
        EventId = 2004,
        Level = LogLevel.Warning,
        Message = "SQLite transaction operation failed. DatabaseKind={DatabaseKind}, Operation={OperationName}, SqliteCode={SqliteErrorCode}, SqliteExtendedCode={SqliteExtendedErrorCode}")]
    private static partial void LogTransactionFailed(
        ILogger logger,
        DatabaseKind databaseKind,
        string operationName,
        int? sqliteErrorCode,
        int? sqliteExtendedErrorCode);

    [LoggerMessage(
        EventId = 2005,
        Level = LogLevel.Warning,
        Message = "SQLite unit-of-work cleanup encountered failures. DatabaseKind={DatabaseKind}, Operation={OperationName}, CleanupFailureCount={CleanupFailureCount}")]
    private static partial void LogCleanupFailures(
        ILogger logger,
        DatabaseKind databaseKind,
        string operationName,
        int cleanupFailureCount);

    [LoggerMessage(
        EventId = 2006,
        Level = LogLevel.Warning,
        Message = "SQLite tainted-connection pool isolation failed. DatabaseKind={DatabaseKind}, PoolClearOutcome={PoolClearOutcome}, ExceptionType={ExceptionType}, HResult={HResult}")]
    private static partial void LogPoolClearFailed(
        ILogger logger,
        DatabaseKind databaseKind,
        PoolClearOutcome poolClearOutcome,
        string exceptionType,
        int hResult);
}
