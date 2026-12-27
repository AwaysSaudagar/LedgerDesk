using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace LedgerDesk.Persistence.Security;

/// <summary>
/// Immutable Windows volume identity derived from a directory handle opened with
/// <c>FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT</c>.
/// </summary>
public readonly record struct WorkspaceVolumeIdentity(uint VolumeSerialNumber, string VolumeGuidPath);

/// <summary>
/// Validated local external archive destination or source path paired with its resolved volume identity.
/// </summary>
public readonly record struct ValidatedExternalArchivePath(
    string CanonicalPath,
    WorkspaceVolumeIdentity VolumeIdentity,
    bool IsSameVolumeAsWorkspace);

/// <summary>
/// Availability classification returned by <see cref="WorkspacePathGuard.ProbeExternalArchiveAvailability"/>
/// to distinguish offline/different external volumes from confirmed missing archives
/// (<c>DEC-P9-06</c>, <c>DEC-P94-08</c>, Revision 3 Safeguard A).
/// </summary>
public enum ExternalArchiveAvailabilityStatus
{
    AvailableFileExists = 0,
    AvailableFileMissing = 1,
    VolumeUnavailable = 2,
    TemporarilyInaccessible = 3,
    UnsafePath = 4
}

/// <summary>
/// Result of probing an external backup archive path and verifying optional volume identity.
/// </summary>
public readonly record struct ExternalArchiveAvailabilityProbeResult(
    ExternalArchiveAvailabilityStatus Status,
    string? CanonicalPath,
    WorkspaceVolumeIdentity? ObservedVolume,
    string? DiagnosticCode);

/// <summary>
/// Mandatory filesystem validation boundary for every LedgerDesk workspace path, database path,
/// archive path, and filesystem probe (<c>DB-01</c>, <c>BKP-SPEC-7.5.3</c>).
/// </summary>
/// <remarks>
/// Security boundary note (Tier 4): Handle-based <c>FILE_FLAG_OPEN_REPARSE_POINT</c> checks prevent
/// pre-staged junctions, symlinks, and NTFS volume mount points, but <c>Microsoft.Data.Sqlite</c>
/// opens databases by path string rather than an inherited Win32 handle. Concurrent same-user or
/// elevated/SYSTEM TOCTOU filesystem tampering remains outside the user-mode security boundary.
/// </remarks>
public sealed partial class WorkspacePathGuard
{
    public const string RegistryFileName = "registry.db";
    public const string CompanyDatabaseFileName = "company.db";
    public const string CompaniesFolderName = "Companies";
    public const string BackupsFolderName = "Backups";
    public const string StagingFolderName = ".staging";
    public const string PreRestoreFolderName = ".pre-restore";
    public const string QuarantineFolderName = ".quarantine";

    private static readonly HashSet<string> AllowedBackupArchiveEntries = new(StringComparer.Ordinal)
    {
        "manifest.json",
        "company.db",
        "registry_entry.json"
    };

    private static readonly HashSet<string> ReservedWindowsDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private readonly string _rootPrefixWithSeparator;

    public WorkspacePathGuard(string workspaceRootDirectory)
    {
        string canonicalRoot = ValidateLocalRootedPathSyntax(workspaceRootDirectory, "PATH_INVALID_ROOT");
        EnsureNoReparsePointsOnExistingAncestors(canonicalRoot);

        WorkspaceVolumeIdentity rootVolume = ResolveVolumeIdentityFromDeepestExistingAncestor(canonicalRoot);

        WorkspaceRootDirectory = canonicalRoot;
        WorkspaceVolume = rootVolume;
        _rootPrefixWithSeparator = canonicalRoot.EndsWith(Path.DirectorySeparatorChar)
            ? canonicalRoot
            : canonicalRoot + Path.DirectorySeparatorChar;
    }

    public string WorkspaceRootDirectory { get; }

    public WorkspaceVolumeIdentity WorkspaceVolume { get; }

    /// <summary>
    /// Validates a 36-character lowercase RFC 4122 UUID v4 company identifier (<c>DB-01</c>).
    /// </summary>
    public static string ValidateCompanyId(string companyId) =>
        ValidateUuidV4(companyId, "company_id");

    /// <summary>
    /// Validates a 36-character lowercase RFC 4122 UUID v4 workspace operation identifier (<c>DB-01</c>).
    /// </summary>
    public static string ValidateOperationId(string operationId) =>
        ValidateUuidV4(operationId, "operation_uuid");

    /// <summary>
    /// Validates a <c>.abak</c> archive entry name against the strict three-file allowlist
    /// (<c>manifest.json</c>, <c>company.db</c>, <c>registry_entry.json</c>) to prevent Zip-Slip.
    /// </summary>
    public static string ValidateBackupArchiveEntryName(string entryName)
    {
        if (string.IsNullOrEmpty(entryName))
        {
            throw new UnsafeWorkspacePathException(
                "PATH_INVALID_ARCHIVE_ENTRY",
                "Backup archive entry name cannot be empty.",
                entryName);
        }

        if (entryName.Contains("..", StringComparison.Ordinal)
            || entryName.IndexOfAny(['/', '\\', ':', '\0']) >= 0
            || !AllowedBackupArchiveEntries.Contains(entryName))
        {
            throw new UnsafeWorkspacePathException(
                "PATH_INVALID_ARCHIVE_ENTRY",
                $"Backup archive entry '{entryName}' is not in the permitted .abak allowlist (manifest.json, company.db, registry_entry.json).",
                entryName);
        }

        return entryName;
    }

