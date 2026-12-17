using LedgerDesk.Calculations.Contracts;
using LedgerDesk.Calculations.Inventory;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Numeric;
using Xunit;

namespace LedgerDesk.Calculations.Tests.Inventory;

public sealed class FifoStockValuationEngineTests
{
    private readonly FifoStockValuationEngine _engine = new();

    private static Money M(decimal amount) => Money.FromDecimalExact(amount);

    private static Quantity Q(decimal quantity) => Quantity.FromDecimalExact(quantity);

    // =========================================================================
    // 1. Strategy Identity & Inbound Lot Creation (DEC-M226-01, DEC-M226-02, UQ-FIFO-RESIDUAL-01)
    // =========================================================================

    [Fact]
    public void CostingMethod_IsFifo()
    {
        Assert.IsAssignableFrom<IStockValuationStrategy>(_engine);
        Assert.Equal(StockCostingMethod.Fifo, _engine.CostingMethod);
    }

    [Fact]
    public void EvaluateInboundLotCreation_TstPur01AndTstPur01B_DeriveExactUnitCostsWithZeroResidual()
    {
        // TST-PUR-01: Capitalized Freight Purchase -> Inventory 2,190.00 / 20 = 109.5000 exact.
        FifoInboundLotEvaluationResult pur01 = _engine.EvaluateInboundLotCreation(new FifoInboundLotRequest(
            ItemId: 1L,
            MovementType: StockMovementType.Purchase,
            MovementDate: new DateOnly(2026, 4, 2),
            Quantity: Q(20m),
            TotalInventoryCost: M(2_190m)));

        Assert.Equal(M(109.50m), pur01.UnitCost);
        Assert.Equal(M(2_190m), pur01.ReconstructedInventoryCost);
        Assert.Equal(Money.Zero, pur01.QuantizationResidual);
        Assert.False(pur01.RequiresFallbackAuditLog);
        Assert.Null(pur01.FallbackAuditReason);

        // TST-PUR-01B: Expensed Freight Purchase -> Inventory 2,090.00 / 20 = 104.5000 exact.
        FifoInboundLotEvaluationResult pur01B = _engine.EvaluateInboundLotCreation(new FifoInboundLotRequest(
            ItemId: 1L,
            MovementType: StockMovementType.Purchase,
            MovementDate: new DateOnly(2026, 4, 2),
            Quantity: Q(20m),
            TotalInventoryCost: M(2_090m)));

        Assert.Equal(M(104.50m), pur01B.UnitCost);
        Assert.Equal(M(2_090m), pur01B.ReconstructedInventoryCost);
        Assert.Equal(Money.Zero, pur01B.QuantizationResidual);
    }

    [Fact]
    public void EvaluateInboundLotCreation_NonTerminatingDivision_ExposesPositiveAndNegativeQuantizationResiduals()
    {
        // Positive residual: 100.0000 / 3 = 33.3333 -> Reconstructed = 99.9999 -> Residual = +0.0001 (+1 tick).
        FifoInboundLotEvaluationResult positiveResidual = _engine.EvaluateInboundLotCreation(new FifoInboundLotRequest(
            ItemId: 1L,
            MovementType: StockMovementType.Purchase,
            MovementDate: new DateOnly(2026, 4, 5),
            Quantity: Q(3m),
            TotalInventoryCost: M(100m)));

        Assert.Equal(M(33.3333m), positiveResidual.UnitCost);
        Assert.Equal(M(99.9999m), positiveResidual.ReconstructedInventoryCost);
        Assert.Equal(Money.FromScaled(1L), positiveResidual.QuantizationResidual);
        Assert.Equal(positiveResidual.TotalInventoryCost, positiveResidual.ReconstructedInventoryCost + positiveResidual.QuantizationResidual);

        // Negative residual: 200.0000 / 3 = 66.6667 -> Reconstructed = 200.0001 -> Residual = -0.0001 (-1 tick).
        FifoInboundLotEvaluationResult negativeResidual = _engine.EvaluateInboundLotCreation(new FifoInboundLotRequest(
            ItemId: 1L,
            MovementType: StockMovementType.Purchase,
            MovementDate: new DateOnly(2026, 4, 5),
            Quantity: Q(3m),
            TotalInventoryCost: M(200m)));

        Assert.Equal(M(66.6667m), negativeResidual.UnitCost);
        Assert.Equal(M(200.0001m), negativeResidual.ReconstructedInventoryCost);
        Assert.Equal(Money.FromScaled(-1L), negativeResidual.QuantizationResidual);
        Assert.Equal(negativeResidual.TotalInventoryCost, negativeResidual.ReconstructedInventoryCost + negativeResidual.QuantizationResidual);
    }

    [Theory]
    [InlineData(StockMovementType.Opening)]
    [InlineData(StockMovementType.Purchase)]
    [InlineData(StockMovementType.AdjustmentAdd)]
    public void EvaluateInboundLotCreation_BackdatedInboundMovements_AreRejectedAndSameDayOrLaterAccepted(StockMovementType movementType)
    {
        DateOnly latestActive = new(2026, 4, 10);

        // Backdated (< latestActive) MUST throw BackdatedStockConflictException.
        BackdatedStockConflictException ex = Assert.Throws<BackdatedStockConflictException>(() =>
            _engine.EvaluateInboundLotCreation(new FifoInboundLotRequest(
                ItemId: 1L,
                MovementType: movementType,
                MovementDate: new DateOnly(2026, 4, 9),
                Quantity: Q(5m),
                TotalInventoryCost: M(500m),
                LatestActiveAllocationDate: latestActive)));

        Assert.Equal(new DateOnly(2026, 4, 9), ex.CandidateMovementDate);
        Assert.Equal(latestActive, ex.LatestActiveAllocationDate);

        // Same-day (== latestActive) MUST succeed.
        FifoInboundLotEvaluationResult sameDay = _engine.EvaluateInboundLotCreation(new FifoInboundLotRequest(
            ItemId: 1L,
            MovementType: movementType,
            MovementDate: latestActive,
            Quantity: Q(5m),
            TotalInventoryCost: M(500m),
            LatestActiveAllocationDate: latestActive));
        Assert.Equal(M(100m), sameDay.UnitCost);

        // Later (> latestActive) MUST succeed.
        FifoInboundLotEvaluationResult laterDay = _engine.EvaluateInboundLotCreation(new FifoInboundLotRequest(
            ItemId: 1L,
            MovementType: movementType,
            MovementDate: new DateOnly(2026, 4, 11),
            Quantity: Q(5m),
            TotalInventoryCost: M(500m),
            LatestActiveAllocationDate: latestActive));
        Assert.Equal(M(100m), laterDay.UnitCost);
    }

