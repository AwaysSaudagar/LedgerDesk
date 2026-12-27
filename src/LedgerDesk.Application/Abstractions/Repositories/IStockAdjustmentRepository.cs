using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Application.Abstractions.Repositories;

/// <summary>
/// Immutable 11-column persistence record for an operational stock adjustment header in <c>stock_adjustments</c>
/// (<c>DEC-P93C-01</c>, <c>DEC-P93C-05</c>).
/// </summary>
public sealed record StockAdjustmentRecord
{
    public long AdjustmentId { get; init; }

    public long FinancialYearId { get; init; }

    public required string AdjustmentNumber { get; init; }

    public required DateOnly AdjustmentDate { get; init; }

    public required string Reason { get; init; }

    public DocumentStatus Status { get; init; } = DocumentStatus.Draft;

    public DateTimeOffset? PostedAtUtc { get; init; }

    public string? OperatorId { get; init; }

    public string Notes { get; init; } = string.Empty;

    public required DateTimeOffset CreatedAtUtc { get; init; }

    public required DateTimeOffset UpdatedAtUtc { get; init; }
}

/// <summary>
/// Immutable 9-column persistence record for a line row in <c>stock_adjustment_lines</c>.
/// </summary>
public sealed record StockAdjustmentLineRecord
{
    public long AdjustmentLineId { get; init; }

    public long AdjustmentId { get; init; }

    public int LineNo { get; init; }

    public long ItemId { get; init; }

    /// <summary>
    /// Signed non-zero quantity delta (<c>quantity_delta_scaled &lt;&gt; 0</c>).
    /// </summary>
    public required Quantity QuantityDelta { get; init; }

    public StockCostingMethod CostingMethod { get; init; } = StockCostingMethod.Fifo;

    public Money UnitCost { get; init; } = Money.Zero;

    public long? TargetStockLotId { get; init; }

    public string Notes { get; init; } = string.Empty;
}

/// <summary>
/// Aggregate view combining a <see cref="StockAdjustmentRecord"/> with its ordered
/// <see cref="StockAdjustmentLineRecord"/> rows.
/// </summary>
public sealed record StockAdjustmentAggregateRecord(
    StockAdjustmentRecord Header,
    IReadOnlyList<StockAdjustmentLineRecord> Lines);

/// <summary>
/// Aggregate repository contract owning <c>stock_adjustments</c> and <c>stock_adjustment_lines</c>
/// in a company SQLite database (<c>DEC-P93C-01</c>, <c>DEC-P93C-05</c>, <c>DEC-P93C1-PO-01</c>,
/// <c>DEC-P93C1-PO-03</c>).
/// </summary>
/// <remarks>
/// Persistence-only boundary: <see cref="MarkPostedAsync"/> and <see cref="MarkReversedOrCancelledAsync"/>
/// execute narrow operational row-status updates ONLY and NEVER generate FIFO stock movements, stock lots,
/// stock lot allocations, General Ledger journals, or audit logs.
/// </remarks>
public interface IStockAdjustmentRepository : IRepository
{
    Task<long> CreateDraftAsync(
        IUnitOfWork unitOfWork,
        StockAdjustmentRecord header,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates a <c>Draft</c> or <c>Validated</c> stock adjustment header inside the caller's active
    /// transaction, preserving <c>created_at</c> and <c>posted_at</c>.
    /// </summary>
    Task<bool> UpdateDraftHeaderAsync(
        IUnitOfWork unitOfWork,
        StockAdjustmentRecord header,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically replaces all <c>stock_adjustment_lines</c> for <paramref name="adjustmentId"/> inside the
    /// caller's active transaction. Rejects empty replacement lists on <c>Posted</c>, <c>Reversed</c>, or
    /// <c>Cancelled</c> parents with <see cref="InvalidOperationException"/> (<c>DEC-P93C1-PO-03</c>).
    /// </summary>
    Task<bool> ReplaceDraftLinesAsync(
        IUnitOfWork unitOfWork,
        long adjustmentId,
        IReadOnlyList<StockAdjustmentLineRecord> lines,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteDraftAsync(
        IUnitOfWork unitOfWork,
        long adjustmentId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes the narrow persistence status transition to <c>Posted</c> ONLY (zero FIFO or GL side effects).
    /// Throws <see cref="InvalidOperationException"/> if the adjustment is already <c>Posted</c> (<c>DEC-P93C1-PO-01</c>).
    /// </summary>
    Task<bool> MarkPostedAsync(
        IUnitOfWork unitOfWork,
        long adjustmentId,
        DateTimeOffset postedAtUtc,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes the narrow persistence status transition to <c>Reversed</c> or <c>Cancelled</c> ONLY
    /// (zero FIFO or GL side effects), preserving <c>posted_at</c>.
    /// </summary>
    Task<bool> MarkReversedOrCancelledAsync(
        IUnitOfWork unitOfWork,
        long adjustmentId,
        DocumentStatus targetStatus,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default);

    Task<StockAdjustmentRecord?> GetByIdAsync(
        string companyId,
        long adjustmentId,
        CancellationToken cancellationToken = default);

    Task<StockAdjustmentRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long adjustmentId,
        CancellationToken cancellationToken = default);

    Task<StockAdjustmentAggregateRecord?> GetAggregateByIdAsync(
        string companyId,
        long adjustmentId,
        CancellationToken cancellationToken = default);

    Task<StockAdjustmentAggregateRecord?> GetAggregateByIdAsync(
        IUnitOfWork unitOfWork,
        long adjustmentId,
        CancellationToken cancellationToken = default);

    Task<StockAdjustmentRecord?> GetByNumberAsync(
        string companyId,
        long financialYearId,
        string adjustmentNumber,
        CancellationToken cancellationToken = default);

    Task<StockAdjustmentRecord?> GetByNumberAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        string adjustmentNumber,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StockAdjustmentRecord>> ListByFinancialYearAsync(
        string companyId,
        long financialYearId,
        DocumentStatus? status = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StockAdjustmentRecord>> ListByFinancialYearAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        DocumentStatus? status = null,
        CancellationToken cancellationToken = default);
}

