namespace LedgerDesk.Application.Abstractions;

/// <summary>
/// Transaction boundary contract owned by <c>LedgerDesk.Application</c> per ADR-002.
/// Implemented by <c>LedgerDesk.Persistence</c> using SQLite <c>BEGIN IMMEDIATE</c>.
/// </summary>
public interface IUnitOfWork : IAsyncDisposable
{
    bool HasActiveTransaction { get; }

    Task BeginImmediateAsync(CancellationToken cancellationToken = default);

    Task CommitAsync(CancellationToken cancellationToken = default);

    Task RollbackAsync(CancellationToken cancellationToken = default);
}