    // =========================================================================
    // 2. Outbound FIFO Consumption & Future-Dated Lot Isolation (DEC-M226-01, FIFO-RULE-03)
    // =========================================================================

    [Fact]
    public void EvaluateOutboundConsumption_TstDb0204_ConsumesStrictFifoAcrossMultipleLots()
    {
        // Passed deliberately unsorted to verify deterministic (ReceivedDate ASC, StockLotId ASC) sorting.
        FifoLotSnapshot lot2 = new(2L, 1L, new DateOnly(2026, 4, 2), Q(20m), Q(20m), M(104.50m));
        FifoLotSnapshot lot1 = new(1L, 1L, new DateOnly(2026, 4, 1), Q(10m), Q(10m), M(600m));

        FifoValuationResult result = _engine.EvaluateOutboundConsumption(new FifoOutboundRequest(
            ItemId: 1L,
            MovementDate: new DateOnly(2026, 4, 5),
            RequestedQuantity: Q(15m),
            OpenLots: [lot2, lot1]));

        Assert.Equal(1L, result.ItemId);
        Assert.Equal(Q(15m), result.TotalQuantity);
        Assert.Equal(M(6_522.50m), result.TotalCost);
        Assert.Equal(2, result.Allocations.Count);

        Assert.Equal(1L, result.Allocations[0].StockLotId);
        Assert.Equal(StockAllocationKind.Consumption, result.Allocations[0].AllocationKind);
        Assert.Equal(Q(10m), result.Allocations[0].Quantity);
        Assert.Equal(M(600m), result.Allocations[0].UnitCost);
        Assert.Equal(M(6_000m), result.Allocations[0].TotalCost);
        Assert.Null(result.Allocations[0].ReferenceAllocationId);

        Assert.Equal(2L, result.Allocations[1].StockLotId);
        Assert.Equal(Q(5m), result.Allocations[1].Quantity);
        Assert.Equal(M(104.50m), result.Allocations[1].UnitCost);
        Assert.Equal(M(522.50m), result.Allocations[1].TotalCost);
    }

    [Fact]
    public void EvaluateOutboundConsumption_SameDayLotsTieBreakByStockLotIdAscAndSkipDepletedLots()
    {
        DateOnly sameDay = new(2026, 4, 2);
        FifoLotSnapshot depleted = new(1L, 1L, new DateOnly(2026, 4, 1), Q(10m), Quantity.Zero, M(50m));
        FifoLotSnapshot lot20 = new(20L, 1L, sameDay, Q(5m), Q(5m), M(200m));
        FifoLotSnapshot lot10 = new(10L, 1L, sameDay, Q(4m), Q(4m), M(100m));

        FifoValuationResult result = _engine.EvaluateOutboundConsumption(new FifoOutboundRequest(
            ItemId: 1L,
            MovementDate: sameDay,
            RequestedQuantity: Q(6m),
            OpenLots: [lot20, depleted, lot10]));

        Assert.Equal(2, result.Allocations.Count);
        Assert.Equal(10L, result.Allocations[0].StockLotId);
        Assert.Equal(Q(4m), result.Allocations[0].Quantity);
        Assert.Equal(20L, result.Allocations[1].StockLotId);
        Assert.Equal(Q(2m), result.Allocations[1].Quantity);
        Assert.Equal(M(800m), result.TotalCost);
    }

    [Fact]
    public void EvaluateOutboundConsumption_DecM22601_ExcludesUnusedFutureDatedLotsWithoutFalseRejectionAndReportsEligibleAvailabilityOnly()
    {
        FifoLotSnapshot eligibleLot = new(1L, 1L, new DateOnly(2026, 4, 1), Q(10m), Q(10m), M(100m));
        FifoLotSnapshot futureLot = new(2L, 1L, new DateOnly(2026, 4, 15), Q(50m), Q(50m), M(80m));

        // Valid movement on 2026-04-05 covered by eligibleLot MUST succeed despite futureLot existing in snapshot.
        FifoValuationResult validSale = _engine.EvaluateOutboundConsumption(new FifoOutboundRequest(
            ItemId: 1L,
            MovementDate: new DateOnly(2026, 4, 5),
            RequestedQuantity: Q(8m),
            OpenLots: [futureLot, eligibleLot]));

        FifoAllocationLineResult onlyLine = Assert.Single(validSale.Allocations);
        Assert.Equal(1L, onlyLine.StockLotId);
        Assert.Equal(Q(8m), onlyLine.Quantity);
        Assert.Equal(M(800m), validSale.TotalCost);

        // Requesting 12 units on 2026-04-05 MUST NOT consume futureLot; throws InsufficientStockException with AvailableQuantity = 10.
        InsufficientStockException ex = Assert.Throws<InsufficientStockException>(() =>
            _engine.EvaluateOutboundConsumption(new FifoOutboundRequest(
                ItemId: 1L,
                MovementDate: new DateOnly(2026, 4, 5),
                RequestedQuantity: Q(12m),
                OpenLots: [eligibleLot, futureLot])));

        Assert.IsAssignableFrom<InvalidOperationException>(ex);
        Assert.Equal(1L, ex.ItemId);
        Assert.Equal(Q(12m), ex.RequestedQuantity);
        Assert.Equal(Q(10m), ex.AvailableQuantity);
    }

