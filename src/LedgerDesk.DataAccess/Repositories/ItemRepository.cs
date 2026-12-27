using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Domain.Common;
using LedgerDesk.Domain.Numeric;
using LedgerDesk.Persistence.Mapping;
using LedgerDesk.Persistence.Transactions;

namespace LedgerDesk.DataAccess.Repositories;

/// <summary>
/// Aggregate Dapper-backed repository owning <c>items</c> and <c>item_unit_conversions</c>
/// (<c>DEC-P93B3-01</c>, <c>DEC-P93B3-03</c>, <c>DEC-P93B3-04</c>, <c>PO-3</c>).
/// </summary>
public sealed class ItemRepository : IItemRepository
{
    private const string ItemSelectColumns = """
        SELECT
            item_id                             AS ItemId,
            sku                                 AS Sku,
            item_name                           AS ItemName,
            item_type                           AS ItemType,
            category_id                         AS CategoryId,
            hsn_sac_code                        AS HsnSacCode,
            base_unit_id                        AS BaseUnitId,
            sale_price_money_scaled             AS SalePrice,
            sale_tax_inclusive                  AS SaleTaxInclusive,
            purchase_price_money_scaled         AS PurchasePrice,
            purchase_tax_inclusive              AS PurchaseTaxInclusive,
            mrp_money_scaled                    AS Mrp,
            tax_calculation_mode                AS TaxCalculationMode,
            default_tax_rate_id                 AS DefaultTaxRateId,
            opening_quantity_scaled             AS OpeningQuantity,
            opening_unit_cost_money_scaled      AS OpeningUnitCost,
            min_stock_quantity_scaled           AS MinStockQuantity,
            cached_stock_quantity_scaled        AS CachedStockQuantity,
            is_active                           AS IsActive,
            created_at                          AS CreatedAtUtc,
            updated_at                          AS UpdatedAtUtc
        FROM items
        """;

    private const string ConversionSelectColumns = """
        SELECT
            conversion_id           AS ConversionId,
            item_id                 AS ItemId,
            secondary_unit_id       AS SecondaryUnitId,
            conversion_rate_scaled  AS ConversionRateScaled
        FROM item_unit_conversions
        """;

    private const string SelectItemByIdSql = ItemSelectColumns + "\nWHERE item_id = @ItemId;";
    private const string SelectItemBySkuSql = ItemSelectColumns + "\nWHERE sku = @Sku;";

    private const string SelectAllItemsActiveOnlySql = ItemSelectColumns + "\n" + """
        WHERE is_active = 1
        ORDER BY item_name ASC, item_id ASC;
        """;

    private const string SelectAllItemsIncludingInactiveSql = ItemSelectColumns + "\n" + """
        ORDER BY item_name ASC, item_id ASC;
        """;

    private const string SelectItemsUncategorizedActiveOnlySql = ItemSelectColumns + "\n" + """
        WHERE category_id IS NULL
          AND is_active = 1
        ORDER BY item_name ASC, item_id ASC;
        """;

    private const string SelectItemsUncategorizedIncludingInactiveSql = ItemSelectColumns + "\n" + """
        WHERE category_id IS NULL
        ORDER BY item_name ASC, item_id ASC;
        """;

    private const string SelectItemsByCategoryActiveOnlySql = ItemSelectColumns + "\n" + """
        WHERE category_id = @CategoryId
          AND is_active = 1
        ORDER BY item_name ASC, item_id ASC;
        """;

    private const string SelectItemsByCategoryIncludingInactiveSql = ItemSelectColumns + "\n" + """
        WHERE category_id = @CategoryId
        ORDER BY item_name ASC, item_id ASC;
        """;

    private const string SelectConversionsByItemSql = ConversionSelectColumns + "\n" + """
        WHERE item_id = @ItemId
        ORDER BY secondary_unit_id ASC, conversion_id ASC;
        """;

