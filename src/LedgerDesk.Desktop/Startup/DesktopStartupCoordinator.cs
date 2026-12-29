using LedgerDesk.Application.Abstractions;
using LedgerDesk.DataAccess.TypeHandlers;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Connections;
using LedgerDesk.Persistence.Execution;
using LedgerDesk.Persistence.Security;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace LedgerDesk.Desktop.Startup;

/// <summary>
/// Deterministic, WPF-window-free desktop startup coordinator implementing the Revision 4
/// four-case registry bootstrap, read-only pre-flight schema check, mandatory startup crash recovery
/// before registry migration, startup-only lock scoping, and sanitized 8-state outcome classification.
/// </summary>
public sealed partial class DesktopStartupCoordinator
{
    /// <summary>
    /// Approved default startup workspace-lock timeout (<c>DEC-P95-06</c> Option A: 5 seconds).
    /// </summary>
    public static readonly TimeSpan DefaultStartupLockTimeout = TimeSpan.FromSeconds(5);

    private readonly ISqliteConnectionFactory _connectionFactory;
    private readonly IWorkspaceLock _workspaceLock;
    private readonly IWorkspaceRecoveryService _recoveryService;
    private readonly ISchemaMigrationRunner _migrationRunner;
    private readonly ILogger<DesktopStartupCoordinator> _logger;

    public DesktopStartupCoordinator(
        ISqliteConnectionFactory connectionFactory,
        IWorkspaceLock workspaceLock,
        IWorkspaceRecoveryService recoveryService,
        ISchemaMigrationRunner migrationRunner,
        ILogger<DesktopStartupCoordinator> logger,
        TimeSpan? startupLockTimeout = null)
    {
        _connectionFactory = Guard.NotNull(connectionFactory);
        _workspaceLock = Guard.NotNull(workspaceLock);
        _recoveryService = Guard.NotNull(recoveryService);
        _migrationRunner = Guard.NotNull(migrationRunner);
        _logger = Guard.NotNull(logger);

        TimeSpan effectiveTimeout = startupLockTimeout ?? DefaultStartupLockTimeout;
        if (effectiveTimeout != Timeout.InfiniteTimeSpan && effectiveTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(startupLockTimeout),
                startupLockTimeout,
                "Startup lock timeout must be positive or Timeout.InfiniteTimeSpan.");
        }