    /// <summary>
    /// Validates a log directory path. Explicit log directory overrides may reside outside the
    /// workspace root, but must still be local rooted paths free of traversal, reserved names,
    /// and reparse points on existing ancestors.
    /// </summary>
    public static string ValidateLocalDirectoryPath(string directoryPath)
    {
        string canonical = ValidateLocalRootedPathSyntax(directoryPath, "PATH_INVALID_DIRECTORY");
        EnsureNoReparsePointsOnExistingAncestors(canonical);
        _ = ResolveVolumeIdentityFromDeepestExistingAncestor(canonical);
        return canonical;
    }

    /// <summary>
    /// Returns the validated canonical path to <c>&lt;root&gt;\registry.db</c>.
    /// </summary>
    public string GetRegistryDatabasePath()
    {
        string path = Path.Combine(WorkspaceRootDirectory, RegistryFileName);
        return ValidateWorkspaceFilePath(path);
    }

    /// <summary>
    /// Returns the validated canonical path to <c>&lt;root&gt;\Companies\&lt;companyId&gt;</c>.
    /// </summary>
    public string GetCompanyDirectoryPath(string companyId)
    {
        string validatedId = ValidateCompanyId(companyId);
        string path = Path.Combine(WorkspaceRootDirectory, CompaniesFolderName, validatedId);
        return ValidateWorkspaceDirectoryPath(path);
    }

    /// <summary>
    /// Returns the validated canonical path to <c>&lt;root&gt;\Companies\&lt;companyId&gt;\company.db</c>.
    /// </summary>
    public string GetCompanyDatabasePath(string companyId)
    {
        string companyDir = GetCompanyDirectoryPath(companyId);
        string dbPath = Path.Combine(companyDir, CompanyDatabaseFileName);
        return ValidateWorkspaceFilePath(dbPath);
    }

    /// <summary>
    /// Returns the validated canonical path to <c>&lt;root&gt;\.staging\&lt;operationId&gt;</c>.
    /// </summary>
    public string GetStagingOperationDirectory(string operationId)
    {
        string validatedOp = ValidateOperationId(operationId);
        string path = Path.Combine(WorkspaceRootDirectory, StagingFolderName, validatedOp);
        return ValidateWorkspaceDirectoryPath(path);
    }

    /// <summary>
    /// Returns the validated canonical path to <c>&lt;root&gt;\.pre-restore\&lt;operationId&gt;</c>.
    /// </summary>
    public string GetPreRestoreOperationDirectory(string operationId)
    {
        string validatedOp = ValidateOperationId(operationId);
        string path = Path.Combine(WorkspaceRootDirectory, PreRestoreFolderName, validatedOp);
        return ValidateWorkspaceDirectoryPath(path);
    }

    /// <summary>
    /// Returns the validated canonical path to <c>&lt;root&gt;\Backups</c>.
    /// </summary>
    public string GetBackupsDirectoryPath()
    {
        string path = Path.Combine(WorkspaceRootDirectory, BackupsFolderName);
        return ValidateWorkspaceDirectoryPath(path);
    }

    /// <summary>
    /// Returns the validated canonical default backup archive path
    /// <c>&lt;root&gt;\Backups\&lt;companyId&gt;_&lt;yyyyMMddTHHmmssZ&gt;.abak</c> (<c>BKP-SPEC-7.5.3 §2.2</c>).
    /// </summary>
    public string GetDefaultBackupArchivePath(string companyId, DateTimeOffset createdAtUtc)
    {
        string validatedId = ValidateCompanyId(companyId);
        string stamp = createdAtUtc.ToUniversalTime().ToString("yyyyMMddTHHmmssZ", System.Globalization.CultureInfo.InvariantCulture);
        string fileName = $"{validatedId}_{stamp}.abak";
        string path = Path.Combine(GetBackupsDirectoryPath(), fileName);
        return ValidateWorkspaceFilePath(path);
    }

    /// <summary>
    /// Returns the validated canonical path to <c>&lt;root&gt;\.quarantine\&lt;operationId&gt;</c>.
    /// </summary>
    public string GetQuarantineOperationDirectory(string operationId)
    {
        string validatedOp = ValidateOperationId(operationId);
        string path = Path.Combine(WorkspaceRootDirectory, QuarantineFolderName, validatedOp);
        return ValidateWorkspaceDirectoryPath(path);
    }

    /// <summary>
    /// Returns the validated canonical quarantine file path
    /// <c>&lt;root&gt;\.quarantine\&lt;operationId&gt;.corrupt.abak</c> (<c>BKP-SPEC-7.5.3 §3.2 Case A.4</c>).
    /// </summary>
    public string GetQuarantineCorruptArchivePath(string operationId)
    {
        string validatedOp = ValidateOperationId(operationId);
        string path = Path.Combine(WorkspaceRootDirectory, QuarantineFolderName, $"{validatedOp}.corrupt.abak");
        return ValidateWorkspaceFilePath(path);
    }

    /// <summary>
    /// Returns the validated canonical quarantine file path
    /// <c>&lt;root&gt;\.quarantine\&lt;operationId&gt;.part.abak</c> used when an operation-owned
    /// <c>.part</c> file must be preserved safely during a collision (Revision 3 Scenario 6b).
    /// </summary>
    public string GetQuarantinePartArchivePath(string operationId)
    {
        string validatedOp = ValidateOperationId(operationId);
        string path = Path.Combine(WorkspaceRootDirectory, QuarantineFolderName, $"{validatedOp}.part.abak");
        return ValidateWorkspaceFilePath(path);
    }

