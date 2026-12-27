namespace LedgerDesk.Application.Abstractions;

/// <summary>
/// Application-owned contract for crash-recoverable <c>.abak</c> company backups and standalone
/// archive verification (<c>BKP-SPEC-7.5.3 §3</c>, <c>BKP-13</c>, <c>DEC-P9-06</c>, <c>DEC-P94-03</c>,
/// <c>DEC-P94-06</c>, <c>DEC-P94-07</c>).
/// </summary>
public interface IWorkspaceBackupService
{
    /// <summary>
    /// Computes the validated canonical default backup path under
    /// <c>&lt;WorkspaceRoot&gt;\Backups\&lt;company_id&gt;_&lt;utc_ts&gt;.abak</c>.
    /// </summary>
    string GetDefaultBackupArchivePath(string companyId, DateTimeOffset createdAtUtc);

    /// <summary>
    /// Acquires the exclusive workspace lock and creates a verified, crash-recoverable <c>.abak</c>
    /// backup for <paramref name="companyId"/>. Fails closed if <paramref name="destinationArchivePath"/>
    /// already exists (<c>DEC-P94-03</c>).
    /// </summary>
    Task<WorkspaceBackupResult> CreateBackupAsync(
        string companyId,
        string? destinationArchivePath = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a verified, crash-recoverable <c>.abak</c> backup under an already-held exclusive
    /// workspace lock. Rejects unrecovered abandoned lock handles.
    /// </summary>
    Task<WorkspaceBackupResult> CreateBackupAsync(
        string companyId,
        IWorkspaceLockHandle heldWorkspaceLock,
        string? destinationArchivePath = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Verifies a <c>.abak</c> archive end-to-end (path security, compressed &amp; actual streamed-byte
    /// limits, exact 3-entry allowlist, manifest/registry-entry identity, SHA-256 digests, and
    /// isolated read-only SQLite integrity + foreign-key checks) without mutating any live company data.
    /// </summary>
    Task<BackupArchiveVerificationResult> VerifyBackupArchiveAsync(
        string archivePath,
        string? expectedCompanyId = null,
        CancellationToken cancellationToken = default);
}

