using System.Collections.ObjectModel;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Calculations.Contracts;

/// <summary>
/// Immutable snapshot of an existing FIFO stock lot (<c>ACCT-FIFO-SPEC-7.5.2 §4.2</c>, <c>company-schema.sql</c>).
/// </summary>
public sealed record FifoLotSnapshot
{
    public FifoLotSnapshot(
        long StockLotId,
        long ItemId,
        DateOnly ReceivedDate,
        Quantity OriginalQuantity,
        Quantity RemainingQuantity,
        Money UnitCost)
    {
        if (StockLotId <= 0L)
        {
            throw new ArgumentOutOfRangeException(nameof(StockLotId), StockLotId, "StockLotId must be positive.");
        }

        if (ItemId <= 0L)
        {
            throw new ArgumentOutOfRangeException(nameof(ItemId), ItemId, "ItemId must be positive.");
        }

        if (!OriginalQuantity.IsPositive)
        {
            throw new ArgumentOutOfRangeException(nameof(OriginalQuantity), OriginalQuantity, "OriginalQuantity must be strictly positive.");
        }

        if (RemainingQuantity.IsNegative || RemainingQuantity > OriginalQuantity)
        {
            throw new ArgumentOutOfRangeException(
                nameof(RemainingQuantity),
                RemainingQuantity,
                "RemainingQuantity must be between 0 and OriginalQuantity.");
        }

        if (UnitCost.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(UnitCost), UnitCost, "UnitCost cannot be negative.");
        }

        this.StockLotId = StockLotId;
        this.ItemId = ItemId;
        this.ReceivedDate = ReceivedDate;
        this.OriginalQuantity = OriginalQuantity;
        this.RemainingQuantity = RemainingQuantity;
        this.UnitCost = UnitCost;
    }

    public long StockLotId { get; }

    public long ItemId { get; }

    public DateOnly ReceivedDate { get; }

    public Quantity OriginalQuantity { get; }

    public Quantity RemainingQuantity { get; }

    public Money UnitCost { get; }
}

/// <summary>
/// Immutable snapshot of a prior sale's FIFO consumption allocation eligible for linked sales return restoration
/// (<c>ACCT-FIFO-SPEC-7.5.2 §4.4</c>).
/// </summary>
public sealed record FifoConsumptionAllocationSnapshot
{
    public FifoConsumptionAllocationSnapshot(
        long LotAllocationId,
        long StockLotId,
        Quantity AllocatedQuantity,
        Quantity AlreadyRestoredQuantity,
        Money UnitCost)
    {
        if (LotAllocationId <= 0L)
        {
            throw new ArgumentOutOfRangeException(nameof(LotAllocationId), LotAllocationId, "LotAllocationId must be positive.");
        }

        if (StockLotId <= 0L)
        {
            throw new ArgumentOutOfRangeException(nameof(StockLotId), StockLotId, "StockLotId must be positive.");
        }

        if (!AllocatedQuantity.IsPositive)
        {
            throw new ArgumentOutOfRangeException(nameof(AllocatedQuantity), AllocatedQuantity, "AllocatedQuantity must be strictly positive.");
        }

        if (AlreadyRestoredQuantity.IsNegative || AlreadyRestoredQuantity > AllocatedQuantity)
        {
            throw new ArgumentOutOfRangeException(
                nameof(AlreadyRestoredQuantity),
                AlreadyRestoredQuantity,
                "AlreadyRestoredQuantity must be between 0 and AllocatedQuantity.");
        }

        if (UnitCost.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(UnitCost), UnitCost, "UnitCost cannot be negative.");
        }

        this.LotAllocationId = LotAllocationId;
        this.StockLotId = StockLotId;
        this.AllocatedQuantity = AllocatedQuantity;
        this.AlreadyRestoredQuantity = AlreadyRestoredQuantity;
        this.UnitCost = UnitCost;
    }

    public long LotAllocationId { get; }

    public long StockLotId { get; }

    public Quantity AllocatedQuantity { get; }

    public Quantity AlreadyRestoredQuantity { get; }

    public Money UnitCost { get; }

    public Quantity RestorableQuantity => AllocatedQuantity - AlreadyRestoredQuantity;
}

