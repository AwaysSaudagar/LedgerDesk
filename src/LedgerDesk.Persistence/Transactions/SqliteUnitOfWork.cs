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
/// Internal Persistence-only fault-injection seam for testing deterministic rollback and disposal
/// cleanup ordering without modifying production behavior.
/// </summary>
internal sealed record UnitOfWorkCleanupHooks(
    Func<SqliteTransaction, CancellationToken, Task>? RollbackTransactionAsync = null,
    Func<SqliteTransaction, ValueTask>? DisposeTransactionAsync = null,
    Func<SqliteConnection, ValueTask>? DisposeConnectionAsync = null);

/// <summary>
/// Hardened SQLite implementation of <see cref="IUnitOfWork"/> and <see cref="ISqliteTransactionContext"/>
/// enforcing native <c>BEGIN IMMEDIATE</c> write transactions, explicit failure/cancellation lifecycle
/// states, sanitized exception translation, and deterministic connection-before-lock disposal.
/// </summary>
public sealed partial class SqliteUnitOfWork : IUnitOfWork, ISqliteTransactionContext
{
    private enum UowState
    {
        Idle = 0,
        Active = 1,
        FaultedPendingRollback = 2,
        IdleCompleted = 3,
        Disposed = 4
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
    private UowState _state = UowState.Idle;
    private bool _connectionTainted;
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

    public bool HasActiveTransaction => _state is UowState.Active or UowState.FaultedPendingRollback;

    public bool IsCompleted => _state is UowState.IdleCompleted or UowState.Disposed;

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

        if (_state == UowState.FaultedPendingRollback)
        {
            throw new InvalidOperationException(
                "The current SQLite transaction is faulted pending rollback. Roll back or dispose this unit of work before starting a new transaction.");
        }

        if (_state == UowState.Active)
        {
            throw new InvalidOperationException("A SQLite transaction is already active on this unit of work.");
        }

        if (_connectionTainted)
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
            _transaction = _connection.BeginTransaction(IsolationLevel.Unspecified, deferred: false);
            _state = UowState.Active;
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

        if (_state == UowState.FaultedPendingRollback)
        {
            throw new InvalidOperationException(
                "Cannot commit a transaction in FaultedPendingRollback state. Call RollbackAsync or dispose this unit of work.");
        }

        if (_state != UowState.Active || _transaction is null || _connection is null)
        {
            throw new InvalidOperationException("No active SQLite transaction to commit.");
        }

        ValidateWorkspaceLockIfBound();

        // Honor cancellation strictly BEFORE initiating COMMIT; if canceled, transition to
        // FaultedPendingRollback leaving the transaction open for explicit rollback or disposal.
        if (cancellationToken.IsCancellationRequested)
        {
            _state = UowState.FaultedPendingRollback;
            throw new OperationCanceledException(
                "Transaction commit was canceled prior to COMMIT. The transaction remains open in FaultedPendingRollback state and must be rolled back or disposed.",
                cancellationToken);
        }

        try
        {
            await _transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            await ExecuteTransactionDisposeAsync(_transaction).ConfigureAwait(false);
            _transaction = null;
            _state = UowState.IdleCompleted;
            LogTransactionCommitted(_logger, DatabaseKind);
        }
        catch (SqliteException ex)
        {
            _connectionTainted = true;
            _state = UowState.FaultedPendingRollback;
            PersistenceException translated = SqliteExceptionTranslator.Translate(ex, DatabaseKind, "Commit");
            LogTransactionFailed(_logger, DatabaseKind, "Commit", translated.SqliteErrorCode, translated.SqliteExtendedErrorCode);
            throw translated;
        }
    }

    public async Task RollbackAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        if (_state is not (UowState.Active or UowState.FaultedPendingRollback) || _transaction is null)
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
            _transaction = null;
            _state = UowState.IdleCompleted;

            Exception primaryFailure = TranslateAndLogIfSqlite(rollbackEx, "Rollback");
            List<Exception> cleanupFailures = [];

            // Path A: Rollback failed before transaction disposal -> attempt transaction disposal once,
            // then always attempt connection disposal regardless of transaction disposal outcome.
            await DisposeTaintedTransactionAsync(transaction, cleanupFailures).ConfigureAwait(false);
            await DisposeTaintedConnectionAsync(cleanupFailures).ConfigureAwait(false);

            ThrowPrimaryWithOptionalCleanupFailures(
                "Rollback",
                "SQLite transaction rollback failed and additional cleanup errors occurred.",
                primaryFailure,
                cleanupFailures);
        }

        // Phase B: Rollback succeeded; clear transaction state and dispose transaction strictly once.
        _transaction = null;
        _state = UowState.IdleCompleted;

        try
        {
            await ExecuteTransactionDisposeAsync(transaction).ConfigureAwait(false);
            LogTransactionRolledBack(_logger, DatabaseKind);
        }
        catch (Exception txDisposeEx)
        {
            _connectionTainted = true;

            Exception primaryFailure = TranslateAndLogIfSqlite(txDisposeEx, "RollbackTransactionDispose");
            List<Exception> cleanupFailures = [];

            // Path B: Transaction disposal already attempted and failed -> DO NOT dispose transaction
            // a second time; proceed directly to connection cleanup and preserve both failures if needed.
            await DisposeTaintedConnectionAsync(cleanupFailures).ConfigureAwait(false);

            ThrowPrimaryWithOptionalCleanupFailures(
                "RollbackTransactionDispose",
                "SQLite transaction disposal failed after rollback and connection cleanup also failed.",
                primaryFailure,
                cleanupFailures);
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
        SqliteConnection? connection = _connection;
        _connection = null;

        List<Exception> failures = [];

        // Step 1: Best-effort rollback of an active/faulted transaction.
        if (transaction is not null
            && stateBeforeDispose is UowState.Active or UowState.FaultedPendingRollback
            && connection is { State: ConnectionState.Open })
        {
            try
            {
                await ExecuteTransactionRollbackAsync(transaction, CancellationToken.None).ConfigureAwait(false);
            }
            catch (SqliteException sqliteEx)
            {
                if (!IsNoActiveTransactionError(sqliteEx))
                {
                    failures.Add(SqliteExceptionTranslator.Translate(sqliteEx, DatabaseKind, "DisposeRollback"));
                }
            }
            catch (Exception ex)
            {
                failures.Add(ex);
            }
        }

        // Step 2: Transaction disposal (always attempted when transaction is present).
        if (transaction is not null)
        {
            try
            {
                await ExecuteTransactionDisposeAsync(transaction).ConfigureAwait(false);
            }
            catch (SqliteException sqliteEx)
            {
                if (!IsNoActiveTransactionError(sqliteEx))
                {
                    failures.Add(SqliteExceptionTranslator.Translate(sqliteEx, DatabaseKind, "DisposeTransaction"));
                }
            }
            catch (Exception ex)
            {
                failures.Add(ex);
            }
        }

        // Step 3: Connection disposal (always attempted before releasing workspace lock).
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

        // Step 4: Unconditionally transition to terminal Disposed state before releasing workspace lock.
        _state = UowState.Disposed;

        // Step 5: ALWAYS release owned workspace lock strictly AFTER connection cleanup,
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
}
