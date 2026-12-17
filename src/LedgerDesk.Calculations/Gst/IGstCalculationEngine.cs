using LedgerDesk.Calculations.Contracts;
using LedgerDesk.Domain.Accounting;

namespace LedgerDesk.Calculations.Gst;

/// <summary>
/// Pure, stateless GST line and voucher calculation engine (<c>TAX-SPEC-7.5.3 §1–§3</c>).
/// Consumes supplied effective-dated <see cref="GstRateSpecification"/> values and delegates
/// all rounding, tax aggregation, and final round-off to <see cref="Rounding.IRoundingPolicyEngine"/>.
/// Contains zero hardcoded statutory rates, zero persistence, and zero UI dependencies.
/// </summary>
public interface IGstCalculationEngine
{
    /// <summary>
    /// Determines <see cref="SupplyClassification.IntraState"/> vs. <see cref="SupplyClassification.InterState"/>
    /// from company and place-of-supply GST state codes (<c>TAX-SPEC-7.5.3 §1.1</c>).
    /// </summary>
    SupplyClassification DetermineSupplyClassification(string companyStateCode, string placeOfSupplyStateCode);

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="stateCode"/> identifies one of the five Union Territories
    /// without legislature (<c>04, 26, 31, 35, 38</c>) where UTGST applies instead of SGST (<c>DEC-M224-01</c>).
    /// </summary>
    bool IsUtgstOnlyJurisdiction(string stateCode);

    /// <summary>
    /// Calculates commercial amounts and statutory GST/Cess for a single line item
    /// (exclusive, tax-inclusive, or opt-in MRP deemed tax; <c>TAX-SPEC-7.5.3 §1.2 &amp; §2</c>).
    /// </summary>
    TaxableLineResult CalculateLine(
        TaxableLineInput line,
        SupplyClassification supplyClassification,
        RoundingPolicySnapshot roundingPolicy);

    /// <summary>
    /// Calculates taxable amount, GST/Cess, and total for a single voucher additional charge
    /// (exclusive or tax-inclusive; <c>TAX-SPEC-7.5.3 §1.3</c>, Context 4).
    /// </summary>
    VoucherChargeResult CalculateCharge(
        VoucherChargeInput charge,
        SupplyClassification supplyClassification,
        RoundingPolicySnapshot roundingPolicy);

    /// <summary>
    /// Calculates all lines, additional charges, exact aggregated voucher tax (Context 3),
    /// and final invoice round-off (Context 6) for a voucher.
    /// For RCM vouchers (<c>IsReverseCharge = true</c>), <c>GrandTotal</c> represents the statutory
    /// gross value including RCM GST; downstream Net AR/AP (M2.2.5) excludes RCM tax from supplier AP.
    /// </summary>
    VoucherTaxSummaryResult CalculateVoucher(VoucherGstCalculationRequest request);
}

