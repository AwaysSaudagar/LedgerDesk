using System.Collections.ObjectModel;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Calculations.Contracts;

/// <summary>
/// Immutable effective-dated GST rate specification enforcing <c>TAX-SPEC-7.5.3 §1.1</c> split invariants.
/// </summary>
public sealed record GstRateSpecification
{
    public GstRateSpecification(
        GstTaxType TaxType,
        PercentageRate TotalRate,
        PercentageRate CgstRate,
        PercentageRate SgstRate,
        PercentageRate IgstRate,
        PercentageRate CessRate = default,
        Money UnitCessAmount = default)
    {
        if (!Enum.IsDefined(TaxType))
        {
            throw new ArgumentOutOfRangeException(nameof(TaxType), TaxType, "Invalid GST tax type.");
        }

        if (UnitCessAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(UnitCessAmount), UnitCessAmount, "Unit cess amount cannot be negative.");
        }

        if (TaxType == GstTaxType.Gst)
        {
            if (CgstRate + SgstRate != TotalRate)
            {
                throw new ArgumentException("For GST rates, CGST + SGST must equal TotalRate.", nameof(TotalRate));
            }

            if (IgstRate != TotalRate)
            {
                throw new ArgumentException("For GST rates, IGST must equal TotalRate.", nameof(IgstRate));
            }
        }
        else
        {
            if (!TotalRate.IsZero || !CgstRate.IsZero || !SgstRate.IsZero || !IgstRate.IsZero)
            {
                throw new ArgumentException(
                    $"Non-GST/Zero/Nil/Exempt tax type '{TaxType}' requires TotalRate, CGST, SGST, and IGST to be zero.",
                    nameof(TotalRate));
            }
        }

        this.TaxType = TaxType;
        this.TotalRate = TotalRate;
        this.CgstRate = CgstRate;
        this.SgstRate = SgstRate;
        this.IgstRate = IgstRate;
        this.CessRate = CessRate;
        this.UnitCessAmount = UnitCessAmount;
    }

    public GstTaxType TaxType { get; }

    public PercentageRate TotalRate { get; }

    public PercentageRate CgstRate { get; }

    public PercentageRate SgstRate { get; }

    public PercentageRate IgstRate { get; }

    public PercentageRate CessRate { get; }

    public Money UnitCessAmount { get; }

    public static GstRateSpecification StandardGst(
        PercentageRate totalRate,
        PercentageRate cessRate = default,
        Money unitCessAmount = default)
    {
        if (totalRate.ScaledValue % 2L != 0L)
        {
            throw new ArgumentOutOfRangeException(
                nameof(totalRate),
                totalRate,
                "Standard symmetric GST rate must be evenly divisible into CGST and SGST storage ticks.");
        }

        PercentageRate half = PercentageRate.FromScaled(totalRate.ScaledValue / 2L);
        return new GstRateSpecification(GstTaxType.Gst, totalRate, half, half, totalRate, cessRate, unitCessAmount);
    }

    public static GstRateSpecification NonTaxable(GstTaxType taxType)
    {
        if (taxType == GstTaxType.Gst)
        {
            throw new ArgumentOutOfRangeException(nameof(taxType), taxType, "Use StandardGst for taxable GST rates.");
        }

        return new GstRateSpecification(taxType, PercentageRate.Zero, PercentageRate.Zero, PercentageRate.Zero, PercentageRate.Zero);
    }
}

