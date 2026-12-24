using System.Runtime.ExceptionServices;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Configuration;
using LedgerDesk.Persistence.Connections;
using LedgerDesk.Persistence.Execution;
using LedgerDesk.Persistence.Security;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LedgerDesk.Persistence.Transactions;

/// <summary>
/// Workspace-lock-coordinated, schema-readiness-verified factory for runtime SQLite
/// <see cref="IUnitOfWork"/> write sessions and <see cref="SqliteLockedReadOnlySession"/> read sessions.
/// </summary>
/// <remarks>
/// Coordinates both runtime write units of work and runtime read-only sessions with exclusive P9.4
/// workspace operations (backup, restore, recovery) by acquiring and holding <see cref="IWorkspaceLock"/>
/// before schema-readiness inspection and retaining it until the SQLite connection is closed and disposed.
/// Never auto-creates databases, never auto-migrates schemas, and never acknowledges abandoned lock recovery.
/// </remarks>
public sealed partial class SqliteUnitOfWorkFactory : IUnitOfWorkFactory
{
    private static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(30);

    private readonly SqliteWorkspaceOptions _options;
    private readonly ISqliteConnectionFactory _connectionFactory;
    private readonly IWorkspaceLock _workspaceLock;
    private readonly ISchemaMigrationRunner _migrationRunner;
    private readonly TimeSpan _lockTimeout;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<SqliteUnitOfWorkFactory> _logger;
    private readonly Func<SqliteConnection, ValueTask>? _disposeConnectionOnFailureAsync;

    public SqliteUnitOfWorkFactory(
        SqliteWorkspaceOptions options,
        ISqliteConnectionFactory connectionFactory,
        IWorkspaceLock workspaceLock,
        ISchemaMigrationRunner migrationRunner,
        ILoggerFactory? loggerFactory = null)
        : this(
            options,
            connectionFactory,
            workspaceLock,
            migrationRunner,
            DefaultLockTimeout,
            loggerFactory,
            disposeConnectionOnFailureAsync: null)
    {
    }

    internal SqliteUnitOfWorkFactory(
        SqliteWorkspaceOptions options,
        ISqliteConnectionFactory connectionFactory,
        IWorkspaceLock workspaceLock,
        ISchemaMigrationRunner migrationRunner,
        TimeSpan lockTimeout,
        ILoggerFactory? loggerFactory = null,
        Func<SqliteConnection, ValueTask>? disposeConnectionOnFailureAsync = null)
    {
        _options = Guard.NotNull(options);
        _connectionFactory = Guard.NotNull(connectionFactory);
        _workspaceLock = Guard.NotNull(workspaceLock);
        _migrationRunner = Guard.NotNull(migrationRunner);

        if (lockTimeout != Timeout.InfiniteTimeSpan && lockTimeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(lockTimeout),
                lockTimeout,
                "Lock timeout must be non-negative or Timeout.InfiniteTimeSpan.");
        }

