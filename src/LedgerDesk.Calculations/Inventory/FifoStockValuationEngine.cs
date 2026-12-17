using LedgerDesk.Calculations.Contracts;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Calculations.Inventory;

/// <summary>
/// Pure, deterministic FIFO inventory costing and lot allocation engine implementing
/// <see cref="IStockValuationStrategy"/> (<c>ACCT-FIFO-SPEC-7.5.2 §4.1–§4.6</c>, <c>DB-02</c>).
/// Adheres strictly to approved decisions <c>DEC-M226-01</c>, <c>DEC-M226-02</c>, <c>UQ-FIFO-RESIDUAL-01</c>
/// (Option A), and <c>DEC-M226-03</c>. Zero floating-point arithmetic, zero persistence or GL side effects.
/// </summary>
public sealed class FifoStockValuationEngine : IStockValuationStrategy
{
    public const string UnlinkedSalesReturnFallbackAuditReason = "UnlinkedSalesReturnFallbackCost";
    public const string UnlinkedPurchaseReturnFallbackAuditReason = "UnlinkedPurchaseReturnFallbackFifo";

    public StockCostingMethod CostingMethod => StockCostingMethod.Fifo;

    public void ValidateNotBackdated(DateOnly candidateMovementDate, DateOnly? latestActiveAllocationDate)
    {
        if (latestActiveAllocationDate.HasValue && candidateMovementDate < latestActiveAllocationDate.Value)
        {
            throw new BackdatedStockConflictException(candidateMovementDate, latestActiveAllocationDate.Value);
        }
    }

    public FifoInboundLotEvaluationResult EvaluateInboundLotCreation(
        FifoInboundLotRequest request,
        RoundingMode roundingMode = RoundingMode.AwayFromZero)
    {
        Guard.NotNull(request);
        ValidateRoundingMode(roundingMode);
        ValidateNotBackdated(request.MovementDate, request.LatestActiveAllocationDate);

        // Exact decimal division to 4-decimal storage ticks (DEC-M226-02).
        decimal exactUnitCostTicks =
            ((decimal)request.TotalInventoryCost.ScaledValue * LedgerDeskConstants.QuantityScale)
            / request.Quantity.ScaledValue;

        Money unitCost = Money.FromScaled(NumericRounding.RoundToInt64(exactUnitCostTicks, roundingMode));
        Money reconstructedInventoryCost = unitCost.MultiplyBy(request.Quantity, roundingMode);
        Money quantizationResidual = request.TotalInventoryCost - reconstructedInventoryCost;

        return new FifoInboundLotEvaluationResult(
            ItemId: request.ItemId,
            MovementType: request.MovementType,
            ReceivedDate: request.MovementDate,
            Quantity: request.Quantity,
            TotalInventoryCost: request.TotalInventoryCost,
            UnitCost: unitCost,
            ReconstructedInventoryCost: reconstructedInventoryCost,
            QuantizationResidual: quantizationResidual,
            RequiresFallbackAuditLog: false,
            FallbackAuditReason: null);
    }

    public FifoInboundLotEvaluationResult EvaluateUnlinkedSalesReturn(
        long itemId,
        DateOnly returnDate,
        Quantity returnQuantity,
        Money fallbackUnitCost,
        DateOnly? latestActiveAllocationDate = null,
        RoundingMode roundingMode = RoundingMode.AwayFromZero)
    {
        if (itemId <= 0L)
        {
            throw new ArgumentOutOfRangeException(nameof(itemId), itemId, "ItemId must be positive.");
        }

        if (!returnQuantity.IsPositive)
        {
            throw new ArgumentOutOfRangeException(nameof(returnQuantity), returnQuantity, "ReturnQuantity must be strictly positive.");
        }

        if (fallbackUnitCost.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(fallbackUnitCost), fallbackUnitCost, "FallbackUnitCost cannot be negative.");
        }

        ValidateRoundingMode(roundingMode);
        ValidateNotBackdated(returnDate, latestActiveAllocationDate);

