namespace LedgerDesk.Domain.Accounting;

/// <summary>
/// Immutable stock ledger movement classification (<c>ACCT-FIFO-SPEC-7.5.2 §4</c>, <c>company-schema.sql</c>).
/// </summary>
public enum StockMovementType
{
    Opening = 0,
    Purchase = 1,
    Sale = 2,
    SalesReturn = 3,
    PurchaseReturn = 4,
    AdjustmentAdd = 5,
    AdjustmentReduce = 6,
    Reversal = 7
}

/// <summary>
/// Append-only FIFO lot allocation classification (<c>ACCT-FIFO-SPEC-7.5.2 §4.2–§4.5</c>, <c>company-schema.sql</c>).
/// </summary>
public enum StockAllocationKind
{
    Consumption = 0,
    SalesReturnRestore = 1,
    PurchaseReturnReverse = 2,
    AdjustmentReduce = 3,
    ReversalRestore = 4,
    ReversalConsume = 5
}

/// <summary>
/// Stock costing method (<c>ACCT-FIFO-SPEC-7.5.2 §4.1</c>; v1 supports FIFO and explicit adjustment/opening cost only).
/// </summary>
public enum StockCostingMethod
{
    Fifo = 0,
    ExplicitUnitCost = 1
}

/// <summary>
/// Persisted source aggregate classification for <c>stock_movements.source_type</c>
/// (<c>company-schema.sql</c>, <c>DEC-P93C-03</c>).
/// </summary>
public enum StockMovementSourceType
{
    ItemOpening = 0,
    Voucher = 1,
    StockAdjustment = 2,
    Reversal = 3
}