/// <summary>
/// Immutable input contract for outbound FIFO consumption (Sales or AdjustmentReduce; <c>ACCT-FIFO-SPEC-7.5.2 §4.3</c>).
/// </summary>
public sealed record FifoOutboundRequest
{
    public FifoOutboundRequest(
        long ItemId,
        DateOnly MovementDate,
        Quantity RequestedQuantity,
        IReadOnlyList<FifoLotSnapshot> OpenLots)
    {
        if (ItemId <= 0L)
        {
            throw new ArgumentOutOfRangeException(nameof(ItemId), ItemId, "ItemId must be positive.");
        }

        if (!RequestedQuantity.IsPositive)
        {
            throw new ArgumentOutOfRangeException(nameof(RequestedQuantity), RequestedQuantity, "RequestedQuantity must be strictly positive.");
        }

        Guard.NotNull(OpenLots);
        List<FifoLotSnapshot> copy = new(OpenLots.Count);
        foreach (FifoLotSnapshot lot in OpenLots)
        {
            Guard.NotNull(lot);
            if (lot.ItemId != ItemId)
            {
                throw new ArgumentException($"Lot {lot.StockLotId} belongs to item {lot.ItemId}, expected item {ItemId}.", nameof(OpenLots));
            }

            copy.Add(lot);
        }

        this.ItemId = ItemId;
        this.MovementDate = MovementDate;
        this.RequestedQuantity = RequestedQuantity;
        this.OpenLots = new ReadOnlyCollection<FifoLotSnapshot>(copy);
    }

    public long ItemId { get; }

    public DateOnly MovementDate { get; }

    public Quantity RequestedQuantity { get; }

    public IReadOnlyList<FifoLotSnapshot> OpenLots { get; }

    public bool Equals(FifoOutboundRequest? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return other is not null
               && ItemId == other.ItemId
               && MovementDate == other.MovementDate
               && RequestedQuantity == other.RequestedQuantity
               && OpenLots.SequenceEqual(other.OpenLots);
    }

    public override int GetHashCode()
    {
        HashCode hash = new();
        hash.Add(ItemId);
        hash.Add(MovementDate);
        hash.Add(RequestedQuantity);
        foreach (FifoLotSnapshot lot in OpenLots)
        {
            hash.Add(lot);
        }

        return hash.ToHashCode();
    }
}

/// <summary>
/// Immutable input contract for deterministic linked Sales Return restoration (<c>ACCT-FIFO-SPEC-7.5.2 §4.4</c>).
/// </summary>
public sealed record FifoSalesReturnRequest
{
    public FifoSalesReturnRequest(
        long ItemId,
        DateOnly ReturnDate,
        Quantity ReturnQuantity,
        IReadOnlyList<FifoConsumptionAllocationSnapshot> OriginalSaleAllocations)
    {
        if (ItemId <= 0L)
        {
            throw new ArgumentOutOfRangeException(nameof(ItemId), ItemId, "ItemId must be positive.");
        }

        if (!ReturnQuantity.IsPositive)
        {
            throw new ArgumentOutOfRangeException(nameof(ReturnQuantity), ReturnQuantity, "ReturnQuantity must be strictly positive.");
        }

        Guard.NotNull(OriginalSaleAllocations);
        List<FifoConsumptionAllocationSnapshot> copy = new(OriginalSaleAllocations.Count);
        foreach (FifoConsumptionAllocationSnapshot allocation in OriginalSaleAllocations)
        {
            copy.Add(Guard.NotNull(allocation));
        }

        this.ItemId = ItemId;
        this.ReturnDate = ReturnDate;
        this.ReturnQuantity = ReturnQuantity;
        this.OriginalSaleAllocations = new ReadOnlyCollection<FifoConsumptionAllocationSnapshot>(copy);
    }

    public long ItemId { get; }

    public DateOnly ReturnDate { get; }

    public Quantity ReturnQuantity { get; }

    public IReadOnlyList<FifoConsumptionAllocationSnapshot> OriginalSaleAllocations { get; }

    public bool Equals(FifoSalesReturnRequest? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return other is not null
               && ItemId == other.ItemId
               && ReturnDate == other.ReturnDate
               && ReturnQuantity == other.ReturnQuantity
               && OriginalSaleAllocations.SequenceEqual(other.OriginalSaleAllocations);
    }

    public override int GetHashCode()
    {
        HashCode hash = new();
        hash.Add(ItemId);
        hash.Add(ReturnDate);
        hash.Add(ReturnQuantity);
        foreach (FifoConsumptionAllocationSnapshot alloc in OriginalSaleAllocations)
        {
            hash.Add(alloc);
        }

        return hash.ToHashCode();
    }
}

/// <summary>
/// Immutable input contract for linked Purchase Return lot reversal (<c>ACCT-FIFO-SPEC-7.5.2 §4.5</c>).
/// </summary>
public sealed record FifoPurchaseReturnRequest
{
    public FifoPurchaseReturnRequest(
        long ItemId,
        DateOnly ReturnDate,
        Quantity ReturnQuantity,
        FifoLotSnapshot OriginalLot)
    {
        if (ItemId <= 0L)
        {
            throw new ArgumentOutOfRangeException(nameof(ItemId), ItemId, "ItemId must be positive.");
        }

        if (!ReturnQuantity.IsPositive)
        {
            throw new ArgumentOutOfRangeException(nameof(ReturnQuantity), ReturnQuantity, "ReturnQuantity must be strictly positive.");
        }

        Guard.NotNull(OriginalLot);
        if (OriginalLot.ItemId != ItemId)
        {
            throw new ArgumentException($"OriginalLot belongs to item {OriginalLot.ItemId}, expected item {ItemId}.", nameof(OriginalLot));
        }

        this.ItemId = ItemId;
        this.ReturnDate = ReturnDate;
        this.ReturnQuantity = ReturnQuantity;
        this.OriginalLot = OriginalLot;
    }