        _lockTimeout = lockTimeout;
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        _logger = _loggerFactory.CreateLogger<SqliteUnitOfWorkFactory>();
        _disposeConnectionOnFailureAsync = disposeConnectionOnFailureAsync;
    }

    public async Task<IUnitOfWork> CreateRegistryUnitOfWorkAsync(CancellationToken cancellationToken = default)
    {
        IWorkspaceLockHandle ownedLock = await AcquireNonAbandonedLockAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await VerifySchemaReadyAsync(DatabaseKind.Registry, validatedCompanyId: null, cancellationToken)
                .ConfigureAwait(false);

            LogUnitOfWorkOpened(_logger, DatabaseKind.Registry, ownsLock: true);
            return new SqliteUnitOfWork(
                _connectionFactory,
                DatabaseKind.Registry,
                companyId: null,
                _workspaceLock,
                ownedLock,
                ownsLockHandle: true,
                _loggerFactory.CreateLogger<SqliteUnitOfWork>());
        }
        catch (Exception primaryFailure)
        {
            await CleanupOnCreationFailureAsync(
                    DatabaseKind.Registry,
                    "CreateRegistryUnitOfWork",
                    connection: null,
                    ownedLock,
                    primaryFailure)
                .ConfigureAwait(false);
            throw;
        }
    }

    public async Task<IUnitOfWork> CreateRegistryUnitOfWorkAsync(
        IWorkspaceLockHandle heldWorkspaceLock,
        CancellationToken cancellationToken = default)
    {
        ValidateHeldWorkspaceLock(heldWorkspaceLock);
        await VerifySchemaReadyAsync(DatabaseKind.Registry, validatedCompanyId: null, cancellationToken)
            .ConfigureAwait(false);

        LogUnitOfWorkOpened(_logger, DatabaseKind.Registry, ownsLock: false);
        return new SqliteUnitOfWork(
            _connectionFactory,
            DatabaseKind.Registry,
            companyId: null,
            _workspaceLock,
            heldWorkspaceLock,
            ownsLockHandle: false,
            _loggerFactory.CreateLogger<SqliteUnitOfWork>());
    }

    public async Task<IUnitOfWork> CreateCompanyUnitOfWorkAsync(
        string companyId,
        CancellationToken cancellationToken = default)
    {
        string validatedCompanyId = WorkspacePathGuard.ValidateCompanyId(companyId);

        IWorkspaceLockHandle ownedLock = await AcquireNonAbandonedLockAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await VerifySchemaReadyAsync(DatabaseKind.Company, validatedCompanyId, cancellationToken)
                .ConfigureAwait(false);

            LogUnitOfWorkOpened(_logger, DatabaseKind.Company, ownsLock: true);
            return new SqliteUnitOfWork(
                _connectionFactory,
                DatabaseKind.Company,
                validatedCompanyId,
                _workspaceLock,
                ownedLock,
                ownsLockHandle: true,
                _loggerFactory.CreateLogger<SqliteUnitOfWork>());
        }
        catch (Exception primaryFailure)
        {
            await CleanupOnCreationFailureAsync(
                    DatabaseKind.Company,
                    "CreateCompanyUnitOfWork",
                    connection: null,
                    ownedLock,
                    primaryFailure)
                .ConfigureAwait(false);
            throw;
        }
    }

    public async Task<IUnitOfWork> CreateCompanyUnitOfWorkAsync(
        string companyId,
        IWorkspaceLockHandle heldWorkspaceLock,
        CancellationToken cancellationToken = default)
    {
        ValidateHeldWorkspaceLock(heldWorkspaceLock);
        string validatedCompanyId = WorkspacePathGuard.ValidateCompanyId(companyId);

        await VerifySchemaReadyAsync(DatabaseKind.Company, validatedCompanyId, cancellationToken)
            .ConfigureAwait(false);

        LogUnitOfWorkOpened(_logger, DatabaseKind.Company, ownsLock: false);
        return new SqliteUnitOfWork(
            _connectionFactory,
            DatabaseKind.Company,
            validatedCompanyId,
            _workspaceLock,
            heldWorkspaceLock,
            ownsLockHandle: false,
            _loggerFactory.CreateLogger<SqliteUnitOfWork>());
    }

    /// <summary>
    /// Acquires the workspace lock, verifies registry schema readiness, and opens a non-pooled
    /// read-only session that closes the SQLite connection before releasing the workspace lock.
    /// </summary>
    public async Task<SqliteLockedReadOnlySession> OpenRegistryReadOnlySessionAsync(
        CancellationToken cancellationToken = default)
    {
        IWorkspaceLockHandle ownedLock = await AcquireNonAbandonedLockAsync(cancellationToken).ConfigureAwait(false);
        SqliteConnection? connection = null;
        try
        {
            await VerifySchemaReadyAsync(DatabaseKind.Registry, validatedCompanyId: null, cancellationToken)
                .ConfigureAwait(false);

            connection = await _connectionFactory
                .OpenRegistryReadOnlyConnectionAsync(cancellationToken)
                .ConfigureAwait(false);

            LogReadOnlySessionOpened(_logger, DatabaseKind.Registry, ownsLock: true);
            return new SqliteLockedReadOnlySession(
                DatabaseKind.Registry,
                companyId: null,
                connection,
                ownedLock);
        }
        catch (Exception primaryFailure)
        {
            await CleanupOnCreationFailureAsync(
                    DatabaseKind.Registry,
                    "OpenRegistryReadOnlySession",
                    connection,
                    ownedLock,
                    primaryFailure)
                .ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Validates caller ownership of <paramref name="heldWorkspaceLock"/>, verifies registry schema
    /// readiness, and opens a non-pooled read-only session without taking ownership of the caller's lock.
    /// </summary>
    public async Task<SqliteLockedReadOnlySession> OpenRegistryReadOnlySessionAsync(
        IWorkspaceLockHandle heldWorkspaceLock,
        CancellationToken cancellationToken = default)
    {
        ValidateHeldWorkspaceLock(heldWorkspaceLock);
        await VerifySchemaReadyAsync(DatabaseKind.Registry, validatedCompanyId: null, cancellationToken)
            .ConfigureAwait(false);

        SqliteConnection connection = await _connectionFactory
            .OpenRegistryReadOnlyConnectionAsync(cancellationToken)
            .ConfigureAwait(false);
        try
        {
            LogReadOnlySessionOpened(_logger, DatabaseKind.Registry, ownsLock: false);
            return new SqliteLockedReadOnlySession(
                DatabaseKind.Registry,
                companyId: null,
                connection,
                ownedLockHandle: null);
        }
        catch (Exception primaryFailure)
        {
            await CleanupOnCreationFailureAsync(
                    DatabaseKind.Registry,
                    "OpenRegistryReadOnlySession",
                    connection,
                    ownedLock: null,
                    primaryFailure)
                .ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Acquires the workspace lock, verifies company schema readiness for <paramref name="companyId"/>,
    /// and opens a non-pooled read-only session that closes the SQLite connection before releasing the lock.
    /// </summary>
    public async Task<SqliteLockedReadOnlySession> OpenCompanyReadOnlySessionAsync(
        string companyId,
        CancellationToken cancellationToken = default)
    {
        string validatedCompanyId = WorkspacePathGuard.ValidateCompanyId(companyId);

        IWorkspaceLockHandle ownedLock = await AcquireNonAbandonedLockAsync(cancellationToken).ConfigureAwait(false);
        SqliteConnection? connection = null;
        try
        {
            await VerifySchemaReadyAsync(DatabaseKind.Company, validatedCompanyId, cancellationToken)
                .ConfigureAwait(false);

            connection = await _connectionFactory
                .OpenCompanyReadOnlyConnectionAsync(validatedCompanyId, cancellationToken)
                .ConfigureAwait(false);

            LogReadOnlySessionOpened(_logger, DatabaseKind.Company, ownsLock: true);
            return new SqliteLockedReadOnlySession(
                DatabaseKind.Company,
                validatedCompanyId,
                connection,
                ownedLock);
        }
        catch (Exception primaryFailure)
        {
            await CleanupOnCreationFailureAsync(
                    DatabaseKind.Company,
                    "OpenCompanyReadOnlySession",
                    connection,
                    ownedLock,
                    primaryFailure)
                .ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Validates caller ownership of <paramref name="heldWorkspaceLock"/>, verifies company schema
    /// readiness for <paramref name="companyId"/>, and opens a non-pooled read-only session without
    /// taking ownership of the caller's lock.
    /// </summary>
    public async Task<SqliteLockedReadOnlySession> OpenCompanyReadOnlySessionAsync(
        string companyId,
        IWorkspaceLockHandle heldWorkspaceLock,
        CancellationToken cancellationToken = default)
    {
        ValidateHeldWorkspaceLock(heldWorkspaceLock);
        string validatedCompanyId = WorkspacePathGuard.ValidateCompanyId(companyId);

        await VerifySchemaReadyAsync(DatabaseKind.Company, validatedCompanyId, cancellationToken)
            .ConfigureAwait(false);

        SqliteConnection connection = await _connectionFactory
            .OpenCompanyReadOnlyConnectionAsync(validatedCompanyId, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            LogReadOnlySessionOpened(_logger, DatabaseKind.Company, ownsLock: false);
            return new SqliteLockedReadOnlySession(
                DatabaseKind.Company,
                validatedCompanyId,
                connection,
                ownedLockHandle: null);
        }
        catch (Exception primaryFailure)
        {
            await CleanupOnCreationFailureAsync(
                    DatabaseKind.Company,
                    "OpenCompanyReadOnlySession",
                    connection,
                    ownedLock: null,
                    primaryFailure)
                .ConfigureAwait(false);
            throw;
        }
    }

    private async Task<IWorkspaceLockHandle> AcquireNonAbandonedLockAsync(CancellationToken cancellationToken)
    {
        IWorkspaceLockHandle lockHandle = await _workspaceLock
            .AcquireAsync(_lockTimeout, cancellationToken)
            .ConfigureAwait(false);

        if (lockHandle.WasAbandoned)
        {
            WorkspaceLockUnavailableException abandonedFailure = new(
                $"Workspace lock for '{_options.WorkspaceRootDirectory}' was acquired from an abandoned OS mutex. " +
                "Crash recovery must complete and acknowledge recovery before runtime database sessions can be opened.");

            await CleanupOnCreationFailureAsync(
                    databaseKind: null,
                    "AcquireNonAbandonedLock",
                    connection: null,
                    lockHandle,
                    abandonedFailure)
                .ConfigureAwait(false);
        }

        return lockHandle;
    }

    private async Task CleanupOnCreationFailureAsync(
        DatabaseKind? databaseKind,
        string operationName,
        SqliteConnection? connection,
        IWorkspaceLockHandle? ownedLock,
        Exception primaryFailure)
    {
        List<Exception> cleanupFailures = [];

        // Step 1: Close connection first (if opened); failure MUST NOT prevent releasing the owned lock.
        if (connection is not null)
        {
            try
            {
                if (_disposeConnectionOnFailureAsync is not null)
                {
                    await _disposeConnectionOnFailureAsync(connection).ConfigureAwait(false);
                }
                else
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch (SqliteException sqliteEx)
            {
                cleanupFailures.Add(SqliteExceptionTranslator.Translate(
                    sqliteEx,
                    databaseKind,
                    "SessionCreationConnectionCleanup"));
            }
            catch (Exception connEx)
            {
                cleanupFailures.Add(connEx);
            }
        }

        // Step 2: Always release owned workspace lock after connection cleanup.
        if (ownedLock is not null)
        {
            try
            {
                await ownedLock.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception lockEx)
            {
                cleanupFailures.Add(lockEx);
            }
        }

        // Step 3: Preserve primary failure unchanged if cleanup succeeded, or compose AggregateException
        // with primaryFailure at index 0 and all sanitized cleanup failures preserved in order.
        if (cleanupFailures.Count == 0)
        {
            ExceptionDispatchInfo.Capture(primaryFailure).Throw();
        }

        LogCreationCleanupFailures(_logger, databaseKind, operationName, cleanupFailures.Count);
        throw new AggregateException(
            "Database session creation failed and additional cleanup errors occurred.",
            [primaryFailure, .. cleanupFailures]);
    }

    private void ValidateHeldWorkspaceLock(IWorkspaceLockHandle heldWorkspaceLock)
    {
        Guard.NotNull(heldWorkspaceLock);

        if (!heldWorkspaceLock.IsHeld)
        {
            throw new WorkspaceLockUnavailableException(
                "Workspace lock handle is disposed or no longer held; database session cannot be opened.");
        }

        if (!string.Equals(
                heldWorkspaceLock.WorkspaceRootDirectory,
                _options.WorkspaceRootDirectory,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new WorkspaceLockUnavailableException(
                $"Workspace lock handle targets '{heldWorkspaceLock.WorkspaceRootDirectory}', which does not match workspace '{_options.WorkspaceRootDirectory}'.");
        }

        if (!_workspaceLock.OwnsActiveHandle(heldWorkspaceLock))
        {
            throw new WorkspaceLockUnavailableException(
                $"Supplied workspace lock handle does not represent active ownership of workspace '{_options.WorkspaceRootDirectory}'.");
        }

        if (heldWorkspaceLock.WasAbandoned && !heldWorkspaceLock.IsAbandonedRecoveryCompleted)
        {
            throw new WorkspaceLockUnavailableException(
                $"Workspace lock for '{_options.WorkspaceRootDirectory}' was acquired from an abandoned OS mutex. " +
                "Crash recovery must complete and acknowledge recovery before runtime database sessions can be opened.");
        }
    }

    private async Task VerifySchemaReadyAsync(
        DatabaseKind databaseKind,
        string? validatedCompanyId,
        CancellationToken cancellationToken)
    {
        SchemaMigrationStatus status = databaseKind == DatabaseKind.Registry
            ? await _migrationRunner.InspectRegistrySchemaAsync(cancellationToken).ConfigureAwait(false)
            : await _migrationRunner.InspectCompanySchemaAsync(validatedCompanyId!, cancellationToken).ConfigureAwait(false);

        if (status.CurrentVersion == 0)
        {
            LogSchemaNotReady(_logger, databaseKind, status.CurrentVersion, status.LatestAvailableVersion);
            throw new DatabaseNotReadyException(
                databaseKind,
                status.CurrentVersion,
                status.LatestAvailableVersion,
                $"{databaseKind} database does not exist or has not been migrated (current version 0, required version {status.LatestAvailableVersion}). Run schema migrations before opening a runtime session.",
                "SchemaReadinessCheck");
        }

        if (status.HasPendingMigrations)
        {
            LogSchemaNotReady(_logger, databaseKind, status.CurrentVersion, status.LatestAvailableVersion);
            throw new DatabaseNotReadyException(
                databaseKind,
                status.CurrentVersion,
                status.LatestAvailableVersion,
                $"{databaseKind} database has pending schema migrations (current version {status.CurrentVersion}, required version {status.LatestAvailableVersion}). Run schema migrations before opening a runtime session.",
                "SchemaReadinessCheck");
        }
    }

    [LoggerMessage(
        EventId = 2051,
        Level = LogLevel.Debug,
        Message = "SQLite runtime unit of work opened. DatabaseKind={DatabaseKind}, OwnsWorkspaceLock={OwnsLock}")]
    private static partial void LogUnitOfWorkOpened(ILogger logger, DatabaseKind databaseKind, bool ownsLock);

    [LoggerMessage(
        EventId = 2052,
        Level = LogLevel.Debug,
        Message = "SQLite locked read-only session opened. DatabaseKind={DatabaseKind}, OwnsWorkspaceLock={OwnsLock}")]
    private static partial void LogReadOnlySessionOpened(ILogger logger, DatabaseKind databaseKind, bool ownsLock);

    [LoggerMessage(
        EventId = 2053,
        Level = LogLevel.Warning,
        Message = "Database failed schema readiness check. DatabaseKind={DatabaseKind}, CurrentVersion={CurrentVersion}, RequiredVersion={RequiredVersion}")]
    private static partial void LogSchemaNotReady(
        ILogger logger,
        DatabaseKind databaseKind,
        int currentVersion,
        int requiredVersion);

    [LoggerMessage(
        EventId = 2054,
        Level = LogLevel.Warning,
        Message = "Database session creation cleanup encountered failures. DatabaseKind={DatabaseKind}, Operation={OperationName}, CleanupFailureCount={CleanupFailureCount}")]
    private static partial void LogCreationCleanupFailures(
        ILogger logger,
        DatabaseKind? databaseKind,
        string operationName,
        int cleanupFailureCount);
}