    [Fact]
    public void EvaluateOutboundConsumption_TstDb0205OverConsumptionAndTstDb0209CrossFyCarryoverAndBackdateGuard()
    {
        // TST-DB02-05: Outbound 11 > remaining 10 throws InsufficientStockException.
        FifoLotSnapshot lot1 = new(1L, 1L, new DateOnly(2025, 11, 10), Q(10m), Q(10m), M(600m));
        Assert.Throws<InsufficientStockException>(() => _engine.EvaluateOutboundConsumption(new FifoOutboundRequest(
            ItemId: 1L,
            MovementDate: new DateOnly(2026, 4, 15),
            RequestedQuantity: Q(11m),
            OpenLots: [lot1])));

        // TST-DB02-09: Carryover lot from prior FY (2025-11-10) consumed cleanly in new FY (2026-04-15) with AdjustmentReduce.
        FifoValuationResult carryover = _engine.EvaluateOutboundConsumption(
            request: new FifoOutboundRequest(1L, new DateOnly(2026, 4, 15), Q(2m), [lot1]),
            allocationKind: StockAllocationKind.AdjustmentReduce,
            latestActiveAllocationDate: new DateOnly(2026, 4, 10));

        Assert.Equal(StockAllocationKind.AdjustmentReduce, Assert.Single(carryover.Allocations).AllocationKind);
        Assert.Equal(M(1_200m), carryover.TotalCost);

        // Backdated outbound movement rejected.
        Assert.Throws<BackdatedStockConflictException>(() => _engine.EvaluateOutboundConsumption(
            request: new FifoOutboundRequest(1L, new DateOnly(2026, 4, 9), Q(2m), [lot1]),
            latestActiveAllocationDate: new DateOnly(2026, 4, 10)));
    }

    // =========================================================================
    // 3. Linked & Unlinked Sales Returns (FIFO-RULE-04, TST-DB02-06, TST-DB02-07)
    // =========================================================================

    [Fact]
    public void EvaluateLinkedSalesReturn_TstDb0206_RestoresInReverseLotAllocationIdDescOrder()
    {
        // Original Sale consumed alloc#1 (Lot 1: 10@600) then alloc#2 (Lot 2: 5@104.50).
        // Returning 7 units MUST restore 5@104.50 from alloc#2 first, then 2@600 from alloc#1 = 1,722.50.
        FifoConsumptionAllocationSnapshot alloc1 = new(101L, 1L, Q(10m), Quantity.Zero, M(600m));
        FifoConsumptionAllocationSnapshot alloc2 = new(102L, 2L, Q(5m), Quantity.Zero, M(104.50m));

        FifoValuationResult result = _engine.EvaluateLinkedSalesReturn(
            new FifoSalesReturnRequest(1L, new DateOnly(2026, 4, 6), Q(7m), [alloc1, alloc2]),
            latestActiveAllocationDate: new DateOnly(2026, 4, 5));

        Assert.Equal(Q(7m), result.TotalQuantity);
        Assert.Equal(M(1_722.50m), result.TotalCost);
        Assert.Equal(2, result.Allocations.Count);

        Assert.Equal(2L, result.Allocations[0].StockLotId);
        Assert.Equal(StockAllocationKind.SalesReturnRestore, result.Allocations[0].AllocationKind);
        Assert.Equal(Q(5m), result.Allocations[0].Quantity);
        Assert.Equal(M(104.50m), result.Allocations[0].UnitCost);
        Assert.Equal(M(522.50m), result.Allocations[0].TotalCost);
        Assert.Equal(102L, result.Allocations[0].ReferenceAllocationId);

        Assert.Equal(1L, result.Allocations[1].StockLotId);
        Assert.Equal(Q(2m), result.Allocations[1].Quantity);
        Assert.Equal(M(600m), result.Allocations[1].UnitCost);
        Assert.Equal(M(1_200m), result.Allocations[1].TotalCost);
        Assert.Equal(101L, result.Allocations[1].ReferenceAllocationId);
    }

    [Fact]
    public void EvaluateLinkedSalesReturn_TstDb0207_RepeatedPartialReturnsAndOverReturnRejection()
    {
        // alloc#2 already had 3 of 5 restored -> only 2 left on alloc#2, plus 10 on alloc#1.
        FifoConsumptionAllocationSnapshot alloc1 = new(101L, 1L, Q(10m), Q(10m), M(600m)); // exhausted
        FifoConsumptionAllocationSnapshot alloc2 = new(102L, 2L, Q(5m), Q(3m), M(104.50m)); // 2 left

        FifoValuationResult secondReturn = _engine.EvaluateLinkedSalesReturn(
            new FifoSalesReturnRequest(1L, new DateOnly(2026, 4, 7), Q(2m), [alloc1, alloc2]));

        FifoAllocationLineResult line = Assert.Single(secondReturn.Allocations);
        Assert.Equal(102L, line.ReferenceAllocationId);
        Assert.Equal(Q(2m), line.Quantity);
        Assert.Equal(M(209m), line.TotalCost);

        // Attempting 3 when only 2 remain MUST throw InvalidOperationException (STOCK_RETURN_EXCEEDS_CONSUMED).
        Assert.Throws<InvalidOperationException>(() => _engine.EvaluateLinkedSalesReturn(
            new FifoSalesReturnRequest(1L, new DateOnly(2026, 4, 7), Q(3m), [alloc1, alloc2])));

        // Backdated linked sales return rejected.
        Assert.Throws<BackdatedStockConflictException>(() => _engine.EvaluateLinkedSalesReturn(
            new FifoSalesReturnRequest(1L, new DateOnly(2026, 4, 4), Q(1m), [alloc2]),
            latestActiveAllocationDate: new DateOnly(2026, 4, 5)));
    }

