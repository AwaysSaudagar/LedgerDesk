using LedgerDesk.Domain.Accounting;

namespace LedgerDesk.Application.Abstractions.Repositories;

/// <summary>
/// Immutable persistence record for a Chart of Accounts row in <c>accounts</c>.
/// </summary>
public sealed record AccountRecord
{
    public long AccountId { get; init; }

    public required string AccountCode { get; init; }

    public required string AccountName { get; init; }

    public long? ParentAccountId { get; init; }

    public required AccountClass AccountClass { get; init; }

    public required string AccountSubType { get; init; }

    public required AccountNormalSide NormalSide { get; init; }

    public bool IsSystem { get; init; }

    public bool IsActive { get; init; } = true;

    public required DateTimeOffset CreatedAtUtc { get; init; }

    public required DateTimeOffset UpdatedAtUtc { get; init; }
}

/// <summary>
/// Repository contract for the Chart of Accounts hierarchy (<c>accounts</c>) in a company SQLite database.
/// </summary>
public interface IAccountRepository : IRepository
{
    Task<long> CreateAsync(
        IUnitOfWork unitOfWork,
        AccountRecord account,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates an account inside the caller's active transaction, enforcing structural self-parent
    /// and multi-hop ancestor cycle prevention in the same transaction before modifying the row.
    /// </summary>
    Task<bool> UpdateAsync(
        IUnitOfWork unitOfWork,
        AccountRecord account,
        CancellationToken cancellationToken = default);

    Task<bool> SetActiveAsync(
        IUnitOfWork unitOfWork,
        long accountId,
        bool isActive,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default);

    Task<AccountRecord?> GetByIdAsync(
        string companyId,
        long accountId,
        CancellationToken cancellationToken = default);

    Task<AccountRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long accountId,
        CancellationToken cancellationToken = default);

    Task<AccountRecord?> GetByCodeAsync(
        string companyId,
        string accountCode,
        CancellationToken cancellationToken = default);

    Task<AccountRecord?> GetByCodeAsync(
        IUnitOfWork unitOfWork,
        string accountCode,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AccountRecord>> ListAllAsync(
        string companyId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AccountRecord>> ListAllAsync(
        IUnitOfWork unitOfWork,
        bool includeInactive = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AccountRecord>> ListByClassAsync(
        string companyId,
        AccountClass accountClass,
        bool includeInactive = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AccountRecord>> ListByClassAsync(
        IUnitOfWork unitOfWork,
        AccountClass accountClass,
        bool includeInactive = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AccountRecord>> ListChildrenAsync(
        string companyId,
        long? parentAccountId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AccountRecord>> ListChildrenAsync(
        IUnitOfWork unitOfWork,
        long? parentAccountId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default);
}

