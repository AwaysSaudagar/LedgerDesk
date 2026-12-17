using System.Collections.ObjectModel;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Calculations.Allocation;

/// <summary>
/// Immutable goods/service line input for Context 5 landed-cost allocation (<c>NUM-SPEC-7.5.2 §4</c>, <c>ACCT-FIFO-SPEC-7.5.2 §3.2</c>).
/// </summary>
public sealed record LandedCostLineInput
{
    public LandedCostLineInput(
        int LineNumber,
        ItemType ItemType,
        Quantity Quantity,
        Money TaxableAmount,
        Money IneligibleTaxAmount = default)
    {
        if (LineNumber < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(LineNumber), LineNumber, "LineNumber must be at least 1.");
        }

        if (!Enum.IsDefined(ItemType))
        {
            throw new ArgumentOutOfRangeException(nameof(ItemType), ItemType, "Invalid item type.");
        }

        if (!Quantity.IsPositive)
        {
            throw new ArgumentOutOfRangeException(nameof(Quantity), Quantity, "Quantity must be strictly positive.");
        }

        if (TaxableAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(TaxableAmount), TaxableAmount, "TaxableAmount cannot be negative.");
        }

        if (IneligibleTaxAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(IneligibleTaxAmount), IneligibleTaxAmount, "IneligibleTaxAmount cannot be negative.");
        }

        this.LineNumber = LineNumber;
        this.ItemType = ItemType;
        this.Quantity = Quantity;
        this.TaxableAmount = TaxableAmount;
        this.IneligibleTaxAmount = IneligibleTaxAmount;
    }

    public int LineNumber { get; }

    public ItemType ItemType { get; }

    public Quantity Quantity { get; }

    public Money TaxableAmount { get; }

    public Money IneligibleTaxAmount { get; }
}

/// <summary>
/// Immutable additional charge input distinguishing <see cref="ChargeCostTreatment.CapitalizeToInventory"/>
/// from expensed/revenue charges (<c>TST-PUR-01</c> vs. <c>TST-PUR-01B</c>).
/// </summary>
public sealed record LandedCostChargeInput
{
    public LandedCostChargeInput(
        string ChargeCode,
        Money TaxableAmount,
        ChargeCostTreatment CostTreatment,
        Money IneligibleTaxAmount = default)
    {
        this.ChargeCode = Guard.NotNullOrWhiteSpace(ChargeCode).Trim();

        if (TaxableAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(TaxableAmount), TaxableAmount, "Charge TaxableAmount cannot be negative.");
        }

        if (!Enum.IsDefined(CostTreatment))
        {
            throw new ArgumentOutOfRangeException(nameof(CostTreatment), CostTreatment, "Invalid charge cost treatment.");
        }

        if (IneligibleTaxAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(IneligibleTaxAmount), IneligibleTaxAmount, "Charge IneligibleTaxAmount cannot be negative.");
        }

        this.TaxableAmount = TaxableAmount;
        this.CostTreatment = CostTreatment;
        this.IneligibleTaxAmount = IneligibleTaxAmount;
    }

    public string ChargeCode { get; }

    public Money TaxableAmount { get; }

    public ChargeCostTreatment CostTreatment { get; }

    public Money IneligibleTaxAmount { get; }

    public Money TotalChargeCost => TaxableAmount + IneligibleTaxAmount;
}

/// <summary>
/// Immutable request contract for multi-item Context 5 landed-cost allocation.
/// </summary>
public sealed record LandedCostAllocationRequest
{
    public LandedCostAllocationRequest(
        IReadOnlyList<LandedCostLineInput> Lines,
        IReadOnlyList<LandedCostChargeInput> Charges)
    {
        Guard.NotNull(Lines);
        Guard.NotNull(Charges);

        if (Lines.Count == 0)
        {
            throw new ArgumentException("At least one line is required for landed-cost allocation.", nameof(Lines));
        }

        HashSet<int> seenLines = [];
        List<LandedCostLineInput> lineCopy = new(Lines.Count);
        foreach (LandedCostLineInput line in Lines)
        {
            Guard.NotNull(line);
            if (!seenLines.Add(line.LineNumber))
            {
                throw new ArgumentException($"Duplicate LineNumber {line.LineNumber} in landed-cost allocation request.", nameof(Lines));
            }

            lineCopy.Add(line);
        }

        List<LandedCostChargeInput> chargeCopy = new(Charges.Count);
        foreach (LandedCostChargeInput charge in Charges)
        {
            chargeCopy.Add(Guard.NotNull(charge));
        }

        this.Lines = new ReadOnlyCollection<LandedCostLineInput>(lineCopy);
        this.Charges = new ReadOnlyCollection<LandedCostChargeInput>(chargeCopy);
    }

    public IReadOnlyList<LandedCostLineInput> Lines { get; }

    public IReadOnlyList<LandedCostChargeInput> Charges { get; }

    public bool Equals(LandedCostAllocationRequest? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return other is not null
               && Lines.SequenceEqual(other.Lines)
               && Charges.SequenceEqual(other.Charges);
    }

    public override int GetHashCode()
    {
        HashCode hash = new();
        foreach (LandedCostLineInput line in Lines)
        {
            hash.Add(line);
        }

        foreach (LandedCostChargeInput charge in Charges)
        {
            hash.Add(charge);
        }

        return hash.ToHashCode();
    }
}

/// <summary>
/// Immutable per-line landed-cost allocation output enforcing <c>TotalLandedCost == BaseTaxable + BaseIneligible + AllocatedCharge</c>.
/// </summary>
public sealed record LandedCostLineAllocationResult
{
    public LandedCostLineAllocationResult(
        int LineNumber,
        ItemType ItemType,
        Quantity Quantity,
        Money BaseTaxableAmount,
        Money BaseIneligibleTaxAmount,
        Money AllocatedChargeAmount,
        Money TotalLandedCost,
        Money EffectiveUnitLandedCost)
    {
        if (LineNumber < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(LineNumber), LineNumber, "LineNumber must be at least 1.");
        }