/// <summary>
/// Immutable line-item input contract for future GST and MRP deemed-tax calculation engines (<c>TAX-SPEC-7.5.3 §1–§3</c>).
/// </summary>
public sealed record TaxableLineInput
{
    public TaxableLineInput(
        int LineNumber,
        ItemType ItemType,
        Quantity Quantity,
        Money UnitPrice,
        bool IsTaxInclusive,
        TaxCalculationMode TaxCalculationMode,
        GstRateSpecification RateSpecification,
        ItcEligibility ItcEligibility,
        PercentageRate? DiscountRate = null,
        Money? ExplicitDiscountAmount = null,
        Money? EffectiveMrp = null)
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
            throw new ArgumentOutOfRangeException(nameof(Quantity), Quantity, "Line quantity must be strictly positive.");
        }

        if (UnitPrice.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(UnitPrice), UnitPrice, "Unit price cannot be negative.");
        }

        if (!Enum.IsDefined(TaxCalculationMode))
        {
            throw new ArgumentOutOfRangeException(nameof(TaxCalculationMode), TaxCalculationMode, "Invalid tax calculation mode.");
        }

        Guard.NotNull(RateSpecification);

        if (!Enum.IsDefined(ItcEligibility))
        {
            throw new ArgumentOutOfRangeException(nameof(ItcEligibility), ItcEligibility, "Invalid ITC eligibility.");
        }

        if (DiscountRate.HasValue && ExplicitDiscountAmount.HasValue)
        {
            throw new ArgumentException("Specify either DiscountRate or ExplicitDiscountAmount, not both.");
        }

        if (DiscountRate.HasValue && DiscountRate.Value > PercentageRate.OneHundredPercent)
        {
            throw new ArgumentOutOfRangeException(nameof(DiscountRate), DiscountRate, "Line discount rate cannot exceed 100%.");
        }

        if (ExplicitDiscountAmount.HasValue && ExplicitDiscountAmount.Value.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(ExplicitDiscountAmount), ExplicitDiscountAmount, "Explicit discount amount cannot be negative.");
        }

        if (TaxCalculationMode == TaxCalculationMode.MrpDeemedTax)
        {
            if (!EffectiveMrp.HasValue || !EffectiveMrp.Value.IsPositive)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(EffectiveMrp),
                    EffectiveMrp,
                    "MrpDeemedTax requires a strictly positive EffectiveMrp.");
            }
        }
        else if (EffectiveMrp.HasValue && EffectiveMrp.Value.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(EffectiveMrp), EffectiveMrp, "EffectiveMrp cannot be negative.");
        }

        this.LineNumber = LineNumber;
        this.ItemType = ItemType;
        this.Quantity = Quantity;
        this.UnitPrice = UnitPrice;
        this.IsTaxInclusive = IsTaxInclusive;
        this.TaxCalculationMode = TaxCalculationMode;
        this.RateSpecification = RateSpecification;
        this.ItcEligibility = ItcEligibility;
        this.DiscountRate = DiscountRate;
        this.ExplicitDiscountAmount = ExplicitDiscountAmount;
        this.EffectiveMrp = EffectiveMrp;
    }

    public int LineNumber { get; }

    public ItemType ItemType { get; }

    public Quantity Quantity { get; }

    public Money UnitPrice { get; }

    public bool IsTaxInclusive { get; }

    public TaxCalculationMode TaxCalculationMode { get; }

    public GstRateSpecification RateSpecification { get; }

    public ItcEligibility ItcEligibility { get; }

    public PercentageRate? DiscountRate { get; }

    public Money? ExplicitDiscountAmount { get; }

    public Money? EffectiveMrp { get; }
}

/// <summary>
/// Immutable additional-charge input contract (e.g., freight, packing, handling; <c>TAX-SPEC-7.5.3 §1.3</c>).
/// </summary>
public sealed record VoucherChargeInput
{
    public VoucherChargeInput(
        string ChargeCode,
        Money Amount,
        bool IsTaxInclusive,
        GstRateSpecification RateSpecification,
        ChargeCostTreatment CostTreatment,
        ItcEligibility ItcEligibility)
    {
        this.ChargeCode = Guard.NotNullOrWhiteSpace(ChargeCode).Trim();

        if (Amount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(Amount), Amount, "Charge amount cannot be negative.");
        }

        Guard.NotNull(RateSpecification);

        if (!Enum.IsDefined(CostTreatment))
        {
            throw new ArgumentOutOfRangeException(nameof(CostTreatment), CostTreatment, "Invalid charge cost treatment.");
        }

        if (!Enum.IsDefined(ItcEligibility))
        {
            throw new ArgumentOutOfRangeException(nameof(ItcEligibility), ItcEligibility, "Invalid ITC eligibility.");
        }

        this.Amount = Amount;
        this.IsTaxInclusive = IsTaxInclusive;
        this.RateSpecification = RateSpecification;
        this.CostTreatment = CostTreatment;
        this.ItcEligibility = ItcEligibility;
    }

    public string ChargeCode { get; }

    public Money Amount { get; }

    public bool IsTaxInclusive { get; }

    public GstRateSpecification RateSpecification { get; }

    public ChargeCostTreatment CostTreatment { get; }

    public ItcEligibility ItcEligibility { get; }
}

