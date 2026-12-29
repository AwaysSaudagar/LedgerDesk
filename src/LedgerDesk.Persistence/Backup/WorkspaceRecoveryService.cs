using LedgerDesk.Application.Abstractions;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Concurrency;
using LedgerDesk.Persistence.Configuration;
using LedgerDesk.Persistence.Connections;
using LedgerDesk.Persistence.Migrations;
using LedgerDesk.Persistence.Security;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LedgerDesk.Persistence.Backup;

internal enum RecoveryFaultStage
{
    DuringRestoreRollbackBeforeComplete = 0,
    DuringBackupRecoveryVerification = 1,
    DuringBackupQuarantineCopy = 2
}

internal delegate void RecoveryFaultHook(
    RecoveryFaultStage stage,
    string operationUuid,
    string targetCompanyId);

/// <summary>
/// Idempotent startup crash-recovery service implementing <see cref="IWorkspaceRecoveryService"/>
/// (<c>BKP-SPEC-7.5.3 §3.2 &amp; §4.3</c>, <c>BKP-13</c>, <c>DEC-P94-04</c>, <c>DEC-P94-06</c>,
/// <c>DEC-P94-07</c>, <c>DEC-P94-08</c>, Revision 3 Safeguards A, B &amp; C).
/// Sole Persistence subsystem authorized to invoke <see cref="WorkspaceMutexLock.AcknowledgeAbandonedRecovery"/>.
/// </summary>
public sealed partial class WorkspaceRecoveryService : IWorkspaceRecoveryService
{
    private static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(30);

    private readonly SqliteWorkspaceOptions _options;
    private readonly ISqliteConnectionFactory _connectionFactory;
    private readonly IWorkspaceLock _workspaceLock;
    private readonly ISchemaMigrationRunner _migrationRunner;
    private readonly BackupArchiveLimits _archiveLimits;
    private readonly WorkspaceDiskSpacePolicy _diskSpacePolicy;
    private readonly AvailableFreeSpaceProvider _freeSpaceProvider;
    private readonly AvailabilityProbeProvider _availabilityProbe;
    private readonly RecoveryFaultHook? _faultHook;
    private readonly ILogger<WorkspaceRecoveryService> _logger;

    public WorkspaceRecoveryService(
        SqliteWorkspaceOptions options,
        ISqliteConnectionFactory connectionFactory,
        IWorkspaceLock workspaceLock,
        ISchemaMigrationRunner migrationRunner,
        ILogger<WorkspaceRecoveryService>? logger = null)
        : this(
            options,
            connectionFactory,
            workspaceLock,
            migrationRunner,
            BackupArchiveLimits.Default,
            WorkspaceDiskSpacePolicy.Default,
            freeSpaceProvider: null,
            availabilityProbe: null,
            faultHook: null,
            logger)
    {
    }

    internal WorkspaceRecoveryService(
        SqliteWorkspaceOptions options,
        ISqliteConnectionFactory connectionFactory,
        IWorkspaceLock workspaceLock,
        ISchemaMigrationRunner migrationRunner,
        BackupArchiveLimits? archiveLimits,
        WorkspaceDiskSpacePolicy? diskSpacePolicy = null,
        AvailableFreeSpaceProvider? freeSpaceProvider = null,
        AvailabilityProbeProvider? availabilityProbe = null,
        RecoveryFaultHook? faultHook = null,
        ILogger<WorkspaceRecoveryService>? logger = null)
    {
        _options = Guard.NotNull(options);
        _connectionFactory = Guard.NotNull(connectionFactory);
        _workspaceLock = Guard.NotNull(workspaceLock);
        _migrationRunner = Guard.NotNull(migrationRunner);
        _archiveLimits = archiveLimits ?? BackupArchiveLimits.Default;
        _diskSpacePolicy = diskSpacePolicy ?? WorkspaceDiskSpacePolicy.Default;
        _freeSpaceProvider = freeSpaceProvider ?? BackupArchivePackage.DefaultAvailableFreeSpaceProvider;
        _availabilityProbe = availabilityProbe ?? WorkspacePathGuard.ProbeExternalArchiveAvailability;
        _faultHook = faultHook;
        _logger = logger ?? NullLogger<WorkspaceRecoveryService>.Instance;
    }

    public async Task<WorkspaceRecoverySummary> RecoverWorkspaceAsync(CancellationToken cancellationToken = default)
    {
        await using IWorkspaceLockHandle lockHandle = await _workspaceLock
            .AcquireAsync(DefaultLockTimeout, cancellationToken)
            .ConfigureAwait(false);

        return await RecoverWorkspaceAsync(lockHandle, cancellationToken).ConfigureAwait(false);
    }

