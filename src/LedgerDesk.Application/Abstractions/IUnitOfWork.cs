namespace LedgerDesk.Application.Abstractions;

/// <summary>
/// Transaction boundary contract owned by <c>LedgerDesk.Application</c> per ADR-002.
/// Implemented by <c>LedgerDesk.Persistence</c> using SQLite <c>BEGIN IMMEDIATE</c>.
/// </summary>
public interface IUnitOfWork : IAsyncDisposable
{
    /// <summary>
    /// Identifies whether this unit of work targets the workspace registry or a company database.
    /// </summary>
    DatabaseKind DatabaseKind { get; }

    /// <summary>
    /// Canonical lowercase UUID v4 company identifier when <see cref="DatabaseKind"/> is
    /// <see cref="DatabaseKind.Company"/>; <c>null</c> for <see cref="DatabaseKind.Registry"/>.
    /// </summary>
    string? CompanyId { get; }

    /// <summary>
    /// <c>true</c> while an explicit <c>BEGIN IMMEDIATE</c> transaction is open on this unit of work.
    /// </summary>
    bool HasActiveTransaction { get; }

    /// <summary>
    /// <c>true</c> after a transaction has completed (committed or rolled back) or after disposal,
    /// and <c>false</c> initially or while a transaction is active.
    /// </summary>
    bool IsCompleted { get; }

    Task BeginImmediateAsync(CancellationToken cancellationToken = default);

    Task CommitAsync(CancellationToken cancellationToken = default);

    Task RollbackAsync(CancellationToken cancellationToken = default);
}