/// <summary>
/// Immutable calculated output contract for a single taxable line item (<c>TAX-SPEC-7.5.3 §1–§2</c>).
/// </summary>
public sealed record TaxableLineResult
{
    public TaxableLineResult(
        int LineNumber,
        TaxCalculationMode TaxCalculationMode,
        Money GrossAmount,
        Money DiscountAmount,
        Money TaxableAmount,
        TaxAmount Tax,
        Money LineTotal,
        Money? DeemedTaxableBase = null)
    {
        if (LineNumber < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(LineNumber), LineNumber, "LineNumber must be at least 1.");
        }

        if (!Enum.IsDefined(TaxCalculationMode))
        {
            throw new ArgumentOutOfRangeException(nameof(TaxCalculationMode), TaxCalculationMode, "Invalid tax calculation mode.");
        }

        if (GrossAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(GrossAmount), GrossAmount, "GrossAmount cannot be negative.");
        }

        if (DiscountAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(DiscountAmount), DiscountAmount, "DiscountAmount cannot be negative.");
        }

        if (TaxableAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(TaxableAmount), TaxableAmount, "TaxableAmount cannot be negative.");
        }

        if (LineTotal.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(LineTotal), LineTotal, "LineTotal cannot be negative.");
        }

        if (TaxCalculationMode == TaxCalculationMode.ActualTax)
        {
            if (DeemedTaxableBase.HasValue)
            {
                throw new ArgumentException("DeemedTaxableBase is only valid for MrpDeemedTax lines.", nameof(DeemedTaxableBase));
            }

            if (LineTotal != TaxableAmount + Tax.TotalTax)
            {
                throw new ArgumentException("For ActualTax lines, LineTotal must equal TaxableAmount + Tax.TotalTax.", nameof(LineTotal));
            }
        }
        else
        {
            if (!DeemedTaxableBase.HasValue || DeemedTaxableBase.Value.IsNegative)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(DeemedTaxableBase),
                    DeemedTaxableBase,
                    "MrpDeemedTax result requires a non-negative DeemedTaxableBase.");
            }

            if (LineTotal < Tax.TotalTax)
            {
                throw new ArgumentException(
                    "Commercial LineTotal cannot be less than deemed Tax.TotalTax (TAX-RULE-02 #4).",
                    nameof(LineTotal));
            }
        }

        this.LineNumber = LineNumber;
        this.TaxCalculationMode = TaxCalculationMode;
        this.GrossAmount = GrossAmount;
        this.DiscountAmount = DiscountAmount;
        this.TaxableAmount = TaxableAmount;
        this.Tax = Tax;
        this.LineTotal = LineTotal;
        this.DeemedTaxableBase = DeemedTaxableBase;
    }

    public int LineNumber { get; }

    public TaxCalculationMode TaxCalculationMode { get; }

    public Money GrossAmount { get; }

    public Money DiscountAmount { get; }

    public Money TaxableAmount { get; }

    public TaxAmount Tax { get; }

    public Money LineTotal { get; }

    public Money? DeemedTaxableBase { get; }
}

/// <summary>
/// Immutable calculated output contract for a single voucher additional charge (<c>TAX-SPEC-7.5.3 §1.3</c>).
/// </summary>
public sealed record VoucherChargeResult
{
    public VoucherChargeResult(
        string ChargeCode,
        Money TaxableAmount,
        TaxAmount Tax,
        Money TotalAmount,
        ChargeCostTreatment CostTreatment,
        ItcEligibility ItcEligibility)
    {
        this.ChargeCode = Guard.NotNullOrWhiteSpace(ChargeCode).Trim();

        if (TaxableAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(TaxableAmount), TaxableAmount, "Charge TaxableAmount cannot be negative.");
        }

        if (TotalAmount != TaxableAmount + Tax.TotalTax)
        {
            throw new ArgumentException("Charge TotalAmount must equal TaxableAmount + Tax.TotalTax.", nameof(TotalAmount));
        }

        if (!Enum.IsDefined(CostTreatment))
        {
            throw new ArgumentOutOfRangeException(nameof(CostTreatment), CostTreatment, "Invalid charge cost treatment.");
        }

        if (!Enum.IsDefined(ItcEligibility))
        {
            throw new ArgumentOutOfRangeException(nameof(ItcEligibility), ItcEligibility, "Invalid ITC eligibility.");
        }

