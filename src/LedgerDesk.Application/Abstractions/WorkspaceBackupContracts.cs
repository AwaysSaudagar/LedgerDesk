using System.Collections.ObjectModel;
using LedgerDesk.Domain.Common;

namespace LedgerDesk.Application.Abstractions;

/// <summary>
/// Persisted operation type stored in <c>registry.db</c> table <c>workspace_operations_log.operation_type</c>
/// (<c>DB-REG-7.5.3</c>, <c>DEC-P94-01</c>).
/// </summary>
public enum WorkspaceOperationType
{
    Backup = 0,
    Restore = 1
}

/// <summary>
/// Persisted 11-state crash-recovery lifecycle stored in <c>registry.db</c> table
/// <c>workspace_operations_log.state</c> (<c>DB-REG-7.5.3</c>, <c>BKP-13</c>, <c>DEC-P94-01</c>).
/// </summary>
public enum WorkspaceOperationState
{
    Staged = 0,
    ArchiveStaged = 1,
    Quiesced = 2,
    LiveBackedUp = 3,
    TargetReplaced = 4,
    RegistryCommitted = 5,
    Completed = 6,
    RollbackInProgress = 7,
    RolledBack = 8,
    Failed = 9,
    ManualRecoveryRequired = 10
}

/// <summary>
/// Deterministic classification returned for each non-terminal operation processed by
/// <see cref="IWorkspaceRecoveryService"/> (<c>BKP-SPEC-7.5.3</c>, <c>DEC-P94-08</c>).
/// </summary>
public enum WorkspaceRecoveryOutcome
{
    CompletedFromRecoveredArchive = 0,
    CompletedForwardCleanup = 1,
    RolledBack = 2,
    Failed = 3,
    FailedQuarantined = 4,
    DeferredDestinationUnavailable = 5,
    DeferredCleanupRetryRequired = 6,
    ManualRecoveryRequired = 7
}

/// <summary>
/// Immutable, self-validating resource-exhaustion and size-limit contract enforced identically
/// across backup creation, restore extraction, and startup crash recovery
/// (<c>DEC-P94-06</c> Option A, Revision 3 Safeguard C).
/// </summary>
public sealed class BackupArchiveLimits : IEquatable<BackupArchiveLimits>
{
    public const long DefaultMaxMetadataEntryUncompressedBytes = 1L * 1024L * 1024L; // 1 MiB
    public const long DefaultMaxArchiveCompressedBytes = 2L * 1024L * 1024L * 1024L; // 2 GiB
    public const long DefaultMaxDatabaseUncompressedBytes = 4L * 1024L * 1024L * 1024L; // 4 GiB
    public const long DefaultMaxTotalUncompressedBytes =
        DefaultMaxDatabaseUncompressedBytes + (2L * DefaultMaxMetadataEntryUncompressedBytes); // 4 GiB + 2 MiB
    public const int DefaultMaxExpansionRatio = 100;
    public const long DefaultRatioCheckFloorBytes = 16L * 1024L * 1024L; // 16 MiB

    /// <summary>
    /// Authoritative locked default limits (<c>DEC-P94-06</c> Option A).
    /// </summary>
    public static BackupArchiveLimits Default { get; } = new(
        DefaultMaxMetadataEntryUncompressedBytes,
        DefaultMaxArchiveCompressedBytes,
        DefaultMaxDatabaseUncompressedBytes,
        DefaultMaxTotalUncompressedBytes,
        DefaultMaxExpansionRatio,
        DefaultRatioCheckFloorBytes);

