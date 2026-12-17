using LedgerDesk.Calculations.Contracts;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Calculations.Inventory;

/// <summary>
/// Pure, deterministic inventory valuation strategy contract (<c>ACCT-FIFO-SPEC-7.5.2 §4.1</c>).
/// v1 supports FIFO only; Weighted Average is deferred to v2+.
/// </summary>
public interface IStockValuationStrategy
{
    /// <summary>Stock costing method implemented by this strategy (FIFO in v1).</summary>
    StockCostingMethod CostingMethod { get; }

    /// <summary>
    /// Enforces <c>FIFO-RULE-06</c> (<c>STK-004</c>) by rejecting any movement dated earlier than
    /// <paramref name="latestActiveAllocationDate"/> with <see cref="BackdatedStockConflictException"/>.
    /// </summary>
    void ValidateNotBackdated(DateOnly candidateMovementDate, DateOnly? latestActiveAllocationDate);

    /// <summary>
    /// Evaluates inbound lot creation (<c>Opening</c>, <c>Purchase</c>, or <c>AdjustmentAdd</c>), enforcing
    /// backdate validation and exposing <c>UnitCost</c>, <c>ReconstructedInventoryCost</c>, and signed
    /// <c>QuantizationResidual</c> (<c>DEC-M226-01</c>, <c>DEC-M226-02</c>, <c>UQ-FIFO-RESIDUAL-01</c> Option A).
    /// </summary>
    FifoInboundLotEvaluationResult EvaluateInboundLotCreation(
        FifoInboundLotRequest request,
        RoundingMode roundingMode = RoundingMode.AwayFromZero);

    /// <summary>
    /// Evaluates an unlinked Sales Return fallback lot creation with explicit audit metadata
    /// (<c>UnlinkedSalesReturnFallbackCost</c>; <c>ACCT-FIFO-SPEC-7.5.2 §4.4 #2</c>).
    /// </summary>
    FifoInboundLotEvaluationResult EvaluateUnlinkedSalesReturn(
        long itemId,
        DateOnly returnDate,
        Quantity returnQuantity,
        Money fallbackUnitCost,
        DateOnly? latestActiveAllocationDate = null,
        RoundingMode roundingMode = RoundingMode.AwayFromZero);

    /// <summary>
    /// Evaluates deterministic outbound FIFO consumption in strict <c>(ReceivedDate ASC, StockLotId ASC)</c> order,
    /// isolating unused future-dated lots (<c>ReceivedDate &gt; MovementDate</c>) without false rejection
    /// (<c>FIFO-RULE-03</c>, <c>DEC-M226-01</c>).
    /// </summary>
    FifoValuationResult EvaluateOutboundConsumption(
        FifoOutboundRequest request,
        StockAllocationKind allocationKind = StockAllocationKind.Consumption,
        DateOnly? latestActiveAllocationDate = null,
        RoundingMode roundingMode = RoundingMode.AwayFromZero);

    /// <summary>
    /// Evaluates deterministic linked Sales Return restoration in reverse allocation order
    /// (<c>LotAllocationId DESC</c>; <c>FIFO-RULE-04</c> Patch 2A).
    /// </summary>
    FifoValuationResult EvaluateLinkedSalesReturn(
        FifoSalesReturnRequest request,
        DateOnly? latestActiveAllocationDate = null,
        RoundingMode roundingMode = RoundingMode.AwayFromZero);

    /// <summary>
    /// Evaluates linked Purchase Return reversal strictly against the originating stock lot, enforcing
    /// <c>ReturnQuantity &lt;= OriginalLot.RemainingQuantity</c> and optional cost variance
    /// (<c>FIFO-RULE-05</c> Patch 2B, <c>§3.3</c>).
    /// </summary>
    FifoPurchaseReturnValuationResult EvaluateLinkedPurchaseReturn(
        FifoPurchaseReturnRequest request,
        Money? returnDocumentTaxableAmount = null,
        DateOnly? latestActiveAllocationDate = null,
        RoundingMode roundingMode = RoundingMode.AwayFromZero);

    /// <summary>
    /// Evaluates an unlinked Purchase Return using standard FIFO ordering and exposes explicit fallback audit
    /// metadata (<c>UnlinkedPurchaseReturnFallbackFifo</c>; <c>ACCT-FIFO-SPEC-7.5.2 §4.5 #3</c>).
    /// </summary>
    FifoFallbackValuationResult EvaluateUnlinkedPurchaseReturn(
        FifoOutboundRequest request,
        DateOnly? latestActiveAllocationDate = null,
        RoundingMode roundingMode = RoundingMode.AwayFromZero);

    /// <summary>
    /// Evaluates full or partial reversal of outbound allocations (<c>Consumption</c>, <c>PurchaseReturnReverse</c>,
    /// <c>AdjustmentReduce</c>), emitting <see cref="StockAllocationKind.ReversalRestore"/> lines with cumulative
    /// reversal caps and parent-lot restoration ceiling enforcement.
    /// </summary>
    FifoValuationResult EvaluateOutboundReversal(
        long itemId,
        DateOnly reversalDate,
        IReadOnlyList<FifoReversibleAllocationSnapshot> allocationsToReverse,
        DateOnly? latestActiveAllocationDate = null,
        RoundingMode roundingMode = RoundingMode.AwayFromZero);

    /// <summary>
    /// Evaluates full or partial reversal of linked <see cref="StockAllocationKind.SalesReturnRestore"/> allocations,
    /// emitting <see cref="StockAllocationKind.ReversalConsume"/> lines referencing the prior restore allocations
    /// and verifying remaining lot stock availability (<c>ACCT-FIFO-SPEC-7.5.2 §4.4 #1</c>).
    /// </summary>
    FifoValuationResult EvaluateSalesReturnReversal(
        long itemId,
        DateOnly reversalDate,
        IReadOnlyList<FifoReversibleAllocationSnapshot> salesReturnAllocationsToReverse,
        DateOnly? latestActiveAllocationDate = null,
        RoundingMode roundingMode = RoundingMode.AwayFromZero);

    /// <summary>
    /// Evaluates controlled reversal of an inbound stock lot (<c>Purchase</c>, <c>AdjustmentAdd</c>, or unlinked
    /// <c>SalesReturn</c>), permitted only when the lot is completely unconsumed (<c>RemainingQuantity == OriginalQuantity</c>;
    /// <c>ACCT-FIFO-SPEC-7.5.2 §4.5 #2</c>).
    /// </summary>
    FifoValuationResult EvaluateInboundLotReversal(
        FifoLotSnapshot originalLot,
        DateOnly reversalDate,
        bool isAlreadyReversed = false,
        DateOnly? latestActiveAllocationDate = null,
        RoundingMode roundingMode = RoundingMode.AwayFromZero);

    /// <summary>
    /// Algebraically reconciles a lot's expected <c>RemainingQuantity</c> from its <paramref name="originalQuantity"/>
    /// and append-only allocation history, mirroring <c>DB-02</c> (<c>trg_stock_lots_immutable_update</c>).
    /// </summary>
    Quantity ReconcileLotRemainingQuantity(
        Quantity originalQuantity,
        IEnumerable<FifoAllocationLineResult> allocations);

    /// <summary>
    /// Computes aggregate closing inventory quantity and valuation across open FIFO lots using exact
    /// <see cref="decimal"/> accumulation and checked <see cref="long"/> conversion (<c>TST-STK-01</c>).
    /// </summary>
    FifoClosingValuationResult CalculateClosingInventoryValuation(
        IEnumerable<FifoLotSnapshot> openLots,
        RoundingMode roundingMode = RoundingMode.AwayFromZero);
}

