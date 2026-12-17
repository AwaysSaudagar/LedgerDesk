using LedgerDesk.Calculations.Contracts;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Calculations.Inventory;

/// <summary>
/// Immutable input contract for creating a new inbound FIFO stock lot
/// (<see cref="StockMovementType.Opening"/>, <see cref="StockMovementType.Purchase"/>, or
/// <see cref="StockMovementType.AdjustmentAdd"/>; <c>ACCT-FIFO-SPEC-7.5.2 §4.2, §4.6</c>).
/// </summary>
public sealed record FifoInboundLotRequest
{
    public FifoInboundLotRequest(
        long ItemId,
        StockMovementType MovementType,
        DateOnly MovementDate,
        Quantity Quantity,
        Money TotalInventoryCost,
        DateOnly? LatestActiveAllocationDate = null)
    {
        if (ItemId <= 0L)
        {
            throw new ArgumentOutOfRangeException(nameof(ItemId), ItemId, "ItemId must be positive.");
        }

        if (MovementType is not (StockMovementType.Opening or StockMovementType.Purchase or StockMovementType.AdjustmentAdd))
        {
            throw new ArgumentOutOfRangeException(
                nameof(MovementType),
                MovementType,
                "Inbound lot creation supports only Opening, Purchase, or AdjustmentAdd movements.");
        }

        if (!Quantity.IsPositive)
        {
            throw new ArgumentOutOfRangeException(nameof(Quantity), Quantity, "Quantity must be strictly positive.");
        }

        if (TotalInventoryCost.IsNegative)
        {
            throw new ArgumentOutOfRangeException(
                nameof(TotalInventoryCost),
                TotalInventoryCost,
                "TotalInventoryCost cannot be negative.");
        }

        this.ItemId = ItemId;
        this.MovementType = MovementType;
        this.MovementDate = MovementDate;
        this.Quantity = Quantity;
        this.TotalInventoryCost = TotalInventoryCost;
        this.LatestActiveAllocationDate = LatestActiveAllocationDate;
    }

    public long ItemId { get; }

    public StockMovementType MovementType { get; }

    public DateOnly MovementDate { get; }

    public Quantity Quantity { get; }

    public Money TotalInventoryCost { get; }

    public DateOnly? LatestActiveAllocationDate { get; }
}

/// <summary>
/// Immutable result of inbound FIFO lot costing, explicitly surfacing
/// <see cref="ReconstructedInventoryCost"/> and signed <see cref="QuantizationResidual"/>
/// (<c>DEC-M226-02</c>, <c>UQ-FIFO-RESIDUAL-01</c> Option A) as well as fallback audit metadata.
/// </summary>
public sealed record FifoInboundLotEvaluationResult
{
    public FifoInboundLotEvaluationResult(
        long ItemId,
        StockMovementType MovementType,
        DateOnly ReceivedDate,
        Quantity Quantity,
        Money TotalInventoryCost,
        Money UnitCost,
        Money ReconstructedInventoryCost,
        Money QuantizationResidual,
        bool RequiresFallbackAuditLog = false,
        string? FallbackAuditReason = null)
    {
        if (ItemId <= 0L)
        {
            throw new ArgumentOutOfRangeException(nameof(ItemId), ItemId, "ItemId must be positive.");
        }

        if (MovementType is not (StockMovementType.Opening or StockMovementType.Purchase or StockMovementType.AdjustmentAdd or StockMovementType.SalesReturn))
        {
            throw new ArgumentOutOfRangeException(nameof(MovementType), MovementType, "Invalid inbound lot movement type.");
        }

        if (!Quantity.IsPositive)
        {
            throw new ArgumentOutOfRangeException(nameof(Quantity), Quantity, "Quantity must be strictly positive.");
        }

        if (TotalInventoryCost.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(TotalInventoryCost), TotalInventoryCost, "TotalInventoryCost cannot be negative.");
        }

