using System.Collections.ObjectModel;
using System.Numerics;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Calculations.Allocation;

/// <summary>
/// Pure, deterministic Hamilton largest-remainder landed-cost allocator (<c>NUM-SPEC-7.5.2 §4</c> Context 5).
/// Computes exact rational floor shares and exact remainder numerators via <see cref="BigInteger.DivRem(BigInteger, BigInteger, out BigInteger)"/>
/// so zero decimal-truncation drift and zero intermediate overflow occur for any valid <see cref="Money"/> inputs.
/// Ties in exact remainder are broken deterministically by <c>LineNumber ASC</c> (or index ascending in <see cref="AllocateProRata"/>).
/// </summary>
public sealed class LargestRemainderLandedCostAllocator : ILandedCostAllocator
{
    public LandedCostAllocationResult Allocate(LandedCostAllocationRequest request)
    {
        Guard.NotNull(request);

        decimal capitalizedTicks = 0m;
        decimal expensedTicks = 0m;
        foreach (LandedCostChargeInput charge in request.Charges)
        {
            Money chargeTotal = charge.TotalChargeCost;
            if (charge.CostTreatment == ChargeCostTreatment.CapitalizeToInventory)
            {
                capitalizedTicks += chargeTotal.ScaledValue;
            }
            else if (charge.CostTreatment == ChargeCostTreatment.Expense)
            {
                expensedTicks += chargeTotal.ScaledValue;
            }
        }

        Money totalCapitalized = Money.FromScaled(checked((long)capitalizedTicks));
        Money totalExpensed = Money.FromScaled(checked((long)expensedTicks));

        // Sort lines deterministically by LineNumber ASC for consistent tie-breaking and output ordering
        LandedCostLineInput[] orderedLines = request.Lines
            .OrderBy(static line => line.LineNumber)
            .ToArray();

        Dictionary<int, Money> allocatedByLineNumber = new(orderedLines.Length);
        foreach (LandedCostLineInput line in orderedLines)
        {
            allocatedByLineNumber[line.LineNumber] = Money.Zero;
        }

        if (!totalCapitalized.IsZero)
        {
            LandedCostLineInput[] goodsLines = orderedLines
                .Where(static line => line.ItemType == ItemType.Goods)
                .ToArray();

            if (goodsLines.Length == 0)
            {
                throw new InvalidOperationException(
                    "Cannot capitalize landed-cost charges when no Goods lines exist in the allocation request.");
            }

            Money[] weights = goodsLines.Select(static line => line.TaxableAmount).ToArray();
            IReadOnlyList<Money> goodsAllocations = AllocateProRata(totalCapitalized, weights);

            for (int i = 0; i < goodsLines.Length; i++)
            {
                allocatedByLineNumber[goodsLines[i].LineNumber] = goodsAllocations[i];
            }
        }

        List<LandedCostLineAllocationResult> lineResults = new(orderedLines.Length);
        decimal totalAllocatedTicks = 0m;
        decimal totalLandedTicks = 0m;

        foreach (LandedCostLineInput line in orderedLines)
        {
            Money allocated = allocatedByLineNumber[line.LineNumber];
            Money lineLanded = line.TaxableAmount + line.IneligibleTaxAmount + allocated;
            Money effectiveUnitCost = ComputeEffectiveUnitCost(lineLanded, line.Quantity);

            totalAllocatedTicks += allocated.ScaledValue;
            totalLandedTicks += lineLanded.ScaledValue;

            lineResults.Add(new LandedCostLineAllocationResult(
                line.LineNumber,
                line.ItemType,
                line.Quantity,
                line.TaxableAmount,
                line.IneligibleTaxAmount,
                allocated,
                lineLanded,
                effectiveUnitCost));
        }

        return new LandedCostAllocationResult(
            TotalCapitalizedCharge: totalCapitalized,
            TotalExpensedCharge: totalExpensed,
            TotalAllocatedCharge: Money.FromScaled(checked((long)totalAllocatedTicks)),
            TotalLandedCost: Money.FromScaled(checked((long)totalLandedTicks)),
            LineAllocations: lineResults);
    }

    public IReadOnlyList<Money> AllocateProRata(Money totalAmount, IReadOnlyList<Money> weights)
    {
        if (totalAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(totalAmount), totalAmount, "Total amount to allocate cannot be negative.");
        }

        Guard.NotNull(weights);
        if (weights.Count == 0)
        {
            throw new ArgumentException("At least one weight is required for pro-rata allocation.", nameof(weights));
        }

        BigInteger totalWeight = BigInteger.Zero;
        for (int i = 0; i < weights.Count; i++)
        {
            if (weights[i].IsNegative)
            {
                throw new ArgumentOutOfRangeException(nameof(weights), weights[i], $"Weight at index {i} cannot be negative.");
            }

            totalWeight += weights[i].ScaledValue;
        }

        if (totalAmount.IsZero)
        {
            return new ReadOnlyCollection<Money>(Enumerable.Repeat(Money.Zero, weights.Count).ToArray());
        }

        if (totalWeight.IsZero)
        {
            throw new InvalidOperationException("Cannot allocate a non-zero total amount when the sum of weights is zero.");
        }

        BigInteger totalTicks = totalAmount.ScaledValue;
        long[] floorShares = new long[weights.Count];
        RemainderEntry[] remainders = new RemainderEntry[weights.Count];
        BigInteger floorSum = BigInteger.Zero;

        for (int i = 0; i < weights.Count; i++)
        {
            BigInteger numerator = totalTicks * weights[i].ScaledValue;
            BigInteger quotient = BigInteger.DivRem(numerator, totalWeight, out BigInteger remainderNumerator);

            floorShares[i] = checked((long)quotient);
            floorSum += quotient;
            remainders[i] = new RemainderEntry(i, remainderNumerator);
        }

        long leftoverTicks = checked((long)(totalTicks - floorSum));

        // Deterministic largest-remainder ordering: exact remainder numerator DESC, original index ASC
        Array.Sort(remainders, static (left, right) =>
        {
            int remCompare = right.RemainderNumerator.CompareTo(left.RemainderNumerator);
            return remCompare != 0 ? remCompare : left.Index.CompareTo(right.Index);
        });

        for (long r = 0L; r < leftoverTicks; r++)
        {
            int targetIndex = remainders[r].Index;
            floorShares[targetIndex] = checked(floorShares[targetIndex] + 1L);
        }

        Money[] results = new Money[weights.Count];
        for (int i = 0; i < weights.Count; i++)
        {
            results[i] = Money.FromScaled(floorShares[i]);
        }

        return new ReadOnlyCollection<Money>(results);
    }

    private static Money ComputeEffectiveUnitCost(Money totalLandedCost, Quantity quantity)
    {
        // Exact decimal division to 4 storage decimals (AwayFromZero); TotalLandedCost retains exact 0-tick conservation.
        decimal exactUnitCost = totalLandedCost.ToDecimal() / quantity.ToDecimal();
        return Money.FromDecimal(exactUnitCost, RoundingMode.AwayFromZero);
    }

    private readonly record struct RemainderEntry(int Index, BigInteger RemainderNumerator);
}