    public BackupArchiveLimits(
        long maxMetadataEntryUncompressedBytes,
        long maxArchiveCompressedBytes,
        long maxDatabaseUncompressedBytes,
        long maxTotalUncompressedBytes,
        int maxExpansionRatio,
        long ratioCheckFloorBytes)
    {
        if (maxMetadataEntryUncompressedBytes <= 0L)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxMetadataEntryUncompressedBytes),
                maxMetadataEntryUncompressedBytes,
                "MaxMetadataEntryUncompressedBytes must be positive.");
        }

        if (maxArchiveCompressedBytes <= 0L)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxArchiveCompressedBytes),
                maxArchiveCompressedBytes,
                "MaxArchiveCompressedBytes must be positive.");
        }

        if (maxDatabaseUncompressedBytes <= 0L)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxDatabaseUncompressedBytes),
                maxDatabaseUncompressedBytes,
                "MaxDatabaseUncompressedBytes must be positive.");
        }

        if (maxTotalUncompressedBytes <= 0L)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxTotalUncompressedBytes),
                maxTotalUncompressedBytes,
                "MaxTotalUncompressedBytes must be positive.");
        }

        if (maxExpansionRatio < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxExpansionRatio),
                maxExpansionRatio,
                "MaxExpansionRatio must be at least 1.");
        }

        if (ratioCheckFloorBytes <= 0L)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ratioCheckFloorBytes),
                ratioCheckFloorBytes,
                "RatioCheckFloorBytes must be positive.");
        }

        decimal minimumTotalRequired = (decimal)maxDatabaseUncompressedBytes
            + (2m * (decimal)maxMetadataEntryUncompressedBytes);
        if ((decimal)maxTotalUncompressedBytes < minimumTotalRequired)
        {
            throw new ArgumentException(
                "MaxTotalUncompressedBytes must be at least MaxDatabaseUncompressedBytes + (2 * MaxMetadataEntryUncompressedBytes).",
                nameof(maxTotalUncompressedBytes));
        }

        if (ratioCheckFloorBytes > maxTotalUncompressedBytes)
        {
            throw new ArgumentException(
                "RatioCheckFloorBytes cannot exceed MaxTotalUncompressedBytes.",
                nameof(ratioCheckFloorBytes));
        }

        MaxMetadataEntryUncompressedBytes = maxMetadataEntryUncompressedBytes;
        MaxArchiveCompressedBytes = maxArchiveCompressedBytes;
        MaxDatabaseUncompressedBytes = maxDatabaseUncompressedBytes;
        MaxTotalUncompressedBytes = maxTotalUncompressedBytes;
        MaxExpansionRatio = maxExpansionRatio;
        RatioCheckFloorBytes = ratioCheckFloorBytes;
    }

    public long MaxMetadataEntryUncompressedBytes { get; }

    public long MaxArchiveCompressedBytes { get; }

    public long MaxDatabaseUncompressedBytes { get; }

    public long MaxTotalUncompressedBytes { get; }

    public int MaxExpansionRatio { get; }

    public long RatioCheckFloorBytes { get; }

    public bool Equals(BackupArchiveLimits? other) =>
        other is not null
        && MaxMetadataEntryUncompressedBytes == other.MaxMetadataEntryUncompressedBytes
        && MaxArchiveCompressedBytes == other.MaxArchiveCompressedBytes
        && MaxDatabaseUncompressedBytes == other.MaxDatabaseUncompressedBytes
        && MaxTotalUncompressedBytes == other.MaxTotalUncompressedBytes
        && MaxExpansionRatio == other.MaxExpansionRatio
        && RatioCheckFloorBytes == other.RatioCheckFloorBytes;

    public override bool Equals(object? obj) => obj is BackupArchiveLimits other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(
        MaxMetadataEntryUncompressedBytes,
        MaxArchiveCompressedBytes,
        MaxDatabaseUncompressedBytes,
        MaxTotalUncompressedBytes,
        MaxExpansionRatio,
        RatioCheckFloorBytes);

    public static bool operator ==(BackupArchiveLimits? left, BackupArchiveLimits? right) =>
        Equals(left, right);

    public static bool operator !=(BackupArchiveLimits? left, BackupArchiveLimits? right) =>
        !Equals(left, right);
}

/// <summary>
/// Immutable per-volume free disk-space headroom policy enforced independently across every volume
/// affected by backup, restore, or recovery (<c>DEC-P94-07</c> Option A, Revision 3 Safeguard B).
/// </summary>
public sealed class WorkspaceDiskSpacePolicy : IEquatable<WorkspaceDiskSpacePolicy>
{
    public const long DefaultSafetyHeadroomBytes = 64L * 1024L * 1024L; // 64 MiB

    public static WorkspaceDiskSpacePolicy Default { get; } = new(DefaultSafetyHeadroomBytes);

    public WorkspaceDiskSpacePolicy(long safetyHeadroomBytes)
    {
        if (safetyHeadroomBytes < 0L)
        {
            throw new ArgumentOutOfRangeException(
                nameof(safetyHeadroomBytes),
                safetyHeadroomBytes,
                "SafetyHeadroomBytes cannot be negative.");
        }

        SafetyHeadroomBytes = safetyHeadroomBytes;
    }

    public long SafetyHeadroomBytes { get; }

    public bool Equals(WorkspaceDiskSpacePolicy? other) =>
        other is not null && SafetyHeadroomBytes == other.SafetyHeadroomBytes;