        Money totalCost = fallbackUnitCost.MultiplyBy(returnQuantity, roundingMode);

        return new FifoInboundLotEvaluationResult(
            ItemId: itemId,
            MovementType: StockMovementType.SalesReturn,
            ReceivedDate: returnDate,
            Quantity: returnQuantity,
            TotalInventoryCost: totalCost,
            UnitCost: fallbackUnitCost,
            ReconstructedInventoryCost: totalCost,
            QuantizationResidual: Money.Zero,
            RequiresFallbackAuditLog: true,
            FallbackAuditReason: UnlinkedSalesReturnFallbackAuditReason);
    }

    public FifoValuationResult EvaluateOutboundConsumption(
        FifoOutboundRequest request,
        StockAllocationKind allocationKind = StockAllocationKind.Consumption,
        DateOnly? latestActiveAllocationDate = null,
        RoundingMode roundingMode = RoundingMode.AwayFromZero)
    {
        Guard.NotNull(request);
        ValidateRoundingMode(roundingMode);

        if (allocationKind is not (StockAllocationKind.Consumption
            or StockAllocationKind.AdjustmentReduce
            or StockAllocationKind.PurchaseReturnReverse))
        {
            throw new ArgumentOutOfRangeException(
                nameof(allocationKind),
                allocationKind,
                "Outbound FIFO consumption supports only Consumption, AdjustmentReduce, or PurchaseReturnReverse.");
        }

        ValidateNotBackdated(request.MovementDate, latestActiveAllocationDate);

        HashSet<long> seenLotIds = [];
        List<FifoLotSnapshot> eligibleLots = [];
        decimal availableEligibleTicks = 0m;

        foreach (FifoLotSnapshot lot in request.OpenLots)
        {
            if (!seenLotIds.Add(lot.StockLotId))
            {
                throw new ArgumentException($"Duplicate StockLotId {lot.StockLotId} supplied in OpenLots.", nameof(request));
            }

            // DEC-M226-01: Exclude depleted lots and unused future-dated lots (ReceivedDate > MovementDate)
            // without falsely rejecting an otherwise valid movement.
            if (!lot.RemainingQuantity.IsPositive || lot.ReceivedDate > request.MovementDate)
            {
                continue;
            }

            eligibleLots.Add(lot);
            availableEligibleTicks += lot.RemainingQuantity.ScaledValue;
        }

        if (availableEligibleTicks < request.RequestedQuantity.ScaledValue)
        {
            Quantity available = Quantity.FromScaled(checked((long)availableEligibleTicks));
            throw new InsufficientStockException(request.ItemId, request.RequestedQuantity, available);
        }

        // FIFO-RULE-03: Strict deterministic ordering (ReceivedDate ASC, StockLotId ASC).
        eligibleLots.Sort(static (left, right) =>
        {
            int dateCompare = left.ReceivedDate.CompareTo(right.ReceivedDate);
            return dateCompare != 0 ? dateCompare : left.StockLotId.CompareTo(right.StockLotId);
        });

        long remainingToConsumeTicks = request.RequestedQuantity.ScaledValue;
        List<FifoAllocationLineResult> allocations = [];

        foreach (FifoLotSnapshot lot in eligibleLots)
        {
            if (remainingToConsumeTicks == 0L)
            {
                break;
            }

            long takeTicks = Math.Min(remainingToConsumeTicks, lot.RemainingQuantity.ScaledValue);
            Quantity takeQuantity = Quantity.FromScaled(takeTicks);
            Money lineCost = lot.UnitCost.MultiplyBy(takeQuantity, roundingMode);

            allocations.Add(new FifoAllocationLineResult(
                StockLotId: lot.StockLotId,
                AllocationKind: allocationKind,
                Quantity: takeQuantity,
                UnitCost: lot.UnitCost,
                TotalCost: lineCost,
                ReferenceAllocationId: null));

            remainingToConsumeTicks -= takeTicks;
        }

        Money totalCost = SumAllocationCosts(allocations);

        return new FifoValuationResult(
            ItemId: request.ItemId,
            TotalQuantity: request.RequestedQuantity,
            TotalCost: totalCost,
            Allocations: allocations);
    }

    public FifoValuationResult EvaluateLinkedSalesReturn(
        FifoSalesReturnRequest request,
        DateOnly? latestActiveAllocationDate = null,
        RoundingMode roundingMode = RoundingMode.AwayFromZero)
    {
        Guard.NotNull(request);
        ValidateRoundingMode(roundingMode);
        ValidateNotBackdated(request.ReturnDate, latestActiveAllocationDate);

        if (request.OriginalSaleAllocations.Count == 0)
        {
            throw new ArgumentException(
                "At least one original sale consumption allocation is required for a linked Sales Return.",
                nameof(request));
        }

        HashSet<long> seenAllocationIds = [];
        List<FifoConsumptionAllocationSnapshot> restorableAllocations = [];
        decimal totalRestorableTicks = 0m;

        foreach (FifoConsumptionAllocationSnapshot allocation in request.OriginalSaleAllocations)
        {
            if (!seenAllocationIds.Add(allocation.LotAllocationId))
            {
                throw new ArgumentException(
                    $"Duplicate LotAllocationId {allocation.LotAllocationId} supplied in OriginalSaleAllocations.",
                    nameof(request));
            }

            if (allocation.RestorableQuantity.IsPositive)
            {
                restorableAllocations.Add(allocation);
                totalRestorableTicks += allocation.RestorableQuantity.ScaledValue;
            }
        }

        if (totalRestorableTicks < request.ReturnQuantity.ScaledValue)
        {
            Quantity totalRestorable = Quantity.FromScaled(checked((long)totalRestorableTicks));
            throw new InvalidOperationException(
                $"Linked Sales Return quantity ({request.ReturnQuantity}) exceeds remaining restorable quantity ({totalRestorable}) from the original sale (STOCK_RETURN_EXCEEDS_CONSUMED).");
        }

        // FIFO-RULE-04 (Patch 2A): Strict reverse allocation order (LotAllocationId DESC).
        restorableAllocations.Sort(static (left, right) => right.LotAllocationId.CompareTo(left.LotAllocationId));

        long remainingToRestoreTicks = request.ReturnQuantity.ScaledValue;
        List<FifoAllocationLineResult> allocations = [];

        foreach (FifoConsumptionAllocationSnapshot originalAllocation in restorableAllocations)
        {
            if (remainingToRestoreTicks == 0L)
            {
                break;
            }

            long restoreTicks = Math.Min(remainingToRestoreTicks, originalAllocation.RestorableQuantity.ScaledValue);
            Quantity restoreQuantity = Quantity.FromScaled(restoreTicks);
            Money lineCost = originalAllocation.UnitCost.MultiplyBy(restoreQuantity, roundingMode);

            allocations.Add(new FifoAllocationLineResult(
                StockLotId: originalAllocation.StockLotId,
                AllocationKind: StockAllocationKind.SalesReturnRestore,
                Quantity: restoreQuantity,
                UnitCost: originalAllocation.UnitCost,
                TotalCost: lineCost,
                ReferenceAllocationId: originalAllocation.LotAllocationId));

            remainingToRestoreTicks -= restoreTicks;
        }

        Money totalCost = SumAllocationCosts(allocations);

        return new FifoValuationResult(
            ItemId: request.ItemId,
            TotalQuantity: request.ReturnQuantity,
            TotalCost: totalCost,
            Allocations: allocations);
    }

    public FifoPurchaseReturnValuationResult EvaluateLinkedPurchaseReturn(
        FifoPurchaseReturnRequest request,
        Money? returnDocumentTaxableAmount = null,
        DateOnly? latestActiveAllocationDate = null,
        RoundingMode roundingMode = RoundingMode.AwayFromZero)
    {
        Guard.NotNull(request);
        ValidateRoundingMode(roundingMode);

        if (returnDocumentTaxableAmount.HasValue && returnDocumentTaxableAmount.Value.IsNegative)
        {
            throw new ArgumentOutOfRangeException(
                nameof(returnDocumentTaxableAmount),
                returnDocumentTaxableAmount,
                "ReturnDocumentTaxableAmount cannot be negative.");
        }

        ValidateNotBackdated(request.ReturnDate, latestActiveAllocationDate);

        if (request.ReturnDate < request.OriginalLot.ReceivedDate)
        {
            throw new InvalidOperationException(
                $"Purchase Return date ({request.ReturnDate:yyyy-MM-dd}) cannot precede original lot receipt date ({request.OriginalLot.ReceivedDate:yyyy-MM-dd}).");
        }

        if (request.ReturnQuantity > request.OriginalLot.RemainingQuantity)
        {
            throw new InsufficientOriginalLotException(
                request.ItemId,
                request.OriginalLot.StockLotId,
                request.ReturnQuantity,
                request.OriginalLot.RemainingQuantity);
        }

        Money reversedInventoryCost = request.OriginalLot.UnitCost.MultiplyBy(request.ReturnQuantity, roundingMode);

        FifoAllocationLineResult line = new(
            StockLotId: request.OriginalLot.StockLotId,
            AllocationKind: StockAllocationKind.PurchaseReturnReverse,
            Quantity: request.ReturnQuantity,
            UnitCost: request.OriginalLot.UnitCost,
            TotalCost: reversedInventoryCost,
            ReferenceAllocationId: null);

        FifoValuationResult valuation = new(
            ItemId: request.ItemId,
            TotalQuantity: request.ReturnQuantity,
            TotalCost: reversedInventoryCost,
            Allocations: [line]);

        Money? costVariance = returnDocumentTaxableAmount.HasValue
            ? returnDocumentTaxableAmount.Value - reversedInventoryCost
            : null;

        return new FifoPurchaseReturnValuationResult(
            Valuation: valuation,
            ReturnDocumentTaxableAmount: returnDocumentTaxableAmount,
            CostVariance: costVariance);
    }

    public FifoFallbackValuationResult EvaluateUnlinkedPurchaseReturn(
        FifoOutboundRequest request,
        DateOnly? latestActiveAllocationDate = null,
        RoundingMode roundingMode = RoundingMode.AwayFromZero)
    {
        Guard.NotNull(request);

        FifoValuationResult valuation = EvaluateOutboundConsumption(
            request: request,
            allocationKind: StockAllocationKind.PurchaseReturnReverse,
            latestActiveAllocationDate: latestActiveAllocationDate,
            roundingMode: roundingMode);

        return new FifoFallbackValuationResult(
            Valuation: valuation,
            RequiresFallbackAuditLog: true,
            FallbackAuditReason: UnlinkedPurchaseReturnFallbackAuditReason);
    }

    public FifoValuationResult EvaluateOutboundReversal(
        long itemId,
        DateOnly reversalDate,
        IReadOnlyList<FifoReversibleAllocationSnapshot> allocationsToReverse,
        DateOnly? latestActiveAllocationDate = null,
        RoundingMode roundingMode = RoundingMode.AwayFromZero)
    {
        return EvaluateAllocationReversals(
            itemId: itemId,
            reversalDate: reversalDate,
            allocationsToReverse: allocationsToReverse,
            isRestoringStock: true,
            latestActiveAllocationDate: latestActiveAllocationDate,
            roundingMode: roundingMode);
    }

    public FifoValuationResult EvaluateSalesReturnReversal(
        long itemId,
        DateOnly reversalDate,
        IReadOnlyList<FifoReversibleAllocationSnapshot> salesReturnAllocationsToReverse,
        DateOnly? latestActiveAllocationDate = null,
        RoundingMode roundingMode = RoundingMode.AwayFromZero)
    {
        return EvaluateAllocationReversals(
            itemId: itemId,
            reversalDate: reversalDate,
            allocationsToReverse: salesReturnAllocationsToReverse,
            isRestoringStock: false,
            latestActiveAllocationDate: latestActiveAllocationDate,
            roundingMode: roundingMode);
    }

    public FifoValuationResult EvaluateInboundLotReversal(
        FifoLotSnapshot originalLot,
        DateOnly reversalDate,
        bool isAlreadyReversed = false,
        DateOnly? latestActiveAllocationDate = null,
        RoundingMode roundingMode = RoundingMode.AwayFromZero)
    {
        Guard.NotNull(originalLot);
        ValidateRoundingMode(roundingMode);
        ValidateNotBackdated(reversalDate, latestActiveAllocationDate);

        if (isAlreadyReversed)
        {
            throw new InvalidOperationException(
                $"Inbound stock lot {originalLot.StockLotId} has already been reversed; duplicate reversal is prohibited.");
        }

        if (reversalDate < originalLot.ReceivedDate)
        {
            throw new InvalidOperationException(
                $"Inbound lot reversal date ({reversalDate:yyyy-MM-dd}) cannot precede original lot receipt date ({originalLot.ReceivedDate:yyyy-MM-dd}).");
        }

        // FIFO-RULE-05 #2: Inbound lot reversal is permitted only if the lot is completely unconsumed.
        if (originalLot.RemainingQuantity != originalLot.OriginalQuantity)
        {
            throw new InsufficientOriginalLotException(
                originalLot.ItemId,
                originalLot.StockLotId,
                originalLot.OriginalQuantity,
                originalLot.RemainingQuantity);
        }

        Money totalCost = originalLot.UnitCost.MultiplyBy(originalLot.OriginalQuantity, roundingMode);

        FifoAllocationLineResult line = new(
            StockLotId: originalLot.StockLotId,
            AllocationKind: StockAllocationKind.ReversalConsume,
            Quantity: originalLot.OriginalQuantity,
            UnitCost: originalLot.UnitCost,
            TotalCost: totalCost,
            ReferenceAllocationId: null);

        return new FifoValuationResult(
            ItemId: originalLot.ItemId,
            TotalQuantity: originalLot.OriginalQuantity,
            TotalCost: totalCost,
            Allocations: [line]);
    }

    public Quantity ReconcileLotRemainingQuantity(
        Quantity originalQuantity,
        IEnumerable<FifoAllocationLineResult> allocations)
    {
        if (!originalQuantity.IsPositive)
        {
            throw new ArgumentOutOfRangeException(
                nameof(originalQuantity),
                originalQuantity,
                "OriginalQuantity must be strictly positive.");
        }

        Guard.NotNull(allocations);

        decimal remainingTicks = originalQuantity.ScaledValue;

        foreach (FifoAllocationLineResult allocation in allocations)
        {
            Guard.NotNull(allocation);

            switch (allocation.AllocationKind)
            {
                case StockAllocationKind.Consumption:
                case StockAllocationKind.PurchaseReturnReverse:
                case StockAllocationKind.AdjustmentReduce:
                case StockAllocationKind.ReversalConsume:
                    remainingTicks -= allocation.Quantity.ScaledValue;
                    break;

                case StockAllocationKind.SalesReturnRestore:
                case StockAllocationKind.ReversalRestore:
                    remainingTicks += allocation.Quantity.ScaledValue;
                    break;

                default:
                    throw new ArgumentOutOfRangeException(
                        nameof(allocations),
                        allocation.AllocationKind,
                        "Unsupported stock allocation kind.");
            }
        }

        if (remainingTicks < 0m)
        {
            throw new InvalidOperationException(
                "Reconciled lot remaining quantity cannot be negative (STOCK_OVER_CONSUMPTION).");
        }

        if (remainingTicks > originalQuantity.ScaledValue)
        {
            throw new InvalidOperationException(
                "Reconciled lot remaining quantity cannot exceed OriginalQuantity (STOCK_OVER_RESTORATION).");
        }

        return Quantity.FromScaled(checked((long)remainingTicks));
    }

    public FifoClosingValuationResult CalculateClosingInventoryValuation(
        IEnumerable<FifoLotSnapshot> openLots,
        RoundingMode roundingMode = RoundingMode.AwayFromZero)
    {
        Guard.NotNull(openLots);
        ValidateRoundingMode(roundingMode);

        HashSet<long> seenLotIds = [];
        decimal totalRemainingTicks = 0m;
        decimal totalValueTicks = 0m;
        int openLotCount = 0;

        foreach (FifoLotSnapshot lot in openLots)
        {
            Guard.NotNull(lot);

            if (!seenLotIds.Add(lot.StockLotId))
            {
                throw new ArgumentException($"Duplicate StockLotId {lot.StockLotId} supplied in openLots.", nameof(openLots));
            }

            if (!lot.RemainingQuantity.IsPositive)
            {
                continue;
            }

            openLotCount++;
            totalRemainingTicks += lot.RemainingQuantity.ScaledValue;
            Money lotValue = lot.UnitCost.MultiplyBy(lot.RemainingQuantity, roundingMode);
            totalValueTicks += lotValue.ScaledValue;
        }

        return new FifoClosingValuationResult(
            TotalRemainingQuantity: Quantity.FromScaled(checked((long)totalRemainingTicks)),
            TotalClosingValue: Money.FromScaled(checked((long)totalValueTicks)),
            OpenLotCount: openLotCount);
    }

    private FifoValuationResult EvaluateAllocationReversals(
        long itemId,
        DateOnly reversalDate,
        IReadOnlyList<FifoReversibleAllocationSnapshot> allocationsToReverse,
        bool isRestoringStock,
        DateOnly? latestActiveAllocationDate,
        RoundingMode roundingMode)
    {
        if (itemId <= 0L)
        {
            throw new ArgumentOutOfRangeException(nameof(itemId), itemId, "ItemId must be positive.");
        }

        Guard.NotNull(allocationsToReverse);
        ValidateRoundingMode(roundingMode);
        ValidateNotBackdated(reversalDate, latestActiveAllocationDate);

        if (allocationsToReverse.Count == 0)
        {
            throw new ArgumentException("At least one allocation snapshot is required for reversal.", nameof(allocationsToReverse));
        }

        HashSet<long> seenAllocationIds = [];
        Dictionary<long, (Quantity Original, Quantity CurrentRemaining, decimal CumulativeDeltaTicks)> lotTrackers = [];
        List<FifoAllocationLineResult> resultLines = new(allocationsToReverse.Count);
        decimal totalQuantityTicks = 0m;

        StockAllocationKind targetKind = isRestoringStock
            ? StockAllocationKind.ReversalRestore
            : StockAllocationKind.ReversalConsume;

        foreach (FifoReversibleAllocationSnapshot snapshot in allocationsToReverse)
        {
            Guard.NotNull(snapshot);

            if (!seenAllocationIds.Add(snapshot.LotAllocationId))
            {
                throw new ArgumentException(
                    $"Duplicate LotAllocationId {snapshot.LotAllocationId} supplied in reversal request.",
                    nameof(allocationsToReverse));
            }

            if (isRestoringStock)
            {
                if (snapshot.OriginalAllocationKind is not (StockAllocationKind.Consumption
                    or StockAllocationKind.PurchaseReturnReverse
                    or StockAllocationKind.AdjustmentReduce))
                {
                    throw new InvalidOperationException(
                        $"Outbound reversal cannot reverse allocation {snapshot.LotAllocationId} of kind '{snapshot.OriginalAllocationKind}'.");
                }
            }
            else if (snapshot.OriginalAllocationKind != StockAllocationKind.SalesReturnRestore)
            {
                throw new InvalidOperationException(
                    $"Sales return reversal requires OriginalAllocationKind.SalesReturnRestore, but allocation {snapshot.LotAllocationId} has kind '{snapshot.OriginalAllocationKind}'.");
            }

            if (snapshot.ReversibleQuantity.IsZero)
            {
                throw new InvalidOperationException(
                    $"Allocation {snapshot.LotAllocationId} has already been fully reversed; duplicate reversal is prohibited.");
            }

            Quantity quantityToReverse = snapshot.RequestedReversalQuantity ?? snapshot.ReversibleQuantity;
            if (quantityToReverse > snapshot.ReversibleQuantity)
            {
                throw new InvalidOperationException(
                    $"Requested reversal quantity ({quantityToReverse}) for allocation {snapshot.LotAllocationId} exceeds remaining reversible quantity ({snapshot.ReversibleQuantity}).");
            }

            if (!lotTrackers.TryGetValue(snapshot.StockLotId, out (Quantity Original, Quantity CurrentRemaining, decimal CumulativeDeltaTicks) tracker))
            {
                tracker = (snapshot.CurrentLotOriginalQuantity, snapshot.CurrentLotRemainingQuantity, 0m);
            }
            else if (tracker.Original != snapshot.CurrentLotOriginalQuantity
                     || tracker.CurrentRemaining != snapshot.CurrentLotRemainingQuantity)
            {
                throw new ArgumentException(
                    $"Conflicting parent lot bounds supplied for StockLotId {snapshot.StockLotId}.",
                    nameof(allocationsToReverse));
            }

            decimal updatedCumulativeTicks = tracker.CumulativeDeltaTicks + quantityToReverse.ScaledValue;

            if (isRestoringStock)
            {
                if ((decimal)tracker.CurrentRemaining.ScaledValue + updatedCumulativeTicks > tracker.Original.ScaledValue)
                {
                    throw new InvalidOperationException(
                        $"Reversing allocation {snapshot.LotAllocationId} would restore lot {snapshot.StockLotId} above its OriginalQuantity ({tracker.Original}) (STOCK_OVER_RESTORATION).");
                }
            }
            else if (updatedCumulativeTicks > tracker.CurrentRemaining.ScaledValue)
            {
                throw new InsufficientStockException(
                    itemId,
                    Quantity.FromScaled(checked((long)updatedCumulativeTicks)),
                    tracker.CurrentRemaining);
            }

            lotTrackers[snapshot.StockLotId] = (tracker.Original, tracker.CurrentRemaining, updatedCumulativeTicks);

            Money lineCost = snapshot.UnitCost.MultiplyBy(quantityToReverse, roundingMode);
            resultLines.Add(new FifoAllocationLineResult(
                StockLotId: snapshot.StockLotId,
                AllocationKind: targetKind,
                Quantity: quantityToReverse,
                UnitCost: snapshot.UnitCost,
                TotalCost: lineCost,
                ReferenceAllocationId: snapshot.LotAllocationId));

            totalQuantityTicks += quantityToReverse.ScaledValue;
        }

        Money totalCost = SumAllocationCosts(resultLines);

        return new FifoValuationResult(
            ItemId: itemId,
            TotalQuantity: Quantity.FromScaled(checked((long)totalQuantityTicks)),
            TotalCost: totalCost,
            Allocations: resultLines);
    }

    private static Money SumAllocationCosts(IReadOnlyList<FifoAllocationLineResult> allocations)
    {
        decimal totalTicks = 0m;
        foreach (FifoAllocationLineResult line in allocations)
        {
            totalTicks += line.TotalCost.ScaledValue;
        }

        return Money.FromScaled(checked((long)totalTicks));
    }

    private static void ValidateRoundingMode(RoundingMode roundingMode)
    {
        if (!Enum.IsDefined(roundingMode))
        {
            throw new ArgumentOutOfRangeException(nameof(roundingMode), roundingMode, "Invalid rounding mode.");
        }
    }
}

