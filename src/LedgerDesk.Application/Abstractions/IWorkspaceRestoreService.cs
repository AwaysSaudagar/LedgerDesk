namespace LedgerDesk.Application.Abstractions;

/// <summary>
/// Application-owned contract for crash-recoverable <c>.abak</c> company restores
/// (<c>BKP-SPEC-7.5.3 §4</c>, <c>DB-03</c>, <c>DEC-P94-02</c>, <c>DEC-P94-06</c>, <c>DEC-P94-07</c>).
/// </summary>
public interface IWorkspaceRestoreService
{
    /// <summary>
    /// Acquires the exclusive workspace lock and executes the 6-step crash-recoverable restore
    /// state machine (<c>Staged -&gt; Quiesced -&gt; LiveBackedUp -&gt; TargetReplaced -&gt;
    /// RegistryCommitted -&gt; Completed</c>), including post-restore forward schema migration when
    /// restoring an older supported schema version.
    /// </summary>
    /// <param name="archivePath">Validated local path to the <c>.abak</c> archive.</param>
    /// <param name="expectedCompanyId">
    /// Optional canonical UUID v4 company identifier (<c>DEC-P94-02</c> Option A). When supplied,
    /// the archive's <c>manifest.companyId</c> and <c>registry_entry.company_id</c> must match it
    /// exactly. When <c>null</c> (e.g., restoring a deleted or new company per <c>BKP-FI-06</c>),
    /// the restore target is derived strictly from the verified archive identity.
    /// </param>
    Task<WorkspaceRestoreResult> RestoreBackupAsync(
        string archivePath,
        string? expectedCompanyId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes the crash-recoverable restore state machine under an already-held exclusive workspace
    /// lock. Rejects unrecovered abandoned lock handles.
    /// </summary>
    Task<WorkspaceRestoreResult> RestoreBackupAsync(
        string archivePath,
        IWorkspaceLockHandle heldWorkspaceLock,
        string? expectedCompanyId = null,
        CancellationToken cancellationToken = default);
}