        if (UnitCost.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(UnitCost), UnitCost, "UnitCost cannot be negative.");
        }

        if (ReconstructedInventoryCost.IsNegative)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ReconstructedInventoryCost),
                ReconstructedInventoryCost,
                "ReconstructedInventoryCost cannot be negative.");
        }

        if (RequiresFallbackAuditLog)
        {
            FallbackAuditReason = Guard.NotNullOrWhiteSpace(FallbackAuditReason).Trim();
        }
        else if (FallbackAuditReason is not null)
        {
            throw new ArgumentException("FallbackAuditReason must be null when RequiresFallbackAuditLog is false.", nameof(FallbackAuditReason));
        }

        this.ItemId = ItemId;
        this.MovementType = MovementType;
        this.ReceivedDate = ReceivedDate;
        this.Quantity = Quantity;
        this.TotalInventoryCost = TotalInventoryCost;
        this.UnitCost = UnitCost;
        this.ReconstructedInventoryCost = ReconstructedInventoryCost;
        this.QuantizationResidual = QuantizationResidual;
        this.RequiresFallbackAuditLog = RequiresFallbackAuditLog;
        this.FallbackAuditReason = FallbackAuditReason;
    }

    public long ItemId { get; }

    public StockMovementType MovementType { get; }

    public DateOnly ReceivedDate { get; }

    public Quantity Quantity { get; }

    public Money TotalInventoryCost { get; }

    public Money UnitCost { get; }

    public Money ReconstructedInventoryCost { get; }

    public Money QuantizationResidual { get; }

    public bool RequiresFallbackAuditLog { get; }

    public string? FallbackAuditReason { get; }
}

/// <summary>
/// Immutable result of linked Purchase Return lot reversal, including optional cost variance against
/// the debit-note / return document taxable amount (<c>ACCT-FIFO-SPEC-7.5.2 §3.3 &amp; §4.5</c>).
/// </summary>
public sealed record FifoPurchaseReturnValuationResult
{
    public FifoPurchaseReturnValuationResult(
        FifoValuationResult Valuation,
        Money? ReturnDocumentTaxableAmount = null,
        Money? CostVariance = null)
    {
        Guard.NotNull(Valuation);

        if (ReturnDocumentTaxableAmount.HasValue && ReturnDocumentTaxableAmount.Value.IsNegative)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ReturnDocumentTaxableAmount),
                ReturnDocumentTaxableAmount,
                "ReturnDocumentTaxableAmount cannot be negative.");
        }

        if (ReturnDocumentTaxableAmount.HasValue != CostVariance.HasValue)
        {
            throw new ArgumentException(
                "CostVariance must be supplied if and only if ReturnDocumentTaxableAmount is supplied.",
                nameof(CostVariance));
        }

        this.Valuation = Valuation;
        this.ReturnDocumentTaxableAmount = ReturnDocumentTaxableAmount;
        this.CostVariance = CostVariance;
    }

    public FifoValuationResult Valuation { get; }

    public Money? ReturnDocumentTaxableAmount { get; }

    public Money? CostVariance { get; }
}

/// <summary>
/// Immutable valuation result wrapper carrying mandatory fallback audit metadata
/// (e.g., <c>UnlinkedPurchaseReturnFallbackFifo</c>; <c>ACCT-FIFO-SPEC-7.5.2 §4.5 #3</c>).
/// </summary>
public sealed record FifoFallbackValuationResult
{
    public FifoFallbackValuationResult(
        FifoValuationResult Valuation,
        bool RequiresFallbackAuditLog,
        string FallbackAuditReason)
    {
        Guard.NotNull(Valuation);

        if (!RequiresFallbackAuditLog)
        {
            throw new ArgumentException("RequiresFallbackAuditLog must be true for a fallback valuation result.", nameof(RequiresFallbackAuditLog));
        }

        this.Valuation = Valuation;
        this.RequiresFallbackAuditLog = RequiresFallbackAuditLog;
        this.FallbackAuditReason = Guard.NotNullOrWhiteSpace(FallbackAuditReason).Trim();
    }

    public FifoValuationResult Valuation { get; }

    public bool RequiresFallbackAuditLog { get; }

    public string FallbackAuditReason { get; }
}