    public async Task<WorkspaceRecoverySummary> RecoverWorkspaceAsync(
        IWorkspaceLockHandle heldWorkspaceLock,
        CancellationToken cancellationToken = default)
    {
        ValidateHeldLockForRecovery(heldWorkspaceLock);

        if (!_connectionFactory.RegistryDatabaseExists())
        {
            bool acknowledgedUninit = TryAcknowledgeAbandonedLockIfNeeded(heldWorkspaceLock);
            return new WorkspaceRecoverySummary(
                registryWasInitialized: false,
                abandonedLockRecovered: acknowledgedUninit,
                items: [],
                manualRecoveryRequiredCompanyIds: [],
                deferredOperationUuids: []);
        }

        // DEC-P94-04: Verify registry.db integrity BEFORE processing or acknowledging abandoned lock recovery.
        // If registry.db itself is corrupt, FAIL CLOSED and NEVER acknowledge abandoned recovery!
        try
        {
            await BackupArchivePackage.VerifySqliteIntegrityAndForeignKeysAsync(
                    _connectionFactory,
                    _options.RegistryDatabasePath,
                    isBackupContext: false,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogRegistryCorrupt(_logger);
            throw new WorkspaceRecoveryException(
                "REGISTRY_CORRUPT",
                "Registry database failed integrity verification during startup recovery; abandoned lock recovery was NOT acknowledged.",
                ex);
        }

        await using SqliteConnection registryConn = await _connectionFactory
            .OpenExistingRegistryWriteConnectionAsync(cancellationToken)
            .ConfigureAwait(false);

        IReadOnlyList<WorkspaceOperationRecord> pending = await WorkspaceOperationsJournal
            .ListNonTerminalOperationsAsync(registryConn, cancellationToken)
            .ConfigureAwait(false);

        List<WorkspaceRecoveryItemResult> results = [];
        List<string> deferredUuids = [];

        foreach (WorkspaceOperationRecord op in pending)
        {
            WorkspaceRecoveryItemResult item = op.OperationType == WorkspaceOperationType.Backup
                ? await RecoverBackupOperationAsync(registryConn, op, cancellationToken).ConfigureAwait(false)
                : await RecoverRestoreOperationAsync(registryConn, heldWorkspaceLock, op, cancellationToken).ConfigureAwait(false);

            results.Add(item);

            if (item.Outcome is WorkspaceRecoveryOutcome.DeferredDestinationUnavailable
                or WorkspaceRecoveryOutcome.DeferredCleanupRetryRequired)
            {
                deferredUuids.Add(item.OperationUuid);
            }
        }

        IReadOnlyList<string> manualCompanyIds = await WorkspaceOperationsJournal
            .ListManualRecoveryRequiredCompanyIdsAsync(registryConn, cancellationToken)
            .ConfigureAwait(false);

        // DEC-P94-04 Option A: registry.db is verified intact and any damaged company is isolated in
        // ManualRecoveryRequired, so abandoned OS mutex recovery can now be acknowledged safely.
        bool abandonedRecovered = TryAcknowledgeAbandonedLockIfNeeded(heldWorkspaceLock);

        return new WorkspaceRecoverySummary(
            registryWasInitialized: true,
            abandonedLockRecovered: abandonedRecovered,
            items: results,
            manualRecoveryRequiredCompanyIds: manualCompanyIds,
            deferredOperationUuids: deferredUuids);
    }

    public async Task<IReadOnlyList<WorkspaceOperationRecord>> GetActiveOperationsAsync(
        CancellationToken cancellationToken = default)
    {
        if (!_connectionFactory.RegistryDatabaseExists())
        {
            return [];
        }

        await using SqliteConnection roConn = await _connectionFactory
            .OpenRegistryReadOnlyConnectionAsync(cancellationToken)
            .ConfigureAwait(false);

        return await WorkspaceOperationsJournal
            .ListNonTerminalOperationsAsync(roConn, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<WorkspaceRecoveryItemResult> RecoverBackupOperationAsync(
        SqliteConnection registryConn,
        WorkspaceOperationRecord op,
        CancellationToken cancellationToken)
    {
        string stagingDir = _options.PathGuard.GetStagingOperationDirectory(op.OperationUuid);
        OperationDetailsParseResult parseResult = WorkspaceOperationsJournal.TryParseDetails(op.DetailsJson);

        if (!TryValidateBackupDetails(op, parseResult, out WorkspaceVolumeIdentity? expectedVolume, out string? validationErrorCode))
        {
            string code = validationErrorCode!;
            LogInvalidOperationDetails(_logger, op.OperationUuid, op.TargetCompanyId, op.State, code);
            throw new WorkspaceRecoveryException(
                code,
                $"Backup operation '{op.OperationUuid}' in state '{op.State}' has missing, malformed, or inconsistent recovery metadata; failing closed without modifying journal or files.");
        }

        WorkspaceOperationDetails details = parseResult.Parsed!.Details;
        bool isCrossVolume = !details.IsSameVolume!.Value;

        // Stage 2 (Correction A / DEC-P94-08): Distinguish disconnected/wrong volume from confirmed missing archive.
        ExternalArchiveAvailabilityProbeResult destProbe = _availabilityProbe(op.DestinationArchivePath!, expectedVolume);

        if (destProbe.Status is ExternalArchiveAvailabilityStatus.VolumeUnavailable
            or ExternalArchiveAvailabilityStatus.TemporarilyInaccessible)
        {
            // DEC-P94-08 Option A: Leave workspace_operations_log UNCHANGED in Staged/ArchiveStaged,
            // preserve .staging/<op_uuid>/ intact, log via ILogger, and return DeferredDestinationUnavailable.
            LogBackupRecoveryDeferred(_logger, op.OperationUuid, op.TargetCompanyId, destProbe.DiagnosticCode ?? "VOLUME_UNAVAILABLE");

            return new WorkspaceRecoveryItemResult(
                op.OperationUuid,
                op.TargetCompanyId,
                op.OperationType,
                op.State,
                op.State,
                WorkspaceRecoveryOutcome.DeferredDestinationUnavailable,
                destProbe.DiagnosticCode ?? "DESTINATION_VOLUME_UNAVAILABLE");
        }

        if (destProbe.Status == ExternalArchiveAvailabilityStatus.UnsafePath)
        {
            const string unsafeCode = "RECOVERY_BACKUP_UNSAFE_DESTINATION";
            LogInvalidOperationDetails(_logger, op.OperationUuid, op.TargetCompanyId, op.State, unsafeCode);
            throw new WorkspaceRecoveryException(
                unsafeCode,
                $"Backup destination for operation '{op.OperationUuid}' failed path/reparse-point safety verification; failing closed without modifying journal or files.");
        }

        // Exact original destination volume is confirmed mounted and available.
        string canonicalDest = destProbe.CanonicalPath ?? op.DestinationArchivePath!;
        bool finalExists = destProbe.Status == ExternalArchiveAvailabilityStatus.AvailableFileExists;

        // Stage 3 & 4 (Safeguard A + Revision 4): Canonical .part validation & live reparse-point verification.
        string? verifiedOwnedPartPath = null;
        if (isCrossVolume)
        {
            OwnedPartResolutionResult partResolution = ResolveOwnedPartForCrossVolumeBackup(
                op,
                details,
                canonicalDest,
                expectedVolume);

            if (partResolution.Status == OwnedPartResolutionStatus.Deferred)
            {
                string deferCode = partResolution.DiagnosticCode ?? "DESTINATION_VOLUME_UNAVAILABLE";
                LogBackupRecoveryDeferred(_logger, op.OperationUuid, op.TargetCompanyId, deferCode);
                return new WorkspaceRecoveryItemResult(
                    op.OperationUuid,
                    op.TargetCompanyId,
                    op.OperationType,
                    op.State,
                    op.State,
                    WorkspaceRecoveryOutcome.DeferredDestinationUnavailable,
                    deferCode);
            }

            if (partResolution.Status == OwnedPartResolutionStatus.FailedClosed)
            {
                string failCode = partResolution.DiagnosticCode ?? "RECOVERY_BACKUP_TEMP_PART_UNSAFE_PATH";
                LogInvalidOperationDetails(_logger, op.OperationUuid, op.TargetCompanyId, op.State, failCode);
                throw new WorkspaceRecoveryException(
                    failCode,
                    $"Cross-volume temporary .part path for operation '{op.OperationUuid}' failed canonical ownership or reparse-point validation; failing closed without modifying journal or files.");
            }

            if (partResolution.Status == OwnedPartResolutionStatus.Present)
            {
                verifiedOwnedPartPath = partResolution.CanonicalPartPath;
            }
        }

        bool partExists = verifiedOwnedPartPath is not null;

        // Case 1 (Scenario 5, 6a, 6b, 7 / BKP-FI-13 & BKP-FI-14): Final archive exists at destination_archive_path.
        if (finalExists)
        {
            (bool finalValid, string? verifiedSha256, string failureCode, bool hitDiskFull) =
                await VerifyArchiveInIsolatedTempAsync(
                        canonicalDest,
                        op.TargetCompanyId,
                        op.ArchiveSha256,
                        op.OperationUuid,
                        cancellationToken)
                    .ConfigureAwait(false);

            if (hitDiskFull)
            {
                // Safeguard B: Disk full during verification -> NEVER delete original archive; defer cleanly!
                LogBackupRecoveryDeferred(_logger, op.OperationUuid, op.TargetCompanyId, "RECOVERY_VERIFICATION_DISK_FULL");
                return new WorkspaceRecoveryItemResult(
                    op.OperationUuid,
                    op.TargetCompanyId,
                    op.OperationType,
                    op.State,
                    op.State,
                    WorkspaceRecoveryOutcome.DeferredDestinationUnavailable,
                    "RECOVERY_VERIFICATION_DISK_FULL");
            }

            if (finalValid && verifiedSha256 is not null)
            {
                // Scenario 5 & 6a: Valid final archive -> preserve it, remove redundant ownership-verified .part & .staging, mark Completed.
                if (partExists)
                {
                    BackupArchivePackage.TryDeleteFileBestEffort(verifiedOwnedPartPath!);
                }

                BackupArchivePackage.TryDeleteDirectoryBestEffort(stagingDir);

                await WorkspaceOperationsJournal.TransitionOperationAsync(
                        registryConn,
                        op.OperationUuid,
                        WorkspaceOperationState.Completed,
                        WorkspaceOperationsJournal.SerializeDetails(details with
                        {
                            DiagnosticCode = partExists
                                ? "BKP13_FINAL_VALID_REDUNDANT_PART_REMOVED"
                                : "BKP13_FINAL_ARCHIVE_RECOVERED"
                        }),
                        DateTimeOffset.UtcNow,
                        archiveSha256: verifiedSha256,
                        cancellationToken)
                    .ConfigureAwait(false);

                return new WorkspaceRecoveryItemResult(
                    op.OperationUuid,
                    op.TargetCompanyId,
                    op.OperationType,
                    op.State,
                    WorkspaceOperationState.Completed,
                    WorkspaceRecoveryOutcome.CompletedFromRecoveredArchive,
                    partExists ? "BKP13_FINAL_VALID_REDUNDANT_PART_REMOVED" : "BKP13_FINAL_ARCHIVE_RECOVERED");
            }

            // Scenario 6b & 7 (BKP-FI-14): Final archive exists but is invalid/corrupt -> quarantine safely, NEVER silently delete!
            (string? quarantinePath, bool quarantineDiskFull) = await TryQuarantineArchiveFileAsync(
                    canonicalDest,
                    _options.PathGuard.GetQuarantineCorruptArchivePath(op.OperationUuid),
                    op.OperationUuid,
                    op.TargetCompanyId,
                    cancellationToken)
                .ConfigureAwait(false);

            if (quarantineDiskFull)
            {
                // Safeguard B: Disk full during quarantine copy -> preserve original archive untouched and defer!
                LogBackupRecoveryDeferred(_logger, op.OperationUuid, op.TargetCompanyId, "RECOVERY_QUARANTINE_DISK_FULL");
                return new WorkspaceRecoveryItemResult(
                    op.OperationUuid,
                    op.TargetCompanyId,
                    op.OperationType,
                    op.State,
                    op.State,
                    WorkspaceRecoveryOutcome.DeferredDestinationUnavailable,
                    "RECOVERY_QUARANTINE_DISK_FULL");
            }

            // Scenario 6b: If owned .part also exists alongside a corrupt final archive, fail closed without silently overwriting:
            // delete incomplete .part, or preserve unexpectedly valid .part in .quarantine/<op_uuid>.part.abak.
            if (partExists)
            {
                (bool partValid, _, _, _) = await VerifyArchiveInIsolatedTempAsync(
                        verifiedOwnedPartPath!,
                        op.TargetCompanyId,
                        op.ArchiveSha256,
                        op.OperationUuid,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (partValid)
                {
                    _ = await TryQuarantineArchiveFileAsync(
                            verifiedOwnedPartPath!,
                            _options.PathGuard.GetQuarantinePartArchivePath(op.OperationUuid),
                            op.OperationUuid,
                            op.TargetCompanyId,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    BackupArchivePackage.TryDeleteFileBestEffort(verifiedOwnedPartPath!);
                }
            }

            BackupArchivePackage.TryDeleteDirectoryBestEffort(stagingDir);
            string failCode = quarantinePath is not null
                ? $"BKP13_CORRUPT_ARCHIVE_QUARANTINED:{failureCode}"
                : $"BKP13_CORRUPT_ARCHIVE_UNQUARANTINED:{failureCode}";

            await TransitionBackupFailedAsync(registryConn, op.OperationUuid, details, failCode, quarantinePath, cancellationToken)
                .ConfigureAwait(false);

            return new WorkspaceRecoveryItemResult(
                op.OperationUuid,
                op.TargetCompanyId,
                op.OperationType,
                op.State,
                WorkspaceOperationState.Failed,
                WorkspaceRecoveryOutcome.FailedQuarantined,
                failCode,
                quarantinePath);
        }

        // Case 2 (Scenarios 2, 3, 4, 8): Final archive absent, operation-owned .part exists.
        if (partExists)
        {
            (bool partValid, string? verifiedPartSha256, string partFailCode, bool partDiskFull) =
                await VerifyArchiveInIsolatedTempAsync(
                        verifiedOwnedPartPath!,
                        op.TargetCompanyId,
                        op.ArchiveSha256,
                        op.OperationUuid,
                        cancellationToken)
                    .ConfigureAwait(false);

            if (partDiskFull)
            {
                LogBackupRecoveryDeferred(_logger, op.OperationUuid, op.TargetCompanyId, "RECOVERY_PART_VERIFICATION_DISK_FULL");
                return new WorkspaceRecoveryItemResult(
                    op.OperationUuid,
                    op.TargetCompanyId,
                    op.OperationType,
                    op.State,
                    op.State,
                    WorkspaceRecoveryOutcome.DeferredDestinationUnavailable,
                    "RECOVERY_PART_VERIFICATION_DISK_FULL");
            }

            if (partValid && verifiedPartSha256 is not null)
            {
                // Scenario 4 (flushed valid .part before final rename): promote via non-overwriting atomic rename!
                if (!_options.PathGuard.SafeExternalEntryExists(canonicalDest))
                {
                    File.Move(verifiedOwnedPartPath!, canonicalDest, overwrite: false);
                    BackupArchivePackage.TryDeleteDirectoryBestEffort(stagingDir);

                    await WorkspaceOperationsJournal.TransitionOperationAsync(
                            registryConn,
                            op.OperationUuid,
                            WorkspaceOperationState.Completed,
                            WorkspaceOperationsJournal.SerializeDetails(details with
                            {
                                DiagnosticCode = "BKP13_PROMOTED_VERIFIED_PART"
                            }),
                            DateTimeOffset.UtcNow,
                            archiveSha256: verifiedPartSha256,
                            cancellationToken)
                        .ConfigureAwait(false);

                    return new WorkspaceRecoveryItemResult(
                        op.OperationUuid,
                        op.TargetCompanyId,
                        op.OperationType,
                        op.State,
                        WorkspaceOperationState.Completed,
                        WorkspaceRecoveryOutcome.CompletedFromRecoveredArchive,
                        "BKP13_PROMOTED_VERIFIED_PART");
                }
            }

            // Scenarios 2, 3, 8: Incomplete/corrupt ownership-verified .part -> delete ONLY owned .part & .staging, mark Failed.
            BackupArchivePackage.TryDeleteFileBestEffort(verifiedOwnedPartPath!);
            BackupArchivePackage.TryDeleteDirectoryBestEffort(stagingDir);
            string code = $"BACKUP_INCOMPLETE_PART_CLEANED:{partFailCode}";
            await TransitionBackupFailedAsync(registryConn, op.OperationUuid, details, code, null, cancellationToken)
                .ConfigureAwait(false);

            return new WorkspaceRecoveryItemResult(
                op.OperationUuid,
                op.TargetCompanyId,
                op.OperationType,
                op.State,
                WorkspaceOperationState.Failed,
                WorkspaceRecoveryOutcome.Failed,
                code);
        }

        // Case 3 (Scenario 1 / BKP-SPEC-7.5.3 §3.2 Case B): Confirmed available volume, neither final nor .part exists.
        BackupArchivePackage.TryDeleteDirectoryBestEffort(stagingDir);
        await TransitionBackupFailedAsync(registryConn, op.OperationUuid, details, "BACKUP_INTERRUPTED_BEFORE_PUBLICATION", null, cancellationToken)
            .ConfigureAwait(false);

        return new WorkspaceRecoveryItemResult(
            op.OperationUuid,
            op.TargetCompanyId,
            op.OperationType,
            op.State,
            WorkspaceOperationState.Failed,
            WorkspaceRecoveryOutcome.Failed,
            "BACKUP_INTERRUPTED_BEFORE_PUBLICATION");
    }

    private async Task<WorkspaceRecoveryItemResult> RecoverRestoreOperationAsync(
        SqliteConnection registryConn,
        IWorkspaceLockHandle heldWorkspaceLock,
        WorkspaceOperationRecord op,
        CancellationToken cancellationToken)
    {
        string stagingDir = _options.PathGuard.GetStagingOperationDirectory(op.OperationUuid);
        string preRestoreDir = _options.PathGuard.GetPreRestoreOperationDirectory(op.OperationUuid);
        string liveCompanyDbPath = _options.PathGuard.GetCompanyDatabasePath(op.TargetCompanyId);

        // Validate operation details & metadata-vs-filesystem invariants BEFORE any journal or filesystem mutation.
        OperationDetailsParseResult parseResult = WorkspaceOperationsJournal.TryParseDetails(op.DetailsJson);
        if (!TryValidateRestoreDetailsForState(op, parseResult, preRestoreDir, out string? validationErrorCode))
        {
            string code = validationErrorCode!;
            LogInvalidOperationDetails(_logger, op.OperationUuid, op.TargetCompanyId, op.State, code);

            if (op.State is WorkspaceOperationState.LiveBackedUp
                or WorkspaceOperationState.TargetReplaced
                or WorkspaceOperationState.RollbackInProgress
                or WorkspaceOperationState.RegistryCommitted)
            {
                // PO-SC-02 Option A: Atomically escalate preserving original details_json bit-for-bit verbatim,
                // with ZERO filesystem mutations, ZERO forward migration, and ZERO cleanup.
                await WorkspaceOperationsJournal.EscalateToManualRecoveryPreservingDetailsAsync(
                        registryConn,
                        op.OperationUuid,
                        op.State,
                        DateTimeOffset.UtcNow,
                        cancellationToken)
                    .ConfigureAwait(false);

                return new WorkspaceRecoveryItemResult(
                    op.OperationUuid,
                    op.TargetCompanyId,
                    op.OperationType,
                    op.State,
                    WorkspaceOperationState.ManualRecoveryRequired,
                    WorkspaceRecoveryOutcome.ManualRecoveryRequired,
                    code);
            }

            // PO-SC-01 Option A: Registry v1 forbids ManualRecoveryRequired from Staged/Quiesced;
            // fail closed without touching journal or filesystem (and without acknowledging abandoned mutex).
            throw new WorkspaceRecoveryException(
                code,
                $"Restore operation '{op.OperationUuid}' in pre-swap state '{op.State}' has missing, malformed, or inconsistent recovery metadata; failing closed without modifying journal or files.");
        }

        WorkspaceOperationDetails details = parseResult.Parsed!.Details;

        // 1. Pre-swap interruption (Staged / Quiesced — BKP-FI-01): Live DB never moved.
        if (op.State is WorkspaceOperationState.Staged or WorkspaceOperationState.Quiesced)
        {
            BackupArchivePackage.TryDeleteDirectoryBestEffort(stagingDir);
            await WorkspaceOperationsJournal.TransitionOperationAsync(
                    registryConn,
                    op.OperationUuid,
                    WorkspaceOperationState.RolledBack,
                    WorkspaceOperationsJournal.SerializeDetails(details with
                    {
                        DiagnosticCode = "RESTORE_PRE_SWAP_ROLLED_BACK",
                        RecoveryAttempts = details.RecoveryAttempts + 1
                    }),
                    DateTimeOffset.UtcNow,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            return new WorkspaceRecoveryItemResult(
                op.OperationUuid,
                op.TargetCompanyId,
                op.OperationType,
                op.State,
                WorkspaceOperationState.RolledBack,
                WorkspaceRecoveryOutcome.RolledBack,
                "RESTORE_PRE_SWAP_ROLLED_BACK");
        }

        // 2. Interrupted during swap (LiveBackedUp / TargetReplaced / RollbackInProgress — BKP-FI-02, 03, 08).
        if (op.State is WorkspaceOperationState.LiveBackedUp
            or WorkspaceOperationState.TargetReplaced
            or WorkspaceOperationState.RollbackInProgress)
        {
            WorkspaceOperationDetails updatedDetails = details with
            {
                RecoveryAttempts = details.RecoveryAttempts + 1,
                DiagnosticCode = "RESTORE_ROLLBACK_IN_PROGRESS"
            };

            await WorkspaceOperationsJournal.TransitionOperationAsync(
                    registryConn,
                    op.OperationUuid,
                    WorkspaceOperationState.RollbackInProgress,
                    WorkspaceOperationsJournal.SerializeDetails(updatedDetails),
                    DateTimeOffset.UtcNow,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            _faultHook?.Invoke(RecoveryFaultStage.DuringRestoreRollbackBeforeComplete, op.OperationUuid, op.TargetCompanyId);

            _connectionFactory.ClearPool(liveCompanyDbPath);
            SqliteConnection.ClearAllPools();

            bool hadLiveDatabase = details.HadLiveDatabase!.Value;
            if (hadLiveDatabase)
            {
                string preRestoreDbPath = Path.Combine(preRestoreDir, WorkspacePathGuard.CompanyDatabaseFileName);
                bool preRestoreExists = _options.PathGuard.SafeFileExists(preRestoreDbPath);

                // If live DB was already restored in a crashed RollbackInProgress retry, detect that idempotently.
                bool liveAlreadyIntact = !preRestoreExists && await IsDatabaseIntactAsync(liveCompanyDbPath, cancellationToken)
                    .ConfigureAwait(false);

                if (!liveAlreadyIntact)
                {
                    if (!preRestoreExists || !await IsDatabaseIntactAsync(preRestoreDbPath, cancellationToken).ConfigureAwait(false))
                    {
                        // BKP-FI-10: Missing or corrupt .pre-restore -> preserve all files & mark ManualRecoveryRequired!
                        await WorkspaceOperationsJournal.TransitionOperationAsync(
                                registryConn,
                                op.OperationUuid,
                                WorkspaceOperationState.ManualRecoveryRequired,
                                WorkspaceOperationsJournal.SerializeDetails(updatedDetails with
                                {
                                    DiagnosticCode = "ROLLBACK_PRE_RESTORE_MISSING_OR_CORRUPT"
                                }),
                                DateTimeOffset.UtcNow,
                                cancellationToken: cancellationToken)
                            .ConfigureAwait(false);

                        return new WorkspaceRecoveryItemResult(
                            op.OperationUuid,
                            op.TargetCompanyId,
                            op.OperationType,
                            op.State,
                            WorkspaceOperationState.ManualRecoveryRequired,
                            WorkspaceRecoveryOutcome.ManualRecoveryRequired,
                            "ROLLBACK_PRE_RESTORE_MISSING_OR_CORRUPT");
                    }

                    string quarantineOpDir = _options.PathGuard.GetQuarantineOperationDirectory(op.OperationUuid);
                    MoveLiveBundleToQuarantineIfPresent(liveCompanyDbPath, quarantineOpDir);
                    RestorePreRestoreBundleToLive(preRestoreDir, liveCompanyDbPath);

                    if (!await IsDatabaseIntactAsync(liveCompanyDbPath, cancellationToken).ConfigureAwait(false))
                    {
                        await WorkspaceOperationsJournal.TransitionOperationAsync(
                                registryConn,
                                op.OperationUuid,
                                WorkspaceOperationState.ManualRecoveryRequired,
                                WorkspaceOperationsJournal.SerializeDetails(updatedDetails with
                                {
                                    DiagnosticCode = "ROLLBACK_RESTORED_LIVE_INTEGRITY_FAILED"
                                }),
                                DateTimeOffset.UtcNow,
                                cancellationToken: cancellationToken)
                            .ConfigureAwait(false);

                        return new WorkspaceRecoveryItemResult(
                            op.OperationUuid,
                            op.TargetCompanyId,
                            op.OperationType,
                            op.State,
                            WorkspaceOperationState.ManualRecoveryRequired,
                            WorkspaceRecoveryOutcome.ManualRecoveryRequired,
                            "ROLLBACK_RESTORED_LIVE_INTEGRITY_FAILED");
                    }
                }
            }
            else
            {
                string quarantineOpDir = _options.PathGuard.GetQuarantineOperationDirectory(op.OperationUuid);
                MoveLiveBundleToQuarantineIfPresent(liveCompanyDbPath, quarantineOpDir);
            }

            BackupArchivePackage.TryDeleteDirectoryBestEffort(preRestoreDir);
            BackupArchivePackage.TryDeleteDirectoryBestEffort(stagingDir);

            await WorkspaceOperationsJournal.TransitionOperationAsync(
                    registryConn,
                    op.OperationUuid,
                    WorkspaceOperationState.RolledBack,
                    WorkspaceOperationsJournal.SerializeDetails(updatedDetails with { DiagnosticCode = "RESTORE_ROLLED_BACK" }),
                    DateTimeOffset.UtcNow,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            return new WorkspaceRecoveryItemResult(
                op.OperationUuid,
                op.TargetCompanyId,
                op.OperationType,
                op.State,
                WorkspaceOperationState.RolledBack,
                WorkspaceRecoveryOutcome.RolledBack,
                "RESTORE_ROLLED_BACK");
        }

        // 3. Committed restore awaiting verification / forward migration / cleanup (RegistryCommitted — BKP-FI-04, 09, 10).
        if (op.State == WorkspaceOperationState.RegistryCommitted)
        {
            WorkspaceOperationDetails updatedDetails = details with
            {
                RecoveryAttempts = details.RecoveryAttempts + 1
            };

            if (!await IsDatabaseIntactAsync(liveCompanyDbPath, cancellationToken).ConfigureAwait(false))
            {
                // BKP-FI-10: Registry vs. Company disagreement -> NEVER delete .pre-restore!
                await WorkspaceOperationsJournal.TransitionOperationAsync(
                        registryConn,
                        op.OperationUuid,
                        WorkspaceOperationState.ManualRecoveryRequired,
                        WorkspaceOperationsJournal.SerializeDetails(updatedDetails with
                        {
                            DiagnosticCode = "REGISTRY_COMMITTED_TARGET_CORRUPT_OR_MISSING"
                        }),
                        DateTimeOffset.UtcNow,
                        cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                return new WorkspaceRecoveryItemResult(
                    op.OperationUuid,
                    op.TargetCompanyId,
                    op.OperationType,
                    op.State,
                    WorkspaceOperationState.ManualRecoveryRequired,
                    WorkspaceRecoveryOutcome.ManualRecoveryRequired,
                    "REGISTRY_COMMITTED_TARGET_CORRUPT_OR_MISSING");
            }

            // Ensure any pending forward migration finishes before deleting .pre-restore.
            try
            {
                SchemaMigrationStatus status = await _migrationRunner
                    .InspectCompanySchemaAsync(op.TargetCompanyId, cancellationToken)
                    .ConfigureAwait(false);
                if (status.HasPendingMigrations)
                {
                    await _migrationRunner
                        .MigrateCompanyAsync(op.TargetCompanyId, heldWorkspaceLock, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                LogForwardMigrationDeferredDuringRecovery(_logger, op.OperationUuid, ex.GetType().Name);

                bool stillIntact = await IsDatabaseIntactAsync(liveCompanyDbPath, CancellationToken.None).ConfigureAwait(false);
                if (stillIntact)
                {
                    await WorkspaceOperationsJournal.TransitionOperationAsync(
                            registryConn,
                            op.OperationUuid,
                            WorkspaceOperationState.RegistryCommitted,
                            WorkspaceOperationsJournal.SerializeDetails(updatedDetails with
                            {
                                DiagnosticCode = "RECOVERY_FORWARD_MIGRATION_RETRY_REQUIRED"
                            }),
                            DateTimeOffset.UtcNow,
                            cancellationToken: CancellationToken.None)
                        .ConfigureAwait(false);

                    return new WorkspaceRecoveryItemResult(
                        op.OperationUuid,
                        op.TargetCompanyId,
                        op.OperationType,
                        op.State,
                        WorkspaceOperationState.RegistryCommitted,
                        WorkspaceRecoveryOutcome.DeferredCleanupRetryRequired,
                        "RECOVERY_FORWARD_MIGRATION_RETRY_REQUIRED");
                }

                await WorkspaceOperationsJournal.TransitionOperationAsync(
                        registryConn,
                        op.OperationUuid,
                        WorkspaceOperationState.ManualRecoveryRequired,
                        WorkspaceOperationsJournal.SerializeDetails(updatedDetails with
                        {
                            DiagnosticCode = "RECOVERY_FORWARD_MIGRATION_CORRUPT"
                        }),
                        DateTimeOffset.UtcNow,
                        cancellationToken: CancellationToken.None)
                    .ConfigureAwait(false);

                return new WorkspaceRecoveryItemResult(
                    op.OperationUuid,
                    op.TargetCompanyId,
                    op.OperationType,
                    op.State,
                    WorkspaceOperationState.ManualRecoveryRequired,
                    WorkspaceRecoveryOutcome.ManualRecoveryRequired,
                    "RECOVERY_FORWARD_MIGRATION_CORRUPT");
            }

            // Retry deleting .pre-restore and .staging (BKP-FI-09).
            bool cleaned = TryDeleteDirectoryStrict(preRestoreDir) && TryDeleteDirectoryStrict(stagingDir);
            if (!cleaned)
            {
                await WorkspaceOperationsJournal.TransitionOperationAsync(
                        registryConn,
                        op.OperationUuid,
                        WorkspaceOperationState.RegistryCommitted,
                        WorkspaceOperationsJournal.SerializeDetails(updatedDetails with
                        {
                            DiagnosticCode = "RECOVERY_CLEANUP_RETRY_REQUIRED"
                        }),
                        DateTimeOffset.UtcNow,
                        cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                return new WorkspaceRecoveryItemResult(
                    op.OperationUuid,
                    op.TargetCompanyId,
                    op.OperationType,
                    op.State,
                    WorkspaceOperationState.RegistryCommitted,
                    WorkspaceRecoveryOutcome.DeferredCleanupRetryRequired,
                    "RECOVERY_CLEANUP_RETRY_REQUIRED");
            }

            await WorkspaceOperationsJournal.TransitionOperationAsync(
                    registryConn,
                    op.OperationUuid,
                    WorkspaceOperationState.Completed,
                    WorkspaceOperationsJournal.SerializeDetails(updatedDetails with
                    {
                        DiagnosticCode = "RESTORE_FORWARD_RECOVERY_COMPLETED"
                    }),
                    DateTimeOffset.UtcNow,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            return new WorkspaceRecoveryItemResult(
                op.OperationUuid,
                op.TargetCompanyId,
                op.OperationType,
                op.State,
                WorkspaceOperationState.Completed,
                WorkspaceRecoveryOutcome.CompletedForwardCleanup,
                "RESTORE_FORWARD_RECOVERY_COMPLETED");
        }

        throw new WorkspaceRecoveryException(
            "UNEXPECTED_OPERATION_STATE",
            $"Unexpected non-terminal restore state '{op.State}' for operation '{op.OperationUuid}'.");
    }

    private enum OwnedPartResolutionStatus
    {
        Absent = 0,
        Present = 1,
        Deferred = 2,
        FailedClosed = 3
    }

    private sealed record OwnedPartResolutionResult(
        OwnedPartResolutionStatus Status,
        string? CanonicalPartPath,
        string? DiagnosticCode)
    {
        public static OwnedPartResolutionResult Absent { get; } = new(OwnedPartResolutionStatus.Absent, null, null);

        public static OwnedPartResolutionResult Present(string canonicalPartPath) =>
            new(OwnedPartResolutionStatus.Present, canonicalPartPath, null);

        public static OwnedPartResolutionResult Deferred(string diagnosticCode) =>
            new(OwnedPartResolutionStatus.Deferred, null, diagnosticCode);

        public static OwnedPartResolutionResult FailedClosed(string diagnosticCode) =>
            new(OwnedPartResolutionStatus.FailedClosed, null, diagnosticCode);
    }

    private bool TryValidateBackupDetails(
        WorkspaceOperationRecord op,
        OperationDetailsParseResult parseResult,
        out WorkspaceVolumeIdentity? expectedVolume,
        out string? diagnosticCode)
    {
        expectedVolume = null;
        diagnosticCode = null;

        if (!parseResult.IsValid)
        {
            diagnosticCode = parseResult.DiagnosticCode ?? "RECOVERY_DETAILS_MALFORMED_JSON";
            return false;
        }

        ParsedOperationDetails parsed = parseResult.Parsed!;
        WorkspaceOperationDetails details = parsed.Details;

        if (parsed.RecoveryAttemptsState == JsonPropertyState.Absent)
        {
            diagnosticCode = "RECOVERY_DETAILS_MISSING_RECOVERY_ATTEMPTS";
            return false;
        }

        if (parsed.RecoveryAttemptsState == JsonPropertyState.ExplicitNull)
        {
            diagnosticCode = "RECOVERY_DETAILS_NULL_RECOVERY_ATTEMPTS";
            return false;
        }

        if (parsed.IsSameVolumeState == JsonPropertyState.Absent)
        {
            diagnosticCode = "RECOVERY_BACKUP_MISSING_IS_SAME_VOLUME";
            return false;
        }

        if (parsed.IsSameVolumeState == JsonPropertyState.ExplicitNull)
        {
            diagnosticCode = "RECOVERY_BACKUP_NULL_IS_SAME_VOLUME";
            return false;
        }

        if (parsed.HadLiveDatabaseState == JsonPropertyState.Absent)
        {
            diagnosticCode = "RECOVERY_BACKUP_MISSING_HAD_LIVE_PROPERTY";
            return false;
        }

        if (parsed.HadLiveDatabaseState == JsonPropertyState.HasValue)
        {
            diagnosticCode = "RECOVERY_BACKUP_UNEXPECTED_HAD_LIVE_FLAG";
            return false;
        }

        if (string.IsNullOrWhiteSpace(op.DestinationArchivePath))
        {
            diagnosticCode = "RECOVERY_BACKUP_MISSING_DESTINATION_PATH";
            return false;
        }

        bool isSameVolume = details.IsSameVolume!.Value;
        if (!isSameVolume)
        {
            if (parsed.DestinationVolumeGuidState != JsonPropertyState.HasValue
                || parsed.DestinationVolumeSerialState != JsonPropertyState.HasValue)
            {
                diagnosticCode = "RECOVERY_BACKUP_MISSING_VOLUME_IDENTITY";
                return false;
            }

            expectedVolume = new WorkspaceVolumeIdentity(
                details.DestinationVolumeSerial!.Value,
                details.DestinationVolumeGuid!);

            if (parsed.DestinationTempPartPathState != JsonPropertyState.HasValue)
            {
                diagnosticCode = "RECOVERY_BACKUP_MISSING_TEMP_PART_PATH";
                return false;
            }

            // Stage 1 (Pre-Probe): Canonical path, containment, and operation UUID ownership check.
            if (!IsCanonicalPartPathSyntaxMatch(
                op.DestinationArchivePath,
                op.OperationUuid,
                details.DestinationTempPartPath!))
            {
                diagnosticCode = "RECOVERY_BACKUP_TEMP_PART_PATH_MISMATCH";
                return false;
            }

            return true;
        }

        // Same-volume backup rules.
        if (parsed.DestinationVolumeGuidState == JsonPropertyState.Absent
            || parsed.DestinationVolumeSerialState == JsonPropertyState.Absent)
        {
            diagnosticCode = "RECOVERY_BACKUP_MISSING_VOLUME_IDENTITY";
            return false;
        }

        bool hasGuid = parsed.DestinationVolumeGuidState == JsonPropertyState.HasValue;
        bool hasSerial = parsed.DestinationVolumeSerialState == JsonPropertyState.HasValue;
        if (hasGuid != hasSerial)
        {
            diagnosticCode = "RECOVERY_BACKUP_PARTIAL_VOLUME_IDENTITY";
            return false;
        }

        if (hasGuid)
        {
            WorkspaceVolumeIdentity recordedVolume = new(
                details.DestinationVolumeSerial!.Value,
                details.DestinationVolumeGuid!);
            WorkspaceVolumeIdentity workspaceVolume = _options.PathGuard.WorkspaceVolume;

            if (recordedVolume.VolumeSerialNumber != workspaceVolume.VolumeSerialNumber
                || !string.Equals(recordedVolume.VolumeGuidPath, workspaceVolume.VolumeGuidPath, StringComparison.OrdinalIgnoreCase))
            {
                diagnosticCode = "RECOVERY_BACKUP_SAME_VOLUME_IDENTITY_MISMATCH";
                return false;
            }

            expectedVolume = recordedVolume;
        }
        else
        {
            // Both ExplicitNull on same-volume backup (e.g., historical/minimal same-volume fixture):
            // bind expectedVolume to WorkspaceVolume so destination-volume verification is NEVER bypassed.
            expectedVolume = _options.PathGuard.WorkspaceVolume;
        }

        if (parsed.DestinationTempPartPathState == JsonPropertyState.Absent)
        {
            diagnosticCode = "RECOVERY_BACKUP_MISSING_TEMP_PART_PROPERTY";
            return false;
        }

        if (parsed.DestinationTempPartPathState == JsonPropertyState.HasValue)
        {
            diagnosticCode = "RECOVERY_BACKUP_UNEXPECTED_TEMP_PART_PATH";
            return false;
        }

        return true;
    }

    private static bool TryValidateRestoreDetailsForState(
        WorkspaceOperationRecord op,
        OperationDetailsParseResult parseResult,
        string preRestoreDir,
        out string? diagnosticCode)
    {
        diagnosticCode = null;

        if (!parseResult.IsValid)
        {
            diagnosticCode = parseResult.DiagnosticCode ?? "RECOVERY_DETAILS_MALFORMED_JSON";
            return false;
        }

        ParsedOperationDetails parsed = parseResult.Parsed!;
        WorkspaceOperationDetails details = parsed.Details;

        if (parsed.RecoveryAttemptsState == JsonPropertyState.Absent)
        {
            diagnosticCode = "RECOVERY_DETAILS_MISSING_RECOVERY_ATTEMPTS";
            return false;
        }

        if (parsed.RecoveryAttemptsState == JsonPropertyState.ExplicitNull)
        {
            diagnosticCode = "RECOVERY_DETAILS_NULL_RECOVERY_ATTEMPTS";
            return false;
        }

        if (parsed.IsSameVolumeState == JsonPropertyState.Absent)
        {
            diagnosticCode = "RECOVERY_RESTORE_MISSING_IS_SAME_VOLUME";
            return false;
        }

        if (parsed.IsSameVolumeState == JsonPropertyState.ExplicitNull)
        {
            diagnosticCode = "RECOVERY_RESTORE_NULL_IS_SAME_VOLUME";
            return false;
        }

        if (details.IsSameVolume != true)
        {
            diagnosticCode = "RECOVERY_RESTORE_INVALID_IS_SAME_VOLUME";
            return false;
        }

        if (op.State is WorkspaceOperationState.Staged or WorkspaceOperationState.Quiesced)
        {
            if (parsed.HadLiveDatabaseState == JsonPropertyState.Absent)
            {
                diagnosticCode = "RECOVERY_PRE_SWAP_MISSING_HAD_LIVE_PROPERTY";
                return false;
            }

            if (parsed.HadLiveDatabaseState == JsonPropertyState.HasValue)
            {
                diagnosticCode = "RECOVERY_PRE_SWAP_UNEXPECTED_HAD_LIVE_FLAG";
                return false;
            }

            if (HasAnySqliteBundleFile(preRestoreDir))
            {
                diagnosticCode = "RECOVERY_PRE_SWAP_UNEXPECTED_PRE_RESTORE_FILES";
                return false;
            }

            return true;
        }

        if (op.State is WorkspaceOperationState.LiveBackedUp
            or WorkspaceOperationState.TargetReplaced
            or WorkspaceOperationState.RollbackInProgress
            or WorkspaceOperationState.RegistryCommitted)
        {
            if (parsed.HadLiveDatabaseState == JsonPropertyState.Absent)
            {
                diagnosticCode = "RECOVERY_MISSING_HAD_LIVE_DATABASE";
                return false;
            }

            if (parsed.HadLiveDatabaseState == JsonPropertyState.ExplicitNull)
            {
                diagnosticCode = "RECOVERY_NULL_HAD_LIVE_DATABASE";
                return false;
            }

            if (details.HadLiveDatabase == false && HasAnySqliteBundleFile(preRestoreDir))
            {
                diagnosticCode = "RECOVERY_HAD_LIVE_DATABASE_CONTRADICTS_PRE_RESTORE";
                return false;
            }

            return true;
        }

        return true;
    }

    private static bool HasAnySqliteBundleFile(string directoryPath)
    {
        if (!Directory.Exists(directoryPath))
        {
            return false;
        }

        string dbPath = Path.Combine(directoryPath, WorkspacePathGuard.CompanyDatabaseFileName);
        foreach (string candidate in BackupArchivePackage.GetSqliteBundlePaths(dbPath))
        {
            if (File.Exists(candidate))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsCanonicalPartPathSyntaxMatch(
        string destinationArchivePath,
        string operationUuid,
        string recordedTempPartPath)
    {
        if (HasUnsafeRawExternalPathSyntax(destinationArchivePath)
            || HasUnsafeRawExternalPathSyntax(recordedTempPartPath))
        {
            return false;
        }

        string expectedCanonicalDest;
        string normalizedRecordedPart;
        try
        {
            expectedCanonicalDest = Path.GetFullPath(destinationArchivePath);
            normalizedRecordedPart = Path.GetFullPath(recordedTempPartPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (!string.Equals(recordedTempPartPath, normalizedRecordedPart, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string expectedPartPath = $"{expectedCanonicalDest}.{operationUuid}.part";
        if (!string.Equals(recordedTempPartPath, expectedPartPath, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string? expectedParentDir = Path.GetDirectoryName(expectedCanonicalDest);
        string? recordedParentDir = Path.GetDirectoryName(recordedTempPartPath);
        if (string.IsNullOrEmpty(expectedParentDir)
            || !string.Equals(recordedParentDir, expectedParentDir, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string expectedSuffix = $".{operationUuid}.part";
        return recordedTempPartPath.EndsWith(expectedSuffix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasUnsafeRawExternalPathSyntax(string path)
    {
        if (string.IsNullOrWhiteSpace(path)
            || path.StartsWith(@"\\", StringComparison.Ordinal)
            || path.StartsWith("//", StringComparison.Ordinal)
            || path.Contains('\0', StringComparison.Ordinal))
        {
            return true;
        }

        if (!Path.IsPathFullyQualified(path))
        {
            return true;
        }

        string[] segments = path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        foreach (string segment in segments)
        {
            if (segment is "." or "..")
            {
                return true;
            }
        }

        return false;
    }

    private OwnedPartResolutionResult ResolveOwnedPartForCrossVolumeBackup(
        WorkspaceOperationRecord op,
        WorkspaceOperationDetails details,
        string canonicalDest,
        WorkspaceVolumeIdentity? expectedVolume)
    {
        // Stage 3: Live PathGuard validation (reparse-point & canonical containment) on derived AND recorded .part paths.
        ValidatedExternalArchivePath derivedPart;
        ValidatedExternalArchivePath validatedRecordedPart;
        try
        {
            derivedPart = _options.PathGuard.GetCrossVolumePartFilePath(canonicalDest, op.OperationUuid);
            validatedRecordedPart = _options.PathGuard.ValidateExternalArchivePath(details.DestinationTempPartPath!);
        }
        catch (UnsafeWorkspacePathException)
        {
            return OwnedPartResolutionResult.FailedClosed("RECOVERY_BACKUP_TEMP_PART_UNSAFE_PATH");
        }

        if (!string.Equals(validatedRecordedPart.CanonicalPath, derivedPart.CanonicalPath, StringComparison.OrdinalIgnoreCase))
        {
            return OwnedPartResolutionResult.FailedClosed("RECOVERY_BACKUP_TEMP_PART_PATH_MISMATCH");
        }

        // Stage 4: Probe .part availability on verified original volume with explicit discriminated status.
        ExternalArchiveAvailabilityProbeResult partProbe = _availabilityProbe(derivedPart.CanonicalPath, expectedVolume);
        return partProbe.Status switch
        {
            ExternalArchiveAvailabilityStatus.AvailableFileExists => OwnedPartResolutionResult.Present(derivedPart.CanonicalPath),
            ExternalArchiveAvailabilityStatus.AvailableFileMissing => OwnedPartResolutionResult.Absent,
            ExternalArchiveAvailabilityStatus.VolumeUnavailable or ExternalArchiveAvailabilityStatus.TemporarilyInaccessible =>
                OwnedPartResolutionResult.Deferred(partProbe.DiagnosticCode ?? "DESTINATION_VOLUME_UNAVAILABLE"),
            ExternalArchiveAvailabilityStatus.UnsafePath => OwnedPartResolutionResult.FailedClosed("RECOVERY_BACKUP_TEMP_PART_UNSAFE_PATH"),
            _ => OwnedPartResolutionResult.FailedClosed("RECOVERY_BACKUP_TEMP_PART_UNSAFE_PATH")
        };
    }

    private async Task<(bool IsValid, string? ArchiveSha256, string DiagnosticCode, bool HitDiskFull)> VerifyArchiveInIsolatedTempAsync(
        string archivePath,
        string expectedCompanyId,
        string? expectedArchiveSha256,
        string ownerOperationUuid,
        CancellationToken cancellationToken)
    {
        string verifyTempOpId = Guid.NewGuid().ToString("D").ToLowerInvariant();
        string verifyTempDir = _options.PathGuard.GetStagingOperationDirectory(verifyTempOpId);

        try
        {
            _faultHook?.Invoke(RecoveryFaultStage.DuringBackupRecoveryVerification, ownerOperationUuid, expectedCompanyId);

            ExtractedVerifiedArchive verified = await BackupArchivePackage.ExtractAndVerifyArchiveAsync(
                    _connectionFactory,
                    archivePath,
                    verifyTempDir,
                    _archiveLimits,
                    _diskSpacePolicy,
                    _freeSpaceProvider,
                    expectedCompanyId: expectedCompanyId,
                    expectedArchiveSha256: expectedArchiveSha256,
                    liveWalBytesForRestoreEstimate: 0L,
                    includeRestoreMigrationOverhead: false,
                    cancellationToken)
                .ConfigureAwait(false);

            return (true, verified.ArchiveSha256, "ARCHIVE_VERIFIED", false);
        }
        catch (Exception ex) when (BackupArchivePackage.IsDiskFullException(ex)
            || (ex is WorkspaceRestoreException rEx && rEx.FailureCode == "INSUFFICIENT_DISK_SPACE"))
        {
            return (false, null, "RECOVERY_DISK_FULL", true);
        }
        catch (WorkspaceRestoreException ex)
        {
            return (false, null, ex.FailureCode, false);
        }
        catch (UnsafeWorkspacePathException ex)
        {
            return (false, null, ex.FailureCode, false);
        }
        catch (Exception)
        {
            return (false, null, "ARCHIVE_VERIFICATION_FAILED", false);
        }
        finally
        {
            BackupArchivePackage.TryDeleteDirectoryBestEffort(verifyTempDir);
        }
    }

    private async Task<(string? QuarantinePath, bool HitDiskFull)> TryQuarantineArchiveFileAsync(
        string sourceCorruptPath,
        string quarantineDestPath,
        string operationUuid,
        string targetCompanyId,
        CancellationToken cancellationToken)
    {
        try
        {
            _faultHook?.Invoke(RecoveryFaultStage.DuringBackupQuarantineCopy, operationUuid, targetCompanyId);

            string? quarantineRoot = Path.GetDirectoryName(quarantineDestPath);
            if (!string.IsNullOrEmpty(quarantineRoot))
            {
                _options.PathGuard.EnsureDirectoryWithinWorkspace(quarantineRoot);
            }

            if (File.Exists(quarantineDestPath))
            {
                string dir = Path.GetDirectoryName(quarantineDestPath)!;
                string name = Path.GetFileNameWithoutExtension(quarantineDestPath);
                quarantineDestPath = Path.Combine(dir, $"{name}.{Guid.NewGuid():N}.abak");
            }

            if (WorkspacePathGuard.IsSameVolume(sourceCorruptPath, quarantineDestPath))
            {
                File.Move(sourceCorruptPath, quarantineDestPath, overwrite: false);
                return (quarantineDestPath, false);
            }

            long corruptBytes = new FileInfo(sourceCorruptPath).Length;
            BackupArchivePackage.EnsureSufficientDiskSpace(
                _options.WorkspaceRootDirectory,
                corruptBytes,
                _diskSpacePolicy,
                _freeSpaceProvider,
                throwBackupException: false);

            string expectedSha = await BackupArchivePackage.ComputeFileSha256Async(sourceCorruptPath, cancellationToken)
                .ConfigureAwait(false);
            string copiedSha = await BackupArchivePackage.CopyFileFlushedWithSha256Async(
                    sourceCorruptPath,
                    quarantineDestPath,
                    FileMode.CreateNew,
                    cancellationToken)
                .ConfigureAwait(false);

            if (!string.Equals(expectedSha, copiedSha, StringComparison.Ordinal))
            {
                BackupArchivePackage.TryDeleteFileBestEffort(quarantineDestPath);
                return (null, false);
            }

            File.Delete(sourceCorruptPath);
            return (quarantineDestPath, false);
        }
        catch (Exception ex) when (BackupArchivePackage.IsDiskFullException(ex)
            || (ex is WorkspaceRestoreException rEx && rEx.FailureCode == "INSUFFICIENT_DISK_SPACE"))
        {
            BackupArchivePackage.TryDeleteFileBestEffort(quarantineDestPath);
            return (null, true);
        }
        catch
        {
            BackupArchivePackage.TryDeleteFileBestEffort(quarantineDestPath);
            return (null, false);
        }
    }

    private static Task TransitionBackupFailedAsync(
        SqliteConnection registryConn,
        string operationUuid,
        WorkspaceOperationDetails details,
        string diagnosticCode,
        string? quarantinePath,
        CancellationToken cancellationToken) =>
        WorkspaceOperationsJournal.TransitionOperationAsync(
            registryConn,
            operationUuid,
            WorkspaceOperationState.Failed,
            WorkspaceOperationsJournal.SerializeDetails(details with
            {
                DiagnosticCode = diagnosticCode,
                QuarantinePath = quarantinePath
            }),
            DateTimeOffset.UtcNow,
            cancellationToken: cancellationToken);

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

    private bool TryAcknowledgeAbandonedLockIfNeeded(IWorkspaceLockHandle heldWorkspaceLock)
    {
        if (!heldWorkspaceLock.WasAbandoned || heldWorkspaceLock.IsAbandonedRecoveryCompleted)
        {
            return false;
        }

        if (_workspaceLock is WorkspaceMutexLock mutexLock)
        {
            mutexLock.AcknowledgeAbandonedRecovery(heldWorkspaceLock);
            LogAbandonedLockAcknowledged(_logger);
            return true;
        }

        return false;
    }

    private void ValidateHeldLockForRecovery(IWorkspaceLockHandle heldWorkspaceLock)
    {
        Guard.NotNull(heldWorkspaceLock);

        if (!heldWorkspaceLock.IsHeld || !_workspaceLock.OwnsActiveHandle(heldWorkspaceLock))
        {
            throw new WorkspaceLockUnavailableException(
                $"Supplied workspace lock handle does not represent active ownership of '{_options.WorkspaceRootDirectory}'.");
        }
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
            string src = Path.Combine(preRestoreDir, Path.GetFileName(livePath));
            if (File.Exists(src))
            {
                File.Move(src, livePath, overwrite: false);
            }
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

    [LoggerMessage(
        EventId = 9421,
        Level = LogLevel.Error,
        Message = "Registry database failed integrity verification during startup crash recovery.")]
    private static partial void LogRegistryCorrupt(ILogger logger);

    [LoggerMessage(
        EventId = 9422,
        Level = LogLevel.Warning,
        Message = "Backup recovery deferred because destination volume is unavailable or inaccessible. OperationUuid={OperationUuid} CompanyId={CompanyId} Code={DiagnosticCode}")]
    private static partial void LogBackupRecoveryDeferred(ILogger logger, string operationUuid, string companyId, string diagnosticCode);

    [LoggerMessage(
        EventId = 9423,
        Level = LogLevel.Information,
        Message = "Abandoned workspace OS mutex recovery acknowledged after startup recovery completed.")]
    private static partial void LogAbandonedLockAcknowledged(ILogger logger);

    [LoggerMessage(
        EventId = 9424,
        Level = LogLevel.Warning,
        Message = "Post-RegistryCommitted forward migration failed during recovery. OperationUuid={OperationUuid} ExceptionType={ExceptionType}")]
    private static partial void LogForwardMigrationDeferredDuringRecovery(ILogger logger, string operationUuid, string exceptionType);

    [LoggerMessage(
        EventId = 9425,
        Level = LogLevel.Error,
        Message = "Workspace recovery detected missing, malformed, or inconsistent operation details; failing closed without filesystem cleanup. OperationUuid={OperationUuid} CompanyId={CompanyId} State={OperationState} Code={DiagnosticCode}")]
    private static partial void LogInvalidOperationDetails(
        ILogger logger,
        string operationUuid,
        string companyId,
        WorkspaceOperationState operationState,
        string diagnosticCode);
}

