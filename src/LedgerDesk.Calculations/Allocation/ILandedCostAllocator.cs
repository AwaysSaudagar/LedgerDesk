using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Calculations.Allocation;

/// <summary>
/// Context 5 multi-item landed-cost and freight allocation engine (<c>NUM-SPEC-7.5.2 §4</c>, <c>ACCT-FIFO-SPEC-7.5.2 §4.2</c>).
/// Uses exact rational largest-remainder (Hamilton) distribution so <c>SUM(allocated_ticks) == total_charge_ticks</c>
/// with zero storage-tick drift.
/// </summary>
public interface ILandedCostAllocator
{
    /// <summary>
    /// Allocates all <see cref="Domain.Accounting.ChargeCostTreatment.CapitalizeToInventory"/> charges
    /// pro-rata across <see cref="Domain.Accounting.ItemType.Goods"/> lines by taxable value.
    /// </summary>
    LandedCostAllocationResult Allocate(LandedCostAllocationRequest request);

    /// <summary>
    /// Distributes a non-negative <paramref name="totalAmount"/> pro-rata across <paramref name="weights"/>
    /// using the largest-remainder algorithm at canonical 10,000-scaled storage ticks, breaking ties deterministically by index ascending.
    /// </summary>
    IReadOnlyList<Money> AllocateProRata(Money totalAmount, IReadOnlyList<Money> weights);
}