    [Fact]
    public void EvaluateUnlinkedSalesReturn_ExposesFallbackAuditMetadataAndEnforcesBackdateGuard()
    {
        FifoInboundLotEvaluationResult unlinked = _engine.EvaluateUnlinkedSalesReturn(
            itemId: 1L,
            returnDate: new DateOnly(2026, 4, 8),
            returnQuantity: Q(3m),
            fallbackUnitCost: M(104.50m),
            latestActiveAllocationDate: new DateOnly(2026, 4, 8));

        Assert.Equal(StockMovementType.SalesReturn, unlinked.MovementType);
        Assert.Equal(M(104.50m), unlinked.UnitCost);
        Assert.Equal(M(313.50m), unlinked.TotalInventoryCost);
        Assert.Equal(M(313.50m), unlinked.ReconstructedInventoryCost);
        Assert.Equal(Money.Zero, unlinked.QuantizationResidual);
        Assert.True(unlinked.RequiresFallbackAuditLog);
        Assert.Equal(FifoStockValuationEngine.UnlinkedSalesReturnFallbackAuditReason, unlinked.FallbackAuditReason);

        Assert.Throws<BackdatedStockConflictException>(() => _engine.EvaluateUnlinkedSalesReturn(
            itemId: 1L,
            returnDate: new DateOnly(2026, 4, 7),
            returnQuantity: Q(3m),
            fallbackUnitCost: M(104.50m),
            latestActiveAllocationDate: new DateOnly(2026, 4, 8)));
    }

    // =========================================================================
    // 4. Linked & Unlinked Purchase Returns (FIFO-RULE-05, TST-DB02-08)
    // =========================================================================

    [Fact]
    public void EvaluateLinkedPurchaseReturn_ValidReturnCostVarianceOverReturnAndDateGuards()
    {
        FifoLotSnapshot lot2 = new(2L, 1L, new DateOnly(2026, 4, 2), Q(20m), Q(18m), M(104.50m));

        // Valid return of 2 units with positive and negative debit-note variance.
        FifoPurchaseReturnValuationResult exactMatch = _engine.EvaluateLinkedPurchaseReturn(
            new FifoPurchaseReturnRequest(1L, new DateOnly(2026, 4, 8), Q(2m), lot2),
            returnDocumentTaxableAmount: M(209m),
            latestActiveAllocationDate: new DateOnly(2026, 4, 7));

        Assert.Equal(M(209m), exactMatch.Valuation.TotalCost);
        Assert.Equal(StockAllocationKind.PurchaseReturnReverse, Assert.Single(exactMatch.Valuation.Allocations).AllocationKind);
        Assert.Null(Assert.Single(exactMatch.Valuation.Allocations).ReferenceAllocationId);
        Assert.Equal(Money.Zero, exactMatch.CostVariance);

        // Capitalized freight lot (109.50/unit) returned at invoice rate 104.50/unit -> negative variance (-10.00).
        FifoLotSnapshot capitalizedLot = new(3L, 1L, new DateOnly(2026, 4, 2), Q(20m), Q(20m), M(109.50m));
        FifoPurchaseReturnValuationResult varianceResult = _engine.EvaluateLinkedPurchaseReturn(
            new FifoPurchaseReturnRequest(1L, new DateOnly(2026, 4, 8), Q(2m), capitalizedLot),
            returnDocumentTaxableAmount: M(209m));

        Assert.Equal(M(219m), varianceResult.Valuation.TotalCost);
        Assert.Equal(M(-10m), varianceResult.CostVariance);

        // TST-DB02-08: Return 19 > remaining 18 throws InsufficientOriginalLotException.
        InsufficientOriginalLotException ex = Assert.Throws<InsufficientOriginalLotException>(() =>
            _engine.EvaluateLinkedPurchaseReturn(new FifoPurchaseReturnRequest(1L, new DateOnly(2026, 4, 8), Q(19m), lot2)));

        Assert.IsAssignableFrom<InvalidOperationException>(ex);
        Assert.Equal(2L, ex.StockLotId);
        Assert.Equal(Q(19m), ex.RequestedQuantity);
        Assert.Equal(Q(18m), ex.RemainingQuantity);

        // Return date earlier than lot received date rejected.
        Assert.Throws<InvalidOperationException>(() =>
            _engine.EvaluateLinkedPurchaseReturn(new FifoPurchaseReturnRequest(1L, new DateOnly(2026, 4, 1), Q(1m), lot2)));

        // Backdated linked purchase return rejected.
        Assert.Throws<BackdatedStockConflictException>(() =>
            _engine.EvaluateLinkedPurchaseReturn(
                new FifoPurchaseReturnRequest(1L, new DateOnly(2026, 4, 6), Q(1m), lot2),
                latestActiveAllocationDate: new DateOnly(2026, 4, 7)));
    }

    [Fact]
    public void EvaluateUnlinkedPurchaseReturn_ConsumesFifoAndExposesFallbackAuditMetadata()
    {
        FifoLotSnapshot lot1 = new(1L, 1L, new DateOnly(2026, 4, 1), Q(5m), Q(3m), M(100m));
        FifoLotSnapshot lot2 = new(2L, 1L, new DateOnly(2026, 4, 2), Q(10m), Q(10m), M(120m));
        FifoLotSnapshot futureLot = new(3L, 1L, new DateOnly(2026, 4, 20), Q(10m), Q(10m), M(90m));

        FifoFallbackValuationResult result = _engine.EvaluateUnlinkedPurchaseReturn(
            new FifoOutboundRequest(1L, new DateOnly(2026, 4, 8), Q(5m), [lot2, futureLot, lot1]),
            latestActiveAllocationDate: new DateOnly(2026, 4, 8));

        Assert.True(result.RequiresFallbackAuditLog);
        Assert.Equal(FifoStockValuationEngine.UnlinkedPurchaseReturnFallbackAuditReason, result.FallbackAuditReason);
        Assert.Equal(Q(5m), result.Valuation.TotalQuantity);
        Assert.Equal(M(540m), result.Valuation.TotalCost); // 3*100 + 2*120
        Assert.All(result.Valuation.Allocations, line => Assert.Equal(StockAllocationKind.PurchaseReturnReverse, line.AllocationKind));

        Assert.Throws<BackdatedStockConflictException>(() => _engine.EvaluateUnlinkedPurchaseReturn(
            new FifoOutboundRequest(1L, new DateOnly(2026, 4, 7), Q(1m), [lot1]),
            latestActiveAllocationDate: new DateOnly(2026, 4, 8)));
    }

