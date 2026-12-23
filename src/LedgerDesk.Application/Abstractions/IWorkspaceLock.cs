namespace LedgerDesk.Application.Abstractions;

/// <summary>
/// Application-owned abstraction for acquiring an exclusive cross-process and in-process lock
/// over a LedgerDesk workspace root directory.
/// </summary>
public interface IWorkspaceLock
{
    /// <summary>
    /// Acquires exclusive ownership of the workspace lock within <paramref name="timeout"/>.
    /// </summary>
    /// <exception cref="WorkspaceLockUnavailableException">
    /// Thrown when the lock cannot be acquired before <paramref name="timeout"/> elapses or when
    /// OS ACL/session boundaries deny access to the underlying synchronization primitive.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// Thrown when <paramref name="cancellationToken"/> is canceled before acquisition completes.
    /// </exception>
    Task<IWorkspaceLockHandle> AcquireAsync(TimeSpan timeout, CancellationToken cancellationToken = default);

    /// <summary>
    /// Verifies that <paramref name="handle"/> is the exact currently active, held lock handle
    /// issued by this workspace lock instance for its canonical workspace root directory.
    /// </summary>
    bool OwnsActiveHandle(IWorkspaceLockHandle handle);
}

/// <summary>
/// Represents an active exclusive workspace lock. Disposing the handle from any thread
/// deterministically releases the underlying workspace lock.
/// </summary>
public interface IWorkspaceLockHandle : IAsyncDisposable, IDisposable
{
    /// <summary>
    /// Canonical root directory of the locked workspace.
    /// </summary>
    string WorkspaceRootDirectory { get; }

    /// <summary>
    /// Indicates that the previous lock holder terminated abnormally without releasing the OS mutex.
    /// Callers MUST run crash recovery before opening company databases or running migrations when
    /// this flag is <c>true</c>.
    /// </summary>
    bool WasAbandoned { get; }

    /// <summary>
    /// UTC timestamp when exclusive ownership was acquired.
    /// </summary>
    DateTimeOffset AcquiredAtUtc { get; }

    /// <summary>
    /// Read-only atomic ownership indicator. <c>true</c> only after successful OS mutex acquisition
    /// and before ownership release/disposal.
    /// </summary>
    bool IsHeld { get; }

    /// <summary>
    /// Read-only indicator showing whether Persistence crash recovery has successfully completed
    /// and acknowledged recovery for an abandoned lock handle. Always <c>false</c> until the
    /// Persistence recovery subsystem acknowledges successful completion.
    /// </summary>
    bool IsAbandonedRecoveryCompleted { get; }
}

/// <summary>
/// Raised when exclusive workspace lock acquisition fails closed due to timeout, OS ACL/session
/// denial, or invalid/unowned/unrecovered lock handle state.
/// </summary>
public sealed class WorkspaceLockUnavailableException : InvalidOperationException
{
    public WorkspaceLockUnavailableException(string message)
        : base(message)
    {
    }

    public WorkspaceLockUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
