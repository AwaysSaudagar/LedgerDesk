using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Transactions;

namespace LedgerDesk.DataAccess.Repositories;

/// <summary>
/// Dapper-backed repository for <c>item_categories</c> with same-transaction self-parent
/// and recursive SQL CTE circular-hierarchy prevention (<c>DEC-P93B3-01</c>, <c>DEC-P93B3-04</c>).
/// </summary>
public sealed class ItemCategoryRepository : IItemCategoryRepository
{
    private const string SelectColumns = """
        SELECT
            category_id         AS CategoryId,
            category_name       AS CategoryName,
            parent_category_id  AS ParentCategoryId,
            is_active           AS IsActive
        FROM item_categories
        """;

    private const string SelectByIdSql = SelectColumns + "\nWHERE category_id = @CategoryId;";
    private const string SelectByNameSql = SelectColumns + "\nWHERE category_name = @CategoryName;";

    private const string SelectAllActiveOnlySql = SelectColumns + "\n" + """
        WHERE is_active = 1
        ORDER BY category_name ASC, category_id ASC;
        """;

    private const string SelectAllIncludingInactiveSql = SelectColumns + "\n" + """
        ORDER BY category_name ASC, category_id ASC;
        """;

    private const string SelectRootChildrenActiveOnlySql = SelectColumns + "\n" + """
        WHERE parent_category_id IS NULL
          AND is_active = 1
        ORDER BY category_name ASC, category_id ASC;
        """;

    private const string SelectRootChildrenIncludingInactiveSql = SelectColumns + "\n" + """
        WHERE parent_category_id IS NULL
        ORDER BY category_name ASC, category_id ASC;
        """;

    private const string SelectChildrenActiveOnlySql = SelectColumns + "\n" + """
        WHERE parent_category_id = @ParentCategoryId
          AND is_active = 1
        ORDER BY category_name ASC, category_id ASC;
        """;

    private const string SelectChildrenIncludingInactiveSql = SelectColumns + "\n" + """
        WHERE parent_category_id = @ParentCategoryId
        ORDER BY category_name ASC, category_id ASC;
        """;

    private const string InsertSql = """
        INSERT INTO item_categories (
            category_name,
            parent_category_id,
            is_active
        )
        VALUES (
            @CategoryName,
            @ParentCategoryId,
            @IsActive
        );
        SELECT last_insert_rowid();
        """;

    private const string DetectCycleSql = """
        WITH RECURSIVE ancestors(category_id, parent_category_id) AS (
            SELECT category_id, parent_category_id
            FROM item_categories
            WHERE category_id = @CandidateParentId
            UNION ALL
            SELECT c.category_id, c.parent_category_id
            FROM item_categories c
            INNER JOIN ancestors anc ON c.category_id = anc.parent_category_id
            WHERE anc.parent_category_id IS NOT NULL
        )
        SELECT 1
        FROM ancestors
        WHERE category_id = @CategoryId
        LIMIT 1;
        """;

    private const string UpdateSql = """
        UPDATE item_categories
        SET
            category_name       = @CategoryName,
            parent_category_id  = @ParentCategoryId,
            is_active           = @IsActive
        WHERE category_id = @CategoryId;
        """;

    private const string SetActiveSql = """
        UPDATE item_categories
        SET is_active = @IsActive
        WHERE category_id = @CategoryId;
        """;

    private const string DeleteSql = """
        DELETE FROM item_categories
        WHERE category_id = @CategoryId;
        """;

    private readonly SqliteUnitOfWorkFactory _unitOfWorkFactory;

    public ItemCategoryRepository(SqliteUnitOfWorkFactory unitOfWorkFactory)
    {
        _unitOfWorkFactory = Guard.NotNull(unitOfWorkFactory);
        DapperRepositoryHelper.EnsureTypeHandlersRegistered();
    }

