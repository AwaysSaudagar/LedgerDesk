using LedgerDesk.Application.Abstractions;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Configuration;
using LedgerDesk.Persistence.Connections;
using LedgerDesk.Persistence.Security;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LedgerDesk.Persistence.Backup;

internal enum BackupFaultStage
{
    AfterStagedBeforeSnapshot = 0,
    BeforeArchiveStagedJournalCommit = 1,
    AfterArchiveStagedBeforePublish = 2,
    DuringCrossVolumePartCopy = 3,
    AfterCrossVolumePartFlushBeforeRename = 4,
    AfterFinalArchivePublishedBeforeCompleted = 5
}

internal delegate void BackupFaultHook(
    BackupFaultStage stage,
    string operationUuid,
    string destinationArchivePath,
    string? partPath);

/// <summary>
/// Crash-recoverable <c>.abak</c> company backup service implementing <see cref="IWorkspaceBackupService"/>
/// (<c>BKP-SPEC-7.5.3 §3</c>, <c>BKP-13</c>, <c>DEC-P9-06</c>, <c>DEC-P94-03</c>, <c>DEC-P94-06</c>,
/// <c>DEC-P94-07</c>, Revision 3 Safeguards A, B &amp; C).
/// </summary>
public sealed partial class WorkspaceBackupService : IWorkspaceBackupService
{
    private static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(30);

    private readonly SqliteWorkspaceOptions _options;
    private readonly ISqliteConnectionFactory _connectionFactory;
    private readonly IWorkspaceLock _workspaceLock;
    private readonly BackupArchiveLimits _archiveLimits;
    private readonly WorkspaceDiskSpacePolicy _diskSpacePolicy;
    private readonly AvailableFreeSpaceProvider _freeSpaceProvider;
    private readonly CrossVolumeOverrideProvider _isCrossVolumeProvider;
    private readonly BackupFaultHook? _faultHook;
    private readonly string _appVersion;
    private readonly ILogger<WorkspaceBackupService> _logger;

    public WorkspaceBackupService(
        SqliteWorkspaceOptions options,
        ISqliteConnectionFactory connectionFactory,
        IWorkspaceLock workspaceLock,
        ILogger<WorkspaceBackupService>? logger = null,
        string? appVersion = null)
        : this(
            options,
            connectionFactory,
            workspaceLock,
            BackupArchiveLimits.Default,
            WorkspaceDiskSpacePolicy.Default,
            freeSpaceProvider: null,
            isCrossVolumeProvider: null,
            faultHook: null,
            logger,
            appVersion)
    {
    }

    internal WorkspaceBackupService(
        SqliteWorkspaceOptions options,
        ISqliteConnectionFactory connectionFactory,
        IWorkspaceLock workspaceLock,
        BackupArchiveLimits? archiveLimits,
        WorkspaceDiskSpacePolicy? diskSpacePolicy = null,
        AvailableFreeSpaceProvider? freeSpaceProvider = null,
        CrossVolumeOverrideProvider? isCrossVolumeProvider = null,
        BackupFaultHook? faultHook = null,
        ILogger<WorkspaceBackupService>? logger = null,
        string? appVersion = null)
    {
        _options = Guard.NotNull(options);
        _connectionFactory = Guard.NotNull(connectionFactory);
        _workspaceLock = Guard.NotNull(workspaceLock);
        _archiveLimits = archiveLimits ?? BackupArchiveLimits.Default;
        _diskSpacePolicy = diskSpacePolicy ?? WorkspaceDiskSpacePolicy.Default;
        _freeSpaceProvider = freeSpaceProvider ?? BackupArchivePackage.DefaultAvailableFreeSpaceProvider;
        _isCrossVolumeProvider = isCrossVolumeProvider ?? (static dest => !dest.IsSameVolumeAsWorkspace);
        _faultHook = faultHook;
        _logger = logger ?? NullLogger<WorkspaceBackupService>.Instance;
        _appVersion = string.IsNullOrWhiteSpace(appVersion)
            ? typeof(WorkspaceBackupService).Assembly.GetName().Version?.ToString() ?? "0.1.0"
            : appVersion.Trim();
    }

    public string GetDefaultBackupArchivePath(string companyId, DateTimeOffset createdAtUtc) =>
        _options.PathGuard.GetDefaultBackupArchivePath(companyId, createdAtUtc);