    private const string SelectItemBaseUnitIdSql = """
        SELECT base_unit_id
        FROM items
        WHERE item_id = @ItemId;
        """;

    private const string HasAnyConversionForItemSql = """
        SELECT 1
        FROM item_unit_conversions
        WHERE item_id = @ItemId
        LIMIT 1;
        """;

    private const string InsertItemSql = """
        INSERT INTO items (
            sku,
            item_name,
            item_type,
            category_id,
            hsn_sac_code,
            base_unit_id,
            sale_price_money_scaled,
            sale_tax_inclusive,
            purchase_price_money_scaled,
            purchase_tax_inclusive,
            mrp_money_scaled,
            tax_calculation_mode,
            default_tax_rate_id,
            opening_quantity_scaled,
            opening_unit_cost_money_scaled,
            min_stock_quantity_scaled,
            cached_stock_quantity_scaled,
            is_active,
            created_at,
            updated_at
        )
        VALUES (
            @Sku,
            @ItemName,
            @ItemType,
            @CategoryId,
            @HsnSacCode,
            @BaseUnitId,
            @SalePrice,
            @SaleTaxInclusive,
            @PurchasePrice,
            @PurchaseTaxInclusive,
            @Mrp,
            @TaxCalculationMode,
            @DefaultTaxRateId,
            @OpeningQuantity,
            @OpeningUnitCost,
            @MinStockQuantity,
            @CachedStockQuantity,
            @IsActive,
            @CreatedAtUtc,
            @UpdatedAtUtc
        );
        SELECT last_insert_rowid();
        """;

    // Preserves created_at and cached_stock_quantity_scaled.
    private const string UpdateItemSql = """
        UPDATE items
        SET
            sku                             = @Sku,
            item_name                       = @ItemName,
            item_type                       = @ItemType,
            category_id                     = @CategoryId,
            hsn_sac_code                    = @HsnSacCode,
            base_unit_id                    = @BaseUnitId,
            sale_price_money_scaled         = @SalePrice,
            sale_tax_inclusive              = @SaleTaxInclusive,
            purchase_price_money_scaled     = @PurchasePrice,
            purchase_tax_inclusive          = @PurchaseTaxInclusive,
            mrp_money_scaled                = @Mrp,
            tax_calculation_mode            = @TaxCalculationMode,
            default_tax_rate_id             = @DefaultTaxRateId,
            opening_quantity_scaled         = @OpeningQuantity,
            opening_unit_cost_money_scaled  = @OpeningUnitCost,
            min_stock_quantity_scaled       = @MinStockQuantity,
            is_active                       = @IsActive,
            updated_at                      = @UpdatedAtUtc
        WHERE item_id = @ItemId;
        """;

    private const string UpdateItemBaseUnitSql = """
        UPDATE items
        SET
            base_unit_id    = @NewBaseUnitId,
            updated_at      = @UpdatedAtUtc
        WHERE item_id = @ItemId;
        """;

    private const string UpdateCachedStockSql = """
        UPDATE items
        SET
            cached_stock_quantity_scaled    = @CachedStockQuantity,
            updated_at                      = @UpdatedAtUtc
        WHERE item_id = @ItemId;
        """;

    private const string SetActiveSql = """
        UPDATE items
        SET
            is_active   = @IsActive,
            updated_at  = @UpdatedAtUtc
        WHERE item_id = @ItemId;
        """;

    private const string DeleteItemSql = """
        DELETE FROM items
        WHERE item_id = @ItemId;
        """;

    private const string InsertConversionSql = """
        INSERT INTO item_unit_conversions (
            item_id,
            secondary_unit_id,
            conversion_rate_scaled
        )
        VALUES (
            @ItemId,
            @SecondaryUnitId,
            @ConversionRateScaled
        );
        SELECT last_insert_rowid();
        """;