    // =========================================================================
    // 5. Reversal Safety: Full, Partial, Duplicate, References & Bounds
    // =========================================================================

    [Fact]
    public void EvaluateOutboundReversal_FullAndPartialReversalsPreserveReferencesAndBlockExcessOrDuplicate()
    {
        // Full reversal of two outbound allocations.
        FifoReversibleAllocationSnapshot alloc1 = new(
            LotAllocationId: 101L,
            StockLotId: 1L,
            OriginalAllocationKind: StockAllocationKind.Consumption,
            OriginalQuantity: Q(10m),
            AlreadyReversedQuantity: Quantity.Zero,
            UnitCost: M(600m),
            CurrentLotOriginalQuantity: Q(10m),
            CurrentLotRemainingQuantity: Quantity.Zero);

        FifoReversibleAllocationSnapshot alloc2 = new(
            LotAllocationId: 102L,
            StockLotId: 2L,
            OriginalAllocationKind: StockAllocationKind.Consumption,
            OriginalQuantity: Q(5m),
            AlreadyReversedQuantity: Quantity.Zero,
            UnitCost: M(104.50m),
            CurrentLotOriginalQuantity: Q(20m),
            CurrentLotRemainingQuantity: Q(15m));

        FifoValuationResult fullReversal = _engine.EvaluateOutboundReversal(
            itemId: 1L,
            reversalDate: new DateOnly(2026, 4, 10),
            allocationsToReverse: [alloc1, alloc2],
            latestActiveAllocationDate: new DateOnly(2026, 4, 10));

        Assert.Equal(Q(15m), fullReversal.TotalQuantity);
        Assert.Equal(M(6_522.50m), fullReversal.TotalCost);
        Assert.Equal(StockAllocationKind.ReversalRestore, fullReversal.Allocations[0].AllocationKind);
        Assert.Equal(101L, fullReversal.Allocations[0].ReferenceAllocationId);
        Assert.Equal(StockAllocationKind.ReversalRestore, fullReversal.Allocations[1].AllocationKind);
        Assert.Equal(102L, fullReversal.Allocations[1].ReferenceAllocationId);

        // Partial reversal (step 1: 2 of 5; step 2: remaining 3 of 5).
        FifoReversibleAllocationSnapshot partialStep1 = new(
            102L, 2L, StockAllocationKind.Consumption, Q(5m), Quantity.Zero, M(104.50m), Q(20m), Q(15m), RequestedReversalQuantity: Q(2m));
        FifoValuationResult step1 = _engine.EvaluateOutboundReversal(1L, new DateOnly(2026, 4, 10), [partialStep1]);
        Assert.Equal(Q(2m), step1.TotalQuantity);
        Assert.Equal(102L, Assert.Single(step1.Allocations).ReferenceAllocationId);

        FifoReversibleAllocationSnapshot partialStep2 = new(
            102L, 2L, StockAllocationKind.Consumption, Q(5m), Q(2m), M(104.50m), Q(20m), Q(17m), RequestedReversalQuantity: Q(3m));
        FifoValuationResult step2 = _engine.EvaluateOutboundReversal(1L, new DateOnly(2026, 4, 10), [partialStep2]);
        Assert.Equal(Q(3m), step2.TotalQuantity);

        // Repeated reversal exceeding remaining reversible quantity (already reversed 2 of 5, asking for 4).
        FifoReversibleAllocationSnapshot overRepeated = new(
            102L, 2L, StockAllocationKind.Consumption, Q(5m), Q(2m), M(104.50m), Q(20m), Q(17m), RequestedReversalQuantity: Q(4m));
        Assert.Throws<InvalidOperationException>(() => _engine.EvaluateOutboundReversal(1L, new DateOnly(2026, 4, 10), [overRepeated]));

        // Duplicate reversal when already fully reversed (AlreadyReversed == Original).
        FifoReversibleAllocationSnapshot duplicateFull = new(
            102L, 2L, StockAllocationKind.Consumption, Q(5m), Q(5m), M(104.50m), Q(20m), Q(20m));
        Assert.Throws<InvalidOperationException>(() => _engine.EvaluateOutboundReversal(1L, new DateOnly(2026, 4, 10), [duplicateFull]));

        // Cumulative parent-lot over-restoration across two allocations targeting the same lot.
        FifoReversibleAllocationSnapshot sameLotA = new(201L, 2L, StockAllocationKind.Consumption, Q(4m), Quantity.Zero, M(104.50m), Q(20m), Q(15m));
        FifoReversibleAllocationSnapshot sameLotB = new(202L, 2L, StockAllocationKind.AdjustmentReduce, Q(3m), Quantity.Zero, M(104.50m), Q(20m), Q(15m));
        Assert.Throws<InvalidOperationException>(() => _engine.EvaluateOutboundReversal(1L, new DateOnly(2026, 4, 10), [sameLotA, sameLotB]));

        // Wrong allocation kind (SalesReturnRestore) rejected in outbound reversal.
        FifoReversibleAllocationSnapshot wrongKind = new(301L, 2L, StockAllocationKind.SalesReturnRestore, Q(3m), Quantity.Zero, M(104.50m), Q(20m), Q(18m));
        Assert.Throws<InvalidOperationException>(() => _engine.EvaluateOutboundReversal(1L, new DateOnly(2026, 4, 10), [wrongKind]));
    }