    /// <summary>
    /// Derives and validates the deterministic operation-owned cross-volume temporary archive path
    /// <c>&lt;destDir&gt;\&lt;destFileName&gt;.&lt;operationId&gt;.part</c> (Revision 3 Correction B).
    /// </summary>
    public ValidatedExternalArchivePath GetCrossVolumePartFilePath(string destinationArchivePath, string operationId)
    {
        string validatedOp = ValidateOperationId(operationId);
        ValidatedExternalArchivePath validatedDest = ValidateExternalArchivePath(destinationArchivePath);
        string partPath = $"{validatedDest.CanonicalPath}.{validatedOp}.part";
        return ValidateExternalArchivePath(partPath);
    }

    /// <summary>
    /// Validates that <paramref name="databasePath"/> is one of LedgerDesk's strictly permitted
    /// canonical workspace database paths:
    /// <list type="bullet">
    /// <item><c>&lt;root&gt;\registry.db</c></item>
    /// <item><c>&lt;root&gt;\Companies\&lt;uuid-v4&gt;\company.db</c></item>
    /// <item><c>&lt;root&gt;\.staging\&lt;uuid-v4&gt;\&lt;safe-name&gt;.db</c></item>
    /// <item><c>&lt;root&gt;\.pre-restore\&lt;uuid-v4&gt;\company.db</c></item>
    /// </list>
    /// Rejects traversal, UNC/device paths, reparse points, outside-workspace paths, non-UUID folders,
    /// and arbitrary filenames.
    /// </summary>
    public string ValidateCanonicalDatabasePath(string databasePath)
    {
        string canonical = ValidateWorkspaceFilePath(databasePath);
        string relative = Path.GetRelativePath(WorkspaceRootDirectory, canonical);
        string[] segments = relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);

        if (segments.Length == 1
            && string.Equals(segments[0], RegistryFileName, StringComparison.OrdinalIgnoreCase))
        {
            return Path.Combine(WorkspaceRootDirectory, RegistryFileName);
        }

        if (segments.Length == 3
            && string.Equals(segments[0], CompaniesFolderName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[2], CompanyDatabaseFileName, StringComparison.OrdinalIgnoreCase))
        {
            string validatedId = ValidateCompanyId(segments[1]);
            return Path.Combine(WorkspaceRootDirectory, CompaniesFolderName, validatedId, CompanyDatabaseFileName);
        }

        if (segments.Length == 3
            && string.Equals(segments[0], StagingFolderName, StringComparison.OrdinalIgnoreCase)
            && IsSafeStagedDatabaseFileName(segments[2]))
        {
            string validatedOp = ValidateOperationId(segments[1]);
            return Path.Combine(WorkspaceRootDirectory, StagingFolderName, validatedOp, segments[2]);
        }

        if (segments.Length == 3
            && string.Equals(segments[0], PreRestoreFolderName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[2], CompanyDatabaseFileName, StringComparison.OrdinalIgnoreCase))
        {
            string validatedOp = ValidateOperationId(segments[1]);
            return Path.Combine(WorkspaceRootDirectory, PreRestoreFolderName, validatedOp, CompanyDatabaseFileName);
        }