    private const string UpsertConversionSql = """
        INSERT INTO item_unit_conversions (
            item_id,
            secondary_unit_id,
            conversion_rate_scaled
        )
        VALUES (
            @ItemId,
            @SecondaryUnitId,
            @ConversionRateScaled
        )
        ON CONFLICT(item_id, secondary_unit_id) DO UPDATE SET
            conversion_rate_scaled = excluded.conversion_rate_scaled;
        SELECT conversion_id
        FROM item_unit_conversions
        WHERE item_id = @ItemId
          AND secondary_unit_id = @SecondaryUnitId;
        """;

    private const string DeleteSingleConversionSql = """
        DELETE FROM item_unit_conversions
        WHERE item_id = @ItemId
          AND secondary_unit_id = @SecondaryUnitId;
        """;

    private const string DeleteAllConversionsForItemSql = """
        DELETE FROM item_unit_conversions
        WHERE item_id = @ItemId;
        """;

    private readonly SqliteUnitOfWorkFactory _unitOfWorkFactory;

    public ItemRepository(SqliteUnitOfWorkFactory unitOfWorkFactory)
    {
        _unitOfWorkFactory = Guard.NotNull(unitOfWorkFactory);
        DapperRepositoryHelper.EnsureTypeHandlersRegistered();
    }

