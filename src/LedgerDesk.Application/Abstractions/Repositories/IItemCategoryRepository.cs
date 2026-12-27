namespace LedgerDesk.Application.Abstractions.Repositories;

/// <summary>
/// Immutable persistence record for a hierarchical category row in <c>item_categories</c>.
/// </summary>
public sealed record ItemCategoryRecord
{
    public long CategoryId { get; init; }

    public required string CategoryName { get; init; }

    public long? ParentCategoryId { get; init; }

    public bool IsActive { get; init; } = true;
}

/// <summary>
/// Repository contract for <c>item_categories</c> in a company SQLite database
/// (<c>DEC-P93B3-01</c>, <c>DEC-P93B3-04</c>).
/// </summary>
public interface IItemCategoryRepository : IRepository
{
    Task<long> CreateAsync(
        IUnitOfWork unitOfWork,
        ItemCategoryRecord category,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates an item category inside the caller's active transaction, enforcing self-parent
    /// and same-transaction recursive SQL CTE circular-hierarchy prevention before modifying the row.
    /// </summary>
    Task<bool> UpdateAsync(
        IUnitOfWork unitOfWork,
        ItemCategoryRecord category,
        CancellationToken cancellationToken = default);

    Task<bool> SetActiveAsync(
        IUnitOfWork unitOfWork,
        long categoryId,
        bool isActive,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteIfUnreferencedAsync(
        IUnitOfWork unitOfWork,
        long categoryId,
        CancellationToken cancellationToken = default);

    Task<ItemCategoryRecord?> GetByIdAsync(
        string companyId,
        long categoryId,
        CancellationToken cancellationToken = default);

    Task<ItemCategoryRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long categoryId,
        CancellationToken cancellationToken = default);

    Task<ItemCategoryRecord?> GetByNameAsync(
        string companyId,
        string categoryName,
        CancellationToken cancellationToken = default);

    Task<ItemCategoryRecord?> GetByNameAsync(
        IUnitOfWork unitOfWork,
        string categoryName,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ItemCategoryRecord>> ListAllAsync(
        string companyId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ItemCategoryRecord>> ListAllAsync(
        IUnitOfWork unitOfWork,
        bool includeInactive = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ItemCategoryRecord>> ListChildrenAsync(
        string companyId,
        long? parentCategoryId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ItemCategoryRecord>> ListChildrenAsync(
        IUnitOfWork unitOfWork,
        long? parentCategoryId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default);
}

