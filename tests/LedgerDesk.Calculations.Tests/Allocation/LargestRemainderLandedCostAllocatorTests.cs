using LedgerDesk.Calculations.Allocation;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Numeric;
using Xunit;

namespace LedgerDesk.Calculations.Tests.Allocation;

/// <summary>
/// Deterministic unit tests for Context 5 multi-item landed-cost / freight allocation
/// using the exact-tick Hamilton largest-remainder algorithm (<c>NUM-SPEC-7.5.2 §4</c>).
/// </summary>
public sealed class LargestRemainderLandedCostAllocatorTests
{
    private readonly LargestRemainderLandedCostAllocator _allocator = new();

    [Fact]
    public void TstPur01_CapitalizedFreight_AllocatesFullFreightAndComputesExactLandedUnitCost()
    {
        // TST-PUR-01: 20 units, taxable ₹2,090.00, capitalized freight ₹100.00 -> Inventory ₹2,190.00 (₹109.50/unit)
        LandedCostAllocationRequest request = new(
            Lines:
            [
                new LandedCostLineInput(
                    LineNumber: 1,
                    ItemType: ItemType.Goods,
                    Quantity: Quantity.FromPositiveDecimal(20m, 0),
                    TaxableAmount: Money.FromDecimalExact(2_090.00m))
            ],
            Charges:
            [
                new LandedCostChargeInput(
                    ChargeCode: "FREIGHT",
                    TaxableAmount: Money.FromDecimalExact(100.00m),
                    CostTreatment: ChargeCostTreatment.CapitalizeToInventory)
            ]);

        LandedCostAllocationResult result = _allocator.Allocate(request);

        Assert.Equal(Money.FromDecimalExact(100.00m), result.TotalCapitalizedCharge);
        Assert.Equal(Money.Zero, result.TotalExpensedCharge);
        Assert.Equal(Money.FromDecimalExact(100.00m), result.TotalAllocatedCharge);
        Assert.Equal(Money.FromDecimalExact(2_190.00m), result.TotalLandedCost);

        LandedCostLineAllocationResult line = Assert.Single(result.LineAllocations);
        Assert.Equal(Money.FromDecimalExact(100.00m), line.AllocatedChargeAmount);
        Assert.Equal(Money.FromDecimalExact(2_190.00m), line.TotalLandedCost);
        Assert.Equal(Money.FromDecimalExact(109.50m), line.EffectiveUnitLandedCost);
    }

    [Fact]
    public void TstPur01B_ExpensedFreight_DoesNotCapitalizeIntoInventoryCost()
    {
        // TST-PUR-01B: 20 units, taxable ₹2,090.00, expensed freight ₹100.00 -> Inventory ₹2,090.00 (₹104.50/unit)
        LandedCostAllocationRequest request = new(
            Lines:
            [
                new LandedCostLineInput(
                    LineNumber: 1,
                    ItemType: ItemType.Goods,
                    Quantity: Quantity.FromPositiveDecimal(20m, 0),
                    TaxableAmount: Money.FromDecimalExact(2_090.00m))
            ],
            Charges:
            [
                new LandedCostChargeInput(
                    ChargeCode: "FREIGHT",
                    TaxableAmount: Money.FromDecimalExact(100.00m),
                    CostTreatment: ChargeCostTreatment.Expense)
            ]);

        LandedCostAllocationResult result = _allocator.Allocate(request);

        Assert.Equal(Money.Zero, result.TotalCapitalizedCharge);
        Assert.Equal(Money.FromDecimalExact(100.00m), result.TotalExpensedCharge);
        Assert.Equal(Money.Zero, result.TotalAllocatedCharge);
        Assert.Equal(Money.FromDecimalExact(2_090.00m), result.TotalLandedCost);

        LandedCostLineAllocationResult line = Assert.Single(result.LineAllocations);
        Assert.Equal(Money.Zero, line.AllocatedChargeAmount);
        Assert.Equal(Money.FromDecimalExact(2_090.00m), line.TotalLandedCost);
        Assert.Equal(Money.FromDecimalExact(104.50m), line.EffectiveUnitLandedCost);
    }

