namespace LedgerDesk.Application.Abstractions.Repositories;

/// <summary>
/// Immutable persistence record for a row in <c>expense_categories</c>.
/// </summary>
public sealed record ExpenseCategoryRecord
{
    public long ExpenseCategoryId { get; init; }

    public required string CategoryName { get; init; }

    public required long AccountId { get; init; }

    public bool IsDirectExpense { get; init; }

    public bool IsActive { get; init; } = true;
}

/// <summary>
/// Repository contract for <c>expense_categories</c> in a company SQLite database.
/// </summary>
public interface IExpenseCategoryRepository : IRepository
{
    Task<long> CreateAsync(
        IUnitOfWork unitOfWork,
        ExpenseCategoryRecord category,
        CancellationToken cancellationToken = default);

    Task<bool> UpdateAsync(
        IUnitOfWork unitOfWork,
        ExpenseCategoryRecord category,
        CancellationToken cancellationToken = default);

    Task<bool> SetActiveAsync(
        IUnitOfWork unitOfWork,
        long expenseCategoryId,
        bool isActive,
        CancellationToken cancellationToken = default);

    Task<ExpenseCategoryRecord?> GetByIdAsync(
        string companyId,
        long expenseCategoryId,
        CancellationToken cancellationToken = default);

    Task<ExpenseCategoryRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long expenseCategoryId,
        CancellationToken cancellationToken = default);

    Task<ExpenseCategoryRecord?> GetByNameAsync(
        string companyId,
        string categoryName,
        CancellationToken cancellationToken = default);

    Task<ExpenseCategoryRecord?> GetByNameAsync(
        IUnitOfWork unitOfWork,
        string categoryName,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ExpenseCategoryRecord>> ListAllAsync(
        string companyId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ExpenseCategoryRecord>> ListAllAsync(
        IUnitOfWork unitOfWork,
        bool includeInactive = false,
        CancellationToken cancellationToken = default);
}

