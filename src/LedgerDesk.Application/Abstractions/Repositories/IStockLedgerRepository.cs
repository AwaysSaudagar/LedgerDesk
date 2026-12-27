using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Application.Abstractions.Repositories;

/// <summary>
/// Immutable 14-column persistence record for an append-only row in <c>stock_movements</c>
/// (<c>DEC-P93C-01</c>, <c>DEC-P93C-03</c>, <c>DEC-P93C-05</c>, <c>DB-02</c>).
/// </summary>
public sealed record StockMovementRecord
{
    public long MovementId { get; init; }

    public long FinancialYearId { get; init; }

    public long ItemId { get; init; }

    public required DateOnly MovementDate { get; init; }

    public required StockMovementType MovementType { get; init; }

    public required StockMovementSourceType SourceType { get; init; }

    public long SourceId { get; init; }

    public long? SourceLineId { get; init; }

    /// <summary>
    /// Signed non-zero quantity delta (<c>quantity_delta_scaled &lt;&gt; 0</c>).
    /// </summary>
    public required Quantity QuantityDelta { get; init; }

    public Money UnitCost { get; init; } = Money.Zero;

    /// <summary>
    /// Signed movement total cost (<c>total_cost_money_scaled</c>).
    /// </summary>
    public Money TotalCost { get; init; } = Money.Zero;

    public bool IsReversed { get; init; }

    public string Notes { get; init; } = string.Empty;

    public required DateTimeOffset CreatedAtUtc { get; init; }
}

/// <summary>
/// Immutable 8-column persistence record for a FIFO inventory lot in <c>stock_lots</c> (<c>DB-02</c>).
/// </summary>
public sealed record StockLotRecord
{
    public long StockLotId { get; init; }

    public long ItemId { get; init; }

    public long SourceMovementId { get; init; }

    public required Quantity OriginalQuantity { get; init; }

    public required Quantity RemainingQuantity { get; init; }

    public Money UnitCost { get; init; } = Money.Zero;

    public required DateOnly ReceivedAt { get; init; }

    public required DateTimeOffset CreatedAtUtc { get; init; }
}

/// <summary>
/// Immutable 9-column persistence record for an append-only row in <c>stock_lot_allocations</c> (<c>DB-02</c>).
/// </summary>
public sealed record StockLotAllocationRecord
{
    public long LotAllocationId { get; init; }

    public long StockLotId { get; init; }

    public long MovementId { get; init; }

    public required StockAllocationKind AllocationKind { get; init; }

    public required Quantity Quantity { get; init; }

    public Money UnitCost { get; init; } = Money.Zero;

    public Money TotalCost { get; init; } = Money.Zero;

    public long? ReferenceAllocationId { get; init; }

    public required DateTimeOffset CreatedAtUtc { get; init; }
}