    [Fact]
    public void EvaluateSalesReturnReversal_PreservesRestoreReferencesAndEnforcesAvailabilityAndDuplicateGuards()
    {
        // TST-DB02-07 step 2: Reverse SalesReturnRestore (alloc#201, qty 3 @ 104.50 on Lot 2).
        FifoReversibleAllocationSnapshot restoreAlloc = new(
            LotAllocationId: 201L,
            StockLotId: 2L,
            OriginalAllocationKind: StockAllocationKind.SalesReturnRestore,
            OriginalQuantity: Q(3m),
            AlreadyReversedQuantity: Quantity.Zero,
            UnitCost: M(104.50m),
            CurrentLotOriginalQuantity: Q(20m),
            CurrentLotRemainingQuantity: Q(18m));

        FifoValuationResult reversed = _engine.EvaluateSalesReturnReversal(
            itemId: 1L,
            reversalDate: new DateOnly(2026, 4, 10),
            salesReturnAllocationsToReverse: [restoreAlloc],
            latestActiveAllocationDate: new DateOnly(2026, 4, 10));

        FifoAllocationLineResult line = Assert.Single(reversed.Allocations);
        Assert.Equal(StockAllocationKind.ReversalConsume, line.AllocationKind);
        Assert.Equal(201L, line.ReferenceAllocationId);
        Assert.Equal(Q(3m), line.Quantity);
        Assert.Equal(M(313.50m), line.TotalCost);

        // Partial sales-return reversal.
        FifoReversibleAllocationSnapshot partialRestore = new(
            201L, 2L, StockAllocationKind.SalesReturnRestore, Q(3m), Q(1m), M(104.50m), Q(20m), Q(17m), RequestedReversalQuantity: Q(2m));
        FifoValuationResult partialResult = _engine.EvaluateSalesReturnReversal(1L, new DateOnly(2026, 4, 10), [partialRestore]);
        Assert.Equal(Q(2m), partialResult.TotalQuantity);

        // Duplicate reversal rejected.
        FifoReversibleAllocationSnapshot alreadyReversed = new(
            201L, 2L, StockAllocationKind.SalesReturnRestore, Q(3m), Q(3m), M(104.50m), Q(20m), Q(15m));
        Assert.Throws<InvalidOperationException>(() => _engine.EvaluateSalesReturnReversal(1L, new DateOnly(2026, 4, 10), [alreadyReversed]));

        // Restored stock already re-sold (remaining 2 < 3) throws InsufficientStockException.
        FifoReversibleAllocationSnapshot resoldLot = new(
            201L, 2L, StockAllocationKind.SalesReturnRestore, Q(3m), Quantity.Zero, M(104.50m), Q(20m), Q(2m));
        Assert.Throws<InsufficientStockException>(() => _engine.EvaluateSalesReturnReversal(1L, new DateOnly(2026, 4, 10), [resoldLot]));

        // Backdated reversal & wrong allocation kind rejected.
        Assert.Throws<BackdatedStockConflictException>(() => _engine.EvaluateSalesReturnReversal(
            1L, new DateOnly(2026, 4, 9), [restoreAlloc], latestActiveAllocationDate: new DateOnly(2026, 4, 10)));
        FifoReversibleAllocationSnapshot wrongKind = new(
            101L, 2L, StockAllocationKind.Consumption, Q(3m), Quantity.Zero, M(104.50m), Q(20m), Q(15m));
        Assert.Throws<InvalidOperationException>(() => _engine.EvaluateSalesReturnReversal(1L, new DateOnly(2026, 4, 10), [wrongKind]));
    }

    [Fact]
    public void EvaluateInboundLotReversal_AllowsOnlyCompletelyUnconsumedNonReversedLots()
    {
        FifoLotSnapshot unconsumed = new(2L, 1L, new DateOnly(2026, 4, 2), Q(20m), Q(20m), M(104.50m));
        FifoValuationResult result = _engine.EvaluateInboundLotReversal(
            originalLot: unconsumed,
            reversalDate: new DateOnly(2026, 4, 5),
            isAlreadyReversed: false,
            latestActiveAllocationDate: new DateOnly(2026, 4, 5));

        FifoAllocationLineResult line = Assert.Single(result.Allocations);
        Assert.Equal(StockAllocationKind.ReversalConsume, line.AllocationKind);
        Assert.Equal(Q(20m), line.Quantity);
        Assert.Equal(M(2_090m), line.TotalCost);
        Assert.Null(line.ReferenceAllocationId);

        // Partially consumed lot cannot be reversed directly (throws InsufficientOriginalLotException).
        FifoLotSnapshot partiallyConsumed = new(2L, 1L, new DateOnly(2026, 4, 2), Q(20m), Q(19m), M(104.50m));
        Assert.Throws<InsufficientOriginalLotException>(() =>
            _engine.EvaluateInboundLotReversal(partiallyConsumed, new DateOnly(2026, 4, 5)));

        // Duplicate reversal blocked.
        Assert.Throws<InvalidOperationException>(() =>
            _engine.EvaluateInboundLotReversal(unconsumed, new DateOnly(2026, 4, 5), isAlreadyReversed: true));

        // Reversal earlier than lot receipt or latest active allocation rejected.
        Assert.Throws<InvalidOperationException>(() =>
            _engine.EvaluateInboundLotReversal(unconsumed, new DateOnly(2026, 4, 1)));
        Assert.Throws<BackdatedStockConflictException>(() =>
            _engine.EvaluateInboundLotReversal(unconsumed, new DateOnly(2026, 4, 4), latestActiveAllocationDate: new DateOnly(2026, 4, 5)));
    }

    // =========================================================================
    // 6. Full TST-STK-01 Lifecycle Trace, Algebraic Reconciliation, Fractional & Overflow
    // =========================================================================