/// <summary>
/// Immutable snapshot of an existing allocation row and its parent lot bounds required to safely
/// compute full or partial controlled reversals without exceeding original allocation or lot limits
/// (<c>ACCT-FIFO-SPEC-7.5.2 §4.4 #1, §4.5 #2</c>, <c>company-schema.sql DB-02</c>).
/// </summary>
public sealed record FifoReversibleAllocationSnapshot
{
    public FifoReversibleAllocationSnapshot(
        long LotAllocationId,
        long StockLotId,
        StockAllocationKind OriginalAllocationKind,
        Quantity OriginalQuantity,
        Quantity AlreadyReversedQuantity,
        Money UnitCost,
        Quantity CurrentLotOriginalQuantity,
        Quantity CurrentLotRemainingQuantity,
        Quantity? RequestedReversalQuantity = null)
    {
        if (LotAllocationId <= 0L)
        {
            throw new ArgumentOutOfRangeException(nameof(LotAllocationId), LotAllocationId, "LotAllocationId must be positive.");
        }

        if (StockLotId <= 0L)
        {
            throw new ArgumentOutOfRangeException(nameof(StockLotId), StockLotId, "StockLotId must be positive.");
        }

        if (!Enum.IsDefined(OriginalAllocationKind))
        {
            throw new ArgumentOutOfRangeException(nameof(OriginalAllocationKind), OriginalAllocationKind, "Invalid original allocation kind.");
        }

        if (!OriginalQuantity.IsPositive)
        {
            throw new ArgumentOutOfRangeException(nameof(OriginalQuantity), OriginalQuantity, "OriginalQuantity must be strictly positive.");
        }

        if (AlreadyReversedQuantity.IsNegative || AlreadyReversedQuantity > OriginalQuantity)
        {
            throw new ArgumentOutOfRangeException(
                nameof(AlreadyReversedQuantity),
                AlreadyReversedQuantity,
                "AlreadyReversedQuantity must be between 0 and OriginalQuantity.");
        }

        if (UnitCost.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(UnitCost), UnitCost, "UnitCost cannot be negative.");
        }

        if (!CurrentLotOriginalQuantity.IsPositive)
        {
            throw new ArgumentOutOfRangeException(
                nameof(CurrentLotOriginalQuantity),
                CurrentLotOriginalQuantity,
                "CurrentLotOriginalQuantity must be strictly positive.");
        }

        if (CurrentLotRemainingQuantity.IsNegative || CurrentLotRemainingQuantity > CurrentLotOriginalQuantity)
        {
            throw new ArgumentOutOfRangeException(
                nameof(CurrentLotRemainingQuantity),
                CurrentLotRemainingQuantity,
                "CurrentLotRemainingQuantity must be between 0 and CurrentLotOriginalQuantity.");
        }

        if (RequestedReversalQuantity.HasValue && !RequestedReversalQuantity.Value.IsPositive)
        {
            throw new ArgumentOutOfRangeException(
                nameof(RequestedReversalQuantity),
                RequestedReversalQuantity,
                "RequestedReversalQuantity must be strictly positive when specified.");
        }

        this.LotAllocationId = LotAllocationId;
        this.StockLotId = StockLotId;
        this.OriginalAllocationKind = OriginalAllocationKind;
        this.OriginalQuantity = OriginalQuantity;
        this.AlreadyReversedQuantity = AlreadyReversedQuantity;
        this.UnitCost = UnitCost;
        this.CurrentLotOriginalQuantity = CurrentLotOriginalQuantity;
        this.CurrentLotRemainingQuantity = CurrentLotRemainingQuantity;
        this.RequestedReversalQuantity = RequestedReversalQuantity;
    }

    public long LotAllocationId { get; }

    public long StockLotId { get; }

    public StockAllocationKind OriginalAllocationKind { get; }

    public Quantity OriginalQuantity { get; }

    public Quantity AlreadyReversedQuantity { get; }

    public Money UnitCost { get; }

    public Quantity CurrentLotOriginalQuantity { get; }

    public Quantity CurrentLotRemainingQuantity { get; }

    public Quantity? RequestedReversalQuantity { get; }

    public Quantity ReversibleQuantity => OriginalQuantity - AlreadyReversedQuantity;
}

/// <summary>
/// Immutable closing stock valuation summary across open FIFO lots (<c>TST-STK-01</c>).
/// </summary>
public sealed record FifoClosingValuationResult
{
    public FifoClosingValuationResult(
        Quantity TotalRemainingQuantity,
        Money TotalClosingValue,
        int OpenLotCount)
    {
        if (TotalRemainingQuantity.IsNegative)
        {
            throw new ArgumentOutOfRangeException(
                nameof(TotalRemainingQuantity),
                TotalRemainingQuantity,
                "TotalRemainingQuantity cannot be negative.");
        }

        if (TotalClosingValue.IsNegative)
        {
            throw new ArgumentOutOfRangeException(
                nameof(TotalClosingValue),
                TotalClosingValue,
                "TotalClosingValue cannot be negative.");
        }

        if (OpenLotCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(OpenLotCount), OpenLotCount, "OpenLotCount cannot be negative.");
        }