    [Fact]
    public void IndivisibleEqualSplits_ConserveExactStorageTicksWithDeterministicTieBreaking()
    {
        // ₹100.00 across 3 equal lines -> ₹33.3334, ₹33.3333, ₹33.3333 (exact 1,000,000 ticks)
        IReadOnlyList<Money> threeWay = _allocator.AllocateProRata(
            Money.FromDecimalExact(100.00m),
            [Money.FromDecimalExact(500m), Money.FromDecimalExact(500m), Money.FromDecimalExact(500m)]);

        Assert.Equal(
            [Money.FromDecimalExact(33.3334m), Money.FromDecimalExact(33.3333m), Money.FromDecimalExact(33.3333m)],
            threeWay);
        Assert.Equal(Money.FromDecimalExact(100.00m), Money.Sum(threeWay));

        // ₹1.00 (10,000 ticks) across 7 equal lines -> 4 × 1,429 + 3 × 1,428 = 10,000 ticks exact
        Money[] sevenWeights = Enumerable.Repeat(Money.FromDecimalExact(100m), 7).ToArray();
        IReadOnlyList<Money> sevenWay = _allocator.AllocateProRata(Money.FromDecimalExact(1.00m), sevenWeights);

        Assert.Equal(4, sevenWay.Count(static m => m.ScaledValue == 1_429L));
        Assert.Equal(3, sevenWay.Count(static m => m.ScaledValue == 1_428L));
        Assert.Equal(1_429L, sevenWay[0].ScaledValue);
        Assert.Equal(1_428L, sevenWay[6].ScaledValue);
        Assert.Equal(Money.FromDecimalExact(1.00m), Money.Sum(sevenWay));

        // 5 storage ticks across 3 equal lines -> 2, 2, 1 ticks exact
        IReadOnlyList<Money> fiveTicks = _allocator.AllocateProRata(
            Money.FromScaled(5L),
            [Money.FromDecimalExact(10m), Money.FromDecimalExact(10m), Money.FromDecimalExact(10m)]);
        Assert.Equal([Money.FromScaled(2L), Money.FromScaled(2L), Money.FromScaled(1L)], fiveTicks);
    }

    [Fact]
    public void UnequalWeights_AssignExtraTicksByLargestRemainderBeforeLineNumber()
    {
        // Total = 10 ticks, weights = [3, 2, 1] (sum 6):
        // Exact shares: 30/6 = 5 + 0/6, 20/6 = 3 + 2/6, 10/6 = 1 + 4/6 -> index 2 has largest remainder (4/6)
        IReadOnlyList<Money> allocated = _allocator.AllocateProRata(
            Money.FromScaled(10L),
            [Money.FromScaled(3L), Money.FromScaled(2L), Money.FromScaled(1L)]);

        Assert.Equal([Money.FromScaled(5L), Money.FromScaled(3L), Money.FromScaled(2L)], allocated);
        Assert.Equal(Money.FromScaled(10L), Money.Sum(allocated));
    }

    [Fact]
    public void Allocate_IsInputOrderIndependent_AndBreaksTiesByLineNumberAscending()
    {
        LandedCostLineInput line3 = new(3, ItemType.Goods, Quantity.FromPositiveDecimal(1m, 0), Money.FromDecimalExact(500m));
        LandedCostLineInput line1 = new(1, ItemType.Goods, Quantity.FromPositiveDecimal(1m, 0), Money.FromDecimalExact(500m));
        LandedCostLineInput line2 = new(2, ItemType.Goods, Quantity.FromPositiveDecimal(1m, 0), Money.FromDecimalExact(500m));
        LandedCostChargeInput freight = new("FREIGHT", Money.FromDecimalExact(100m), ChargeCostTreatment.CapitalizeToInventory);

        LandedCostAllocationResult unsortedResult = _allocator.Allocate(new([line3, line1, line2], [freight]));
        LandedCostAllocationResult sortedResult = _allocator.Allocate(new([line1, line2, line3], [freight]));

        Assert.Equal(sortedResult, unsortedResult);
        Assert.Equal(1, unsortedResult.LineAllocations[0].LineNumber);
        Assert.Equal(Money.FromDecimalExact(33.3334m), unsortedResult.LineAllocations[0].AllocatedChargeAmount);
        Assert.Equal(Money.FromDecimalExact(33.3333m), unsortedResult.LineAllocations[1].AllocatedChargeAmount);
        Assert.Equal(Money.FromDecimalExact(33.3333m), unsortedResult.LineAllocations[2].AllocatedChargeAmount);
    }

