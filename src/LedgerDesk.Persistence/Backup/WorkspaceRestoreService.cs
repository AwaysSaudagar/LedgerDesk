using LedgerDesk.Application.Abstractions;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Configuration;
using LedgerDesk.Persistence.Connections;
using LedgerDesk.Persistence.Migrations;
using LedgerDesk.Persistence.Security;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LedgerDesk.Persistence.Backup;

internal enum RestoreFaultStage
{
    AfterStaged = 0,
    AfterQuiescedBeforeHandleProbe = 1,
    AfterLiveBackedUp = 2,
    AfterTargetReplaced = 3,
    AfterRegistryCommittedBeforePostChecks = 4,
    BeforePostCommitForwardMigration = 5
}

internal delegate void RestoreFaultHook(
    RestoreFaultStage stage,
    string operationUuid,
    string targetCompanyId,
    string liveCompanyDbPath,
    string preRestoreDirectory);

/// <summary>
/// Crash-recoverable <c>.abak</c> company restore service implementing <see cref="IWorkspaceRestoreService"/>
/// (<c>BKP-SPEC-7.5.3 §4</c>, <c>DB-03</c>, <c>DEC-P94-02</c>, <c>DEC-P94-06</c>, <c>DEC-P94-07</c>,
/// Revision 3 Safeguards B &amp; C).
/// </summary>
public sealed partial class WorkspaceRestoreService : IWorkspaceRestoreService
{
    private static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(30);

    private readonly SqliteWorkspaceOptions _options;
    private readonly ISqliteConnectionFactory _connectionFactory;
    private readonly IWorkspaceLock _workspaceLock;
    private readonly ISchemaMigrationRunner _migrationRunner;
    private readonly BackupArchiveLimits _archiveLimits;
    private readonly WorkspaceDiskSpacePolicy _diskSpacePolicy;
    private readonly AvailableFreeSpaceProvider _freeSpaceProvider;
    private readonly RestoreFaultHook? _faultHook;
    private readonly ILogger<WorkspaceRestoreService> _logger;

    public WorkspaceRestoreService(
        SqliteWorkspaceOptions options,
        ISqliteConnectionFactory connectionFactory,
        IWorkspaceLock workspaceLock,
        ISchemaMigrationRunner migrationRunner,
        ILogger<WorkspaceRestoreService>? logger = null)
        : this(
            options,
            connectionFactory,
            workspaceLock,
            migrationRunner,
            BackupArchiveLimits.Default,
            WorkspaceDiskSpacePolicy.Default,
            freeSpaceProvider: null,
            faultHook: null,
            logger)
    {
    }

    internal WorkspaceRestoreService(
        SqliteWorkspaceOptions options,
        ISqliteConnectionFactory connectionFactory,
        IWorkspaceLock workspaceLock,
        ISchemaMigrationRunner migrationRunner,
        BackupArchiveLimits? archiveLimits,
        WorkspaceDiskSpacePolicy? diskSpacePolicy = null,
        AvailableFreeSpaceProvider? freeSpaceProvider = null,
        RestoreFaultHook? faultHook = null,
        ILogger<WorkspaceRestoreService>? logger = null)
    {
        _options = Guard.NotNull(options);
        _connectionFactory = Guard.NotNull(connectionFactory);
        _workspaceLock = Guard.NotNull(workspaceLock);
        _migrationRunner = Guard.NotNull(migrationRunner);
        _archiveLimits = archiveLimits ?? BackupArchiveLimits.Default;
        _diskSpacePolicy = diskSpacePolicy ?? WorkspaceDiskSpacePolicy.Default;
        _freeSpaceProvider = freeSpaceProvider ?? BackupArchivePackage.DefaultAvailableFreeSpaceProvider;
        _faultHook = faultHook;
        _logger = logger ?? NullLogger<WorkspaceRestoreService>.Instance;
    }

