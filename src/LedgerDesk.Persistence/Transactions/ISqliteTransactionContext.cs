using LedgerDesk.Application.Abstractions;
using LedgerDesk.Domain.Common;
using Microsoft.Data.Sqlite;

namespace LedgerDesk.Persistence.Transactions;

/// <summary>
/// Persistence-layer transaction handoff contract (<c>DEC-P9-03</c> Option A) consumed by
/// <c>LedgerDesk.DataAccess</c> repositories through the existing <c>DataAccess -&gt; Persistence</c>
/// dependency without exposing SQLite types in <c>LedgerDesk.Application</c>.
/// </summary>
public interface ISqliteTransactionContext
{
    DatabaseKind DatabaseKind { get; }

    string? CompanyId { get; }

    bool HasActiveTransaction { get; }

    /// <summary>
    /// Open SQLite connection bound to this transaction context.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown when no connection/transaction is currently open.</exception>
    SqliteConnection Connection { get; }

    /// <summary>
    /// Active <c>BEGIN IMMEDIATE</c> <see cref="SqliteTransaction"/>, or <c>null</c> when no
    /// transaction is currently open.
    /// </summary>
    SqliteTransaction? Transaction { get; }

    /// <summary>
    /// Creates a <see cref="SqliteCommand"/> bound to the active connection and transaction.
    /// Callers must pass static parameterized SQL and bind values via parameters.
    /// </summary>
    SqliteCommand CreateCommand(string parameterizedSql);
}

/// <summary>
/// Safe extraction helper for obtaining <see cref="ISqliteTransactionContext"/> from an
/// Application-owned <see cref="IUnitOfWork"/> inside <c>LedgerDesk.Persistence</c> or
/// <c>LedgerDesk.DataAccess</c>.
/// </summary>
public static class SqliteTransactionContextAccessor
{
    public static ISqliteTransactionContext GetRequiredContext(IUnitOfWork unitOfWork)
    {
        Guard.NotNull(unitOfWork);

        if (unitOfWork is ISqliteTransactionContext context)
        {
            return context;
        }

        throw new InvalidOperationException(
            $"Unit of work of type '{unitOfWork.GetType().Name}' does not implement {nameof(ISqliteTransactionContext)}.");
    }
}

/// <summary>
/// Lock-coordinated, non-pooled read-only SQLite session created by <see cref="SqliteUnitOfWorkFactory"/>.
/// Retains ownership of the non-pooled <see cref="SqliteConnection"/> and (when acquired by the factory)
/// its <see cref="IWorkspaceLockHandle"/> for the full session lifetime, always closing the SQLite
/// connection before releasing the workspace lock.
/// </summary>
public sealed class SqliteLockedReadOnlySession : IAsyncDisposable, IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly IWorkspaceLockHandle? _ownedLockHandle;
    private int _disposed;

    internal SqliteLockedReadOnlySession(
        DatabaseKind databaseKind,
        string? companyId,
        SqliteConnection connection,
        IWorkspaceLockHandle? ownedLockHandle)
    {
        DatabaseKind = databaseKind;
        CompanyId = companyId;
        _connection = Guard.NotNull(connection);
        _ownedLockHandle = ownedLockHandle;
    }

    public DatabaseKind DatabaseKind { get; }

    public string? CompanyId { get; }

    public SqliteConnection Connection
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return _connection;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Exception? connectionCloseFailure = null;
        try
        {
            _connection.Dispose();
        }
        catch (Exception ex)
        {
            connectionCloseFailure = ex;
        }

        Exception? lockReleaseFailure = null;
        if (_ownedLockHandle is not null)
        {
            try
            {
                _ownedLockHandle.Dispose();
            }
            catch (Exception ex)
            {
                lockReleaseFailure = ex;
            }
        }

        RethrowCleanupFailures(connectionCloseFailure, lockReleaseFailure);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Exception? connectionCloseFailure = null;
        try
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            connectionCloseFailure = ex;
        }

        Exception? lockReleaseFailure = null;
        if (_ownedLockHandle is not null)
        {
            try
            {
                await _ownedLockHandle.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                lockReleaseFailure = ex;
            }
        }

        RethrowCleanupFailures(connectionCloseFailure, lockReleaseFailure);
    }

    private static void RethrowCleanupFailures(Exception? connectionCloseFailure, Exception? lockReleaseFailure)
    {
        if (connectionCloseFailure is not null && lockReleaseFailure is not null)
        {
            throw new AggregateException(
                "Both SQLite read-only connection disposal and workspace lock release failed.",
                connectionCloseFailure,
                lockReleaseFailure);
        }

        if (lockReleaseFailure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(lockReleaseFailure).Throw();
        }

        if (connectionCloseFailure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(connectionCloseFailure).Throw();
        }
    }
}

