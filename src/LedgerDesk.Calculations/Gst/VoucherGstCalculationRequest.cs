using System.Collections.ObjectModel;
using LedgerDesk.Calculations.Contracts;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;

namespace LedgerDesk.Calculations.Gst;

/// <summary>
/// Immutable voucher-level input request for <see cref="IGstCalculationEngine.CalculateVoucher"/>
/// (<c>TAX-SPEC-7.5.3 §1–§3</c>; enforces <c>DEC-M224-01</c>, <c>DEC-M224-04</c>, <c>DEC-M224-05</c>, and <c>TAX-RULE-02 #4</c>).
/// </summary>
public sealed record VoucherGstCalculationRequest
{
    public VoucherGstCalculationRequest(
        VoucherType VoucherType,
        GstRegistrationType CompanyRegistrationType,
        SupplyClassification SupplyClassification,
        bool IsReverseCharge,
        IReadOnlyList<TaxableLineInput> Lines,
        IReadOnlyList<VoucherChargeInput> Charges,
        RoundingPolicySnapshot RoundingPolicy,
        string PlaceOfSupplyStateCode,
        bool HasVoucherLumpSumDiscount = false)
    {
        if (!Enum.IsDefined(VoucherType))
        {
            throw new ArgumentOutOfRangeException(nameof(VoucherType), VoucherType, "Invalid voucher type.");
        }

        if (!Enum.IsDefined(CompanyRegistrationType))
        {
            throw new ArgumentOutOfRangeException(nameof(CompanyRegistrationType), CompanyRegistrationType, "Invalid company GST registration type.");
        }

        // company-schema.sql:101 restricts company_profile.gst_registration_type to Regular, Composition, or Unregistered (UIN is party-only).
        if (CompanyRegistrationType == GstRegistrationType.Uin)
        {
            throw new ArgumentOutOfRangeException(
                nameof(CompanyRegistrationType),
                CompanyRegistrationType,
                "GstRegistrationType.Uin is valid for parties only, not for company_profile.");
        }

        if (!Enum.IsDefined(SupplyClassification))
        {
            throw new ArgumentOutOfRangeException(nameof(SupplyClassification), SupplyClassification, "Invalid supply classification.");
        }

        // DEC-M224-05: RCM is restricted in v1 to inward Purchase, PurchaseReturn, and Expense vouchers.
        if (IsReverseCharge && VoucherType is VoucherType.Sale or VoucherType.SalesReturn)
        {
            throw new ArgumentException(
                $"Reverse Charge (IsReverseCharge = true) is only permitted on inward Purchase, PurchaseReturn, and Expense vouchers in v1, not {VoucherType}.",
                nameof(IsReverseCharge));
        }

        Guard.NotNull(Lines);
        Guard.NotNull(Charges);
        Guard.NotNull(RoundingPolicy);

        if (Lines.Count == 0)
        {
            throw new ArgumentException("VoucherGstCalculationRequest requires at least one line item.", nameof(Lines));
        }

        HashSet<int> seenLineNumbers = [];
        List<TaxableLineInput> lineCopy = new(Lines.Count);
        bool hasMrpDeemedTaxLine = false;

        foreach (TaxableLineInput line in Lines)
        {
            Guard.NotNull(line);
            if (!seenLineNumbers.Add(line.LineNumber))
            {
                throw new ArgumentException($"Duplicate LineNumber {line.LineNumber} in VoucherGstCalculationRequest.", nameof(Lines));
            }

            if (line.TaxCalculationMode == TaxCalculationMode.MrpDeemedTax)
            {
                hasMrpDeemedTaxLine = true;
            }

            lineCopy.Add(line);
        }

        // TAX-RULE-02 #4: prohibit voucher-level lump-sum discounts on vouchers containing MrpDeemedTax lines.
        if (HasVoucherLumpSumDiscount && hasMrpDeemedTaxLine)
        {
            throw new ArgumentException(
                "Voucher-level lump-sum discounts are prohibited when any line uses TaxCalculationMode.MrpDeemedTax (TAX-RULE-02 #4).",
                nameof(HasVoucherLumpSumDiscount));
        }

        List<VoucherChargeInput> chargeCopy = new(Charges.Count);
        foreach (VoucherChargeInput charge in Charges)
        {
            chargeCopy.Add(Guard.NotNull(charge));
        }

        // Mandatory PlaceOfSupplyStateCode ensures DEC-M224-01 UTGST jurisdiction checks can never be bypassed.
        string normalizedPos = Guard.NotNullOrWhiteSpace(PlaceOfSupplyStateCode, nameof(PlaceOfSupplyStateCode)).Trim();

        this.VoucherType = VoucherType;
        this.CompanyRegistrationType = CompanyRegistrationType;
        this.SupplyClassification = SupplyClassification;
        this.IsReverseCharge = IsReverseCharge;
        this.Lines = new ReadOnlyCollection<TaxableLineInput>(lineCopy);
        this.Charges = new ReadOnlyCollection<VoucherChargeInput>(chargeCopy);
        this.RoundingPolicy = RoundingPolicy;
        this.PlaceOfSupplyStateCode = normalizedPos;
        this.HasVoucherLumpSumDiscount = HasVoucherLumpSumDiscount;
    }

    public VoucherType VoucherType { get; }

    public GstRegistrationType CompanyRegistrationType { get; }

    public SupplyClassification SupplyClassification { get; }

    public bool IsReverseCharge { get; }

    public IReadOnlyList<TaxableLineInput> Lines { get; }

    public IReadOnlyList<VoucherChargeInput> Charges { get; }

    public RoundingPolicySnapshot RoundingPolicy { get; }

    public string PlaceOfSupplyStateCode { get; }

    public bool HasVoucherLumpSumDiscount { get; }

    public bool Equals(VoucherGstCalculationRequest? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return other is not null
               && VoucherType == other.VoucherType
               && CompanyRegistrationType == other.CompanyRegistrationType
               && SupplyClassification == other.SupplyClassification
               && IsReverseCharge == other.IsReverseCharge
               && RoundingPolicy == other.RoundingPolicy
               && HasVoucherLumpSumDiscount == other.HasVoucherLumpSumDiscount
               && string.Equals(PlaceOfSupplyStateCode, other.PlaceOfSupplyStateCode, StringComparison.OrdinalIgnoreCase)
               && Lines.SequenceEqual(other.Lines)
               && Charges.SequenceEqual(other.Charges);
    }

    public override int GetHashCode()
    {
        HashCode hash = new();
        hash.Add(VoucherType);
        hash.Add(CompanyRegistrationType);
        hash.Add(SupplyClassification);
        hash.Add(IsReverseCharge);
        hash.Add(RoundingPolicy);
        hash.Add(HasVoucherLumpSumDiscount);
        hash.Add(PlaceOfSupplyStateCode, StringComparer.OrdinalIgnoreCase);
        foreach (TaxableLineInput line in Lines)
        {
            hash.Add(line);
        }

        foreach (VoucherChargeInput charge in Charges)
        {
            hash.Add(charge);
        }

        return hash.ToHashCode();
    }
}

