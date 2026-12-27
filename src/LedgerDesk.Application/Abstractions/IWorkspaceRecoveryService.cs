namespace LedgerDesk.Application.Abstractions;

/// <summary>
/// Application-owned contract for mandatory idempotent startup crash recovery across
/// <c>workspace_operations_log</c> and abandoned OS workspace mutexes
/// (<c>BKP-SPEC-7.5.3 §3.2 &amp; §4.3</c>, <c>BKP-13</c>, <c>DEC-P94-04</c>, <c>DEC-P94-08</c>).
/// </summary>
public interface IWorkspaceRecoveryService
{
    /// <summary>
    /// Acquires the exclusive workspace lock, verifies <c>registry.db</c> integrity (when initialized),
    /// recovers all non-terminal <c>Backup</c> and <c>Restore</c> operations deterministically, and
    /// acknowledges abandoned lock recovery when permitted by <c>DEC-P94-04</c>.
    /// </summary>
    Task<WorkspaceRecoverySummary> RecoverWorkspaceAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs deterministic startup crash recovery under an already-held exclusive workspace lock
    /// (including an abandoned lock handle, acknowledging recovery upon safe completion per
    /// <c>DEC-P94-04</c>).
    /// </summary>
    Task<WorkspaceRecoverySummary> RecoverWorkspaceAsync(
        IWorkspaceLockHandle heldWorkspaceLock,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all currently non-terminal <c>workspace_operations_log</c> rows (including any deferred
    /// external-volume backups or cleanup-pending restores) in read-only mode.
    /// </summary>
    Task<IReadOnlyList<WorkspaceOperationRecord>> GetActiveOperationsAsync(
        CancellationToken cancellationToken = default);
}

