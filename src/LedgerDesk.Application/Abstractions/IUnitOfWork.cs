namespace LedgerDesk.Application.Abstractions;

/// <summary>
/// Observable transaction lifecycle outcome exposed by <see cref="IUnitOfWork"/> (<c>DEC-P101A-06</c> Option B).
/// Terminal outcomes (<see cref="Committed"/>, <see cref="CommitUncertain"/>, <see cref="RolledBack"/>,
/// <see cref="RollbackFailed"/>) are preserved after unit-of-work disposal so callers can distinguish
/// pre-commit cancellation, post-commit cleanup failures, and uncertain commits deterministically.
/// </summary>
public enum UnitOfWorkTransactionOutcome
{
    NotStarted = 0,
    Active = 1,
    PreCommitCanceled = 2,
    CommitAttempted = 3,
    Committed = 4,
    CommitUncertain = 5,
    RolledBack = 6,
    RollbackFailed = 7
}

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
    /// <c>true</c> while an explicit <c>BEGIN IMMEDIATE</c> transaction is open and eligible for
    /// commit or pre-commit rollback (<see cref="UnitOfWorkTransactionOutcome.Active"/> or
    /// <see cref="UnitOfWorkTransactionOutcome.PreCommitCanceled"/>).
    /// </summary>
    bool HasActiveTransaction { get; }

    /// <summary>
    /// <c>true</c> after a transaction has reached a completed outcome
    /// (<see cref="UnitOfWorkTransactionOutcome.Committed"/>,
    /// <see cref="UnitOfWorkTransactionOutcome.CommitUncertain"/>,
    /// <see cref="UnitOfWorkTransactionOutcome.RolledBack"/>,
    /// <see cref="UnitOfWorkTransactionOutcome.RollbackFailed"/>) or after disposal,
    /// and <c>false</c> initially or while a transaction is active.
    /// </summary>
    bool IsCompleted { get; }

    /// <summary>
    /// Authoritative transaction lifecycle outcome synchronized with the unit of work's internal
    /// state machine and preserved across disposal (<c>DEC-P101A-06</c> Option B).
    /// </summary>
    UnitOfWorkTransactionOutcome LastTransactionOutcome { get; }

    Task BeginImmediateAsync(CancellationToken cancellationToken = default);

    Task CommitAsync(CancellationToken cancellationToken = default);

    Task RollbackAsync(CancellationToken cancellationToken = default);
}
