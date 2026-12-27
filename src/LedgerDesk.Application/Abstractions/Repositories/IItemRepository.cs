using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Application.Abstractions.Repositories;

/// <summary>
/// Immutable 21-column persistence record for a catalog row in <c>items</c>.
/// </summary>
public sealed record ItemRecord
{
    public long ItemId { get; init; }

    public string? Sku { get; init; }

    public required string ItemName { get; init; }

    public required ItemType ItemType { get; init; }

    public long? CategoryId { get; init; }

    public string? HsnSacCode { get; init; }

    public long BaseUnitId { get; init; }

    public Money SalePrice { get; init; } = Money.Zero;

    public bool SaleTaxInclusive { get; init; }

    public Money PurchasePrice { get; init; } = Money.Zero;

    public bool PurchaseTaxInclusive { get; init; }

    public Money Mrp { get; init; } = Money.Zero;

    public TaxCalculationMode TaxCalculationMode { get; init; } = TaxCalculationMode.ActualTax;

    public long? DefaultTaxRateId { get; init; }

    public Quantity OpeningQuantity { get; init; } = Quantity.Zero;

    public Money OpeningUnitCost { get; init; } = Money.Zero;

    public Quantity MinStockQuantity { get; init; } = Quantity.Zero;

    public Quantity CachedStockQuantity { get; init; } = Quantity.Zero;

    public bool IsActive { get; init; } = true;

    public required DateTimeOffset CreatedAtUtc { get; init; }

    public required DateTimeOffset UpdatedAtUtc { get; init; }
}

/// <summary>
/// Immutable persistence record for a unidirectional unit-conversion row in <c>item_unit_conversions</c>.
/// <see cref="ConversionRateScaled"/> uses canonical integer scale <c>10,000</c> (<c>1.0000 = 10,000</c>),
/// strictly greater than zero (<c>DEC-P93B3-03</c>, <c>UQ-P93B3-01</c>).
/// </summary>
public sealed record ItemUnitConversionRecord
{
    public long ConversionId { get; init; }

    public long ItemId { get; init; }

    public long SecondaryUnitId { get; init; }

    /// <summary>
    /// Strictly positive (<c>1..long.MaxValue</c>) conversion factor at scale <c>10,000</c>
    /// expressing how many base units equal 1 secondary unit.
    /// </summary>
    public long ConversionRateScaled { get; init; }
}

/// <summary>
/// Explicit replacement conversion entry for <see cref="IItemRepository.ChangeBaseUnitWithConversionsAsync"/>.
/// Intentionally omits <c>ItemId</c> so callers can never pass a wildcard or cross-item override (<c>PO-3</c>).
/// </summary>
public sealed record ItemUnitConversionReplacement(
    long SecondaryUnitId,
    long ConversionRateScaled);

/// <summary>
/// Aggregate view combining an <see cref="ItemRecord"/> with its ordered <see cref="ItemUnitConversionRecord"/> rows.
/// </summary>
public sealed record ItemAggregateRecord(
    ItemRecord Item,
    IReadOnlyList<ItemUnitConversionRecord> UnitConversions);

/// <summary>
/// Aggregate repository contract owning <c>items</c> and <c>item_unit_conversions</c> in a company SQLite database
/// (<c>DEC-P93B3-01</c>, <c>DEC-P93B3-03</c>, <c>DEC-P93B3-04</c>, <c>PO-3</c>).
/// </summary>
public interface IItemRepository : IRepository
{
    Task<long> CreateAsync(
        IUnitOfWork unitOfWork,
        ItemRecord item,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates an item inside the caller's active transaction, preserving <c>created_at</c> and
    /// <c>cached_stock_quantity_scaled</c>. Rejects changing <c>base_unit_id</c> whenever any unit
    /// conversions exist for the item (<c>PO-3</c>).
    /// </summary>
    Task<bool> UpdateAsync(
        IUnitOfWork unitOfWork,
        ItemRecord item,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically changes an item's <c>base_unit_id</c> and removes or replaces all of its unit conversions
    /// inside the caller's active <c>BEGIN IMMEDIATE</c> transaction (<c>PO-3</c>).
    /// Validates all replacement entries upfront (no self-unit conversion, no duplicates, strictly positive
    /// <c>ConversionRateScaled</c>) and performs zero historical stock or accounting recalculation.
    /// </summary>
    Task<bool> ChangeBaseUnitWithConversionsAsync(
        IUnitOfWork unitOfWork,
        long itemId,
        long newBaseUnitId,
        IReadOnlyList<ItemUnitConversionReplacement> replacementConversions,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default);

    Task<bool> UpdateCachedStockQuantityAsync(
        IUnitOfWork unitOfWork,
        long itemId,
        Quantity cachedStockQuantity,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default);

    Task<bool> SetActiveAsync(
        IUnitOfWork unitOfWork,
        long itemId,
        bool isActive,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteIfUnreferencedAsync(
        IUnitOfWork unitOfWork,
        long itemId,
        CancellationToken cancellationToken = default);

    Task<long> AddUnitConversionAsync(
        IUnitOfWork unitOfWork,
        ItemUnitConversionRecord conversion,
        CancellationToken cancellationToken = default);

    Task<long> UpsertUnitConversionAsync(
        IUnitOfWork unitOfWork,
        ItemUnitConversionRecord conversion,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteUnitConversionAsync(
        IUnitOfWork unitOfWork,
        long itemId,
        long secondaryUnitId,
        CancellationToken cancellationToken = default);

    Task<ItemRecord?> GetByIdAsync(
        string companyId,
        long itemId,
        CancellationToken cancellationToken = default);

    Task<ItemRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long itemId,
        CancellationToken cancellationToken = default);

    Task<ItemAggregateRecord?> GetAggregateByIdAsync(
        string companyId,
        long itemId,
        CancellationToken cancellationToken = default);

    Task<ItemAggregateRecord?> GetAggregateByIdAsync(
        IUnitOfWork unitOfWork,
        long itemId,
        CancellationToken cancellationToken = default);

    Task<ItemRecord?> GetBySkuAsync(
        string companyId,
        string sku,
        CancellationToken cancellationToken = default);

    Task<ItemRecord?> GetBySkuAsync(
        IUnitOfWork unitOfWork,
        string sku,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ItemRecord>> ListAllAsync(
        string companyId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ItemRecord>> ListAllAsync(
        IUnitOfWork unitOfWork,
        bool includeInactive = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ItemRecord>> ListByCategoryAsync(
        string companyId,
        long? categoryId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ItemRecord>> ListByCategoryAsync(
        IUnitOfWork unitOfWork,
        long? categoryId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ItemUnitConversionRecord>> ListUnitConversionsAsync(
        string companyId,
        long itemId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ItemUnitConversionRecord>> ListUnitConversionsAsync(
        IUnitOfWork unitOfWork,
        long itemId,
        CancellationToken cancellationToken = default);
}