        this.TaxableAmount = TaxableAmount;
        this.Tax = Tax;
        this.TotalAmount = TotalAmount;
        this.CostTreatment = CostTreatment;
        this.ItcEligibility = ItcEligibility;
    }

    public string ChargeCode { get; }

    public Money TaxableAmount { get; }

    public TaxAmount Tax { get; }

    public Money TotalAmount { get; }

    public ChargeCostTreatment CostTreatment { get; }

    public ItcEligibility ItcEligibility { get; }
}

/// <summary>
/// Immutable voucher-level tax summary result contract with defensive collection immutability and sequence equality.
/// </summary>
public sealed record VoucherTaxSummaryResult
{
    public VoucherTaxSummaryResult(
        SupplyClassification SupplyClassification,
        bool IsReverseCharge,
        IReadOnlyList<TaxableLineResult> Lines,
        IReadOnlyList<VoucherChargeResult> Charges,
        Money TotalTaxableAmount,
        Money TotalChargesTaxableAmount,
        TaxAmount TotalTax,
        Money RoundOffAmount,
        Money GrandTotal)
    {
        if (!Enum.IsDefined(SupplyClassification))
        {
            throw new ArgumentOutOfRangeException(nameof(SupplyClassification), SupplyClassification, "Invalid supply classification.");
        }

        Guard.NotNull(Lines);
        Guard.NotNull(Charges);

        if (Lines.Count == 0)
        {
            throw new ArgumentException("VoucherTaxSummaryResult requires at least one line result.", nameof(Lines));
        }

        if (TotalTaxableAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(TotalTaxableAmount), TotalTaxableAmount, "TotalTaxableAmount cannot be negative.");
        }

        if (TotalChargesTaxableAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(TotalChargesTaxableAmount), TotalChargesTaxableAmount, "TotalChargesTaxableAmount cannot be negative.");
        }

        if (GrandTotal.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(GrandTotal), GrandTotal, "GrandTotal cannot be negative.");
        }

        if (SupplyClassification == SupplyClassification.IntraState && TotalTax.IsInterState)
        {
            throw new ArgumentException("IntraState voucher summary cannot contain IGST.", nameof(TotalTax));
        }

        if (SupplyClassification == SupplyClassification.InterState && TotalTax.IsIntraState)
        {
            throw new ArgumentException("InterState voucher summary cannot contain CGST/SGST.", nameof(TotalTax));
        }

        this.SupplyClassification = SupplyClassification;
        this.IsReverseCharge = IsReverseCharge;
        this.Lines = new ReadOnlyCollection<TaxableLineResult>([.. Lines]);
        this.Charges = new ReadOnlyCollection<VoucherChargeResult>([.. Charges]);
        this.TotalTaxableAmount = TotalTaxableAmount;
        this.TotalChargesTaxableAmount = TotalChargesTaxableAmount;
        this.TotalTax = TotalTax;
        this.RoundOffAmount = RoundOffAmount;
        this.GrandTotal = GrandTotal;
    }

    public SupplyClassification SupplyClassification { get; }

    public bool IsReverseCharge { get; }

    public IReadOnlyList<TaxableLineResult> Lines { get; }

    public IReadOnlyList<VoucherChargeResult> Charges { get; }

    public Money TotalTaxableAmount { get; }

    public Money TotalChargesTaxableAmount { get; }

    public TaxAmount TotalTax { get; }

    public Money RoundOffAmount { get; }

    public Money GrandTotal { get; }

    public bool Equals(VoucherTaxSummaryResult? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null)
        {
            return false;
        }

        return SupplyClassification == other.SupplyClassification
               && IsReverseCharge == other.IsReverseCharge
               && TotalTaxableAmount == other.TotalTaxableAmount
               && TotalChargesTaxableAmount == other.TotalChargesTaxableAmount
               && TotalTax == other.TotalTax
               && RoundOffAmount == other.RoundOffAmount
               && GrandTotal == other.GrandTotal
               && Lines.SequenceEqual(other.Lines)
               && Charges.SequenceEqual(other.Charges);
    }

    public override int GetHashCode()
    {
        HashCode hash = new();
        hash.Add(SupplyClassification);
        hash.Add(IsReverseCharge);
        hash.Add(TotalTaxableAmount);
        hash.Add(TotalChargesTaxableAmount);
        hash.Add(TotalTax);
        hash.Add(RoundOffAmount);
        hash.Add(GrandTotal);
        foreach (TaxableLineResult line in Lines)
        {
            hash.Add(line);
        }

        foreach (VoucherChargeResult charge in Charges)
        {
            hash.Add(charge);
        }

        return hash.ToHashCode();
    }
}