    public Task<long> CreateAsync(
        IUnitOfWork unitOfWork,
        ItemRecord item,
        CancellationToken cancellationToken = default)
    {
        ValidateItem(item);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Item.Create",
            requireActiveTransaction: true,
            (ctx, ct) => DapperRepositoryHelper.ExecuteScalarAsync<long>(
                ctx.Connection,
                ctx.Transaction,
                InsertItemSql,
                item,
                ct),
            cancellationToken);
    }

    public Task<bool> UpdateAsync(
        IUnitOfWork unitOfWork,
        ItemRecord item,
        CancellationToken cancellationToken = default)
    {
        ValidateItem(item);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Item.Update",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (item.ItemId <= 0L)
                {
                    return false;
                }

                long? existingBaseUnitId = await DapperRepositoryHelper.ExecuteScalarAsync<long?>(
                    ctx.Connection,
                    ctx.Transaction,
                    SelectItemBaseUnitIdSql,
                    new { ItemId = item.ItemId },
                    ct).ConfigureAwait(false);

                if (!existingBaseUnitId.HasValue)
                {
                    return false;
                }

                // PO-3: Reject ordinary base-unit change when any unit conversions exist.
                if (existingBaseUnitId.Value != item.BaseUnitId)
                {
                    long? hasConversions = await DapperRepositoryHelper.ExecuteScalarAsync<long?>(
                        ctx.Connection,
                        ctx.Transaction,
                        HasAnyConversionForItemSql,
                        new { ItemId = item.ItemId },
                        ct).ConfigureAwait(false);

                    if (hasConversions.HasValue)
                    {
                        throw new InvalidOperationException(
                            "Cannot change item base_unit_id via UpdateAsync while unit conversions exist; use ChangeBaseUnitWithConversionsAsync.");
                    }
                }

                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    UpdateItemSql,
                    item,
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<bool> ChangeBaseUnitWithConversionsAsync(
        IUnitOfWork unitOfWork,
        long itemId,
        long newBaseUnitId,
        IReadOnlyList<ItemUnitConversionReplacement> replacementConversions,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(replacementConversions);

        if (newBaseUnitId <= 0L)
        {
            throw new ArgumentOutOfRangeException(
                nameof(newBaseUnitId),
                newBaseUnitId,
                "New base_unit_id must be a positive identifier.");
        }

        // Validate every replacement entry upfront before any SQL write so failure leaves zero partial mutations.
        HashSet<long> seenSecondaryUnitIds = [];
        for (int i = 0; i < replacementConversions.Count; i++)
        {
            ItemUnitConversionReplacement replacement = Guard.NotNull(replacementConversions[i]);

            if (replacement.SecondaryUnitId <= 0L)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(replacementConversions),
                    replacement.SecondaryUnitId,
                    "Replacement SecondaryUnitId must be a positive identifier.");
            }

            if (replacement.SecondaryUnitId == newBaseUnitId)
            {
                throw new InvalidOperationException(
                    "Replacement conversion SecondaryUnitId cannot equal the item's new base_unit_id.");
            }

            if (!seenSecondaryUnitIds.Add(replacement.SecondaryUnitId))
            {
                throw new InvalidOperationException(
                    "Replacement conversions cannot contain duplicate SecondaryUnitId entries.");
            }

            ValidateConversionRateScaled(replacement.ConversionRateScaled);
        }

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Item.ChangeBaseUnitWithConversions",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (itemId <= 0L)
                {
                    return false;
                }

                long? existingBaseUnitId = await DapperRepositoryHelper.ExecuteScalarAsync<long?>(
                    ctx.Connection,
                    ctx.Transaction,
                    SelectItemBaseUnitIdSql,
                    new { ItemId = itemId },
                    ct).ConfigureAwait(false);

                if (!existingBaseUnitId.HasValue)
                {
                    return false;
                }

                // Atomic removal of existing conversions, base-unit update, and explicit replacement inserts
                // strictly scoped to @ItemId inside the caller's active BEGIN IMMEDIATE transaction (PO-3).
                await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    DeleteAllConversionsForItemSql,
                    new { ItemId = itemId },
                    ct).ConfigureAwait(false);

                int updated = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    UpdateItemBaseUnitSql,
                    new
                    {
                        ItemId = itemId,
                        NewBaseUnitId = newBaseUnitId,
                        UpdatedAtUtc = updatedAtUtc
                    },
                    ct).ConfigureAwait(false);

                if (updated != 1)
                {
                    return false;
                }

                foreach (ItemUnitConversionReplacement replacement in replacementConversions)
                {
                    await DapperRepositoryHelper.ExecuteScalarAsync<long>(
                        ctx.Connection,
                        ctx.Transaction,
                        InsertConversionSql,
                        new
                        {
                            ItemId = itemId,
                            SecondaryUnitId = replacement.SecondaryUnitId,
                            ConversionRateScaled = replacement.ConversionRateScaled
                        },
                        ct).ConfigureAwait(false);
                }

                return true;
            },
            cancellationToken);
    }

    public Task<bool> UpdateCachedStockQuantityAsync(
        IUnitOfWork unitOfWork,
        long itemId,
        Quantity cachedStockQuantity,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Item.UpdateCachedStockQuantity",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    UpdateCachedStockSql,
                    new
                    {
                        ItemId = itemId,
                        CachedStockQuantity = cachedStockQuantity,
                        UpdatedAtUtc = updatedAtUtc
                    },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<bool> SetActiveAsync(
        IUnitOfWork unitOfWork,
        long itemId,
        bool isActive,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Item.SetActive",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    SetActiveSql,
                    new
                    {
                        ItemId = itemId,
                        IsActive = isActive,
                        UpdatedAtUtc = updatedAtUtc
                    },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<bool> DeleteIfUnreferencedAsync(
        IUnitOfWork unitOfWork,
        long itemId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Item.DeleteIfUnreferenced",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    DeleteItemSql,
                    new { ItemId = itemId },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<long> AddUnitConversionAsync(
        IUnitOfWork unitOfWork,
        ItemUnitConversionRecord conversion,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(conversion);
        ValidateConversionRateScaled(conversion.ConversionRateScaled);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Item.AddUnitConversion",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                await EnsureSecondaryUnitDiffersFromBaseUnitAsync(
                    ctx,
                    conversion.ItemId,
                    conversion.SecondaryUnitId,
                    ct).ConfigureAwait(false);

                return await DapperRepositoryHelper.ExecuteScalarAsync<long>(
                    ctx.Connection,
                    ctx.Transaction,
                    InsertConversionSql,
                    conversion,
                    ct).ConfigureAwait(false);
            },
            cancellationToken);
    }

    public Task<long> UpsertUnitConversionAsync(
        IUnitOfWork unitOfWork,
        ItemUnitConversionRecord conversion,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(conversion);
        ValidateConversionRateScaled(conversion.ConversionRateScaled);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Item.UpsertUnitConversion",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                await EnsureSecondaryUnitDiffersFromBaseUnitAsync(
                    ctx,
                    conversion.ItemId,
                    conversion.SecondaryUnitId,
                    ct).ConfigureAwait(false);

                return await DapperRepositoryHelper.ExecuteScalarAsync<long>(
                    ctx.Connection,
                    ctx.Transaction,
                    UpsertConversionSql,
                    conversion,
                    ct).ConfigureAwait(false);
            },
            cancellationToken);
    }

    public Task<bool> DeleteUnitConversionAsync(
        IUnitOfWork unitOfWork,
        long itemId,
        long secondaryUnitId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Item.DeleteUnitConversion",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    DeleteSingleConversionSql,
                    new
                    {
                        ItemId = itemId,
                        SecondaryUnitId = secondaryUnitId
                    },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<ItemRecord?> GetByIdAsync(
        string companyId,
        long itemId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "Item.GetById",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<ItemRecord>(
                conn,
                transaction: null,
                SelectItemByIdSql,
                new { ItemId = itemId },
                ct),
            cancellationToken);
    }

    public Task<ItemRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long itemId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Item.GetById",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<ItemRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectItemByIdSql,
                new { ItemId = itemId },
                ct),
            cancellationToken);
    }

    public Task<ItemAggregateRecord?> GetAggregateByIdAsync(
        string companyId,
        long itemId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "Item.GetAggregateById",
            async (conn, ct) =>
            {
                ItemRecord? item = await DapperRepositoryHelper.QuerySingleOrDefaultAsync<ItemRecord>(
                    conn,
                    transaction: null,
                    SelectItemByIdSql,
                    new { ItemId = itemId },
                    ct).ConfigureAwait(false);

                if (item is null)
                {
                    return null;
                }

                IReadOnlyList<ItemUnitConversionRecord> conversions = await DapperRepositoryHelper.QueryListAsync<ItemUnitConversionRecord>(
                    conn,
                    transaction: null,
                    SelectConversionsByItemSql,
                    new { ItemId = itemId },
                    ct).ConfigureAwait(false);

                return new ItemAggregateRecord(item, conversions);
            },
            cancellationToken);
    }

    public Task<ItemAggregateRecord?> GetAggregateByIdAsync(
        IUnitOfWork unitOfWork,
        long itemId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Item.GetAggregateById",
            requireActiveTransaction: false,
            async (ctx, ct) =>
            {
                ItemRecord? item = await DapperRepositoryHelper.QuerySingleOrDefaultAsync<ItemRecord>(
                    ctx.Connection,
                    ctx.Transaction,
                    SelectItemByIdSql,
                    new { ItemId = itemId },
                    ct).ConfigureAwait(false);

                if (item is null)
                {
                    return null;
                }

                IReadOnlyList<ItemUnitConversionRecord> conversions = await DapperRepositoryHelper.QueryListAsync<ItemUnitConversionRecord>(
                    ctx.Connection,
                    ctx.Transaction,
                    SelectConversionsByItemSql,
                    new { ItemId = itemId },
                    ct).ConfigureAwait(false);

                return new ItemAggregateRecord(item, conversions);
            },
            cancellationToken);
    }

    public Task<ItemRecord?> GetBySkuAsync(
        string companyId,
        string sku,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNullOrWhiteSpace(sku);

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "Item.GetBySku",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<ItemRecord>(
                conn,
                transaction: null,
                SelectItemBySkuSql,
                new { Sku = sku },
                ct),
            cancellationToken);
    }

    public Task<ItemRecord?> GetBySkuAsync(
        IUnitOfWork unitOfWork,
        string sku,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNullOrWhiteSpace(sku);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Item.GetBySku",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<ItemRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectItemBySkuSql,
                new { Sku = sku },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<ItemRecord>> ListAllAsync(
        string companyId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        string sql = includeInactive ? SelectAllItemsIncludingInactiveSql : SelectAllItemsActiveOnlySql;

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "Item.ListAll",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<ItemRecord>(
                conn,
                transaction: null,
                sql,
                parameters: null,
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<ItemRecord>> ListAllAsync(
        IUnitOfWork unitOfWork,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        string sql = includeInactive ? SelectAllItemsIncludingInactiveSql : SelectAllItemsActiveOnlySql;

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Item.ListAll",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<ItemRecord>(
                ctx.Connection,
                ctx.Transaction,
                sql,
                parameters: null,
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<ItemRecord>> ListByCategoryAsync(
        string companyId,
        long? categoryId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        string sql = SelectItemsByCategorySql(categoryId, includeInactive);
        object? parameters = categoryId.HasValue ? new { CategoryId = categoryId.Value } : null;

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "Item.ListByCategory",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<ItemRecord>(
                conn,
                transaction: null,
                sql,
                parameters,
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<ItemRecord>> ListByCategoryAsync(
        IUnitOfWork unitOfWork,
        long? categoryId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        string sql = SelectItemsByCategorySql(categoryId, includeInactive);
        object? parameters = categoryId.HasValue ? new { CategoryId = categoryId.Value } : null;

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Item.ListByCategory",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<ItemRecord>(
                ctx.Connection,
                ctx.Transaction,
                sql,
                parameters,
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<ItemUnitConversionRecord>> ListUnitConversionsAsync(
        string companyId,
        long itemId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "Item.ListUnitConversions",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<ItemUnitConversionRecord>(
                conn,
                transaction: null,
                SelectConversionsByItemSql,
                new { ItemId = itemId },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<ItemUnitConversionRecord>> ListUnitConversionsAsync(
        IUnitOfWork unitOfWork,
        long itemId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Item.ListUnitConversions",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<ItemUnitConversionRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectConversionsByItemSql,
                new { ItemId = itemId },
                ct),
            cancellationToken);
    }

    private static async Task EnsureSecondaryUnitDiffersFromBaseUnitAsync(
        ISqliteTransactionContext ctx,
        long itemId,
        long secondaryUnitId,
        CancellationToken ct)
    {
        long? baseUnitId = await DapperRepositoryHelper.ExecuteScalarAsync<long?>(
            ctx.Connection,
            ctx.Transaction,
            SelectItemBaseUnitIdSql,
            new { ItemId = itemId },
            ct).ConfigureAwait(false);

        if (baseUnitId.HasValue && baseUnitId.Value == secondaryUnitId)
        {
            throw new InvalidOperationException(
                "Secondary unit cannot be the same as the item's base unit.");
        }
    }

    private static void ValidateConversionRateScaled(long conversionRateScaled)
    {
        if (conversionRateScaled <= 0L)
        {
            throw new ArgumentOutOfRangeException(
                nameof(conversionRateScaled),
                conversionRateScaled,
                "ConversionRateScaled (scale 10,000) must be strictly greater than zero.");
        }
    }

    private static void ValidateItem(ItemRecord item)
    {
        Guard.NotNull(item);
        _ = SqlEnumCodec.ToSql(item.ItemType);
        _ = SqlEnumCodec.ToSql(item.TaxCalculationMode);
    }

    private static string SelectItemsByCategorySql(long? categoryId, bool includeInactive)
    {
        return (categoryId.HasValue, includeInactive) switch
        {
            (false, false) => SelectItemsUncategorizedActiveOnlySql,
            (false, true) => SelectItemsUncategorizedIncludingInactiveSql,
            (true, false) => SelectItemsByCategoryActiveOnlySql,
            (true, true) => SelectItemsByCategoryIncludingInactiveSql
        };
    }
}

