using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Transactions;

namespace LedgerDesk.DataAccess.Repositories;

/// <summary>
/// Dapper-backed repository for <c>expense_categories</c>.
/// </summary>
public sealed class ExpenseCategoryRepository : IExpenseCategoryRepository
{
    private const string SelectColumns = """
        SELECT
            expense_category_id AS ExpenseCategoryId,
            category_name       AS CategoryName,
            account_id          AS AccountId,
            is_direct_expense   AS IsDirectExpense,
            is_active           AS IsActive
        FROM expense_categories
        """;

    private const string SelectByIdSql = SelectColumns + " WHERE expense_category_id = @ExpenseCategoryId;";
    private const string SelectByNameSql = SelectColumns + " WHERE category_name = @CategoryName;";

    private const string SelectAllActiveOnlySql = SelectColumns + "\n" + """
        WHERE is_active = 1
        ORDER BY category_name ASC, expense_category_id ASC;
        """;

    private const string SelectAllIncludingInactiveSql = SelectColumns + "\n" + """
        ORDER BY category_name ASC, expense_category_id ASC;
        """;

    private const string InsertSql = """
        INSERT INTO expense_categories (
            category_name,
            account_id,
            is_direct_expense,
            is_active
        )
        VALUES (
            @CategoryName,
            @AccountId,
            @IsDirectExpense,
            @IsActive
        );
        SELECT last_insert_rowid();
        """;

    private const string UpdateSql = """
        UPDATE expense_categories
        SET
            category_name       = @CategoryName,
            account_id          = @AccountId,
            is_direct_expense   = @IsDirectExpense,
            is_active           = @IsActive
        WHERE expense_category_id = @ExpenseCategoryId;
        """;

    private const string SetActiveSql = """
        UPDATE expense_categories
        SET is_active = @IsActive
        WHERE expense_category_id = @ExpenseCategoryId;
        """;

    private readonly SqliteUnitOfWorkFactory _unitOfWorkFactory;

    public ExpenseCategoryRepository(SqliteUnitOfWorkFactory unitOfWorkFactory)
    {
        _unitOfWorkFactory = Guard.NotNull(unitOfWorkFactory);
        DapperRepositoryHelper.EnsureTypeHandlersRegistered();
    }

    public Task<long> CreateAsync(
        IUnitOfWork unitOfWork,
        ExpenseCategoryRecord category,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(category);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "ExpenseCategory.Create",
            requireActiveTransaction: true,
            (ctx, ct) => DapperRepositoryHelper.ExecuteScalarAsync<long>(
                ctx.Connection,
                ctx.Transaction,
                InsertSql,
                category,
                ct),
            cancellationToken);
    }

    public Task<bool> UpdateAsync(
        IUnitOfWork unitOfWork,
        ExpenseCategoryRecord category,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(category);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "ExpenseCategory.Update",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    UpdateSql,
                    category,
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<bool> SetActiveAsync(
        IUnitOfWork unitOfWork,
        long expenseCategoryId,
        bool isActive,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "ExpenseCategory.SetActive",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    SetActiveSql,
                    new
                    {
                        ExpenseCategoryId = expenseCategoryId,
                        IsActive = isActive
                    },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<ExpenseCategoryRecord?> GetByIdAsync(
        string companyId,
        long expenseCategoryId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "ExpenseCategory.GetById",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<ExpenseCategoryRecord>(
                conn,
                transaction: null,
                SelectByIdSql,
                new { ExpenseCategoryId = expenseCategoryId },
                ct),
            cancellationToken);
    }

    public Task<ExpenseCategoryRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long expenseCategoryId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "ExpenseCategory.GetById",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<ExpenseCategoryRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectByIdSql,
                new { ExpenseCategoryId = expenseCategoryId },
                ct),
            cancellationToken);
    }

    public Task<ExpenseCategoryRecord?> GetByNameAsync(
        string companyId,
        string categoryName,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNullOrWhiteSpace(categoryName);

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "ExpenseCategory.GetByName",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<ExpenseCategoryRecord>(
                conn,
                transaction: null,
                SelectByNameSql,
                new { CategoryName = categoryName },
                ct),
            cancellationToken);
    }

    public Task<ExpenseCategoryRecord?> GetByNameAsync(
        IUnitOfWork unitOfWork,
        string categoryName,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNullOrWhiteSpace(categoryName);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "ExpenseCategory.GetByName",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<ExpenseCategoryRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectByNameSql,
                new { CategoryName = categoryName },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<ExpenseCategoryRecord>> ListAllAsync(
        string companyId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        string sql = includeInactive ? SelectAllIncludingInactiveSql : SelectAllActiveOnlySql;

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "ExpenseCategory.ListAll",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<ExpenseCategoryRecord>(
                conn,
                transaction: null,
                sql,
                parameters: null,
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<ExpenseCategoryRecord>> ListAllAsync(
        IUnitOfWork unitOfWork,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        string sql = includeInactive ? SelectAllIncludingInactiveSql : SelectAllActiveOnlySql;

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "ExpenseCategory.ListAll",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<ExpenseCategoryRecord>(
                ctx.Connection,
                ctx.Transaction,
                sql,
                parameters: null,
                ct),
            cancellationToken);
    }
}