        throw new UnsafeWorkspacePathException(
            "PATH_NON_CANONICAL_DB",
            $"Database path '{databasePath}' is not a permitted canonical workspace database location.",
            databasePath);
    }

    /// <summary>
    /// Validates containment, reparse points, and same-volume identity before checking whether
    /// a canonical workspace file exists. Rejects live and dangling reparse points without
    /// following link targets.
    /// </summary>
    public bool SafeFileExists(string canonicalWorkspaceFilePath)
    {
        string validated = ValidateWorkspaceFilePath(canonicalWorkspaceFilePath);
        if (!TryProbeEntryAttributes(validated, out FileAttributes attributes))
        {
            return false;
        }

        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new UnsafeWorkspacePathException(
                "PATH_REPARSE_POINT",
                $"Reparse point (NTFS junction, symlink, or volume mount point) detected at '{validated}'.",
                validated);
        }

        return (attributes & FileAttributes.Directory) == 0;
    }

    /// <summary>
    /// Validates existing ancestors under the workspace root, creates <paramref name="directoryPath"/>
    /// if missing, and immediately re-validates the resulting directory handle for zero reparse points
    /// and same-volume identity.
    /// </summary>
    public string EnsureDirectoryWithinWorkspace(string directoryPath)
    {
        string validated = ValidateWorkspaceDirectoryPath(directoryPath);

        if (!TryProbeEntryAttributes(validated, out FileAttributes existingAttributes))
        {
            Directory.CreateDirectory(validated);
        }
        else if ((existingAttributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new UnsafeWorkspacePathException(
                "PATH_REPARSE_POINT",
                $"Reparse point (NTFS junction, symlink, or volume mount point) detected at '{validated}'.",
                validated);
        }
        else if ((existingAttributes & FileAttributes.Directory) == 0)
        {
            throw new UnsafeWorkspacePathException(
                "PATH_NOT_DIRECTORY",
                $"Expected directory path '{validated}' already exists as a non-directory entry.",
                validated);
        }

        // Re-validate the actual materialized directory handle immediately after creation.
        EnsureNoReparsePointsOnExistingAncestors(validated);
        WorkspaceVolumeIdentity dirVolume = ResolveVolumeIdentityFromDeepestExistingAncestor(validated);
        EnsureSameVolumeAsWorkspace(dirVolume, validated);
        return validated;
    }

    /// <summary>
    /// Resolves the Windows volume identity for <paramref name="path"/> (walking upward to the
    /// deepest existing ancestor directory when the path does not yet exist).
    /// </summary>
    public static WorkspaceVolumeIdentity GetVolumeIdentity(string path)
    {
        string canonical = ValidateLocalRootedPathSyntax(path, "PATH_INVALID_VOLUME_TARGET");
        EnsureNoReparsePointsOnExistingAncestors(canonical);
        return ResolveVolumeIdentityFromDeepestExistingAncestor(canonical);
    }

    /// <summary>
    /// Returns <c>true</c> only when both paths resolve to the exact same Windows volume GUID and
    /// volume serial number after validating existing ancestors for reparse points.
    /// </summary>
    public static bool IsSameVolume(string pathA, string pathB)
    {
        WorkspaceVolumeIdentity volumeA = GetVolumeIdentity(pathA);
        WorkspaceVolumeIdentity volumeB = GetVolumeIdentity(pathB);
        return AreSameVolume(volumeA, volumeB);
    }

    /// <summary>
    /// Validates a user-selected external backup <c>.abak</c> path (which may not exist yet for
    /// export or may reside on a different local drive), rejecting UNC/device paths, traversal,
    /// reserved names, and reparse points on any existing ancestor or target file.
    /// </summary>
    public ValidatedExternalArchivePath ValidateExternalArchivePath(string archivePath)
    {
        string canonical = ValidateLocalRootedPathSyntax(archivePath, "PATH_INVALID_ARCHIVE");

        string fileName = Path.GetFileName(canonical);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            throw new UnsafeWorkspacePathException(
                "PATH_INVALID_ARCHIVE",
                "External archive path must specify a file name.",
                archivePath);
        }

        EnsureNoReparsePointsOnExistingAncestors(canonical);
        WorkspaceVolumeIdentity volume = ResolveVolumeIdentityFromDeepestExistingAncestor(canonical);
        bool sameVolume = AreSameVolume(WorkspaceVolume, volume);

        return new ValidatedExternalArchivePath(canonical, volume, sameVolume);
    }

    /// <summary>
    /// Checks whether a validated external archive path already exists as any filesystem entry
    /// (file or directory) without following reparse points (<c>DEC-P94-03</c>).
    /// </summary>
    public bool SafeExternalEntryExists(string archivePath)
    {
        ValidatedExternalArchivePath validated = ValidateExternalArchivePath(archivePath);
        if (!TryProbeEntryAttributes(validated.CanonicalPath, out FileAttributes attributes))
        {
            return false;
        }

        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new UnsafeWorkspacePathException(
                "PATH_REPARSE_POINT",
                $"Reparse point (NTFS junction, symlink, or volume mount point) detected at '{validated.CanonicalPath}'.",
                validated.CanonicalPath);
        }

        return true;
    }

    /// <summary>
    /// Probes an external archive path during startup crash recovery, explicitly distinguishing:
    /// (1) offline / missing drive root or wrong removable volume mounted on the same drive letter
    /// (<see cref="ExternalArchiveAvailabilityStatus.VolumeUnavailable"/>),
    /// (2) transient access/I/O error (<see cref="ExternalArchiveAvailabilityStatus.TemporarilyInaccessible"/>),
    /// (3) confirmed missing on the verified volume (<see cref="ExternalArchiveAvailabilityStatus.AvailableFileMissing"/>),
    /// (4) confirmed normal file present (<see cref="ExternalArchiveAvailabilityStatus.AvailableFileExists"/>), and
    /// (5) unsafe path / reparse point (<see cref="ExternalArchiveAvailabilityStatus.UnsafePath"/>).
    /// </summary>
    public static ExternalArchiveAvailabilityProbeResult ProbeExternalArchiveAvailability(
        string archivePath,
        WorkspaceVolumeIdentity? expectedVolume = null)
    {
        string canonical;
        try
        {
            canonical = ValidateLocalRootedPathSyntax(archivePath, "PATH_INVALID_ARCHIVE");
            if (string.IsNullOrWhiteSpace(Path.GetFileName(canonical)))
            {
                return new ExternalArchiveAvailabilityProbeResult(
                    ExternalArchiveAvailabilityStatus.UnsafePath,
                    canonical,
                    ObservedVolume: null,
                    DiagnosticCode: "PATH_INVALID_ARCHIVE");
            }
        }
        catch (UnsafeWorkspacePathException ex)
        {
            return new ExternalArchiveAvailabilityProbeResult(
                ExternalArchiveAvailabilityStatus.UnsafePath,
                CanonicalPath: null,
                ObservedVolume: null,
                DiagnosticCode: ex.FailureCode);
        }

        string? root = Path.GetPathRoot(canonical);
        if (string.IsNullOrEmpty(root))
        {
            return new ExternalArchiveAvailabilityProbeResult(
                ExternalArchiveAvailabilityStatus.UnsafePath,
                canonical,
                ObservedVolume: null,
                DiagnosticCode: "PATH_INVALID_ROOT");
        }

        // 1. Check drive root readiness before walking ancestors so disconnected drives are never
        //    misclassified as confirmed missing files (Correction A / DEC-P94-08).
        try
        {
            DriveInfo drive = new(root);
            if (!drive.IsReady)
            {
                return new ExternalArchiveAvailabilityProbeResult(
                    ExternalArchiveAvailabilityStatus.VolumeUnavailable,
                    canonical,
                    ObservedVolume: null,
                    DiagnosticCode: "DESTINATION_VOLUME_NOT_READY");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DriveNotFoundException or ArgumentException)
        {
            return new ExternalArchiveAvailabilityProbeResult(
                ExternalArchiveAvailabilityStatus.VolumeUnavailable,
                canonical,
                ObservedVolume: null,
                DiagnosticCode: "DESTINATION_VOLUME_UNAVAILABLE");
        }

        // 2. Verify zero reparse points on existing ancestors and resolve exact volume identity.
        WorkspaceVolumeIdentity observedVolume;
        try
        {
            EnsureNoReparsePointsOnExistingAncestors(canonical);
            observedVolume = ResolveVolumeIdentityFromDeepestExistingAncestor(canonical);
        }
        catch (UnsafeWorkspacePathException ex) when (ex.FailureCode is "PATH_REPARSE_POINT" or "PATH_ANCESTOR_NOT_DIRECTORY")
        {
            return new ExternalArchiveAvailabilityProbeResult(
                ExternalArchiveAvailabilityStatus.UnsafePath,
                canonical,
                ObservedVolume: null,
                DiagnosticCode: ex.FailureCode);
        }
        catch (UnsafeWorkspacePathException ex) when (ex.FailureCode is "PATH_MISSING_ANCESTOR" or "PATH_VOLUME_PROBE_FAILED")
        {
            return new ExternalArchiveAvailabilityProbeResult(
                ExternalArchiveAvailabilityStatus.VolumeUnavailable,
                canonical,
                ObservedVolume: null,
                DiagnosticCode: ex.FailureCode);
        }
        catch (UnsafeWorkspacePathException ex) when (ex.FailureCode == "PATH_ATTRIBUTE_PROBE_FAILED")
        {
            return new ExternalArchiveAvailabilityProbeResult(
                ExternalArchiveAvailabilityStatus.TemporarilyInaccessible,
                canonical,
                ObservedVolume: null,
                DiagnosticCode: ex.FailureCode);
        }

        // 3. If the operation recorded its original volume identity, require exact GUID + serial match
        //    so a different removable drive mounted on the same drive letter is never misclassified.
        if (expectedVolume.HasValue && !AreSameVolume(expectedVolume.Value, observedVolume))
        {
            return new ExternalArchiveAvailabilityProbeResult(
                ExternalArchiveAvailabilityStatus.VolumeUnavailable,
                canonical,
                observedVolume,
                DiagnosticCode: "DESTINATION_VOLUME_IDENTITY_MISMATCH");
        }

        // 4. Probe the target entry on the verified available volume without following links.
        try
        {
            if (!TryProbeEntryAttributes(canonical, out FileAttributes attributes))
            {
                return new ExternalArchiveAvailabilityProbeResult(
                    ExternalArchiveAvailabilityStatus.AvailableFileMissing,
                    canonical,
                    observedVolume,
                    DiagnosticCode: "DESTINATION_FILE_MISSING");
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                return new ExternalArchiveAvailabilityProbeResult(
                    ExternalArchiveAvailabilityStatus.UnsafePath,
                    canonical,
                    observedVolume,
                    DiagnosticCode: "PATH_REPARSE_POINT");
            }

            if ((attributes & FileAttributes.Directory) != 0)
            {
                return new ExternalArchiveAvailabilityProbeResult(
                    ExternalArchiveAvailabilityStatus.UnsafePath,
                    canonical,
                    observedVolume,
                    DiagnosticCode: "PATH_IS_DIRECTORY");
            }

            return new ExternalArchiveAvailabilityProbeResult(
                ExternalArchiveAvailabilityStatus.AvailableFileExists,
                canonical,
                observedVolume,
                DiagnosticCode: "DESTINATION_FILE_EXISTS");
        }
        catch (UnsafeWorkspacePathException ex) when (ex.FailureCode == "PATH_ATTRIBUTE_PROBE_FAILED")
        {
            return new ExternalArchiveAvailabilityProbeResult(
                ExternalArchiveAvailabilityStatus.TemporarilyInaccessible,
                canonical,
                observedVolume,
                DiagnosticCode: ex.FailureCode);
        }
    }

    private string ValidateWorkspaceDirectoryPath(string directoryPath)
    {
        string canonical = ValidateLocalRootedPathSyntax(directoryPath, "PATH_INVALID_DIRECTORY");
        EnsureContainedWithinWorkspace(canonical, directoryPath);
        EnsureNoReparsePointsOnExistingAncestors(canonical);
        WorkspaceVolumeIdentity targetVolume = ResolveVolumeIdentityFromDeepestExistingAncestor(canonical);
        EnsureSameVolumeAsWorkspace(targetVolume, canonical);
        return canonical;
    }

    private string ValidateWorkspaceFilePath(string filePath)
    {
        string canonical = ValidateLocalRootedPathSyntax(filePath, "PATH_INVALID_FILE");
        EnsureContainedWithinWorkspace(canonical, filePath);
        EnsureNoReparsePointsOnExistingAncestors(canonical);

        string? parentDirectory = Path.GetDirectoryName(canonical);
        if (string.IsNullOrEmpty(parentDirectory))
        {
            throw new UnsafeWorkspacePathException(
                "PATH_OUTSIDE_WORKSPACE",
                $"File path '{filePath}' has no valid parent directory inside workspace root.",
                filePath);
        }

        WorkspaceVolumeIdentity parentVolume = ResolveVolumeIdentityFromDeepestExistingAncestor(parentDirectory);
        EnsureSameVolumeAsWorkspace(parentVolume, canonical);
        return canonical;
    }

    private void EnsureContainedWithinWorkspace(string canonicalPath, string originalCandidate)
    {
        bool isExactRoot = string.Equals(canonicalPath, WorkspaceRootDirectory, StringComparison.OrdinalIgnoreCase);
        bool isChildOfRoot = canonicalPath.StartsWith(_rootPrefixWithSeparator, StringComparison.OrdinalIgnoreCase);

        if (!isExactRoot && !isChildOfRoot)
        {
            throw new UnsafeWorkspacePathException(
                "PATH_OUTSIDE_WORKSPACE",
                $"Path '{originalCandidate}' resolves outside workspace root '{WorkspaceRootDirectory}'.",
                originalCandidate);
        }
    }

    private void EnsureSameVolumeAsWorkspace(WorkspaceVolumeIdentity candidateVolume, string candidatePath)
    {
        if (!AreSameVolume(WorkspaceVolume, candidateVolume))
        {
            throw new UnsafeWorkspacePathException(
                "PATH_VOLUME_MISMATCH",
                $"Path '{candidatePath}' does not reside on the same NTFS volume as workspace root '{WorkspaceRootDirectory}'.",
                candidatePath);
        }
    }

    private static bool AreSameVolume(WorkspaceVolumeIdentity left, WorkspaceVolumeIdentity right) =>
        left.VolumeSerialNumber == right.VolumeSerialNumber
        && string.Equals(left.VolumeGuidPath, right.VolumeGuidPath, StringComparison.OrdinalIgnoreCase);

    private static string ValidateUuidV4(string value, string parameterLabel)
    {
        if (string.IsNullOrEmpty(value) || !UuidV4Regex().IsMatch(value))
        {
            throw new UnsafeWorkspacePathException(
                "PATH_INVALID_UUID",
                $"Invalid {parameterLabel} '{value}'. Expected a 36-character lowercase RFC 4122 UUID v4.",
                value);
        }

        return value;
    }

    private static bool IsSafeStagedDatabaseFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)
            || !fileName.EndsWith(".db", StringComparison.OrdinalIgnoreCase)
            || fileName.Length <= 3
            || fileName.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|', '\0']) >= 0)
        {
            return false;
        }

        return StagedDatabaseFileNameRegex().IsMatch(fileName);
    }

    private static string ValidateLocalRootedPathSyntax(string rawPath, string emptyFailureCode)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            throw new UnsafeWorkspacePathException(
                emptyFailureCode,
                "Path cannot be null, empty, or whitespace.",
                rawPath);
        }

        if (rawPath.Contains('\0', StringComparison.Ordinal))
        {
            throw new UnsafeWorkspacePathException(
                "PATH_INVALID_CHAR",
                "Path contains an embedded NUL character.",
                rawPath);
        }

        string trimmed = rawPath.Trim();

        // Reject UNC (\\server\share), extended-length (\\?\), device (\\.\), and slash variants.
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal)
            || trimmed.StartsWith("//", StringComparison.Ordinal)
            || trimmed.StartsWith(@"\?", StringComparison.Ordinal)
            || trimmed.StartsWith(@"\/", StringComparison.Ordinal)
            || trimmed.StartsWith(@"/\", StringComparison.Ordinal))
        {
            throw new UnsafeWorkspacePathException(
                "PATH_UNC_OR_DEVICE",
                $"UNC or device path '{rawPath}' is not permitted.",
                rawPath);
        }

        if (!Path.IsPathFullyQualified(trimmed))
        {
            throw new UnsafeWorkspacePathException(
                "PATH_RELATIVE",
                $"Relative or drive-relative path '{rawPath}' is not permitted; an absolute local path is required.",
                rawPath);
        }

        // Enforce standard local Windows drive root syntax (e.g. C:\...)
        if (OperatingSystem.IsWindows())
        {
            if (trimmed.Length < 3
                || !char.IsAsciiLetter(trimmed[0])
                || trimmed[1] != ':'
                || (trimmed[2] != '\\' && trimmed[2] != '/'))
            {
                throw new UnsafeWorkspacePathException(
                    "PATH_UNC_OR_DEVICE",
                    $"Path '{rawPath}' must start with a local Windows drive root (e.g. C:\\).",
                    rawPath);
            }
        }

        // Reject raw traversal segments, trailing dots/spaces, and reserved DOS device names before canonicalization.
        string remainder = OperatingSystem.IsWindows() ? trimmed[3..] : trimmed;
        string[] rawSegments = remainder.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        foreach (string segment in rawSegments)
        {
            if (segment is "." or "..")
            {
                throw new UnsafeWorkspacePathException(
                    "PATH_TRAVERSAL",
                    $"Path traversal segment '{segment}' is prohibited in '{rawPath}'.",
                    rawPath);
            }

            if (segment.EndsWith('.') || segment.EndsWith(' '))
            {
                throw new UnsafeWorkspacePathException(
                    "PATH_INVALID_SEGMENT",
                    $"Path segment '{segment}' cannot end with a trailing dot or space.",
                    rawPath);
            }

            string baseName = segment;
            int dotIndex = segment.IndexOf('.', StringComparison.Ordinal);
            if (dotIndex >= 0)
            {
                baseName = segment[..dotIndex];
            }

            if (ReservedWindowsDeviceNames.Contains(baseName))
            {
                throw new UnsafeWorkspacePathException(
                    "PATH_RESERVED_NAME",
                    $"Reserved Windows device name '{segment}' is prohibited in '{rawPath}'.",
                    rawPath);
            }
        }

        string canonical;
        try
        {
            canonical = Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new UnsafeWorkspacePathException(
                "PATH_INVALID_SYNTAX",
                $"Path '{rawPath}' is syntactically invalid.",
                rawPath,
                ex);
        }

        if (canonical.Length > 3)
        {
            canonical = canonical.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        return canonical;
    }

    private static void EnsureNoReparsePointsOnExistingAncestors(string canonicalPath)
    {
        string? root = Path.GetPathRoot(canonicalPath);
        if (string.IsNullOrEmpty(root))
        {
            throw new UnsafeWorkspacePathException(
                "PATH_INVALID_ROOT",
                $"Unable to determine path root for '{canonicalPath}'.",
                canonicalPath);
        }

        string relative = canonicalPath[root.Length..];
        string[] segments = relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);

        string current = root;
        for (int i = 0; i < segments.Length; i++)
        {
            current = Path.Combine(current, segments[i]);

            // Probe raw filesystem entry attributes without following symbolic links or reparse points.
            // Unlike Directory.Exists/File.Exists, this detects dangling symbolic links and junctions
            // and fails closed on unexpected OS probe errors.
            if (!TryProbeEntryAttributes(current, out FileAttributes attributes))
            {
                break;
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new UnsafeWorkspacePathException(
                    "PATH_REPARSE_POINT",
                    $"Reparse point (NTFS junction, symlink, or volume mount point) detected at '{current}'.",
                    current);
            }

            if (i < segments.Length - 1 && (attributes & FileAttributes.Directory) == 0)
            {
                throw new UnsafeWorkspacePathException(
                    "PATH_ANCESTOR_NOT_DIRECTORY",
                    $"Path ancestor '{current}' exists as a non-directory entry and cannot contain child path '{canonicalPath}'.",
                    current);
            }
        }
    }

    /// <summary>
    /// Queries filesystem entry attributes for <paramref name="path"/> without following symbolic links
    /// or reparse points. Returns <c>false</c> ONLY when the OS explicitly reports that the entry does
    /// not exist (<c>ERROR_FILE_NOT_FOUND</c> or <c>ERROR_PATH_NOT_FOUND</c>). Any other OS error fails closed.
    /// </summary>
    private static bool TryProbeEntryAttributes(string path, out FileAttributes attributes)
    {
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                attributes = File.GetAttributes(path);
                return true;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                attributes = default;
                return false;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                throw new UnsafeWorkspacePathException(
                    "PATH_ATTRIBUTE_PROBE_FAILED",
                    $"Failed to inspect filesystem attributes for '{path}'.",
                    path,
                    ex);
            }
        }

        uint rawAttributes = NativeMethods.GetFileAttributesW(path);
        if (rawAttributes != NativeMethods.InvalidFileAttributes)
        {
            attributes = (FileAttributes)rawAttributes;
            return true;
        }

        int win32Error = Marshal.GetLastWin32Error();
        if (win32Error is NativeMethods.ErrorFileNotFound or NativeMethods.ErrorPathNotFound)
        {
            attributes = default;
            return false;
        }

        // Secondary no-follow handle probe for locked entries (e.g. sharing violation) where
        // CreateFileW with dwDesiredAccess=0 and FILE_FLAG_OPEN_REPARSE_POINT can still read metadata.
        using SafeFileHandle handle = NativeMethods.CreateFileW(
            path,
            dwDesiredAccess: 0u,
            dwShareMode: NativeMethods.FileShareRead | NativeMethods.FileShareWrite | NativeMethods.FileShareDelete,
            lpSecurityAttributes: IntPtr.Zero,
            dwCreationDisposition: NativeMethods.OpenExisting,
            dwFlagsAndAttributes: NativeMethods.FileFlagBackupSemantics | NativeMethods.FileFlagOpenReparsePoint,
            hTemplateFile: IntPtr.Zero);

        if (!handle.IsInvalid
            && NativeMethods.GetFileInformationByHandle(handle, out NativeMethods.ByHandleFileInformation info))
        {
            attributes = (FileAttributes)info.FileAttributes;
            return true;
        }

        int handleError = Marshal.GetLastWin32Error();
        if (handleError is NativeMethods.ErrorFileNotFound or NativeMethods.ErrorPathNotFound)
        {
            attributes = default;
            return false;
        }

        throw new UnsafeWorkspacePathException(
            "PATH_ATTRIBUTE_PROBE_FAILED",
            $"Failed to inspect filesystem attributes for '{path}' without following links (Win32 error {win32Error}, handle error {handleError}).",
            path,
            new Win32Exception(win32Error));
    }

    private static WorkspaceVolumeIdentity ResolveVolumeIdentityFromDeepestExistingAncestor(string canonicalPath)
    {
        string existingDir = FindDeepestExistingDirectory(canonicalPath);

        if (!OperatingSystem.IsWindows())
        {
            string fallbackRoot = Path.GetPathRoot(existingDir) ?? "/";
            return new WorkspaceVolumeIdentity(0u, fallbackRoot);
        }

        using SafeFileHandle handle = NativeMethods.CreateFileW(
            existingDir,
            dwDesiredAccess: 0u, // Metadata-only handle; requires no read/write data ACL
            dwShareMode: NativeMethods.FileShareRead | NativeMethods.FileShareWrite | NativeMethods.FileShareDelete,
            lpSecurityAttributes: IntPtr.Zero,
            dwCreationDisposition: NativeMethods.OpenExisting,
            dwFlagsAndAttributes: NativeMethods.FileFlagBackupSemantics | NativeMethods.FileFlagOpenReparsePoint,
            hTemplateFile: IntPtr.Zero);

        if (handle.IsInvalid)
        {
            int win32Error = Marshal.GetLastWin32Error();
            throw new UnsafeWorkspacePathException(
                "PATH_VOLUME_PROBE_FAILED",
                $"Failed to open directory handle for volume verification on '{existingDir}' (Win32 error {win32Error}).",
                existingDir,
                new Win32Exception(win32Error));
        }

        if (!NativeMethods.GetFileInformationByHandle(handle, out NativeMethods.ByHandleFileInformation info))
        {
            int win32Error = Marshal.GetLastWin32Error();
            throw new UnsafeWorkspacePathException(
                "PATH_VOLUME_PROBE_FAILED",
                $"Failed to query handle file information on '{existingDir}' (Win32 error {win32Error}).",
                existingDir,
                new Win32Exception(win32Error));
        }

        // Direct handle-level reparse point check (covers junctions, symlinks, and NTFS mount points).
        if ((info.FileAttributes & NativeMethods.FileAttributeReparsePoint) != 0)
        {
            throw new UnsafeWorkspacePathException(
                "PATH_REPARSE_POINT",
                $"Handle verification detected a reparse point at '{existingDir}'.",
                existingDir);
        }

        string volumeGuidPath = ResolveVolumeGuidPath(existingDir);
        return new WorkspaceVolumeIdentity(info.VolumeSerialNumber, volumeGuidPath);
    }

    private static string FindDeepestExistingDirectory(string canonicalPath)
    {
        string? current = canonicalPath;

        while (!string.IsNullOrEmpty(current))
        {
            if (TryProbeEntryAttributes(current, out FileAttributes attributes))
            {
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new UnsafeWorkspacePathException(
                        "PATH_REPARSE_POINT",
                        $"Reparse point (NTFS junction, symlink, or volume mount point) detected at '{current}'.",
                        current);
                }

                if ((attributes & FileAttributes.Directory) != 0)
                {
                    return current;
                }
            }

            string? parent = Path.GetDirectoryName(current);
            if (string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            current = parent;
        }

        throw new UnsafeWorkspacePathException(
            "PATH_MISSING_ANCESTOR",
            $"No existing ancestor directory or volume root was found for '{canonicalPath}'.",
            canonicalPath);
    }

    private static string ResolveVolumeGuidPath(string existingDirectory)
    {
        char[] mountPointBuffer = new char[1024];
        if (!NativeMethods.GetVolumePathNameW(existingDirectory, mountPointBuffer, (uint)mountPointBuffer.Length))
        {
            int win32Error = Marshal.GetLastWin32Error();
            throw new UnsafeWorkspacePathException(
                "PATH_VOLUME_PROBE_FAILED",
                $"Failed to resolve volume mount point for '{existingDirectory}' (Win32 error {win32Error}).",
                existingDirectory,
                new Win32Exception(win32Error));
        }

        string mountPoint = ExtractNullTerminatedString(mountPointBuffer);
        if (!mountPoint.EndsWith('\\'))
        {
            mountPoint += "\\";
        }

        char[] volumeNameBuffer = new char[128];
        if (!NativeMethods.GetVolumeNameForVolumeMountPointW(mountPoint, volumeNameBuffer, (uint)volumeNameBuffer.Length))
        {
            int win32Error = Marshal.GetLastWin32Error();
            throw new UnsafeWorkspacePathException(
                "PATH_VOLUME_PROBE_FAILED",
                $"Failed to resolve volume GUID name for mount point '{mountPoint}' (Win32 error {win32Error}).",
                existingDirectory,
                new Win32Exception(win32Error));
        }

        return ExtractNullTerminatedString(volumeNameBuffer);
    }

    private static string ExtractNullTerminatedString(char[] buffer)
    {
        int length = Array.IndexOf(buffer, '\0');
        return length < 0 ? new string(buffer) : new string(buffer, 0, length);
    }

    [GeneratedRegex("^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$", RegexOptions.CultureInvariant)]
    private static partial Regex UuidV4Regex();

    [GeneratedRegex("^[A-Za-z0-9._-]+\\.db$", RegexOptions.CultureInvariant)]
    private static partial Regex StagedDatabaseFileNameRegex();

    // LedgerDesk.Persistence intentionally keeps AllowUnsafeBlocks=false; DllImport with SafeFileHandle
    // requires zero unsafe code while preserving deterministic Win32 directory-handle semantics.