    [Fact]
    public void FullLifecycleTrace_TstStk01_MatchesAuthoritativeCogsReturnsAndClosingValuation()
    {
        // Step 1: Opening 10 @ 600.00 (Lot 1) + Purchase 20 @ 104.50 (Lot 2).
        FifoInboundLotEvaluationResult opening = _engine.EvaluateInboundLotCreation(new FifoInboundLotRequest(
            1L, StockMovementType.Opening, new DateOnly(2026, 4, 1), Q(10m), M(6_000m)));
        FifoInboundLotEvaluationResult purchase = _engine.EvaluateInboundLotCreation(new FifoInboundLotRequest(
            1L, StockMovementType.Purchase, new DateOnly(2026, 4, 2), Q(20m), M(2_090m)));

        FifoLotSnapshot lot1 = new(1L, 1L, opening.ReceivedDate, opening.Quantity, opening.Quantity, opening.UnitCost);
        FifoLotSnapshot lot2 = new(2L, 1L, purchase.ReceivedDate, purchase.Quantity, purchase.Quantity, purchase.UnitCost);

        // Step 2: Sale 15 -> COGS = 6,522.50 (10@600 + 5@104.50).
        FifoValuationResult sale = _engine.EvaluateOutboundConsumption(new FifoOutboundRequest(
            1L, new DateOnly(2026, 4, 5), Q(15m), [lot1, lot2]));
        Assert.Equal(M(6_522.50m), sale.TotalCost);

        // Step 3: Linked Sales Return 3 -> 3@104.50 = 313.50 restored to Lot 2.
        FifoValuationResult salesReturn = _engine.EvaluateLinkedSalesReturn(new FifoSalesReturnRequest(
            1L,
            new DateOnly(2026, 4, 6),
            Q(3m),
            [
                new FifoConsumptionAllocationSnapshot(101L, 1L, Q(10m), Quantity.Zero, M(600m)),
                new FifoConsumptionAllocationSnapshot(102L, 2L, Q(5m), Quantity.Zero, M(104.50m))
            ]));
        Assert.Equal(M(313.50m), salesReturn.TotalCost);

        // Step 4: Linked Purchase Return 2 from Lot 2 (rem 18 -> 16) -> 209.00.
        FifoLotSnapshot lot2AfterSalesReturn = new(2L, 1L, lot2.ReceivedDate, lot2.OriginalQuantity, Q(18m), lot2.UnitCost);
        FifoPurchaseReturnValuationResult purchaseReturn = _engine.EvaluateLinkedPurchaseReturn(
            new FifoPurchaseReturnRequest(1L, new DateOnly(2026, 4, 7), Q(2m), lot2AfterSalesReturn));
        Assert.Equal(M(209m), purchaseReturn.Valuation.TotalCost);

        // Step 5: Stock Adjustment Reduce 1 (rem 16 -> 15) -> 104.50.
        FifoLotSnapshot lot1Depleted = new(1L, 1L, lot1.ReceivedDate, lot1.OriginalQuantity, Quantity.Zero, lot1.UnitCost);
        FifoLotSnapshot lot2AfterPurReturn = new(2L, 1L, lot2.ReceivedDate, lot2.OriginalQuantity, Q(16m), lot2.UnitCost);
        FifoValuationResult adjustmentReduce = _engine.EvaluateOutboundConsumption(
            new FifoOutboundRequest(1L, new DateOnly(2026, 4, 8), Q(1m), [lot1Depleted, lot2AfterPurReturn]),
            StockAllocationKind.AdjustmentReduce);
        Assert.Equal(M(104.50m), adjustmentReduce.TotalCost);

        // Step 6: Algebraic reconciliation (DB-02) & Closing Stock Valuation = 15 @ 104.50 = 1,567.50.
        Quantity lot1Remaining = _engine.ReconcileLotRemainingQuantity(lot1.OriginalQuantity, [sale.Allocations[0]]);
        Quantity lot2Remaining = _engine.ReconcileLotRemainingQuantity(
            lot2.OriginalQuantity,
            [sale.Allocations[1], salesReturn.Allocations[0], purchaseReturn.Valuation.Allocations[0], adjustmentReduce.Allocations[0]]);

        Assert.Equal(Quantity.Zero, lot1Remaining);
        Assert.Equal(Q(15m), lot2Remaining);

        FifoClosingValuationResult closing = _engine.CalculateClosingInventoryValuation(
        [
            new FifoLotSnapshot(1L, 1L, lot1.ReceivedDate, lot1.OriginalQuantity, lot1Remaining, lot1.UnitCost),
            new FifoLotSnapshot(2L, 1L, lot2.ReceivedDate, lot2.OriginalQuantity, lot2Remaining, lot2.UnitCost)
        ]);

        Assert.Equal(Q(15m), closing.TotalRemainingQuantity);
        Assert.Equal(M(1_567.50m), closing.TotalClosingValue);
        Assert.Equal(1, closing.OpenLotCount);
    }

    [Fact]
    public void ReconcileLotRemainingQuantity_HandlesAllAllocationKindsAndRejectsBoundsViolations()
    {
        FifoAllocationLineResult[] history =
        [
            new(1L, StockAllocationKind.Consumption, Q(6m), M(100m), M(600m)),
            new(1L, StockAllocationKind.SalesReturnRestore, Q(2m), M(100m), M(200m), ReferenceAllocationId: 10L),
            new(1L, StockAllocationKind.ReversalConsume, Q(1m), M(100m), M(100m), ReferenceAllocationId: 11L),
            new(1L, StockAllocationKind.ReversalRestore, Q(2m), M(100m), M(200m), ReferenceAllocationId: 10L),
            new(1L, StockAllocationKind.PurchaseReturnReverse, Q(1m), M(100m), M(100m)),
            new(1L, StockAllocationKind.AdjustmentReduce, Q(1m), M(100m), M(100m))
        ];

        // 10 - 6 + 2 - 1 + 2 - 1 - 1 = 5.
        Assert.Equal(Q(5m), _engine.ReconcileLotRemainingQuantity(Q(10m), history));

        // Negative reconciled balance rejected (STOCK_OVER_CONSUMPTION).
        Assert.Throws<InvalidOperationException>(() => _engine.ReconcileLotRemainingQuantity(
            Q(5m), [new FifoAllocationLineResult(1L, StockAllocationKind.Consumption, Q(6m), M(100m), M(600m))]));

        // Reconciled balance > original rejected (STOCK_OVER_RESTORATION).
        Assert.Throws<InvalidOperationException>(() => _engine.ReconcileLotRemainingQuantity(
            Q(5m), [new FifoAllocationLineResult(1L, StockAllocationKind.ReversalRestore, Q(1m), M(100m), M(100m), ReferenceAllocationId: 1L)]));
    }