        if (!Enum.IsDefined(ItemType))
        {
            throw new ArgumentOutOfRangeException(nameof(ItemType), ItemType, "Invalid item type.");
        }

        if (!Quantity.IsPositive)
        {
            throw new ArgumentOutOfRangeException(nameof(Quantity), Quantity, "Quantity must be strictly positive.");
        }

        if (BaseTaxableAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(BaseTaxableAmount), BaseTaxableAmount, "BaseTaxableAmount cannot be negative.");
        }

        if (BaseIneligibleTaxAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(BaseIneligibleTaxAmount), BaseIneligibleTaxAmount, "BaseIneligibleTaxAmount cannot be negative.");
        }

        if (AllocatedChargeAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(AllocatedChargeAmount), AllocatedChargeAmount, "AllocatedChargeAmount cannot be negative.");
        }

        if (EffectiveUnitLandedCost.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(EffectiveUnitLandedCost), EffectiveUnitLandedCost, "EffectiveUnitLandedCost cannot be negative.");
        }

        Money expectedTotal = BaseTaxableAmount + BaseIneligibleTaxAmount + AllocatedChargeAmount;
        if (TotalLandedCost != expectedTotal)
        {
            throw new ArgumentException(
                "TotalLandedCost must equal BaseTaxableAmount + BaseIneligibleTaxAmount + AllocatedChargeAmount.",
                nameof(TotalLandedCost));
        }

        this.LineNumber = LineNumber;
        this.ItemType = ItemType;
        this.Quantity = Quantity;
        this.BaseTaxableAmount = BaseTaxableAmount;
        this.BaseIneligibleTaxAmount = BaseIneligibleTaxAmount;
        this.AllocatedChargeAmount = AllocatedChargeAmount;
        this.TotalLandedCost = TotalLandedCost;
        this.EffectiveUnitLandedCost = EffectiveUnitLandedCost;
    }

    public int LineNumber { get; }

    public ItemType ItemType { get; }

    public Quantity Quantity { get; }

    public Money BaseTaxableAmount { get; }

    public Money BaseIneligibleTaxAmount { get; }

    public Money AllocatedChargeAmount { get; }

    public Money TotalLandedCost { get; }

    public Money EffectiveUnitLandedCost { get; }
}

/// <summary>
/// Immutable aggregate Context 5 allocation output enforcing exact storage-tick conservation:
/// <c>TotalAllocatedCharge == TotalCapitalizedCharge</c> (<c>NUM-SPEC-7.5.2 §4</c> Context 5).
/// </summary>
public sealed record LandedCostAllocationResult
{
    public LandedCostAllocationResult(
        Money TotalCapitalizedCharge,
        Money TotalExpensedCharge,
        Money TotalAllocatedCharge,
        Money TotalLandedCost,
        IReadOnlyList<LandedCostLineAllocationResult> LineAllocations)
    {
        if (TotalCapitalizedCharge.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(TotalCapitalizedCharge), TotalCapitalizedCharge, "TotalCapitalizedCharge cannot be negative.");
        }

        if (TotalExpensedCharge.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(TotalExpensedCharge), TotalExpensedCharge, "TotalExpensedCharge cannot be negative.");
        }

        if (TotalAllocatedCharge != TotalCapitalizedCharge)
        {
            throw new ArgumentException(
                "Exact-tick conservation invariant violated: TotalAllocatedCharge must equal TotalCapitalizedCharge.",
                nameof(TotalAllocatedCharge));
        }

        if (TotalLandedCost.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(TotalLandedCost), TotalLandedCost, "TotalLandedCost cannot be negative.");
        }

        Guard.NotNull(LineAllocations);
        if (LineAllocations.Count == 0)
        {
            throw new ArgumentException("LineAllocations cannot be empty.", nameof(LineAllocations));
        }

        List<LandedCostLineAllocationResult> copy = new(LineAllocations.Count);
        foreach (LandedCostLineAllocationResult line in LineAllocations)
        {
            copy.Add(Guard.NotNull(line));
        }

        this.TotalCapitalizedCharge = TotalCapitalizedCharge;
        this.TotalExpensedCharge = TotalExpensedCharge;
        this.TotalAllocatedCharge = TotalAllocatedCharge;
        this.TotalLandedCost = TotalLandedCost;
        this.LineAllocations = new ReadOnlyCollection<LandedCostLineAllocationResult>(copy);
    }

    public Money TotalCapitalizedCharge { get; }

    public Money TotalExpensedCharge { get; }

    public Money TotalAllocatedCharge { get; }

    public Money TotalLandedCost { get; }

    public IReadOnlyList<LandedCostLineAllocationResult> LineAllocations { get; }

    public bool Equals(LandedCostAllocationResult? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return other is not null
               && TotalCapitalizedCharge == other.TotalCapitalizedCharge
               && TotalExpensedCharge == other.TotalExpensedCharge
               && TotalAllocatedCharge == other.TotalAllocatedCharge
               && TotalLandedCost == other.TotalLandedCost
               && LineAllocations.SequenceEqual(other.LineAllocations);
    }

    public override int GetHashCode()
    {
        HashCode hash = new();
        hash.Add(TotalCapitalizedCharge);
        hash.Add(TotalExpensedCharge);
        hash.Add(TotalAllocatedCharge);
        hash.Add(TotalLandedCost);
        foreach (LandedCostLineAllocationResult line in LineAllocations)
        {
            hash.Add(line);
        }

        return hash.ToHashCode();
    }
}