#pragma warning disable SYSLIB1054
    private static class NativeMethods
    {
        internal const uint FileShareRead = 0x00000001;
        internal const uint FileShareWrite = 0x00000002;
        internal const uint FileShareDelete = 0x00000004;
        internal const uint OpenExisting = 3;
        internal const uint FileFlagBackupSemantics = 0x02000000;
        internal const uint FileFlagOpenReparsePoint = 0x00200000;
        internal const uint FileAttributeReparsePoint = 0x00000400;
        internal const uint InvalidFileAttributes = 0xFFFFFFFF;
        internal const int ErrorFileNotFound = 2;
        internal const int ErrorPathNotFound = 3;

        [StructLayout(LayoutKind.Sequential)]
        internal struct FileTime
        {
            public uint LowDateTime;
            public uint HighDateTime;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct ByHandleFileInformation
        {
            public uint FileAttributes;
            public FileTime CreationTime;
            public FileTime LastAccessTime;
            public FileTime LastWriteTime;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        [DllImport("kernel32.dll", EntryPoint = "GetFileAttributesW", SetLastError = true, CharSet = CharSet.Unicode)]
        internal static extern uint GetFileAttributesW(string lpFileName);

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, CharSet = CharSet.Unicode)]
        internal static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetFileInformationByHandle(
            SafeFileHandle hFile,
            out ByHandleFileInformation lpFileInformation);

        [DllImport("kernel32.dll", EntryPoint = "GetVolumePathNameW", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetVolumePathNameW(
            string lpszFileName,
            [Out] char[] lpszVolumePathName,
            uint cchBufferLength);

        [DllImport("kernel32.dll", EntryPoint = "GetVolumeNameForVolumeMountPointW", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetVolumeNameForVolumeMountPointW(
            string lpszVolumeMountPoint,
            [Out] char[] lpszVolumeName,
            uint cchBufferLength);
    }
#pragma warning restore SYSLIB1054
}