    [Fact]
    public void FractionalQuantitiesAndCheckedOverflowBoundaries_BehaveDeterministically()
    {
        // Fractional quantity 0.3333 kg @ 100.0005 -> exact decimal product 33.33016665 -> 33.3302 (AwayFromZero) vs 33.3301 (Floor).
        FifoLotSnapshot fractionalLot = new(1L, 1L, new DateOnly(2026, 4, 1), Q(1m), Q(1m), M(100.0005m));
        FifoOutboundRequest fractionalRequest = new(1L, new DateOnly(2026, 4, 2), Q(0.3333m), [fractionalLot]);

        FifoValuationResult awayFromZero = _engine.EvaluateOutboundConsumption(fractionalRequest, roundingMode: RoundingMode.AwayFromZero);
        FifoValuationResult floor = _engine.EvaluateOutboundConsumption(fractionalRequest, roundingMode: RoundingMode.Floor);

        Assert.Equal(M(33.3302m), awayFromZero.TotalCost);
        Assert.Equal(M(33.3301m), floor.TotalCost);

        // Overflow on inbound unit cost division: Money.MaxValue / 0.0001 units exceeds Int64.
        Assert.Throws<OverflowException>(() => _engine.EvaluateInboundLotCreation(new FifoInboundLotRequest(
            1L, StockMovementType.Purchase, new DateOnly(2026, 4, 1), Quantity.FromScaled(1L), Money.MaxValue)));

        // Overflow on closing valuation sum across two extreme lots.
        FifoLotSnapshot maxLot1 = new(1L, 1L, new DateOnly(2026, 4, 1), Q(1m), Q(1m), Money.MaxValue);
        FifoLotSnapshot maxLot2 = new(2L, 1L, new DateOnly(2026, 4, 2), Q(1m), Q(1m), Money.OneTick);
        Assert.Throws<OverflowException>(() => _engine.CalculateClosingInventoryValuation([maxLot1, maxLot2]));

        // Overflow on closing quantity sum across two extreme lots.
        FifoLotSnapshot maxQtyLot1 = new(1L, 1L, new DateOnly(2026, 4, 1), Quantity.MaxValue, Quantity.MaxValue, Money.Zero);
        FifoLotSnapshot maxQtyLot2 = new(2L, 1L, new DateOnly(2026, 4, 2), Quantity.FromScaled(1L), Quantity.FromScaled(1L), Money.Zero);
        Assert.Throws<OverflowException>(() => _engine.CalculateClosingInventoryValuation([maxQtyLot1, maxQtyLot2]));
    }

    [Fact]
    public void ContractsAndGuards_RejectInvalidInputsAndDuplicateIdentifiers()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new FifoInboundLotRequest(0L, StockMovementType.Purchase, new DateOnly(2026, 4, 1), Q(1m), M(10m)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FifoInboundLotRequest(1L, StockMovementType.Sale, new DateOnly(2026, 4, 1), Q(1m), M(10m)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FifoInboundLotRequest(1L, StockMovementType.Purchase, new DateOnly(2026, 4, 1), Quantity.Zero, M(10m)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FifoInboundLotRequest(1L, StockMovementType.Purchase, new DateOnly(2026, 4, 1), Q(1m), M(-1m)));

        Assert.Throws<ArgumentException>(() => new FifoInboundLotEvaluationResult(
            1L, StockMovementType.Purchase, new DateOnly(2026, 4, 1), Q(1m), M(10m), M(10m), M(10m), Money.Zero, RequiresFallbackAuditLog: false, FallbackAuditReason: "Unexpected"));
        Assert.Throws<ArgumentException>(() => new FifoInboundLotEvaluationResult(
            1L, StockMovementType.SalesReturn, new DateOnly(2026, 4, 1), Q(1m), M(10m), M(10m), M(10m), Money.Zero, RequiresFallbackAuditLog: true, FallbackAuditReason: "   "));

        // Duplicate StockLotId in Outbound & Closing Valuation rejected.
        FifoLotSnapshot lot = new(1L, 1L, new DateOnly(2026, 4, 1), Q(5m), Q(5m), M(10m));
        Assert.Throws<ArgumentException>(() => _engine.EvaluateOutboundConsumption(new FifoOutboundRequest(1L, new DateOnly(2026, 4, 2), Q(1m), [lot, lot])));
        Assert.Throws<ArgumentException>(() => _engine.CalculateClosingInventoryValuation([lot, lot]));

        // Invalid outbound allocation kind rejected.
        Assert.Throws<ArgumentOutOfRangeException>(() => _engine.EvaluateOutboundConsumption(
            new FifoOutboundRequest(1L, new DateOnly(2026, 4, 2), Q(1m), [lot]), StockAllocationKind.SalesReturnRestore));

        // Duplicate LotAllocationId & empty allocations rejected in linked sales return.
        FifoConsumptionAllocationSnapshot alloc = new(101L, 1L, Q(5m), Quantity.Zero, M(10m));
        Assert.Throws<ArgumentException>(() => _engine.EvaluateLinkedSalesReturn(new FifoSalesReturnRequest(1L, new DateOnly(2026, 4, 2), Q(1m), [])));
        Assert.Throws<ArgumentException>(() => _engine.EvaluateLinkedSalesReturn(new FifoSalesReturnRequest(1L, new DateOnly(2026, 4, 2), Q(1m), [alloc, alloc])));

        // Conflicting parent lot bounds on same StockLotId in reversal rejected.
        FifoReversibleAllocationSnapshot revA = new(101L, 1L, StockAllocationKind.Consumption, Q(2m), Quantity.Zero, M(10m), Q(10m), Q(5m));
        FifoReversibleAllocationSnapshot revB = new(102L, 1L, StockAllocationKind.Consumption, Q(2m), Quantity.Zero, M(10m), Q(10m), Q(6m));
        Assert.Throws<ArgumentException>(() => _engine.EvaluateOutboundReversal(1L, new DateOnly(2026, 4, 5), [revA, revB]));

        // Standard exception constructors smoke-checked (DEC-M226-03).
        Assert.IsAssignableFrom<InvalidOperationException>(new InsufficientStockException());
        Assert.IsAssignableFrom<InvalidOperationException>(new InsufficientOriginalLotException());
        Assert.IsAssignableFrom<InvalidOperationException>(new BackdatedStockConflictException());
    }
}