/// <summary>
/// Aggregate repository contract owning <c>stock_movements</c>, <c>stock_lots</c>, and
/// <c>stock_lot_allocations</c> in a company SQLite database (<c>DEC-P93C-01</c>, <c>DEC-P93C-03</c>,
/// <c>DEC-P93C-05</c>, <c>DEC-P93C2-PO-03</c>, <c>DB-02</c>).
/// Intentionally exposes zero deletion APIs and zero unpaired lot-update or allocation-insert write APIs.
/// </summary>
/// <remarks>
/// Persistence-only boundary: methods persist validated FIFO ledger records inside the caller's active
/// <c>BEGIN IMMEDIATE</c> transaction and never perform FIFO costing calculations or synchronize
/// <c>items.cached_stock_quantity_scaled</c> or General Ledger journals.
/// </remarks>
public interface IStockLedgerRepository : IRepository
{
    Task<long> AppendMovementAsync(
        IUnitOfWork unitOfWork,
        StockMovementRecord movement,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Performs the one-way <c>is_reversed: 0 -&gt; 1</c> reversal flag transition on an existing movement.
    /// </summary>
    Task<bool> MarkMovementReversedAsync(
        IUnitOfWork unitOfWork,
        long movementId,
        CancellationToken cancellationToken = default);

    Task<long> CreateLotAsync(
        IUnitOfWork unitOfWork,
        StockLotRecord lot,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically inserts a <c>stock_lot_allocations</c> row and reconciles
    /// <c>stock_lots.remaining_quantity_scaled</c> to <paramref name="expectedNewRemainingQuantity"/>
    /// inside a local SQLite savepoint (<c>SAVEPOINT sp_stock_alloc_reconcile</c>) within the caller's
    /// active <c>BEGIN IMMEDIATE</c> transaction (<c>DEC-P93C2-PO-03</c>, <c>DB-02</c>).
    /// SQLite <c>trg_stock_lots_immutable_update</c> remains authoritative for exact algebraic balance.
    /// </summary>
    Task<long> AppendLotAllocationAndReconcileLotAsync(
        IUnitOfWork unitOfWork,
        StockLotAllocationRecord allocation,
        Quantity expectedNewRemainingQuantity,
        CancellationToken cancellationToken = default);

    Task<StockMovementRecord?> GetMovementByIdAsync(
        string companyId,
        long movementId,
        CancellationToken cancellationToken = default);

    Task<StockMovementRecord?> GetMovementByIdAsync(
        IUnitOfWork unitOfWork,
        long movementId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StockMovementRecord>> ListMovementsByItemAsync(
        string companyId,
        long itemId,
        DateOnly? fromDate = null,
        DateOnly? toDate = null,
        bool includeReversed = true,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StockMovementRecord>> ListMovementsByItemAsync(
        IUnitOfWork unitOfWork,
        long itemId,
        DateOnly? fromDate = null,
        DateOnly? toDate = null,
        bool includeReversed = true,
        CancellationToken cancellationToken = default);

    Task<StockLotRecord?> GetLotByIdAsync(
        string companyId,
        long stockLotId,
        CancellationToken cancellationToken = default);

    Task<StockLotRecord?> GetLotByIdAsync(
        IUnitOfWork unitOfWork,
        long stockLotId,
        CancellationToken cancellationToken = default);

    Task<StockLotRecord?> GetLotBySourceMovementAsync(
        string companyId,
        long sourceMovementId,
        CancellationToken cancellationToken = default);

    Task<StockLotRecord?> GetLotBySourceMovementAsync(
        IUnitOfWork unitOfWork,
        long sourceMovementId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists open FIFO lots (<c>remaining_quantity_scaled &gt; 0</c>) strictly ordered by
    /// <c>received_at ASC, stock_lot_id ASC</c>, optionally excluding future-dated lots after
    /// <paramref name="receivedOnOrBefore"/> (<c>DEC-M226-01</c>).
    /// </summary>
    Task<IReadOnlyList<StockLotRecord>> ListOpenLotsFifoAsync(
        string companyId,
        long itemId,
        DateOnly? receivedOnOrBefore = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StockLotRecord>> ListOpenLotsFifoAsync(
        IUnitOfWork unitOfWork,
        long itemId,
        DateOnly? receivedOnOrBefore = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StockLotAllocationRecord>> ListAllocationsByMovementAsync(
        string companyId,
        long movementId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StockLotAllocationRecord>> ListAllocationsByMovementAsync(
        IUnitOfWork unitOfWork,
        long movementId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StockLotAllocationRecord>> ListAllocationsByLotAsync(
        string companyId,
        long stockLotId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StockLotAllocationRecord>> ListAllocationsByLotAsync(
        IUnitOfWork unitOfWork,
        long stockLotId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the maximum <c>movement_date</c> across active (<c>is_reversed = 0</c>) lot allocations
    /// for <paramref name="itemId"/>, or <c>null</c> if none exist (<c>DEC-M226-01</c>).
    /// </summary>
    Task<DateOnly?> GetLatestActiveAllocationDateAsync(
        string companyId,
        long itemId,
        CancellationToken cancellationToken = default);

    Task<DateOnly?> GetLatestActiveAllocationDateAsync(
        IUnitOfWork unitOfWork,
        long itemId,
        CancellationToken cancellationToken = default);
}