    public long ItemId { get; }

    public DateOnly ReturnDate { get; }

    public Quantity ReturnQuantity { get; }

    public FifoLotSnapshot OriginalLot { get; }
}

/// <summary>
/// Immutable per-lot allocation result line produced by the future FIFO valuation engine.
/// </summary>
public sealed record FifoAllocationLineResult
{
    public FifoAllocationLineResult(
        long StockLotId,
        StockAllocationKind AllocationKind,
        Quantity Quantity,
        Money UnitCost,
        Money TotalCost,
        long? ReferenceAllocationId = null)
    {
        if (StockLotId <= 0L)
        {
            throw new ArgumentOutOfRangeException(nameof(StockLotId), StockLotId, "StockLotId must be positive.");
        }

        if (!Enum.IsDefined(AllocationKind))
        {
            throw new ArgumentOutOfRangeException(nameof(AllocationKind), AllocationKind, "Invalid stock allocation kind.");
        }

        if (!Quantity.IsPositive)
        {
            throw new ArgumentOutOfRangeException(nameof(Quantity), Quantity, "Allocated Quantity must be strictly positive.");
        }

        if (UnitCost.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(UnitCost), UnitCost, "UnitCost cannot be negative.");
        }

        if (TotalCost.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(TotalCost), TotalCost, "TotalCost cannot be negative.");
        }

        if (ReferenceAllocationId.HasValue && ReferenceAllocationId.Value <= 0L)
        {
            throw new ArgumentOutOfRangeException(nameof(ReferenceAllocationId), ReferenceAllocationId, "ReferenceAllocationId must be positive when specified.");
        }

        this.StockLotId = StockLotId;
        this.AllocationKind = AllocationKind;
        this.Quantity = Quantity;
        this.UnitCost = UnitCost;
        this.TotalCost = TotalCost;
        this.ReferenceAllocationId = ReferenceAllocationId;
    }

    public long StockLotId { get; }

    public StockAllocationKind AllocationKind { get; }

    public Quantity Quantity { get; }

    public Money UnitCost { get; }

    public Money TotalCost { get; }

    public long? ReferenceAllocationId { get; }
}

/// <summary>
/// Immutable aggregate result contract for FIFO consumption or return restoration (<c>ACCT-FIFO-SPEC-7.5.2 §4</c>).
/// </summary>
public sealed record FifoValuationResult
{
    public FifoValuationResult(
        long ItemId,
        Quantity TotalQuantity,
        Money TotalCost,
        IReadOnlyList<FifoAllocationLineResult> Allocations)
    {
        if (ItemId <= 0L)
        {
            throw new ArgumentOutOfRangeException(nameof(ItemId), ItemId, "ItemId must be positive.");
        }

        if (!TotalQuantity.IsPositive)
        {
            throw new ArgumentOutOfRangeException(nameof(TotalQuantity), TotalQuantity, "TotalQuantity must be strictly positive.");
        }

        if (TotalCost.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(TotalCost), TotalCost, "TotalCost cannot be negative.");
        }

        Guard.NotNull(Allocations);
        if (Allocations.Count == 0)
        {
            throw new ArgumentException("FifoValuationResult requires at least one allocation line.", nameof(Allocations));
        }

        List<FifoAllocationLineResult> copy = new(Allocations.Count);
        foreach (FifoAllocationLineResult line in Allocations)
        {
            copy.Add(Guard.NotNull(line));
        }

        this.ItemId = ItemId;
        this.TotalQuantity = TotalQuantity;
        this.TotalCost = TotalCost;
        this.Allocations = new ReadOnlyCollection<FifoAllocationLineResult>(copy);
    }

    public long ItemId { get; }

    public Quantity TotalQuantity { get; }

    public Money TotalCost { get; }

    public IReadOnlyList<FifoAllocationLineResult> Allocations { get; }

    public bool Equals(FifoValuationResult? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return other is not null
               && ItemId == other.ItemId
               && TotalQuantity == other.TotalQuantity
               && TotalCost == other.TotalCost
               && Allocations.SequenceEqual(other.Allocations);
    }

    public override int GetHashCode()
    {
        HashCode hash = new();
        hash.Add(ItemId);
        hash.Add(TotalQuantity);
        hash.Add(TotalCost);
        foreach (FifoAllocationLineResult line in Allocations)
        {
            hash.Add(line);
        }

        return hash.ToHashCode();
    }
}