    [Fact]
    public void MixedGoodsServiceIneligibleTaxAndCharges_CapitalizesOnlyEligibleGoodsBasis()
    {
        // Goods line 1: ₹1,000 + ₹180 ineligible Sec 17(5) tax
        // Service line 2: ₹500 (must receive ₹0 capitalized inventory freight)
        // Goods line 3: ₹3,000 (3x weight of line 1 -> 75% of capitalized freight)
        // Free-sample Goods line 4: ₹0 taxable (receives ₹0 freight)
        // Capitalized freight: ₹100 + ₹18 ineligible freight GST = ₹118 total capitalized
        // Expensed handling: ₹50 (tracked separately, not capitalized)
        LandedCostAllocationRequest request = new(
            Lines:
            [
                new LandedCostLineInput(1, ItemType.Goods, Quantity.FromPositiveDecimal(10m, 0), Money.FromDecimalExact(1_000m), Money.FromDecimalExact(180m)),
                new LandedCostLineInput(2, ItemType.Service, Quantity.FromPositiveDecimal(1m, 0), Money.FromDecimalExact(500m)),
                new LandedCostLineInput(3, ItemType.Goods, Quantity.FromPositiveDecimal(20m, 0), Money.FromDecimalExact(3_000m)),
                new LandedCostLineInput(4, ItemType.Goods, Quantity.FromPositiveDecimal(1m, 0), Money.Zero)
            ],
            Charges:
            [
                new LandedCostChargeInput("FREIGHT", Money.FromDecimalExact(100m), ChargeCostTreatment.CapitalizeToInventory, Money.FromDecimalExact(18m)),
                new LandedCostChargeInput("HANDLING", Money.FromDecimalExact(50m), ChargeCostTreatment.Expense)
            ]);

        LandedCostAllocationResult result = _allocator.Allocate(request);

        Assert.Equal(Money.FromDecimalExact(118.00m), result.TotalCapitalizedCharge);
        Assert.Equal(Money.FromDecimalExact(50.00m), result.TotalExpensedCharge);
        Assert.Equal(Money.FromDecimalExact(118.00m), result.TotalAllocatedCharge);

        // Line 1 (25% of ₹118 = ₹29.50) + ₹1,000 + ₹180 = ₹1,209.50
        Assert.Equal(Money.FromDecimalExact(29.50m), result.LineAllocations[0].AllocatedChargeAmount);
        Assert.Equal(Money.FromDecimalExact(1_209.50m), result.LineAllocations[0].TotalLandedCost);

        // Line 2 (Service -> ₹0 allocated)
        Assert.Equal(Money.Zero, result.LineAllocations[1].AllocatedChargeAmount);
        Assert.Equal(Money.FromDecimalExact(500.00m), result.LineAllocations[1].TotalLandedCost);

        // Line 3 (75% of ₹118 = ₹88.50) + ₹3,000 = ₹3,088.50
        Assert.Equal(Money.FromDecimalExact(88.50m), result.LineAllocations[2].AllocatedChargeAmount);
        Assert.Equal(Money.FromDecimalExact(3_088.50m), result.LineAllocations[2].TotalLandedCost);

        // Line 4 (₹0 taxable goods -> ₹0 allocated)
        Assert.Equal(Money.Zero, result.LineAllocations[3].AllocatedChargeAmount);
    }

    [Fact]
    public void LargeValuesNearInt64Boundaries_AvoidIntermediateOverflow_AndCatchFinalOverflow()
    {
        // Product 10^14 * 5*10^14 = 5*10^28 would overflow System.Decimal if done naively, but BigInteger.DivRem stays exact
        Money hugeCharge = Money.FromDecimalExact(10_000_000_000m); // 10^14 ticks
        Money hugeWeight = Money.FromDecimalExact(50_000_000_000m); // 5 * 10^14 ticks

        IReadOnlyList<Money> split = _allocator.AllocateProRata(hugeCharge, [hugeWeight, hugeWeight, hugeWeight]);
        Assert.Equal(hugeCharge, Money.Sum(split));

        // Final TotalLandedCost exceeding Money.MaxValue must still throw OverflowException
        LandedCostAllocationRequest overflowing = new(
            Lines: [new LandedCostLineInput(1, ItemType.Goods, Quantity.FromPositiveDecimal(1m, 0), Money.MaxValue)],
            Charges: [new LandedCostChargeInput("FREIGHT", Money.OneTick, ChargeCostTreatment.CapitalizeToInventory)]);

        Assert.Throws<OverflowException>(() => _allocator.Allocate(overflowing));
    }