        this.TotalRemainingQuantity = TotalRemainingQuantity;
        this.TotalClosingValue = TotalClosingValue;
        this.OpenLotCount = OpenLotCount;
    }

    public Quantity TotalRemainingQuantity { get; }

    public Money TotalClosingValue { get; }

    public int OpenLotCount { get; }
}

/// <summary>
/// Raised when eligible FIFO stock is insufficient to satisfy an outbound movement or sales-return reversal
/// (v1 prohibits negative inventory; <c>ACCT-FIFO-SPEC-7.5.2 §4.3</c>, <c>DEC-M226-03</c>).
/// </summary>
public sealed class InsufficientStockException : InvalidOperationException
{
    public InsufficientStockException()
        : base("Eligible inventory stock is insufficient to satisfy the requested quantity.")
    {
    }

    public InsufficientStockException(string message)
        : base(message)
    {
    }

    public InsufficientStockException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public InsufficientStockException(long itemId, Quantity requestedQuantity, Quantity availableQuantity)
        : base($"Insufficient eligible stock for item {itemId}: requested {requestedQuantity}, available {availableQuantity}.")
    {
        ItemId = itemId;
        RequestedQuantity = requestedQuantity;
        AvailableQuantity = availableQuantity;
    }

    public long ItemId { get; }

    public Quantity RequestedQuantity { get; }

    public Quantity AvailableQuantity { get; }
}

/// <summary>
/// Raised when a linked Purchase Return exceeds the originating lot's remaining quantity or when reversing
/// an inbound lot that has already been partially or fully consumed (<c>ACCT-FIFO-SPEC-7.5.2 §4.5</c>, <c>DEC-M226-03</c>).
/// </summary>
public sealed class InsufficientOriginalLotException : InvalidOperationException
{
    public InsufficientOriginalLotException()
        : base("The originating stock lot does not have sufficient remaining quantity for this operation.")
    {
    }

    public InsufficientOriginalLotException(string message)
        : base(message)
    {
    }

    public InsufficientOriginalLotException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public InsufficientOriginalLotException(long itemId, long stockLotId, Quantity requestedQuantity, Quantity remainingQuantity)
        : base($"Insufficient remaining quantity on original lot {stockLotId} (item {itemId}): requested {requestedQuantity}, remaining {remainingQuantity}.")
    {
        ItemId = itemId;
        StockLotId = stockLotId;
        RequestedQuantity = requestedQuantity;
        RemainingQuantity = remainingQuantity;
    }

    public long ItemId { get; }

    public long StockLotId { get; }

    public Quantity RequestedQuantity { get; }

    public Quantity RemainingQuantity { get; }
}

/// <summary>
/// Raised when a stock-affecting movement is dated earlier than an item's latest active allocation date
/// (<c>ACCT-FIFO-SPEC-7.5.2 §4.6</c>, <c>FIFO-RULE-06</c>, <c>STK-004</c>, <c>DEC-M226-01</c>, <c>DEC-M226-03</c>).
/// </summary>
public sealed class BackdatedStockConflictException : InvalidOperationException
{
    public BackdatedStockConflictException()
        : base("Backdated stock movements earlier than existing active allocations are prohibited.")
    {
    }

    public BackdatedStockConflictException(string message)
        : base(message)
    {
    }

    public BackdatedStockConflictException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public BackdatedStockConflictException(DateOnly candidateMovementDate, DateOnly latestActiveAllocationDate)
        : base($"Backdated stock movement ({candidateMovementDate:yyyy-MM-dd}) precedes latest active allocation date ({latestActiveAllocationDate:yyyy-MM-dd}) (FIFO-RULE-06).")
    {
        CandidateMovementDate = candidateMovementDate;
        LatestActiveAllocationDate = latestActiveAllocationDate;
    }

    public DateOnly CandidateMovementDate { get; }

    public DateOnly LatestActiveAllocationDate { get; }
}