    public override bool Equals(object? obj) => obj is WorkspaceDiskSpacePolicy other && Equals(other);

    public override int GetHashCode() => SafetyHeadroomBytes.GetHashCode();

    public static bool operator ==(WorkspaceDiskSpacePolicy? left, WorkspaceDiskSpacePolicy? right) =>
        Equals(left, right);

    public static bool operator !=(WorkspaceDiskSpacePolicy? left, WorkspaceDiskSpacePolicy? right) =>
        !Equals(left, right);
}

/// <summary>
/// Immutable manifest metadata persisted inside <c>.abak</c> as <c>manifest.json</c>
/// (<c>BKP-SPEC-7.5.3 §3.1 #4</c>).
/// </summary>
public sealed record BackupArchiveManifest(
    int FormatVersion,
    string AppVersion,
    int CompanySchemaVersion,
    int RegistrySchemaVersion,
    string CompanyId,
    DateTimeOffset CreatedAtUtc,
    string CompanyDbSha256,
    string RegistryEntrySha256);

/// <summary>
/// Read-only verification summary returned by <see cref="IWorkspaceBackupService.VerifyBackupArchiveAsync"/>.
/// </summary>
public sealed record BackupArchiveVerificationResult(
    string ArchivePath,
    string ArchiveSha256,
    long CompressedBytes,
    BackupArchiveManifest Manifest,
    string CompanyName,
    string DatabasePath);

/// <summary>
/// Structured outcome returned after completing a crash-recoverable <c>.abak</c> workspace backup.
/// </summary>
public sealed record WorkspaceBackupResult(
    string OperationUuid,
    string CompanyId,
    string DestinationArchivePath,
    string ArchiveSha256,
    long CompressedBytes,
    WorkspaceOperationState FinalState,
    BackupArchiveManifest Manifest,
    DateTimeOffset CompletedAtUtc);

/// <summary>
/// Structured outcome returned after completing a crash-recoverable <c>.abak</c> workspace restore.
/// </summary>
public sealed record WorkspaceRestoreResult(
    string OperationUuid,
    string TargetCompanyId,
    string ArchivePath,
    string ArchiveSha256,
    bool HadLiveDatabase,
    int RestoredCompanySchemaVersion,
    int FinalCompanySchemaVersion,
    WorkspaceOperationState FinalState,
    DateTimeOffset CompletedAtUtc);

/// <summary>
/// Immutable 13-column snapshot of a row in <c>registry.db</c> table <c>workspace_operations_log</c>.
/// </summary>
public sealed record WorkspaceOperationRecord
{
    public long OperationId { get; init; }

    public required string OperationUuid { get; init; }

    public string? CompanyId { get; init; }

    public required string TargetCompanyId { get; init; }

    public required WorkspaceOperationType OperationType { get; init; }

    public required WorkspaceOperationState State { get; init; }

    public string? ArchiveSha256 { get; init; }

    public required string StagingRelPath { get; init; }

    public string? PreRestoreRelPath { get; init; }

    public string? DestinationArchivePath { get; init; }

    public string DetailsJson { get; init; } = "{}";

    public required DateTimeOffset StartedAtUtc { get; init; }

    public required DateTimeOffset UpdatedAtUtc { get; init; }
}

/// <summary>
/// Per-operation recovery outcome recorded by <see cref="IWorkspaceRecoveryService"/>.
/// </summary>
public sealed record WorkspaceRecoveryItemResult(
    string OperationUuid,
    string TargetCompanyId,
    WorkspaceOperationType OperationType,
    WorkspaceOperationState InitialState,
    WorkspaceOperationState FinalState,
    WorkspaceRecoveryOutcome Outcome,
    string DiagnosticCode,
    string? QuarantinePath = null);

/// <summary>
/// Aggregate startup crash-recovery report returned by <see cref="IWorkspaceRecoveryService"/>.
/// </summary>
public sealed record WorkspaceRecoverySummary
{
    public WorkspaceRecoverySummary(
        bool registryWasInitialized,
        bool abandonedLockRecovered,
        IReadOnlyList<WorkspaceRecoveryItemResult> items,
        IReadOnlyList<string> manualRecoveryRequiredCompanyIds,
        IReadOnlyList<string> deferredOperationUuids)
    {
        Guard.NotNull(items);
        Guard.NotNull(manualRecoveryRequiredCompanyIds);
        Guard.NotNull(deferredOperationUuids);

        RegistryWasInitialized = registryWasInitialized;
        AbandonedLockRecovered = abandonedLockRecovered;
        Items = new ReadOnlyCollection<WorkspaceRecoveryItemResult>([.. items]);
        ManualRecoveryRequiredCompanyIds = new ReadOnlyCollection<string>([.. manualRecoveryRequiredCompanyIds]);
        DeferredOperationUuids = new ReadOnlyCollection<string>([.. deferredOperationUuids]);
    }