        StartupLockTimeout = effectiveTimeout;
    }

    public TimeSpan StartupLockTimeout { get; }

    public async Task<DesktopStartupOutcome> ExecuteStartupAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!DapperTypeHandlerRegistrar.IsRegistered)
        {
            DapperTypeHandlerRegistrar.RegisterAll();
        }

        string logDirectory = _connectionFactory.LogDirectory;

        try
        {
            await using IWorkspaceLockHandle startupLock = await _workspaceLock
                .AcquireAsync(StartupLockTimeout, cancellationToken)
                .ConfigureAwait(false);

            bool registryFileExists = _connectionFactory.RegistryDatabaseExists();

            // Case A: registry.db does not exist (fresh workspace).
            // Run RecoverWorkspaceAsync on its verified non-mutating fast path (acknowledges any abandoned
            // OS mutex without creating registry.db) and DO NOT auto-create or migrate (DEC-P95-02 Option A).
            if (!registryFileExists)
            {
                WorkspaceRecoverySummary freshSummary = await _recoveryService
                    .RecoverWorkspaceAsync(startupLock, cancellationToken)
                    .ConfigureAwait(false);

                DesktopStartupOutcome freshOutcome = DesktopStartupOutcome.FromRecoverySummary(
                    freshSummary,
                    registrySchemaStatus: null,
                    logDirectory);

                LogStartupCompleted(
                    _logger,
                    freshOutcome.Status,
                    freshOutcome.DiagnosticCode,
                    freshOutcome.RegistryWasInitialized,
                    freshOutcome.AbandonedLockRecovered,
                    freshOutcome.CompletedCount,
                    freshOutcome.RolledBackCount,
                    freshOutcome.FailedBackupCount,
                    freshOutcome.QuarantinedBackupCount,
                    freshOutcome.DeferredCount,
                    freshOutcome.ManualRecoveryCompanyIds.Count);

                return freshOutcome;
            }

            // Existing registry.db: run strictly read-only schema inspection FIRST.
            // Catches Case B2 (unversioned objects / empty schema_migrations) and Case C-1
            // (header/catalog/schema_migrations corruption, incompatible future version, checksum mismatch)
            // before RecoverWorkspaceAsync is ever invoked or any ReadWrite connection is opened.
            SchemaMigrationStatus schemaStatus = await _migrationRunner
                .InspectRegistrySchemaAsync(cancellationToken)
                .ConfigureAwait(false);

            // Case B1: registry.db exists on disk as an empty 0-table SQLite file.
            // Do NOT call RecoverWorkspaceAsync (workspace_operations_log does not exist) and
            // do NOT auto-migrate (DEC-P95-02 Option A). Fail closed without acknowledging abandoned lock.
            if (schemaStatus.CurrentVersion == 0)
            {
                const string uninitializedCode = "REGISTRY_EXISTS_UNINITIALIZED";
                LogStartupRecoveryOrSchemaFailed(_logger, uninitializedCode, nameof(SchemaMigrationStatus));
                return DesktopStartupOutcome.RecoveryOrSchemaFailure(uninitializedCode, logDirectory);
            }

            // Case C-2 or Case D (schemaStatus.CurrentVersion >= 1):
            // Progress into mandatory WorkspaceRecoveryService.RecoverWorkspaceAsync FIRST (strictly before
            // any registry migration). Inside RecoverWorkspaceAsync, VerifySqliteIntegrityAndForeignKeysAsync
            // runs strictly ReadOnly BEFORE OpenExistingRegistryWriteConnectionAsync, catching Case C-2
            // (PRAGMA integrity_check / foreign_key_check failures) without ReadWrite opens, mutations, or
            // abandoned-mutex acknowledgement.
            WorkspaceRecoverySummary summary = await _recoveryService
                .RecoverWorkspaceAsync(startupLock, cancellationToken)
                .ConfigureAwait(false);

            // DEC-P95-01 Option A: ManualRecoveryRequired stops startup; do NOT run registry migration.
            if (summary.HasManualRecoveryRequired)
            {
                DesktopStartupOutcome manualOutcome = DesktopStartupOutcome.FromRecoverySummary(
                    summary,
                    schemaStatus,
                    logDirectory);

                LogStartupManualRecoveryRequired(
                    _logger,
                    manualOutcome.ManualRecoveryCompanyIds.Count,
                    manualOutcome.AbandonedLockRecovered);

                return manualOutcome;
            }

            // DEC-P95-02 Option A: Migrate an existing valid initialized registry ONLY after recovery
            // succeeds (abandoned OS mutex is now acknowledged per DEC-P94-04) and only when pending.
            if (schemaStatus.HasPendingMigrations)
            {
                await _migrationRunner
                    .MigrateRegistryAsync(startupLock, cancellationToken)
                    .ConfigureAwait(false);

                schemaStatus = await _migrationRunner
                    .InspectRegistrySchemaAsync(cancellationToken)
                    .ConfigureAwait(false);
            }

            DesktopStartupOutcome outcome = DesktopStartupOutcome.FromRecoverySummary(
                summary,
                schemaStatus,
                logDirectory);

            LogStartupCompleted(
                _logger,
                outcome.Status,
                outcome.DiagnosticCode,
                outcome.RegistryWasInitialized,
                outcome.AbandonedLockRecovered,
                outcome.CompletedCount,
                outcome.RolledBackCount,
                outcome.FailedBackupCount,
                outcome.QuarantinedBackupCount,
                outcome.DeferredCount,
                outcome.ManualRecoveryCompanyIds.Count);

            return outcome;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (WorkspaceLockUnavailableException ex)
        {
            LogStartupLockUnavailable(_logger, ex.GetType().Name);
            return DesktopStartupOutcome.LockUnavailable(logDirectory);
        }
        catch (WorkspaceRecoveryException ex)
        {
            // Log ONLY FailureCode and exception type — never raw InnerException text or ex.ToString().
            LogStartupRecoveryOrSchemaFailed(_logger, ex.FailureCode, ex.GetType().Name);
            return DesktopStartupOutcome.RecoveryOrSchemaFailure(ex.FailureCode, logDirectory);
        }
        catch (IncompatibleSchemaVersionException ex)
        {
            const string code = "REGISTRY_SCHEMA_INCOMPATIBLE";
            LogStartupRecoveryOrSchemaFailed(_logger, code, ex.GetType().Name);
            return DesktopStartupOutcome.RecoveryOrSchemaFailure(code, logDirectory);
        }
        catch (MigrationChecksumMismatchException ex)
        {
            const string code = "REGISTRY_SCHEMA_CHECKSUM_MISMATCH";
            LogStartupRecoveryOrSchemaFailed(_logger, code, ex.GetType().Name);
            return DesktopStartupOutcome.RecoveryOrSchemaFailure(code, logDirectory);
        }
        catch (MigrationHistoryInvalidException ex)
        {
            const string code = "REGISTRY_SCHEMA_HISTORY_INVALID";
            LogStartupRecoveryOrSchemaFailed(_logger, code, ex.GetType().Name);
            return DesktopStartupOutcome.RecoveryOrSchemaFailure(code, logDirectory);
        }
        catch (SchemaMigrationException ex)
        {
            const string code = "REGISTRY_SCHEMA_MIGRATION_FAILED";
            LogStartupRecoveryOrSchemaFailed(_logger, code, ex.GetType().Name);
            return DesktopStartupOutcome.RecoveryOrSchemaFailure(code, logDirectory);
        }
        catch (SqliteException ex)
        {
            PersistenceException translated = SqliteExceptionTranslator.Translate(
                ex,
                DatabaseKind.Registry,
                "StartupRegistryInspect");
            string code = translated is PersistenceCorruptionException
                ? "REGISTRY_SQLITE_CORRUPT"
                : "REGISTRY_SQLITE_ERROR";
            LogStartupRecoveryOrSchemaFailed(_logger, code, translated.GetType().Name);
            return DesktopStartupOutcome.RecoveryOrSchemaFailure(code, logDirectory);
        }
        catch (PersistenceException ex)
        {
            string code = ex is PersistenceCorruptionException
                ? "REGISTRY_SQLITE_CORRUPT"
                : "REGISTRY_PERSISTENCE_ERROR";
            LogStartupRecoveryOrSchemaFailed(_logger, code, ex.GetType().Name);
            return DesktopStartupOutcome.RecoveryOrSchemaFailure(code, logDirectory);
        }
        catch (UnsafeWorkspacePathException ex)
        {
            const string code = "WORKSPACE_UNSAFE_PATH";
            LogStartupUnexpectedFailure(_logger, code, ex.GetType().Name);
            return DesktopStartupOutcome.GeneralError(code, logDirectory);
        }
        catch (Exception ex)
        {
            const string code = "STARTUP_UNEXPECTED_ERROR";
            LogStartupUnexpectedFailure(_logger, code, ex.GetType().Name);
            return DesktopStartupOutcome.GeneralError(code, logDirectory);
        }
    }

    [LoggerMessage(
        EventId = 2101,
        Level = LogLevel.Information,
        Message = "Desktop startup sequence completed. Status={Status} Code={DiagnosticCode} RegistryInitialized={RegistryInitialized} AbandonedLockRecovered={AbandonedLockRecovered} Completed={CompletedCount} RolledBack={RolledBackCount} FailedBackups={FailedBackupCount} QuarantinedBackups={QuarantinedBackupCount} Deferred={DeferredCount} ManualRecoveryCompanies={ManualRecoveryCount}")]
    private static partial void LogStartupCompleted(
        ILogger logger,
        DesktopStartupStatus status,
        string diagnosticCode,
        bool registryInitialized,
        bool abandonedLockRecovered,
        int completedCount,
        int rolledBackCount,
        int failedBackupCount,
        int quarantinedBackupCount,
        int deferredCount,
        int manualRecoveryCount);

    [LoggerMessage(
        EventId = 2102,
        Level = LogLevel.Warning,
        Message = "Desktop startup blocked: workspace lock unavailable. ExceptionType={ExceptionType}")]
    private static partial void LogStartupLockUnavailable(ILogger logger, string exceptionType);

    [LoggerMessage(
        EventId = 2103,
        Level = LogLevel.Error,
        Message = "Desktop startup failed closed during registry or recovery verification. Code={DiagnosticCode} ExceptionType={ExceptionType}")]
    private static partial void LogStartupRecoveryOrSchemaFailed(
        ILogger logger,
        string diagnosticCode,
        string exceptionType);

    [LoggerMessage(
        EventId = 2104,
        Level = LogLevel.Error,
        Message = "Desktop startup halted: manual recovery required. CompanyCount={CompanyCount} AbandonedLockRecovered={AbandonedLockRecovered}")]
    private static partial void LogStartupManualRecoveryRequired(
        ILogger logger,
        int companyCount,
        bool abandonedLockRecovered);

    [LoggerMessage(
        EventId = 2105,
        Level = LogLevel.Critical,
        Message = "Desktop startup halted due to unexpected failure. Code={DiagnosticCode} ExceptionType={ExceptionType}")]
    private static partial void LogStartupUnexpectedFailure(
        ILogger logger,
        string diagnosticCode,
        string exceptionType);
}