    public Task<long> CreateAsync(
        IUnitOfWork unitOfWork,
        ItemCategoryRecord category,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(category);
        Guard.NotNullOrWhiteSpace(category.CategoryName);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "ItemCategory.Create",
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
        ItemCategoryRecord category,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(category);
        Guard.NotNullOrWhiteSpace(category.CategoryName);

        if (category.ParentCategoryId.HasValue && category.ParentCategoryId.Value == category.CategoryId)
        {
            throw new InvalidOperationException(
                "Item category cannot be assigned as its own parent.");
        }

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "ItemCategory.Update",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (category.CategoryId <= 0L)
                {
                    return false;
                }

                // Validate hierarchy acyclicity inside the exact same active BEGIN IMMEDIATE transaction
                // as the UPDATE so concurrent writers cannot interleave and failures never mutate rows.
                if (category.ParentCategoryId.HasValue)
                {
                    long? cycleDetected = await DapperRepositoryHelper.ExecuteScalarAsync<long?>(
                        ctx.Connection,
                        ctx.Transaction,
                        DetectCycleSql,
                        new
                        {
                            CategoryId = category.CategoryId,
                            CandidateParentId = category.ParentCategoryId.Value
                        },
                        ct).ConfigureAwait(false);

                    if (cycleDetected.HasValue)
                    {
                        throw new InvalidOperationException(
                            "Updating parent_category_id would introduce a cycle in the item category hierarchy.");
                    }
                }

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
        long categoryId,
        bool isActive,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "ItemCategory.SetActive",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    SetActiveSql,
                    new
                    {
                        CategoryId = categoryId,
                        IsActive = isActive
                    },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<bool> DeleteIfUnreferencedAsync(
        IUnitOfWork unitOfWork,
        long categoryId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "ItemCategory.DeleteIfUnreferenced",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    DeleteSql,
                    new { CategoryId = categoryId },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<ItemCategoryRecord?> GetByIdAsync(
        string companyId,
        long categoryId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "ItemCategory.GetById",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<ItemCategoryRecord>(
                conn,
                transaction: null,
                SelectByIdSql,
                new { CategoryId = categoryId },
                ct),
            cancellationToken);
    }

    public Task<ItemCategoryRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long categoryId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "ItemCategory.GetById",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<ItemCategoryRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectByIdSql,
                new { CategoryId = categoryId },
                ct),
            cancellationToken);
    }

    public Task<ItemCategoryRecord?> GetByNameAsync(
        string companyId,
        string categoryName,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNullOrWhiteSpace(categoryName);

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "ItemCategory.GetByName",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<ItemCategoryRecord>(
                conn,
                transaction: null,
                SelectByNameSql,
                new { CategoryName = categoryName },
                ct),
            cancellationToken);
    }

    public Task<ItemCategoryRecord?> GetByNameAsync(
        IUnitOfWork unitOfWork,
        string categoryName,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNullOrWhiteSpace(categoryName);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "ItemCategory.GetByName",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<ItemCategoryRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectByNameSql,
                new { CategoryName = categoryName },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<ItemCategoryRecord>> ListAllAsync(
        string companyId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        string sql = includeInactive ? SelectAllIncludingInactiveSql : SelectAllActiveOnlySql;

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "ItemCategory.ListAll",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<ItemCategoryRecord>(
                conn,
                transaction: null,
                sql,
                parameters: null,
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<ItemCategoryRecord>> ListAllAsync(
        IUnitOfWork unitOfWork,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        string sql = includeInactive ? SelectAllIncludingInactiveSql : SelectAllActiveOnlySql;

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "ItemCategory.ListAll",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<ItemCategoryRecord>(
                ctx.Connection,
                ctx.Transaction,
                sql,
                parameters: null,
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<ItemCategoryRecord>> ListChildrenAsync(
        string companyId,
        long? parentCategoryId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        string sql = SelectChildrenSql(parentCategoryId, includeInactive);
        object? parameters = parentCategoryId.HasValue
            ? new { ParentCategoryId = parentCategoryId.Value }
            : null;

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "ItemCategory.ListChildren",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<ItemCategoryRecord>(
                conn,
                transaction: null,
                sql,
                parameters,
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<ItemCategoryRecord>> ListChildrenAsync(
        IUnitOfWork unitOfWork,
        long? parentCategoryId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        string sql = SelectChildrenSql(parentCategoryId, includeInactive);
        object? parameters = parentCategoryId.HasValue
            ? new { ParentCategoryId = parentCategoryId.Value }
            : null;

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "ItemCategory.ListChildren",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<ItemCategoryRecord>(
                ctx.Connection,
                ctx.Transaction,
                sql,
                parameters,
                ct),
            cancellationToken);
    }

    private static string SelectChildrenSql(long? parentCategoryId, bool includeInactive)
    {
        return (parentCategoryId.HasValue, includeInactive) switch
        {
            (false, false) => SelectRootChildrenActiveOnlySql,
            (false, true) => SelectRootChildrenIncludingInactiveSql,
            (true, false) => SelectChildrenActiveOnlySql,
            (true, true) => SelectChildrenIncludingInactiveSql
        };
    }
}