    public bool RegistryWasInitialized { get; }

    public bool AbandonedLockRecovered { get; }

    public IReadOnlyList<WorkspaceRecoveryItemResult> Items { get; }

    public IReadOnlyList<string> ManualRecoveryRequiredCompanyIds { get; }

    public IReadOnlyList<string> DeferredOperationUuids { get; }

    public bool HasManualRecoveryRequired => ManualRecoveryRequiredCompanyIds.Count > 0;

    public bool HasDeferredOperations => DeferredOperationUuids.Count > 0;
}

/// <summary>
/// Raised when a workspace backup operation fails closed (e.g., collision, disk space, verification,
/// or limit violation).
/// </summary>
public sealed class WorkspaceBackupException : PersistenceException
{
    public WorkspaceBackupException(
        string failureCode,
        string message,
        Exception? innerException = null)
        : base(
            message,
            Abstractions.DatabaseKind.Registry,
            "WorkspaceBackup",
            sqliteErrorCode: null,
            sqliteExtendedErrorCode: null,
            isTransient: false,
            innerException)
    {
        FailureCode = string.IsNullOrWhiteSpace(failureCode) ? "BACKUP_FAILED" : failureCode.Trim();
    }

    public string FailureCode { get; }
}

/// <summary>
/// Raised when a workspace restore operation fails closed (e.g., invalid archive, Zip-Slip,
/// size/ratio limit exceeded, external handle lock, schema incompatibility, or disk space).
/// </summary>
public sealed class WorkspaceRestoreException : PersistenceException
{
    public WorkspaceRestoreException(
        string failureCode,
        string message,
        Exception? innerException = null)
        : base(
            message,
            Abstractions.DatabaseKind.Registry,
            "WorkspaceRestore",
            sqliteErrorCode: null,
            sqliteExtendedErrorCode: null,
            isTransient: false,
            innerException)
    {
        FailureCode = string.IsNullOrWhiteSpace(failureCode) ? "RESTORE_FAILED" : failureCode.Trim();
    }

    public string FailureCode { get; }
}

/// <summary>
/// Raised when startup crash recovery encounters an unrecoverable registry-level failure
/// (such as a corrupt <c>registry.db</c>) and must fail closed without acknowledging abandoned recovery.
/// </summary>
public sealed class WorkspaceRecoveryException : PersistenceException
{
    public WorkspaceRecoveryException(
        string failureCode,
        string message,
        Exception? innerException = null)
        : base(
            message,
            Abstractions.DatabaseKind.Registry,
            "WorkspaceRecovery",
            sqliteErrorCode: null,
            sqliteExtendedErrorCode: null,
            isTransient: false,
            innerException)
    {
        FailureCode = string.IsNullOrWhiteSpace(failureCode) ? "RECOVERY_FAILED" : failureCode.Trim();
    }

    public string FailureCode { get; }
}

/// <summary>
/// Raised when a specific company operation escalates to <see cref="WorkspaceOperationState.ManualRecoveryRequired"/>
/// because live and registry state disagree or <c>.pre-restore</c> is damaged.
/// </summary>
public sealed class WorkspaceManualRecoveryRequiredException : PersistenceException
{
    public WorkspaceManualRecoveryRequiredException(
        string companyId,
        string operationUuid,
        string failureCode,
        string message,
        string? preRestoreDirectory = null,
        Exception? innerException = null)
        : base(
            message,
            Abstractions.DatabaseKind.Company,
            "WorkspaceManualRecovery",
            sqliteErrorCode: null,
            sqliteExtendedErrorCode: null,
            isTransient: false,
            innerException)
    {
        CompanyId = Guard.NotNullOrWhiteSpace(companyId);
        OperationUuid = Guard.NotNullOrWhiteSpace(operationUuid);
        FailureCode = string.IsNullOrWhiteSpace(failureCode) ? "MANUAL_RECOVERY_REQUIRED" : failureCode.Trim();
        PreRestoreDirectory = preRestoreDirectory;
    }

    public string CompanyId { get; }

    public string OperationUuid { get; }

    public string FailureCode { get; }

    public string? PreRestoreDirectory { get; }
}