    public async Task<WorkspaceBackupResult> CreateBackupAsync(
        string companyId,
        string? destinationArchivePath = null,
        CancellationToken cancellationToken = default)
    {
        await using IWorkspaceLockHandle lockHandle = await _workspaceLock
            .AcquireAsync(DefaultLockTimeout, cancellationToken)
            .ConfigureAwait(false);

        return await CreateBackupAsync(companyId, lockHandle, destinationArchivePath, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<WorkspaceBackupResult> CreateBackupAsync(
        string companyId,
        IWorkspaceLockHandle heldWorkspaceLock,
        string? destinationArchivePath = null,
        CancellationToken cancellationToken = default)
    {
        ValidateHeldLockForNormalOperation(heldWorkspaceLock);

        string validatedCompanyId = WorkspacePathGuard.ValidateCompanyId(companyId);
        DateTimeOffset startedAtUtc = DateTimeOffset.UtcNow;

        string targetArchiveCandidate = string.IsNullOrWhiteSpace(destinationArchivePath)
            ? _options.PathGuard.GetDefaultBackupArchivePath(validatedCompanyId, startedAtUtc)
            : destinationArchivePath;

        // DEC-P9-06 Option A: Validate destination path (local, non-UNC, non-reparse-point).
        ValidatedExternalArchivePath validatedDestination = _options.PathGuard
            .ValidateExternalArchivePath(targetArchiveCandidate);

        bool isCrossVolume = _isCrossVolumeProvider(validatedDestination);
        string operationUuid = Guid.NewGuid().ToString("D").ToLowerInvariant();
        string? partPath = isCrossVolume
            ? _options.PathGuard.GetCrossVolumePartFilePath(validatedDestination.CanonicalPath, operationUuid).CanonicalPath
            : null;

        // Safeguard A & DEC-P94-03: Fail closed before touching any files or registry if destination or .part exists.
        if (_options.PathGuard.SafeExternalEntryExists(validatedDestination.CanonicalPath))
        {
            throw new WorkspaceBackupException(
                "BACKUP_DESTINATION_EXISTS",
                $"Backup destination '{validatedDestination.CanonicalPath}' already exists; overwriting existing backups is prohibited (DEC-P94-03).");
        }

        if (partPath is not null && _options.PathGuard.SafeExternalEntryExists(partPath))
        {
            throw new WorkspaceBackupException(
                "BACKUP_TEMP_PART_COLLISION",
                $"Temporary cross-volume backup file '{partPath}' already exists; failing closed (DEC-P94-03).");
        }

        string companyDbPath = _options.PathGuard.GetCompanyDatabasePath(validatedCompanyId);
        if (!_options.PathGuard.SafeFileExists(companyDbPath))
        {
            throw new WorkspaceBackupException(
                "COMPANY_DATABASE_NOT_FOUND",
                $"Company database for '{validatedCompanyId}' does not exist.");
        }

        // Ensure destination parent directory exists (and re-validate zero reparse points).
        string? destDir = Path.GetDirectoryName(validatedDestination.CanonicalPath);
        if (string.IsNullOrEmpty(destDir))
        {
            throw new WorkspaceBackupException("BACKUP_INVALID_DESTINATION", "Destination archive path has no valid directory.");
        }

        if (!Directory.Exists(destDir))
        {
            if (validatedDestination.IsSameVolumeAsWorkspace
                && destDir.StartsWith(_options.WorkspaceRootDirectory, StringComparison.OrdinalIgnoreCase))
            {
                _options.PathGuard.EnsureDirectoryWithinWorkspace(destDir);
            }
            else
            {
                Directory.CreateDirectory(destDir);
                _ = _options.PathGuard.ValidateExternalArchivePath(validatedDestination.CanonicalPath);
            }
        }

        // Safeguard B / DEC-P94-07: Per-volume conservative peak disk-space check upfront.
        long liveBundleBytes = BackupArchivePackage.ComputeLiveBundleSizeBytes(companyDbPath);
        long workspacePeakBytes = BackupArchivePackage.ComputeBackupWorkspacePeakBytes(liveBundleBytes, _archiveLimits);
        BackupArchivePackage.EnsureSufficientDiskSpace(
            _options.WorkspaceRootDirectory,
            workspacePeakBytes,
            _diskSpacePolicy,
            _freeSpaceProvider,
            throwBackupException: true);

        if (isCrossVolume)
        {
            long destUpfrontPeakBytes = BackupArchivePackage.ComputeBackupDestinationUpfrontPeakBytes(liveBundleBytes, _archiveLimits);
            BackupArchivePackage.EnsureSufficientDiskSpace(
                validatedDestination.CanonicalPath,
                destUpfrontPeakBytes,
                _diskSpacePolicy,
                _freeSpaceProvider,
                throwBackupException: true);
        }

        string stagingDir = _options.PathGuard.GetStagingOperationDirectory(operationUuid);
        string stagingRelPath = $"{WorkspacePathGuard.StagingFolderName}/{operationUuid}";

        WorkspaceOperationDetails details = new()
        {
            IsSameVolume = !isCrossVolume,
            DestinationTempPartPath = partPath,
            DestinationVolumeGuid = validatedDestination.VolumeIdentity.VolumeGuidPath,
            DestinationVolumeSerial = validatedDestination.VolumeIdentity.VolumeSerialNumber
        };

        await using SqliteConnection registryConn = await _connectionFactory
            .OpenExistingRegistryWriteConnectionAsync(cancellationToken)
            .ConfigureAwait(false);

        RegistryCompanyEntry? companyEntry = await WorkspaceOperationsJournal
            .ReadCompanyAsync(registryConn, validatedCompanyId, cancellationToken)
            .ConfigureAwait(false);

        if (companyEntry is null)
        {
            throw new WorkspaceBackupException(
                "COMPANY_NOT_REGISTERED",
                $"Company '{validatedCompanyId}' is not registered in registry.db.");
        }

        int registrySchemaVersion = await BackupArchivePackage
            .ReadMaxSchemaVersionAsync(_connectionFactory, _options.RegistryDatabasePath, cancellationToken)
            .ConfigureAwait(false);

        // Journal Step 1: INSERT Staged row (enforces single active operation per target_company_id).
        await WorkspaceOperationsJournal.InsertStagedOperationAsync(
                registryConn,
                new WorkspaceOperationRecord
                {
                    OperationUuid = operationUuid,
                    CompanyId = validatedCompanyId,
                    TargetCompanyId = validatedCompanyId,
                    OperationType = WorkspaceOperationType.Backup,
                    State = WorkspaceOperationState.Staged,
                    ArchiveSha256 = null,
                    StagingRelPath = stagingRelPath,
                    PreRestoreRelPath = null,
                    DestinationArchivePath = validatedDestination.CanonicalPath,
                    DetailsJson = WorkspaceOperationsJournal.SerializeDetails(details),
                    StartedAtUtc = startedAtUtc,
                    UpdatedAtUtc = startedAtUtc
                },
                cancellationToken)
            .ConfigureAwait(false);

        bool publishedToFinalDestination = false;
        bool createdOwnedPartFile = false;

        try
        {
            _faultHook?.Invoke(BackupFaultStage.AfterStagedBeforeSnapshot, operationUuid, validatedDestination.CanonicalPath, partPath);

            _options.PathGuard.EnsureDirectoryWithinWorkspace(stagingDir);
            string stagedCompanyDbPath = _options.PathGuard.ValidateCanonicalDatabasePath(
                Path.Combine(stagingDir, BackupArchivePackage.CompanyDbEntryName));
            string stagedArchiveTmpPath = Path.Combine(stagingDir, "backup.abak.tmp");

            // Step 2: Online Backup into standalone verified DELETE-mode snapshot.
            await BackupArchivePackage.CreateVerifiedDeleteModeSnapshotAsync(
                    _connectionFactory,
                    companyDbPath,
                    stagedCompanyDbPath,
                    cancellationToken)
                .ConfigureAwait(false);

            int companySchemaVersion = await BackupArchivePackage
                .ReadMaxSchemaVersionAsync(_connectionFactory, stagedCompanyDbPath, cancellationToken)
                .ConfigureAwait(false);

            // Step 3: Build & flush .staging/<op_uuid>/backup.abak.tmp enforcing shared BackupArchiveLimits.
            BuiltStagedArchive built = await BackupArchivePackage.BuildStagedArchiveAsync(
                    stagedCompanyDbPath,
                    companyEntry,
                    companySchemaVersion,
                    registrySchemaVersion,
                    _appVersion,
                    startedAtUtc,
                    stagedArchiveTmpPath,
                    _archiveLimits,
                    cancellationToken)
                .ConfigureAwait(false);

            _faultHook?.Invoke(BackupFaultStage.BeforeArchiveStagedJournalCommit, operationUuid, validatedDestination.CanonicalPath, partPath);

            // Journal Step 2 (BKP-13): Checkpoint ArchiveStaged + archive_sha256 BEFORE external publication.
            await WorkspaceOperationsJournal.TransitionOperationAsync(
                    registryConn,
                    operationUuid,
                    WorkspaceOperationState.ArchiveStaged,
                    WorkspaceOperationsJournal.SerializeDetails(details),
                    DateTimeOffset.UtcNow,
                    archiveSha256: built.ArchiveSha256,
                    cancellationToken)
                .ConfigureAwait(false);

            _faultHook?.Invoke(BackupFaultStage.AfterArchiveStagedBeforePublish, operationUuid, validatedDestination.CanonicalPath, partPath);

            // Step 4: Publish to destination (same-volume File.Move vs. cross-volume .part copy->flush->verify->rename).
            if (!isCrossVolume)
            {
                if (_options.PathGuard.SafeExternalEntryExists(validatedDestination.CanonicalPath))
                {
                    throw new WorkspaceBackupException(
                        "BACKUP_DESTINATION_EXISTS",
                        $"Backup destination '{validatedDestination.CanonicalPath}' appeared before publication; refusing overwrite (DEC-P94-03).");
                }

                File.Move(built.StagedArchivePath, validatedDestination.CanonicalPath, overwrite: false);
                publishedToFinalDestination = true;
            }
            else
            {
                string requiredPartPath = partPath!;

                // Re-check destination volume free space using exact staged archive byte length (Safeguard B).
                BackupArchivePackage.EnsureSufficientDiskSpace(
                    validatedDestination.CanonicalPath,
                    built.CompressedBytes,
                    _diskSpacePolicy,
                    _freeSpaceProvider,
                    throwBackupException: true);

                if (_options.PathGuard.SafeExternalEntryExists(requiredPartPath))
                {
                    throw new WorkspaceBackupException(
                        "BACKUP_TEMP_PART_COLLISION",
                        $"Cross-volume temporary file '{requiredPartPath}' already exists before copy; failing closed.");
                }

                _faultHook?.Invoke(BackupFaultStage.DuringCrossVolumePartCopy, operationUuid, validatedDestination.CanonicalPath, requiredPartPath);

                string copiedSha256;
                try
                {
                    createdOwnedPartFile = true;
                    copiedSha256 = await BackupArchivePackage.CopyFileFlushedWithSha256Async(
                            built.StagedArchivePath,
                            requiredPartPath,
                            FileMode.CreateNew,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (IOException ioEx) when (ioEx.HResult == unchecked((int)0x80070050) || ioEx.HResult == unchecked((int)0x800700B7))
                {
                    createdOwnedPartFile = false;
                    throw new WorkspaceBackupException(
                        "BACKUP_TEMP_PART_COLLISION",
                        $"Cross-volume temporary file '{requiredPartPath}' already exists; failing closed (DEC-P94-03).",
                        ioEx);
                }

                if (!string.Equals(copiedSha256, built.ArchiveSha256, StringComparison.Ordinal))
                {
                    throw new WorkspaceBackupException(
                        "BACKUP_CROSS_VOLUME_HASH_MISMATCH",
                        "Cross-volume temporary archive copy SHA-256 verification failed before final rename.");
                }

                _faultHook?.Invoke(BackupFaultStage.AfterCrossVolumePartFlushBeforeRename, operationUuid, validatedDestination.CanonicalPath, requiredPartPath);

                if (_options.PathGuard.SafeExternalEntryExists(validatedDestination.CanonicalPath))
                {
                    throw new WorkspaceBackupException(
                        "BACKUP_DESTINATION_EXISTS",
                        $"Backup destination '{validatedDestination.CanonicalPath}' appeared before final rename; refusing overwrite (DEC-P94-03).");
                }

                File.Move(requiredPartPath, validatedDestination.CanonicalPath, overwrite: false);
                publishedToFinalDestination = true;
            }

            // Step 5: Remove staging directory AFTER final publication.
            BackupArchivePackage.TryDeleteDirectoryBestEffort(stagingDir);

            _faultHook?.Invoke(BackupFaultStage.AfterFinalArchivePublishedBeforeCompleted, operationUuid, validatedDestination.CanonicalPath, partPath);

            // Journal Step 3: Finalize ArchiveStaged -> Completed.
            DateTimeOffset completedAtUtc = DateTimeOffset.UtcNow;
            await WorkspaceOperationsJournal.TransitionOperationAsync(
                    registryConn,
                    operationUuid,
                    WorkspaceOperationState.Completed,
                    WorkspaceOperationsJournal.SerializeDetails(details with { DiagnosticCode = "BACKUP_COMPLETED" }),
                    completedAtUtc,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            LogBackupCompleted(_logger, operationUuid, validatedCompanyId);

            return new WorkspaceBackupResult(
                operationUuid,
                validatedCompanyId,
                validatedDestination.CanonicalPath,
                built.ArchiveSha256,
                built.CompressedBytes,
                WorkspaceOperationState.Completed,
                built.Manifest,
                completedAtUtc);
        }
        catch (Exception ex) when (!publishedToFinalDestination && ex is not BackupSimulatedCrashException)
        {
            // Clean ONLY operation-owned staging and operation-owned incomplete .part; never touch pre-existing files.
            if (createdOwnedPartFile && partPath is not null)
            {
                BackupArchivePackage.TryDeleteFileBestEffort(partPath);
            }

            BackupArchivePackage.TryDeleteDirectoryBestEffort(stagingDir);

            string failureCode = BackupArchivePackage.IsDiskFullException(ex)
                ? "BACKUP_DISK_FULL"
                : ex is WorkspaceBackupException bEx
                    ? bEx.FailureCode
                    : "BACKUP_FAILED";

            LogBackupFailed(_logger, operationUuid, validatedCompanyId, failureCode);

            try
            {
                await WorkspaceOperationsJournal.TransitionOperationAsync(
                        registryConn,
                        operationUuid,
                        WorkspaceOperationState.Failed,
                        WorkspaceOperationsJournal.SerializeDetails(details with { DiagnosticCode = failureCode }),
                        DateTimeOffset.UtcNow,
                        cancellationToken: CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch
            {
                // Preserve primary failure if journal failure transition also fails.
            }

            if (BackupArchivePackage.IsDiskFullException(ex))
            {
                throw new WorkspaceBackupException(
                    "BACKUP_DISK_FULL",
                    "Backup failed because the target or workspace volume ran out of free disk space.",
                    ex);
            }

            throw;
        }
    }

    public async Task<BackupArchiveVerificationResult> VerifyBackupArchiveAsync(
        string archivePath,
        string? expectedCompanyId = null,
        CancellationToken cancellationToken = default)
    {
        string tempVerifyOpId = Guid.NewGuid().ToString("D").ToLowerInvariant();
        string tempVerifyDir = _options.PathGuard.GetStagingOperationDirectory(tempVerifyOpId);

        try
        {
            ExtractedVerifiedArchive verified = await BackupArchivePackage.ExtractAndVerifyArchiveAsync(
                    _connectionFactory,
                    archivePath,
                    tempVerifyDir,
                    _archiveLimits,
                    _diskSpacePolicy,
                    _freeSpaceProvider,
                    expectedCompanyId: expectedCompanyId,
                    expectedArchiveSha256: null,
                    liveWalBytesForRestoreEstimate: 0L,
                    includeRestoreMigrationOverhead: false,
                    cancellationToken)
                .ConfigureAwait(false);

            return new BackupArchiveVerificationResult(
                verified.ArchivePath,
                verified.ArchiveSha256,
                verified.CompressedBytes,
                verified.Manifest,
                verified.RegistryEntry.CompanyName,
                verified.RegistryEntry.DatabasePath);
        }
        finally
        {
            BackupArchivePackage.TryDeleteDirectoryBestEffort(tempVerifyDir);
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
                "Run IWorkspaceRecoveryService.RecoverWorkspaceAsync before starting a backup.");
        }
    }

    [LoggerMessage(
        EventId = 9401,
        Level = LogLevel.Information,
        Message = "Workspace backup completed. OperationUuid={OperationUuid} CompanyId={CompanyId}")]
    private static partial void LogBackupCompleted(ILogger logger, string operationUuid, string companyId);

    [LoggerMessage(
        EventId = 9402,
        Level = LogLevel.Warning,
        Message = "Workspace backup failed cleanly. OperationUuid={OperationUuid} CompanyId={CompanyId} Code={FailureCode}")]
    private static partial void LogBackupFailed(ILogger logger, string operationUuid, string companyId, string failureCode);
}

/// <summary>
/// Internal test-only exception thrown by fault-injection hooks to simulate abrupt process termination
/// without running the normal pre-publication catch/cleanup handler.
/// </summary>
internal sealed class BackupSimulatedCrashException : Exception
{
    public BackupSimulatedCrashException(string stageName)
        : base($"Simulated abrupt process crash at stage '{stageName}'.")
    {
    }
}

