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
    /// Callers MUST run crash recovery before opening company databases when this flag is <c>true</c>.
    /// </summary>
    bool WasAbandoned { get; }

    /// <summary>
    /// UTC timestamp when exclusive ownership was acquired.
    /// </summary>
    DateTimeOffset AcquiredAtUtc { get; }
}

/// <summary>
/// Raised when exclusive workspace lock acquisition fails closed due to timeout or OS ACL/session denial.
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