    [Fact]
    public void ZeroCharge_InvalidInputs_DefensiveCopy_AndConservationGuard_AreEnforced()
    {
        // Zero charge succeeds cleanly even with zero taxable lines
        LandedCostAllocationRequest zeroReq = new(
            Lines: [new LandedCostLineInput(1, ItemType.Goods, Quantity.FromPositiveDecimal(1m, 0), Money.Zero)],
            Charges: []);
        LandedCostAllocationResult zeroRes = _allocator.Allocate(zeroReq);
        Assert.Equal(Money.Zero, zeroRes.TotalAllocatedCharge);

        // Positive capitalized charge with only Service lines or zero goods weight throws InvalidOperationException
        Assert.Throws<InvalidOperationException>(() => _allocator.Allocate(new(
            Lines: [new LandedCostLineInput(1, ItemType.Service, Quantity.FromPositiveDecimal(1m, 0), Money.FromDecimalExact(500m))],
            Charges: [new LandedCostChargeInput("FREIGHT", Money.FromDecimalExact(10m), ChargeCostTreatment.CapitalizeToInventory)])));

        Assert.Throws<InvalidOperationException>(() => _allocator.Allocate(new(
            Lines: [new LandedCostLineInput(1, ItemType.Goods, Quantity.FromPositiveDecimal(1m, 0), Money.Zero)],
            Charges: [new LandedCostChargeInput("FREIGHT", Money.FromDecimalExact(10m), ChargeCostTreatment.CapitalizeToInventory)])));

        // Duplicate line numbers and empty lines rejected
        LandedCostLineInput dupLine = new(1, ItemType.Goods, Quantity.FromPositiveDecimal(1m, 0), Money.FromDecimalExact(100m));
        Assert.Throws<ArgumentException>(() => new LandedCostAllocationRequest([dupLine, dupLine], []));
        Assert.Throws<ArgumentException>(() => new LandedCostAllocationRequest([], []));

        // Negative amount / weights rejected in AllocateProRata
        Assert.Throws<ArgumentOutOfRangeException>(() => _allocator.AllocateProRata(Money.FromDecimalExact(-1m), [Money.FromDecimalExact(10m)]));
        Assert.Throws<ArgumentOutOfRangeException>(() => _allocator.AllocateProRata(Money.FromDecimalExact(10m), [Money.FromDecimalExact(-1m)]));
        Assert.Throws<ArgumentException>(() => _allocator.AllocateProRata(Money.FromDecimalExact(10m), []));
        Assert.Throws<ArgumentNullException>(() => _allocator.Allocate(null!));

        // Defensive copy immutability on request
        List<LandedCostLineInput> mutableLines = [dupLine];
        LandedCostAllocationRequest defensiveReq = new(mutableLines, []);
        mutableLines.Clear();
        Assert.Single(defensiveReq.Lines);

        // Result conservation invariant cannot be bypassed directly
        LandedCostLineAllocationResult dummyLine = new(
            1, ItemType.Goods, Quantity.FromPositiveDecimal(1m, 0), Money.FromDecimalExact(100m),
            Money.Zero, Money.FromDecimalExact(9m), Money.FromDecimalExact(109m), Money.FromDecimalExact(109m));
        Assert.Throws<ArgumentException>(() => new LandedCostAllocationResult(
            TotalCapitalizedCharge: Money.FromDecimalExact(10m),
            TotalExpensedCharge: Money.Zero,
            TotalAllocatedCharge: Money.FromDecimalExact(9m),
            TotalLandedCost: Money.FromDecimalExact(109m),
            LineAllocations: [dummyLine]));
    }
}

