using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Configuration;
using LedgerDesk.Persistence.Security;

namespace LedgerDesk.Persistence.Concurrency;

/// <summary>
/// Exclusive workspace lock backed by a Windows session-scoped named OS <see cref="Mutex"/>
/// (<c>Local\LedgerDesk_Workspace_&lt;sha256&gt;</c>) owned by a dedicated background thread so
/// <see cref="Mutex.WaitOne()"/> and <see cref="Mutex.ReleaseMutex()"/> always execute on the exact
/// same OS thread regardless of <c>async</c>/<c>await</c> continuation thread switches.
/// </summary>
/// <remarks>
/// <para>
/// ACL &amp; Session Boundary: The named mutex uses the default Windows process security descriptor
/// inside the <c>Local\</c> interactive logon session namespace (never weakened to <c>Everyone</c>/<c>World</c>).
/// It coordinates multiple standard-user LedgerDesk instances in the same session targeting the same
/// workspace root. Cross-session RDP runs or mixed elevated/non-elevated UAC split-token instances
/// are outside the <c>Local\</c> mutex boundary; if an ACL mismatch produces
/// <see cref="UnauthorizedAccessException"/>, acquisition fails closed with
/// <see cref="WorkspaceLockUnavailableException"/>.
/// </para>
/// </remarks>
public sealed class WorkspaceMutexLock : IWorkspaceLock
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> InProcessFairnessGates =
        new(StringComparer.Ordinal);

    private readonly SemaphoreSlim _inProcessGate;
    private WorkspaceMutexHandle? _activeHandle;

    public WorkspaceMutexLock(SqliteWorkspaceOptions options)
        : this(Guard.NotNull(options).PathGuard)
    {
    }

    public WorkspaceMutexLock(WorkspacePathGuard pathGuard)
    {
        WorkspacePathGuard validatedGuard = Guard.NotNull(pathGuard);
        WorkspaceRootDirectory = validatedGuard.WorkspaceRootDirectory;
        MutexName = ComputeMutexName(WorkspaceRootDirectory);
        _inProcessGate = InProcessFairnessGates.GetOrAdd(MutexName, static _ => new SemaphoreSlim(1, 1));
    }

    public string WorkspaceRootDirectory { get; }

    public string MutexName { get; }

    /// <summary>
    /// Computes the deterministic <c>Local\LedgerDesk_Workspace_&lt;sha256&gt;</c> OS mutex name
    /// from a canonical workspace root directory path.
    /// </summary>
    public static string ComputeMutexName(string canonicalWorkspaceRoot)
    {
        string normalized = Guard.NotNullOrWhiteSpace(canonicalWorkspaceRoot).Trim().ToUpperInvariant();
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return $"Local\\LedgerDesk_Workspace_{Convert.ToHexStringLower(hash)}";
    }

    public bool OwnsActiveHandle(IWorkspaceLockHandle handle)
    {
        if (handle is not WorkspaceMutexHandle concrete)
        {
            return false;
        }

        WorkspaceMutexHandle? active = Volatile.Read(ref _activeHandle);
        return ReferenceEquals(active, concrete)
            && concrete.IsHeld
            && string.Equals(concrete.WorkspaceRootDirectory, WorkspaceRootDirectory, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Internal Persistence-only capability allowing the crash-recovery subsystem to acknowledge
    /// successful recovery on an active abandoned lock handle without releasing the OS mutex.
    /// Migration runners and general Application callers must NEVER invoke this method.
    /// </summary>
    internal void AcknowledgeAbandonedRecovery(IWorkspaceLockHandle handle)
    {
        Guard.NotNull(handle);

        if (!OwnsActiveHandle(handle))
        {
            throw new WorkspaceLockUnavailableException(
                $"Cannot acknowledge abandoned recovery because the supplied handle is not the active held lock for '{WorkspaceRootDirectory}'.");
        }

        ((WorkspaceMutexHandle)handle).AcknowledgeAbandonedRecoveryInternal();
    }

    public async Task<IWorkspaceLockHandle> AcquireAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (timeout != Timeout.InfiniteTimeSpan && timeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(timeout),
                timeout,
                "Timeout must be non-negative or Timeout.InfiniteTimeSpan.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        long startTimestamp = Stopwatch.GetTimestamp();

        // Step 1: In-process fairness queue only (does NOT handle OS mutex thread affinity).
        bool gateAcquired = await _inProcessGate
            .WaitAsync(timeout, cancellationToken)
            .ConfigureAwait(false);

        if (!gateAcquired)
        {
            throw new WorkspaceLockUnavailableException(
                $"Timed out waiting to acquire in-process workspace lock for '{WorkspaceRootDirectory}' after {timeout}.");
        }

        int remainingMilliseconds = ComputeRemainingMilliseconds(timeout, startTimestamp);
        if (timeout != Timeout.InfiniteTimeSpan && remainingMilliseconds == 0)
        {
            // Still allow a 0ms non-blocking probe on the OS mutex when timeout == TimeSpan.Zero,
            // but if timeout > 0 and already fully elapsed on the in-process gate, fail closed cleanly.
            if (timeout > TimeSpan.Zero)
            {
                _inProcessGate.Release();
                throw new WorkspaceLockUnavailableException(
                    $"Timed out waiting to acquire workspace lock for '{WorkspaceRootDirectory}' after {timeout}.");
            }
        }

        TaskCompletionSource<AcquireOutcome> acquireTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ManualResetEventSlim cancelWaitSignal = new(initialState: false);
        ManualResetEventSlim releaseSignal = new(initialState: false);
        ManualResetEventSlim threadExited = new(initialState: false);
        OwnershipStateBox ownershipState = new();

        CancellationTokenRegistration cancellationRegistration = cancellationToken.Register(
            static state => ((ManualResetEventSlim)state!).Set(),
            cancelWaitSignal);

        Thread ownerThread = new(() => RunMutexOwnerLoop(
            MutexName,
            remainingMilliseconds,
            acquireTcs,
            cancelWaitSignal,
            releaseSignal,
            threadExited,
            ownershipState))
        {
            IsBackground = true,
            Name = "LedgerDesk.WorkspaceMutexOwner"
        };

        try
        {
            ownerThread.Start();
            AcquireOutcome outcome = await acquireTcs.Task.ConfigureAwait(false);

            // Owner thread has now finished WaitAny; cancel registration & signal are no longer touched.
            await cancellationRegistration.DisposeAsync().ConfigureAwait(false);
            cancelWaitSignal.Dispose();

            if (outcome.Acquired)
            {
                WorkspaceMutexHandle handle = new(
                    this,
                    WorkspaceRootDirectory,
                    outcome.WasAbandoned,
                    outcome.AcquiredAtUtc,
                    outcome.OwnerThreadId,
                    ownershipState,
                    releaseSignal,
                    threadExited,
                    _inProcessGate);

                Volatile.Write(ref _activeHandle, handle);
                return handle;
            }

            // Acquisition failed, timed out, or canceled: always wait unconditionally for owner thread exit before cleanup.
            threadExited.Wait(CancellationToken.None);
            releaseSignal.Dispose();
            threadExited.Dispose();
            _inProcessGate.Release();

            if (outcome.Canceled)
            {
                throw new OperationCanceledException(
                    $"Workspace lock acquisition for '{WorkspaceRootDirectory}' was canceled.",
                    cancellationToken);
            }

            if (outcome.Failure is not null)
            {
                throw outcome.Failure;
            }

            throw new WorkspaceLockUnavailableException(
                $"Timed out waiting to acquire OS workspace mutex '{MutexName}' for '{WorkspaceRootDirectory}' after {timeout}.");
        }
        catch
        {
            // Ensure no leak if Start() itself throws before acquireTcs completes.
            if (!acquireTcs.Task.IsCompleted)
            {
                await cancellationRegistration.DisposeAsync().ConfigureAwait(false);
                cancelWaitSignal.Dispose();
                releaseSignal.Dispose();
                threadExited.Dispose();
                _inProcessGate.Release();
            }

            throw;
        }
    }

    private void ClearActiveHandle(WorkspaceMutexHandle handle)
    {
        Interlocked.CompareExchange(ref _activeHandle, null, handle);
    }

    private static int ComputeRemainingMilliseconds(TimeSpan timeout, long startTimestamp)
    {
        if (timeout == Timeout.InfiniteTimeSpan)
        {
            return Timeout.Infinite;
        }

        TimeSpan elapsed = Stopwatch.GetElapsedTime(startTimestamp);
        TimeSpan remaining = timeout - elapsed;
        if (remaining <= TimeSpan.Zero)
        {
            return 0;
        }

        double totalMs = remaining.TotalMilliseconds;
        return totalMs >= int.MaxValue ? int.MaxValue - 1 : (int)Math.Ceiling(totalMs);
    }

    private static void RunMutexOwnerLoop(
        string mutexName,
        int waitTimeoutMilliseconds,
        TaskCompletionSource<AcquireOutcome> acquireTcs,
        ManualResetEventSlim cancelWaitSignal,
        ManualResetEventSlim releaseSignal,
        ManualResetEventSlim threadExited,
        OwnershipStateBox ownershipState)
    {
        Mutex? mutex = null;
        bool ownsMutex = false;

        try
        {
            mutex = new Mutex(initiallyOwned: false, name: mutexName);

            int waitIndex;
            bool wasAbandoned = false;
            try
            {
                waitIndex = WaitHandle.WaitAny(
                    [mutex, cancelWaitSignal.WaitHandle],
                    waitTimeoutMilliseconds);
            }
            catch (AbandonedMutexException ex)
            {
                // WaitHandle index 0 is the OS mutex; Windows granted ownership to THIS thread.
                if (ex.MutexIndex <= 0)
                {
                    waitIndex = 0;
                    wasAbandoned = true;
                }
                else
                {
                    throw;
                }
            }

            if (waitIndex == 0)
            {
                ownsMutex = true;
                ownershipState.MarkHeld();

                AcquireOutcome acquiredOutcome = new(
                    Acquired: true,
                    WasAbandoned: wasAbandoned,
                    AcquiredAtUtc: DateTimeOffset.UtcNow,
                    OwnerThreadId: Environment.CurrentManagedThreadId,
                    Canceled: false,
                    Failure: null);

                if (acquireTcs.TrySetResult(acquiredOutcome))
                {
                    // Park on THIS EXACT OS thread until Dispose() signals release.
                    releaseSignal.Wait();
                }
            }
            else if (waitIndex == 1)
            {
                acquireTcs.TrySetResult(new AcquireOutcome(
                    Acquired: false,
                    WasAbandoned: false,
                    AcquiredAtUtc: default,
                    OwnerThreadId: Environment.CurrentManagedThreadId,
                    Canceled: true,
                    Failure: null));
            }
            else
            {
                acquireTcs.TrySetResult(new AcquireOutcome(
                    Acquired: false,
                    WasAbandoned: false,
                    AcquiredAtUtc: default,
                    OwnerThreadId: Environment.CurrentManagedThreadId,
                    Canceled: false,
                    Failure: null));
            }
        }
        catch (UnauthorizedAccessException ex)
        {
            acquireTcs.TrySetResult(new AcquireOutcome(
                Acquired: false,
                WasAbandoned: false,
                AcquiredAtUtc: default,
                OwnerThreadId: Environment.CurrentManagedThreadId,
                Canceled: false,
                Failure: new WorkspaceLockUnavailableException(
                    $"Access denied opening OS workspace mutex '{mutexName}'. Another Windows session or elevated process may hold the lock.",
                    ex)));
        }
        catch (Exception ex)
        {
            acquireTcs.TrySetResult(new AcquireOutcome(
                Acquired: false,
                WasAbandoned: false,
                AcquiredAtUtc: default,
                OwnerThreadId: Environment.CurrentManagedThreadId,
                Canceled: false,
                Failure: ex));
        }
        finally
        {
            if (ownsMutex && mutex is not null)
            {
                try
                {
                    // Release OS mutex strictly on the acquiring owner thread.
                    mutex.ReleaseMutex();
                    ownsMutex = false;

                    // Clear atomic ownership state ONLY AFTER ReleaseMutex() succeeds.
                    ownershipState.MarkReleased();
                }
                catch (Exception releaseEx)
                {
                    // Never falsely mark ownership Released if ReleaseMutex() fails.
                    ownershipState.MarkReleaseFailed(releaseEx);
                }
            }
            else
            {
                // OS mutex was never acquired (timeout, cancellation, or pre-acquisition failure).
                ownershipState.MarkReleased();
            }

            mutex?.Dispose();
            threadExited.Set();
        }
    }

    private sealed class OwnershipStateBox
    {
        private const int NotHeld = 0;
        private const int Held = 1;
        private const int Released = 2;
        private const int ReleaseFailed = 3;

        private int _state = NotHeld;
        private Exception? _releaseFailure;

        public bool IsHeld => Volatile.Read(ref _state) == Held;

        public Exception? ReleaseFailure => Volatile.Read(ref _releaseFailure);

        public void MarkHeld() => Interlocked.CompareExchange(ref _state, Held, NotHeld);

        public void MarkReleased() => Interlocked.Exchange(ref _state, Released);

        public void MarkReleaseFailed(Exception failure)
        {
            Volatile.Write(ref _releaseFailure, failure);
            Interlocked.Exchange(ref _state, ReleaseFailed);
        }
    }

    private readonly record struct AcquireOutcome(
        bool Acquired,
        bool WasAbandoned,
        DateTimeOffset AcquiredAtUtc,
        int OwnerThreadId,
        bool Canceled,
        Exception? Failure);

    private sealed class WorkspaceMutexHandle : IWorkspaceLockHandle
    {
        private readonly WorkspaceMutexLock _ownerLock;
        private readonly OwnershipStateBox _ownershipState;
        private readonly ManualResetEventSlim _releaseSignal;
        private readonly ManualResetEventSlim _threadExited;
        private readonly SemaphoreSlim _inProcessGate;
        private int _disposeStarted;
        private int _abandonedRecoveryCompleted;

        internal WorkspaceMutexHandle(
            WorkspaceMutexLock ownerLock,
            string workspaceRootDirectory,
            bool wasAbandoned,
            DateTimeOffset acquiredAtUtc,
            int ownerThreadId,
            OwnershipStateBox ownershipState,
            ManualResetEventSlim releaseSignal,
            ManualResetEventSlim threadExited,
            SemaphoreSlim inProcessGate)
        {
            _ownerLock = ownerLock;
            WorkspaceRootDirectory = workspaceRootDirectory;
            WasAbandoned = wasAbandoned;
            AcquiredAtUtc = acquiredAtUtc;
            OwnerManagedThreadId = ownerThreadId;
            _ownershipState = ownershipState;
            _releaseSignal = releaseSignal;
            _threadExited = threadExited;
            _inProcessGate = inProcessGate;
        }

        public string WorkspaceRootDirectory { get; }

        public bool WasAbandoned { get; }

        public DateTimeOffset AcquiredAtUtc { get; }

        public bool IsHeld => _ownershipState.IsHeld;

        public bool IsAbandonedRecoveryCompleted => Volatile.Read(ref _abandonedRecoveryCompleted) == 1;

        internal int OwnerManagedThreadId { get; }

        internal void AcknowledgeAbandonedRecoveryInternal()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeStarted) != 0 || !_ownershipState.IsHeld, this);

            if (!WasAbandoned)
            {
                throw new InvalidOperationException(
                    "Abandoned recovery acknowledgement is only valid for an abandoned workspace lock handle.");
            }

            Interlocked.Exchange(ref _abandonedRecoveryCompleted, 1);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
            {
                return;
            }

            try
            {
                // Signal the dedicated owner thread and wait until ReleaseMutex() completes on that thread.
                // Ownership state remains Held until the owner thread actually releases the OS mutex.
                _releaseSignal.Set();
                _threadExited.Wait();

                _ownerLock.ClearActiveHandle(this);

                if (_ownershipState.ReleaseFailure is Exception releaseFailure)
                {
                    throw new WorkspaceLockUnavailableException(
                        $"Failed to release OS workspace mutex for '{WorkspaceRootDirectory}'.",
                        releaseFailure);
                }
            }
            finally
            {
                _ownerLock.ClearActiveHandle(this);
                _releaseSignal.Dispose();
                _threadExited.Dispose();
                _inProcessGate.Release();
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