    public async Task<WorkspaceRestoreResult> RestoreBackupAsync(
        string archivePath,
        string? expectedCompanyId = null,
        CancellationToken cancellationToken = default)
    {
        await using IWorkspaceLockHandle lockHandle = await _workspaceLock
            .AcquireAsync(DefaultLockTimeout, cancellationToken)
            .ConfigureAwait(false);

        return await RestoreBackupAsync(archivePath, lockHandle, expectedCompanyId, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<WorkspaceRestoreResult> RestoreBackupAsync(
        string archivePath,
        IWorkspaceLockHandle heldWorkspaceLock,
        string? expectedCompanyId = null,
        CancellationToken cancellationToken = default)
    {
        ValidateHeldLockForNormalOperation(heldWorkspaceLock);

        string operationUuid = Guid.NewGuid().ToString("D").ToLowerInvariant();
        string stagingDir = _options.PathGuard.GetStagingOperationDirectory(operationUuid);
        string preRestoreDir = _options.PathGuard.GetPreRestoreOperationDirectory(operationUuid);
        string stagingRelPath = $"{WorkspacePathGuard.StagingFolderName}/{operationUuid}";
        string preRestoreRelPath = $"{WorkspacePathGuard.PreRestoreFolderName}/{operationUuid}";

        long tentativeLiveWalBytes = expectedCompanyId is not null
            ? BackupArchivePackage.ComputeLiveWalSizeBytes(
                _options.PathGuard.GetCompanyDatabasePath(WorkspacePathGuard.ValidateCompanyId(expectedCompanyId)))
            : 0L;

        // Step 1 (Pre-Staged validation): Validate & extract archive into .staging/<op_uuid>/ BEFORE touching live files.
        ExtractedVerifiedArchive verified;
        try
        {
            verified = await BackupArchivePackage.ExtractAndVerifyArchiveAsync(
                    _connectionFactory,
                    archivePath,
                    stagingDir,
                    _archiveLimits,
                    _diskSpacePolicy,
                    _freeSpaceProvider,
                    expectedCompanyId: expectedCompanyId,
                    expectedArchiveSha256: null,
                    liveWalBytesForRestoreEstimate: tentativeLiveWalBytes,
                    includeRestoreMigrationOverhead: true,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            BackupArchivePackage.TryDeleteDirectoryBestEffort(stagingDir);
            if (BackupArchivePackage.IsDiskFullException(ex))
            {
                throw new WorkspaceRestoreException(
                    "RESTORE_DISK_FULL",
                    "Restore staging failed because the workspace volume ran out of free disk space.",
                    ex);
            }

            throw;
        }

        string targetCompanyId = verified.Manifest.CompanyId;
        string liveCompanyDir = _options.PathGuard.GetCompanyDirectoryPath(targetCompanyId);
        string liveCompanyDbPath = _options.PathGuard.GetCompanyDatabasePath(targetCompanyId);

        // If expectedCompanyId was null (DEC-P94-02), re-check disk space if live DB has an existing -wal file.
        if (expectedCompanyId is null)
        {
            long actualLiveWalBytes = BackupArchivePackage.ComputeLiveWalSizeBytes(liveCompanyDbPath);
            if (actualLiveWalBytes > 0L)
            {
                int latestCompanyVer = MigrationScriptDefinition.LoadBuiltInManifest(DatabaseKind.Company).Count;
                long peakWithWal = BackupArchivePackage.ComputeRestoreWorkspacePeakBytes(
                    verified.ExtractedTotalBytes,
                    actualLiveWalBytes,
                    requiresForwardMigration: verified.Manifest.CompanySchemaVersion < latestCompanyVer);

                try
                {
                    BackupArchivePackage.EnsureSufficientDiskSpace(
                        _options.WorkspaceRootDirectory,
                        peakWithWal,
                        _diskSpacePolicy,
                        _freeSpaceProvider,
                        throwBackupException: false);
                }
                catch
                {
                    BackupArchivePackage.TryDeleteDirectoryBestEffort(stagingDir);
                    throw;
                }
            }
        }

        await using SqliteConnection registryConn = await _connectionFactory
            .OpenExistingRegistryWriteConnectionAsync(cancellationToken)
            .ConfigureAwait(false);

        RegistryCompanyEntry? existingRegistryRow = await WorkspaceOperationsJournal
            .ReadCompanyAsync(registryConn, targetCompanyId, cancellationToken)
            .ConfigureAwait(false);

        DateTimeOffset startedAtUtc = DateTimeOffset.UtcNow;
        WorkspaceOperationDetails details = new()
        {
            IsSameVolume = true
        };

        // Journal Step 1: Insert Staged row (company_id = NULL when restoring deleted/new company per BKP-FI-06).
        try
        {
            await WorkspaceOperationsJournal.InsertStagedOperationAsync(
                    registryConn,
                    new WorkspaceOperationRecord
                    {
                        OperationUuid = operationUuid,
                        CompanyId = existingRegistryRow is not null ? targetCompanyId : null,
                        TargetCompanyId = targetCompanyId,
                        OperationType = WorkspaceOperationType.Restore,
                        State = WorkspaceOperationState.Staged,
                        ArchiveSha256 = verified.ArchiveSha256,
                        StagingRelPath = stagingRelPath,
                        PreRestoreRelPath = preRestoreRelPath,
                        DestinationArchivePath = null,
                        DetailsJson = WorkspaceOperationsJournal.SerializeDetails(details),
                        StartedAtUtc = startedAtUtc,
                        UpdatedAtUtc = startedAtUtc
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            BackupArchivePackage.TryDeleteDirectoryBestEffort(stagingDir);
            throw;
        }

        WorkspaceOperationState currentState = WorkspaceOperationState.Staged;

        try
        {
            _faultHook?.Invoke(RestoreFaultStage.AfterStaged, operationUuid, targetCompanyId, liveCompanyDbPath, preRestoreDir);

            // Step 2: Staged -> Quiesced (clear pools, transition to Quiesced, then probe external OS handles).
            _connectionFactory.ClearPool(liveCompanyDbPath);
            SqliteConnection.ClearAllPools();

            await WorkspaceOperationsJournal.TransitionOperationAsync(
                    registryConn,
                    operationUuid,
                    WorkspaceOperationState.Quiesced,
                    WorkspaceOperationsJournal.SerializeDetails(details),
                    DateTimeOffset.UtcNow,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            currentState = WorkspaceOperationState.Quiesced;

            _faultHook?.Invoke(RestoreFaultStage.AfterQuiescedBeforeHandleProbe, operationUuid, targetCompanyId, liveCompanyDbPath, preRestoreDir);

            // BKP-FI-05: Verify zero external OS locks on ALL three live bundle files BEFORE moving any file.
            VerifyNoExternalLocksOnLiveBundle(liveCompanyDbPath);

            // Checkpoint live DB ONLY if it exists and opens cleanly (corrupt-but-unlocked live DBs still repair cleanly).
            if (_options.PathGuard.SafeFileExists(liveCompanyDbPath))
            {
                string? checkpointWarning = await TryCheckpointLiveDatabaseAsync(liveCompanyDbPath, cancellationToken)
                    .ConfigureAwait(false);
                if (checkpointWarning is not null)
                {
                    details = details with { CheckpointWarning = checkpointWarning };
                }

                _connectionFactory.ClearPool(liveCompanyDbPath);
                SqliteConnection.ClearAllPools();
                VerifyNoExternalLocksOnLiveBundle(liveCompanyDbPath);
            }

            // Step 3: Quiesced -> LiveBackedUp (move live bundle into same-volume .pre-restore/<op_uuid>/).
            _options.PathGuard.EnsureDirectoryWithinWorkspace(preRestoreDir);
            bool hadLiveDatabase = MoveLiveBundleToPreRestore(liveCompanyDbPath, preRestoreDir);
            details = details with { HadLiveDatabase = hadLiveDatabase };

            await WorkspaceOperationsJournal.TransitionOperationAsync(
                    registryConn,
                    operationUuid,
                    WorkspaceOperationState.LiveBackedUp,
                    WorkspaceOperationsJournal.SerializeDetails(details),
                    DateTimeOffset.UtcNow,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            currentState = WorkspaceOperationState.LiveBackedUp;

            _faultHook?.Invoke(RestoreFaultStage.AfterLiveBackedUp, operationUuid, targetCompanyId, liveCompanyDbPath, preRestoreDir);

            // Step 4: LiveBackedUp -> TargetReplaced (move staged company.db into canonical Companies/<id>/company.db).
            _options.PathGuard.EnsureDirectoryWithinWorkspace(liveCompanyDir);
            AssertNoLiveBundleFilesPresent(liveCompanyDbPath);
            File.Move(verified.StagedCompanyDatabasePath, liveCompanyDbPath, overwrite: false);
            AssertNoSidecarsPresent(liveCompanyDbPath);

            await WorkspaceOperationsJournal.TransitionOperationAsync(
                    registryConn,
                    operationUuid,
                    WorkspaceOperationState.TargetReplaced,
                    WorkspaceOperationsJournal.SerializeDetails(details),
                    DateTimeOffset.UtcNow,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            currentState = WorkspaceOperationState.TargetReplaced;

            _faultHook?.Invoke(RestoreFaultStage.AfterTargetReplaced, operationUuid, targetCompanyId, liveCompanyDbPath, preRestoreDir);

            // Step 5: Atomic Commit Point (TargetReplaced -> RegistryCommitted).
            await WorkspaceOperationsJournal.CommitRestoreRegistryAsync(
                    registryConn,
                    verified.RegistryEntry,
                    operationUuid,
                    WorkspaceOperationsJournal.SerializeDetails(details),
                    DateTimeOffset.UtcNow,
                    cancellationToken)
                .ConfigureAwait(false);
            currentState = WorkspaceOperationState.RegistryCommitted;

            _faultHook?.Invoke(RestoreFaultStage.AfterRegistryCommittedBeforePostChecks, operationUuid, targetCompanyId, liveCompanyDbPath, preRestoreDir);

            // Step 6: Post-Commit Verification, Forward Migration & Cleanup (zero backward rollback permitted!).
            return await CompletePostCommitVerificationMigrationAndCleanupAsync(
                    registryConn,
                    heldWorkspaceLock,
                    operationUuid,
                    targetCompanyId,
                    liveCompanyDbPath,
                    stagingDir,
                    preRestoreDir,
                    verified,
                    details,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (BackupSimulatedCrashException)
        {
            throw;
        }
        catch (WorkspaceManualRecoveryRequiredException)
        {
            throw;
        }
        catch (Exception ex) when (currentState is WorkspaceOperationState.Staged or WorkspaceOperationState.Quiesced)
        {
            BackupArchivePackage.TryDeleteDirectoryBestEffort(stagingDir);
            string code = ex is WorkspaceRestoreException rEx ? rEx.FailureCode : "RESTORE_FAILED_BEFORE_SWAP";
            LogRestoreFailed(_logger, operationUuid, targetCompanyId, code);

            try
            {
                await WorkspaceOperationsJournal.TransitionOperationAsync(
                        registryConn,
                        operationUuid,
                        WorkspaceOperationState.Failed,
                        WorkspaceOperationsJournal.SerializeDetails(details with { DiagnosticCode = code }),
                        DateTimeOffset.UtcNow,
                        cancellationToken: CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch
            {
                // Preserve original failure.
            }

            throw;
        }
        catch (Exception ex) when (currentState is WorkspaceOperationState.LiveBackedUp or WorkspaceOperationState.TargetReplaced)
        {
            // Live files were moved before RegistryCommitted -> perform immediate rollback from .pre-restore.
            await RollbackBeforeRegistryCommitAsync(
                    registryConn,
                    operationUuid,
                    targetCompanyId,
                    liveCompanyDbPath,
                    stagingDir,
                    preRestoreDir,
                    details,
                    ex)
                .ConfigureAwait(false);
            throw;
        }
    }

    private async Task<WorkspaceRestoreResult> CompletePostCommitVerificationMigrationAndCleanupAsync(
        SqliteConnection registryConn,
        IWorkspaceLockHandle heldWorkspaceLock,
        string operationUuid,
        string targetCompanyId,
        string liveCompanyDbPath,
        string stagingDir,
        string preRestoreDir,
        ExtractedVerifiedArchive verified,
        WorkspaceOperationDetails details,
        CancellationToken cancellationToken)
    {
        // 6a. Re-verify restored live company.db integrity & FK before deleting .pre-restore.
        try
        {
            if (!_options.PathGuard.SafeFileExists(liveCompanyDbPath))
            {
                throw new WorkspaceRestoreException("POST_COMMIT_TARGET_MISSING", "Restored company.db is missing after RegistryCommitted.");
            }

            await BackupArchivePackage.VerifySqliteIntegrityAndForeignKeysAsync(
                    _connectionFactory,
                    liveCompanyDbPath,
                    isBackupContext: false,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Registry vs. Company disagreement: NEVER delete .pre-restore!
            await EscalateToManualRecoveryAsync(
                    registryConn,
                    operationUuid,
                    targetCompanyId,
                    preRestoreDir,
                    details,
                    "POST_COMMIT_INTEGRITY_FAILED",
                    "Restored company database failed post-commit integrity verification; .pre-restore has been preserved.",
                    ex)
                .ConfigureAwait(false);
        }

        // 6b. Run pending forward migrations if older supported company schema version was restored.
        int finalCompanySchemaVersion = verified.Manifest.CompanySchemaVersion;
        int latestCompanyVersion = MigrationScriptDefinition.LoadBuiltInManifest(DatabaseKind.Company).Count;

        if (finalCompanySchemaVersion < latestCompanyVersion)
        {
            try
            {
                _faultHook?.Invoke(
                    RestoreFaultStage.BeforePostCommitForwardMigration,
                    operationUuid,
                    targetCompanyId,
                    liveCompanyDbPath,
                    preRestoreDir);

                SchemaMigrationResult migrationResult = await _migrationRunner
                    .MigrateCompanyAsync(targetCompanyId, heldWorkspaceLock, cancellationToken)
                    .ConfigureAwait(false);

                finalCompanySchemaVersion = migrationResult.FinalVersion;
            }
            catch (Exception migEx)
            {
                // Post-RegistryCommitted: NEVER delete .pre-restore and NEVER roll back registry.db!
                // Check if restored live DB is still intact; if intact, remain in RegistryCommitted for retry.
                bool liveStillIntact = await IsDatabaseIntactAsync(liveCompanyDbPath, CancellationToken.None)
                    .ConfigureAwait(false);

                if (liveStillIntact)
                {
                    string retryCode = BackupArchivePackage.IsDiskFullException(migEx)
                        ? "POST_COMMIT_MIGRATION_DISK_FULL"
                        : "POST_COMMIT_MIGRATION_RETRY_REQUIRED";

                    await WorkspaceOperationsJournal.TransitionOperationAsync(
                            registryConn,
                            operationUuid,
                            WorkspaceOperationState.RegistryCommitted,
                            WorkspaceOperationsJournal.SerializeDetails(details with
                            {
                                DiagnosticCode = retryCode,
                                RecoveryAttempts = details.RecoveryAttempts + 1
                            }),
                            DateTimeOffset.UtcNow,
                            cancellationToken: CancellationToken.None)
                        .ConfigureAwait(false);

                    throw new WorkspaceRestoreException(
                        retryCode,
                        "Post-restore forward migration failed while the restored database remained intact; .pre-restore is preserved and recovery will retry.",
                        migEx);
                }

                await EscalateToManualRecoveryAsync(
                        registryConn,
                        operationUuid,
                        targetCompanyId,
                        preRestoreDir,
                        details,
                        "POST_COMMIT_MIGRATION_CORRUPT",
                        "Post-restore forward migration failed and live database integrity could not be confirmed; .pre-restore has been preserved.",
                        migEx)
                    .ConfigureAwait(false);
            }
        }

        // 6c. Cleanup .pre-restore/<op_uuid>/ and .staging/<op_uuid>/ ONLY after all checks & migrations succeed.
        bool cleanupSucceeded = TryDeleteDirectoryStrict(preRestoreDir) && TryDeleteDirectoryStrict(stagingDir);

        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        if (!cleanupSucceeded)
        {
            // BKP-FI-09: Transient cleanup lock -> remain RegistryCommitted (live DB intact) for next startup retry.
            await WorkspaceOperationsJournal.TransitionOperationAsync(
                    registryConn,
                    operationUuid,
                    WorkspaceOperationState.RegistryCommitted,
                    WorkspaceOperationsJournal.SerializeDetails(details with
                    {
                        DiagnosticCode = "POST_COMMIT_CLEANUP_RETRY_REQUIRED",
                        RecoveryAttempts = details.RecoveryAttempts + 1
                    }),
                    nowUtc,
                    cancellationToken: CancellationToken.None)
                .ConfigureAwait(false);

            LogRestoreCleanupDeferred(_logger, operationUuid, targetCompanyId);

            return new WorkspaceRestoreResult(
                operationUuid,
                targetCompanyId,
                verified.ArchivePath,
                verified.ArchiveSha256,
                details.HadLiveDatabase ?? false,
                verified.Manifest.CompanySchemaVersion,
                finalCompanySchemaVersion,
                WorkspaceOperationState.RegistryCommitted,
                nowUtc);
        }

        // 6d. Finalize RegistryCommitted -> Completed.
        await WorkspaceOperationsJournal.TransitionOperationAsync(
                registryConn,
                operationUuid,
                WorkspaceOperationState.Completed,
                WorkspaceOperationsJournal.SerializeDetails(details with { DiagnosticCode = "RESTORE_COMPLETED" }),
                nowUtc,
                cancellationToken: CancellationToken.None)
            .ConfigureAwait(false);

        LogRestoreCompleted(_logger, operationUuid, targetCompanyId);

        return new WorkspaceRestoreResult(
            operationUuid,
            targetCompanyId,
            verified.ArchivePath,
            verified.ArchiveSha256,
            details.HadLiveDatabase ?? false,
            verified.Manifest.CompanySchemaVersion,
            finalCompanySchemaVersion,
            WorkspaceOperationState.Completed,
            nowUtc);
    }

    private async Task RollbackBeforeRegistryCommitAsync(
        SqliteConnection registryConn,
        string operationUuid,
        string targetCompanyId,
        string liveCompanyDbPath,
        string stagingDir,
        string preRestoreDir,
        WorkspaceOperationDetails details,
        Exception primaryException)
    {
        try
        {
            await WorkspaceOperationsJournal.TransitionOperationAsync(
                    registryConn,
                    operationUuid,
                    WorkspaceOperationState.RollbackInProgress,
                    WorkspaceOperationsJournal.SerializeDetails(details with
                    {
                        DiagnosticCode = "ROLLBACK_AFTER_SWAP_FAILURE",
                        RecoveryAttempts = details.RecoveryAttempts + 1
                    }),
                    DateTimeOffset.UtcNow,
                    cancellationToken: CancellationToken.None)
                .ConfigureAwait(false);

            _connectionFactory.ClearPool(liveCompanyDbPath);
            SqliteConnection.ClearAllPools();

            string quarantineOpDir = _options.PathGuard.GetQuarantineOperationDirectory(operationUuid);
            MoveLiveBundleToQuarantineIfPresent(liveCompanyDbPath, quarantineOpDir);

            if (details.HadLiveDatabase == true)
            {
                string preRestoreDbPath = Path.Combine(preRestoreDir, WorkspacePathGuard.CompanyDatabaseFileName);
                if (!File.Exists(preRestoreDbPath))
                {
                    await EscalateToManualRecoveryAsync(
                            registryConn,
                            operationUuid,
                            targetCompanyId,
                            preRestoreDir,
                            details,
                            "ROLLBACK_PRE_RESTORE_MISSING",
                            "Pre-restore backup missing during rollback; manual recovery required.",
                            primaryException)
                        .ConfigureAwait(false);
                }

                RestorePreRestoreBundleToLive(preRestoreDir, liveCompanyDbPath);
                await BackupArchivePackage.VerifySqliteIntegrityAndForeignKeysAsync(
                        _connectionFactory,
                        liveCompanyDbPath,
                        isBackupContext: false,
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }

            BackupArchivePackage.TryDeleteDirectoryBestEffort(preRestoreDir);
            BackupArchivePackage.TryDeleteDirectoryBestEffort(stagingDir);

            await WorkspaceOperationsJournal.TransitionOperationAsync(
                    registryConn,
                    operationUuid,
                    WorkspaceOperationState.RolledBack,
                    WorkspaceOperationsJournal.SerializeDetails(details with { DiagnosticCode = "RESTORE_ROLLED_BACK" }),
                    DateTimeOffset.UtcNow,
                    cancellationToken: CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (WorkspaceManualRecoveryRequiredException)
        {
            throw;
        }
        catch
        {
            // Leave RollbackInProgress for startup recovery to finish idempotently.
        }
    }

    private async Task EscalateToManualRecoveryAsync(
        SqliteConnection registryConn,
        string operationUuid,
        string targetCompanyId,
        string preRestoreDir,
        WorkspaceOperationDetails details,
        string diagnosticCode,
        string message,
        Exception innerException)
    {
        await WorkspaceOperationsJournal.TransitionOperationAsync(
                registryConn,
                operationUuid,
                WorkspaceOperationState.ManualRecoveryRequired,
                WorkspaceOperationsJournal.SerializeDetails(details with { DiagnosticCode = diagnosticCode }),
                DateTimeOffset.UtcNow,
                cancellationToken: CancellationToken.None)
            .ConfigureAwait(false);

        LogManualRecoveryRequired(_logger, operationUuid, targetCompanyId, diagnosticCode);

        throw new WorkspaceManualRecoveryRequiredException(
            targetCompanyId,
            operationUuid,
            diagnosticCode,
            message,
            preRestoreDir,
            innerException);
    }

    private async Task<bool> IsDatabaseIntactAsync(string canonicalDbPath, CancellationToken cancellationToken)
    {
        try
        {
            if (!_options.PathGuard.SafeFileExists(canonicalDbPath))
            {
                return false;
            }

            await BackupArchivePackage.VerifySqliteIntegrityAndForeignKeysAsync(
                    _connectionFactory,
                    canonicalDbPath,
                    isBackupContext: false,
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void VerifyNoExternalLocksOnLiveBundle(string liveCompanyDbPath)
    {
        foreach (string path in BackupArchivePackage.GetSqliteBundlePaths(liveCompanyDbPath))
        {
            if (!File.Exists(path))
            {
                continue;
            }

            try
            {
                using FileStream probe = new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new WorkspaceRestoreException(
                    "RESTORE_LIVE_FILE_LOCKED",
                    $"Cannot quiesce live company database because an external process holds a lock on '{Path.GetFileName(path)}'.",
                    ex);
            }
        }
    }

    private static async Task<string?> TryCheckpointLiveDatabaseAsync(
        string liveCompanyDbPath,
        CancellationToken cancellationToken)
    {
        try
        {
            SqliteConnectionStringBuilder builder = new()
            {
                DataSource = liveCompanyDbPath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false,
                ForeignKeys = true
            };

            await using SqliteConnection conn = new(builder.ToString());
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA busy_timeout = 5000; PRAGMA wal_checkpoint(TRUNCATE);";
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (SqliteException ex)
        {
            // BKP-SPEC-7.5.3 §4.2: Checkpoint only if live DB opens cleanly; corrupt live DBs must still restore.
            return $"LIVE_CHECKPOINT_SKIPPED_SQLITE_{ex.SqliteErrorCode}";
        }
    }

    private static bool MoveLiveBundleToPreRestore(string liveCompanyDbPath, string preRestoreDir)
    {
        bool movedAny = false;
        foreach (string src in BackupArchivePackage.GetSqliteBundlePaths(liveCompanyDbPath))
        {
            if (!File.Exists(src))
            {
                continue;
            }

            string dst = Path.Combine(preRestoreDir, Path.GetFileName(src));
            File.Move(src, dst, overwrite: false);
            movedAny = true;
        }

        AssertNoLiveBundleFilesPresent(liveCompanyDbPath);
        return movedAny;
    }

    private static void MoveLiveBundleToQuarantineIfPresent(string liveCompanyDbPath, string quarantineOpDir)
    {
        foreach (string src in BackupArchivePackage.GetSqliteBundlePaths(liveCompanyDbPath))
        {
            if (!File.Exists(src))
            {
                continue;
            }

            Directory.CreateDirectory(quarantineOpDir);
            string dst = Path.Combine(quarantineOpDir, Path.GetFileName(src));
            if (File.Exists(dst))
            {
                dst = Path.Combine(quarantineOpDir, $"{Path.GetFileName(src)}.{Guid.NewGuid():N}");
            }

            File.Move(src, dst, overwrite: false);
        }
    }

    private static void RestorePreRestoreBundleToLive(string preRestoreDir, string liveCompanyDbPath)
    {
        string? liveDir = Path.GetDirectoryName(liveCompanyDbPath);
        if (!string.IsNullOrEmpty(liveDir))
        {
            Directory.CreateDirectory(liveDir);
        }

        foreach (string livePath in BackupArchivePackage.GetSqliteBundlePaths(liveCompanyDbPath))
        {
            string fileName = Path.GetFileName(livePath);
            string src = Path.Combine(preRestoreDir, fileName);
            if (File.Exists(src))
            {
                File.Move(src, livePath, overwrite: false);
            }
        }
    }

    private static void AssertNoLiveBundleFilesPresent(string liveCompanyDbPath)
    {
        foreach (string path in BackupArchivePackage.GetSqliteBundlePaths(liveCompanyDbPath))
        {
            if (File.Exists(path))
            {
                throw new WorkspaceRestoreException(
                    "RESTORE_LIVE_BUNDLE_REMAINS",
                    $"Target file '{Path.GetFileName(path)}' unexpectedly remained after moving live database to .pre-restore.");
            }
        }
    }

    private static void AssertNoSidecarsPresent(string liveCompanyDbPath)
    {
        if (File.Exists(liveCompanyDbPath + "-wal") || File.Exists(liveCompanyDbPath + "-shm"))
        {
            throw new WorkspaceRestoreException(
                "RESTORE_STALE_SIDECAR_DETECTED",
                "Unexpected stale -wal or -shm sidecar detected alongside restored company.db.");
        }
    }

    private static bool TryDeleteDirectoryStrict(string directoryPath)
    {
        if (!Directory.Exists(directoryPath))
        {
            return true;
        }

        try
        {
            Directory.Delete(directoryPath, recursive: true);
            return !Directory.Exists(directoryPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void ValidateHeldLockForNormalOperation(IWorkspaceLockHandle heldWorkspaceLock)
    {
        Guard.NotNull(heldWorkspaceLock);

        if (!heldWorkspaceLock.IsHeld || !_workspaceLock.OwnsActiveHandle(heldWorkspaceLock))
        {
            throw new WorkspaceLockUnavailableException(
                $"Supplied workspace lock handle does not represent active ownership of '{_options.WorkspaceRootDirectory}'.");
        }

        if (heldWorkspaceLock.WasAbandoned && !heldWorkspaceLock.IsAbandonedRecoveryCompleted)
        {
            throw new WorkspaceLockUnavailableException(
                $"Workspace lock for '{_options.WorkspaceRootDirectory}' was acquired from an abandoned OS mutex. " +
                "Run IWorkspaceRecoveryService.RecoverWorkspaceAsync before starting a restore.");
        }
    }

    [LoggerMessage(
        EventId = 9411,
        Level = LogLevel.Information,
        Message = "Workspace restore completed. OperationUuid={OperationUuid} CompanyId={CompanyId}")]
    private static partial void LogRestoreCompleted(ILogger logger, string operationUuid, string companyId);

    [LoggerMessage(
        EventId = 9412,
        Level = LogLevel.Warning,
        Message = "Workspace restore failed before swap. OperationUuid={OperationUuid} CompanyId={CompanyId} Code={FailureCode}")]
    private static partial void LogRestoreFailed(ILogger logger, string operationUuid, string companyId, string failureCode);

    [LoggerMessage(
        EventId = 9413,
        Level = LogLevel.Warning,
        Message = "Workspace restore committed but post-commit cleanup deferred for startup retry. OperationUuid={OperationUuid} CompanyId={CompanyId}")]
    private static partial void LogRestoreCleanupDeferred(ILogger logger, string operationUuid, string companyId);

    [LoggerMessage(
        EventId = 9414,
        Level = LogLevel.Error,
        Message = "Workspace restore escalated to ManualRecoveryRequired. OperationUuid={OperationUuid} CompanyId={CompanyId} Code={DiagnosticCode}")]
    private static partial void LogManualRecoveryRequired(ILogger logger, string operationUuid, string companyId, string diagnosticCode);
}

