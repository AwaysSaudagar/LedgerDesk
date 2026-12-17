using LedgerDesk.Calculations.Contracts;
using LedgerDesk.Calculations.Gst;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Domain.Numeric;
using Xunit;

namespace LedgerDesk.Calculations.Tests.Gst;

/// <summary>
/// Comprehensive deterministic tests for <see cref="GstCalculationEngine"/> covering
/// authoritative fixtures (<c>TST-PUR-01</c>, <c>TST-SAL-01/02</c>, <c>TST-RET-01/02</c>, <c>TST-RCM-PUR-01/02</c>),
/// approved decisions <c>DEC-M224-01</c> through <c>DEC-M224-05</c>, MRP deemed tax, inclusive charges,
/// fractional quantities, composition returns, and <c>Int64</c> overflow boundaries.
/// </summary>
public sealed class GstCalculationEngineTests
{
    private readonly GstCalculationEngine _engine = new();

    private static GstRateSpecification Gst18 =>
        GstRateSpecification.StandardGst(PercentageRate.FromPercentExact(18m));

    // =========================================================================
    // Authoritative Fixtures — Exact Tick-Level Verification
    // =========================================================================

    [Fact]
    public void TstPur01_InterStatePurchaseWithFreightAndRoundOff_MatchesExactTicks()
    {
        VoucherGstCalculationRequest request = new(
            VoucherType: VoucherType.Purchase,
            CompanyRegistrationType: GstRegistrationType.Regular,
            SupplyClassification: SupplyClassification.InterState,
            IsReverseCharge: false,
            Lines:
            [
                new TaxableLineInput(
                    LineNumber: 1,
                    ItemType: ItemType.Goods,
                    Quantity: Quantity.FromPositiveDecimal(20m, 0),
                    UnitPrice: Money.FromDecimalExact(110.00m),
                    IsTaxInclusive: false,
                    TaxCalculationMode: TaxCalculationMode.ActualTax,
                    RateSpecification: Gst18,
                    ItcEligibility: ItcEligibility.EligibleInputs,
                    DiscountRate: PercentageRate.FromBoundedPercent(5m))
            ],
            Charges:
            [
                new VoucherChargeInput(
                    ChargeCode: "FREIGHT",
                    Amount: Money.FromDecimalExact(100.00m),
                    IsTaxInclusive: false,
                    RateSpecification: Gst18,
                    CostTreatment: ChargeCostTreatment.CapitalizeToInventory,
                    ItcEligibility: ItcEligibility.EligibleServices)
            ],
            RoundingPolicy: RoundingPolicySnapshot.DefaultInr,
            PlaceOfSupplyStateCode: "29");

        VoucherTaxSummaryResult result = _engine.CalculateVoucher(request);

        TaxableLineResult line = Assert.Single(result.Lines);
        Assert.Equal(22_000_000L, line.GrossAmount.ScaledValue);
        Assert.Equal(1_100_000L, line.DiscountAmount.ScaledValue);
        Assert.Equal(20_900_000L, line.TaxableAmount.ScaledValue);
        Assert.Equal(3_762_000L, line.Tax.Igst.ScaledValue);
        Assert.Equal(24_662_000L, line.LineTotal.ScaledValue);

        VoucherChargeResult charge = Assert.Single(result.Charges);
        Assert.Equal(1_000_000L, charge.TaxableAmount.ScaledValue);
        Assert.Equal(180_000L, charge.Tax.Igst.ScaledValue);
        Assert.Equal(1_180_000L, charge.TotalAmount.ScaledValue);

        Assert.Equal(20_900_000L, result.TotalTaxableAmount.ScaledValue);
        Assert.Equal(1_000_000L, result.TotalChargesTaxableAmount.ScaledValue);
        Assert.Equal(3_942_000L, result.TotalTax.Igst.ScaledValue);
        Assert.Equal(-2_000L, result.RoundOffAmount.ScaledValue);
        Assert.Equal(25_840_000L, result.GrandTotal.ScaledValue);
    }

    [Fact]
    public void TstSal01_IntraStateSaleWithSpecificCessAndRoundOff_MatchesExactTicks()
    {
        GstRateSpecification gst18WithUnitCess = GstRateSpecification.StandardGst(
            PercentageRate.FromPercentExact(18m),
            unitCessAmount: Money.FromDecimalExact(2.00m));

        VoucherGstCalculationRequest request = new(
            VoucherType: VoucherType.Sale,
            CompanyRegistrationType: GstRegistrationType.Regular,
            SupplyClassification: SupplyClassification.IntraState,
            IsReverseCharge: false,
            Lines:
            [
                new TaxableLineInput(
                    LineNumber: 1,
                    ItemType: ItemType.Goods,
                    Quantity: Quantity.FromPositiveDecimal(15m, 0),
                    UnitPrice: Money.FromDecimalExact(150.00m),
                    IsTaxInclusive: false,
                    TaxCalculationMode: TaxCalculationMode.ActualTax,
                    RateSpecification: gst18WithUnitCess,
                    ItcEligibility: ItcEligibility.NotApplicable,
                    DiscountRate: PercentageRate.FromBoundedPercent(10m))
            ],
            Charges: [],
            RoundingPolicy: RoundingPolicySnapshot.DefaultInr,
            PlaceOfSupplyStateCode: "27");

        VoucherTaxSummaryResult result = _engine.CalculateVoucher(request);

        TaxableLineResult line = Assert.Single(result.Lines);
        Assert.Equal(22_500_000L, line.GrossAmount.ScaledValue);
        Assert.Equal(2_250_000L, line.DiscountAmount.ScaledValue);
        Assert.Equal(20_250_000L, line.TaxableAmount.ScaledValue);
        Assert.Equal(1_822_500L, line.Tax.Cgst.ScaledValue);
        Assert.Equal(1_822_500L, line.Tax.Sgst.ScaledValue);
        Assert.Equal(300_000L, line.Tax.Cess.ScaledValue);
        Assert.Equal(3_945_000L, line.Tax.TotalTax.ScaledValue);
        Assert.Equal(24_195_000L, line.LineTotal.ScaledValue);

        Assert.Equal(5_000L, result.RoundOffAmount.ScaledValue);
        Assert.Equal(24_200_000L, result.GrandTotal.ScaledValue);
    }

    [Fact]
    public void TstSal02_TaxInclusiveSaleWithDiscountOnExclusiveBase_MatchesExactTicks()
    {
        VoucherGstCalculationRequest request = new(
            VoucherType: VoucherType.Sale,
            CompanyRegistrationType: GstRegistrationType.Regular,
            SupplyClassification: SupplyClassification.IntraState,
            IsReverseCharge: false,
            Lines:
            [
                new TaxableLineInput(
                    LineNumber: 1,
                    ItemType: ItemType.Goods,
                    Quantity: Quantity.FromPositiveDecimal(2m, 0),
                    UnitPrice: Money.FromDecimalExact(1_180.00m),
                    IsTaxInclusive: true,
                    TaxCalculationMode: TaxCalculationMode.ActualTax,
                    RateSpecification: Gst18,
                    ItcEligibility: ItcEligibility.NotApplicable,
                    DiscountRate: PercentageRate.FromBoundedPercent(10m))
            ],
            Charges: [],
            RoundingPolicy: RoundingPolicySnapshot.DefaultInr,
            PlaceOfSupplyStateCode: "27");

        VoucherTaxSummaryResult result = _engine.CalculateVoucher(request);

        TaxableLineResult line = Assert.Single(result.Lines);
        Assert.Equal(20_000_000L, line.GrossAmount.ScaledValue);
        Assert.Equal(2_000_000L, line.DiscountAmount.ScaledValue);
        Assert.Equal(18_000_000L, line.TaxableAmount.ScaledValue);
        Assert.Equal(1_620_000L, line.Tax.Cgst.ScaledValue);
        Assert.Equal(1_620_000L, line.Tax.Sgst.ScaledValue);
        Assert.Equal(3_240_000L, line.Tax.TotalTax.ScaledValue);
        Assert.Equal(21_240_000L, line.LineTotal.ScaledValue);
        Assert.Equal(0L, result.RoundOffAmount.ScaledValue);
        Assert.Equal(21_240_000L, result.GrandTotal.ScaledValue);
    }

    [Fact]
    public void TstRet01_AndTstRet02_SalesAndPurchaseReturns_MatchExactTicks()
    {
        // TST-RET-01: 3 × ₹150, 10% disc, 9%+9% + ₹2/unit Cess, RO +₹0.10 -> ₹484.00
        GstRateSpecification gst18WithUnitCess = GstRateSpecification.StandardGst(
            PercentageRate.FromPercentExact(18m),
            unitCessAmount: Money.FromDecimalExact(2.00m));

        VoucherTaxSummaryResult salRet = _engine.CalculateVoucher(new(
            VoucherType.SalesReturn,
            GstRegistrationType.Regular,
            SupplyClassification.IntraState,
            IsReverseCharge: false,
            Lines:
            [
                new TaxableLineInput(
                    1, ItemType.Goods, Quantity.FromPositiveDecimal(3m, 0), Money.FromDecimalExact(150m),
                    false, TaxCalculationMode.ActualTax, gst18WithUnitCess, ItcEligibility.NotApplicable,
                    DiscountRate: PercentageRate.FromBoundedPercent(10m))
            ],
            Charges: [],
            RoundingPolicy: RoundingPolicySnapshot.DefaultInr,
            PlaceOfSupplyStateCode: "27"));

        Assert.Equal(4_050_000L, salRet.TotalTaxableAmount.ScaledValue);
        Assert.Equal(364_500L, salRet.TotalTax.Cgst.ScaledValue);
        Assert.Equal(364_500L, salRet.TotalTax.Sgst.ScaledValue);
        Assert.Equal(60_000L, salRet.TotalTax.Cess.ScaledValue);
        Assert.Equal(1_000L, salRet.RoundOffAmount.ScaledValue);
        Assert.Equal(4_840_000L, salRet.GrandTotal.ScaledValue);

        // TST-RET-02: 2 × ₹110, 5% disc, 18% IGST, RO +₹0.38 -> ₹247.00
        VoucherTaxSummaryResult purRet = _engine.CalculateVoucher(new(
            VoucherType.PurchaseReturn,
            GstRegistrationType.Regular,
            SupplyClassification.InterState,
            IsReverseCharge: false,
            Lines:
            [
                new TaxableLineInput(
                    1, ItemType.Goods, Quantity.FromPositiveDecimal(2m, 0), Money.FromDecimalExact(110m),
                    false, TaxCalculationMode.ActualTax, Gst18, ItcEligibility.EligibleInputs,
                    DiscountRate: PercentageRate.FromBoundedPercent(5m))
            ],
            Charges: [],
            RoundingPolicy: RoundingPolicySnapshot.DefaultInr,
            PlaceOfSupplyStateCode: "29"));

        Assert.Equal(2_090_000L, purRet.TotalTaxableAmount.ScaledValue);
        Assert.Equal(376_200L, purRet.TotalTax.Igst.ScaledValue);
        Assert.Equal(3_800L, purRet.RoundOffAmount.ScaledValue);
        Assert.Equal(2_470_000L, purRet.GrandTotal.ScaledValue);
    }

    [Theory]
    [InlineData(ItcEligibility.EligibleInputs)]
    [InlineData(ItcEligibility.IneligibleSection17Sub5)]
    public void TstRcmPur01_And02_ReverseChargePurchase_ProducesStatutoryGrossIncludingRcmGst(ItcEligibility itcEligibility)
    {
        // RCM output semantics: GrandTotal includes statutory RCM GST (₹5,900) and IsReverseCharge = true;
        // downstream Net AR/AP (M2.2.5) excludes TotalTax from Supplier AP (₹5,000).
        RoundingPolicySnapshot noRoundOff = new(
            2, RoundingMode.AwayFromZero, RoundingMode.AwayFromZero, RoundingMode.AwayFromZero,
            InvoiceRoundOffMode.Disabled, Money.Zero);

        VoucherTaxSummaryResult result = _engine.CalculateVoucher(new(
            VoucherType.Purchase,
            GstRegistrationType.Regular,
            SupplyClassification.InterState,
            IsReverseCharge: true,
            Lines:
            [
                new TaxableLineInput(
                    1, ItemType.Goods, Quantity.FromPositiveDecimal(1m, 0), Money.FromDecimalExact(5_000m),
                    false, TaxCalculationMode.ActualTax, Gst18, itcEligibility)
            ],
            Charges: [],
            RoundingPolicy: noRoundOff,
            PlaceOfSupplyStateCode: "29"));

        Assert.True(result.IsReverseCharge);
        Assert.Equal(50_000_000L, result.TotalTaxableAmount.ScaledValue);
        Assert.Equal(9_000_000L, result.TotalTax.Igst.ScaledValue);
        Assert.Equal(59_000_000L, result.GrandTotal.ScaledValue);
    }

    // =========================================================================
    // DEC-M224-01 — UTGST Limitation & Place of Supply
    // =========================================================================

    [Theory]
    [InlineData("04")] // Chandigarh
    [InlineData("26")] // Dadra & Nagar Haveli and Daman & Diu
    [InlineData("31")] // Lakshadweep
    [InlineData("35")] // Andaman & Nicobar Islands
    [InlineData("38")] // Ladakh
    public void DecM224_01_UtgstOnlyJurisdictions_RejectTaxableIntraState_AllowInterStateAndNonTaxable(string utCode)
    {
        Assert.True(_engine.IsUtgstOnlyJurisdiction(utCode));
        Assert.Equal(SupplyClassification.IntraState, _engine.DetermineSupplyClassification(utCode, utCode));
        Assert.Equal(SupplyClassification.InterState, _engine.DetermineSupplyClassification(utCode, "27"));

        // Taxable IntraState in UT-without-legislature MUST throw NotSupportedException (never silent SGST)
        Assert.Throws<NotSupportedException>(() => _engine.CalculateVoucher(new(
            VoucherType.Sale,
            GstRegistrationType.Regular,
            SupplyClassification.IntraState,
            IsReverseCharge: false,
            Lines:
            [
                new TaxableLineInput(1, ItemType.Goods, Quantity.FromPositiveDecimal(1m, 0), Money.FromDecimalExact(100m),
                    false, TaxCalculationMode.ActualTax, Gst18, ItcEligibility.NotApplicable)
            ],
            Charges: [],
            RoundingPolicy: RoundingPolicySnapshot.DefaultInr,
            PlaceOfSupplyStateCode: utCode)));

        // Taxable IntraState charge (even with Exempt line) in UT-without-legislature MUST also throw NotSupportedException
        Assert.Throws<NotSupportedException>(() => _engine.CalculateVoucher(new(
            VoucherType.Sale,
            GstRegistrationType.Regular,
            SupplyClassification.IntraState,
            IsReverseCharge: false,
            Lines:
            [
                new TaxableLineInput(1, ItemType.Goods, Quantity.FromPositiveDecimal(1m, 0), Money.FromDecimalExact(100m),
                    false, TaxCalculationMode.ActualTax, GstRateSpecification.NonTaxable(GstTaxType.Exempt), ItcEligibility.NotApplicable)
            ],
            Charges:
            [
                new VoucherChargeInput("FREIGHT", Money.FromDecimalExact(50m), false, Gst18, ChargeCostTreatment.Revenue, ItcEligibility.NotApplicable)
            ],
            RoundingPolicy: RoundingPolicySnapshot.DefaultInr,
            PlaceOfSupplyStateCode: $" {utCode} ")));

        // Inter-State IGST involving that UT state code MUST succeed
        VoucherTaxSummaryResult interState = _engine.CalculateVoucher(new(
            VoucherType.Sale,
            GstRegistrationType.Regular,
            SupplyClassification.InterState,
            IsReverseCharge: false,
            Lines:
            [
                new TaxableLineInput(1, ItemType.Goods, Quantity.FromPositiveDecimal(1m, 0), Money.FromDecimalExact(100m),
                    false, TaxCalculationMode.ActualTax, Gst18, ItcEligibility.NotApplicable)
            ],
            Charges: [],
            RoundingPolicy: RoundingPolicySnapshot.DefaultInr,
            PlaceOfSupplyStateCode: utCode));
        Assert.Equal(Money.FromDecimalExact(18.00m), interState.TotalTax.Igst);

        // Non-taxable (Exempt) IntraState in that UT MUST succeed
        VoucherTaxSummaryResult exempt = _engine.CalculateVoucher(new(
            VoucherType.Sale,
            GstRegistrationType.Regular,
            SupplyClassification.IntraState,
            IsReverseCharge: false,
            Lines:
            [
                new TaxableLineInput(1, ItemType.Goods, Quantity.FromPositiveDecimal(1m, 0), Money.FromDecimalExact(100m),
                    false, TaxCalculationMode.ActualTax, GstRateSpecification.NonTaxable(GstTaxType.Exempt), ItcEligibility.NotApplicable)
            ],
            Charges: [],
            RoundingPolicy: RoundingPolicySnapshot.DefaultInr,
            PlaceOfSupplyStateCode: utCode));
        Assert.Equal(TaxAmount.Zero, exempt.TotalTax);
    }

    [Theory]
    [InlineData("01")] // Jammu & Kashmir (UT with legislature -> SGST)
    [InlineData("07")] // Delhi (UT with legislature -> SGST)
    [InlineData("34")] // Puducherry (UT with legislature -> SGST)
    [InlineData("27")] // Maharashtra (State -> SGST)
    public void DecM224_01_StatesAndUtsWithLegislature_AllowIntraStateCgstSgst(string stateCode)
    {
        Assert.False(_engine.IsUtgstOnlyJurisdiction(stateCode));

        VoucherTaxSummaryResult res = _engine.CalculateVoucher(new(
            VoucherType.Sale,
            GstRegistrationType.Regular,
            SupplyClassification.IntraState,
            IsReverseCharge: false,
            Lines:
            [
                new TaxableLineInput(1, ItemType.Goods, Quantity.FromPositiveDecimal(1m, 0), Money.FromDecimalExact(100m),
                    false, TaxCalculationMode.ActualTax, Gst18, ItcEligibility.NotApplicable)
            ],
            Charges: [],
            RoundingPolicy: RoundingPolicySnapshot.DefaultInr,
            PlaceOfSupplyStateCode: stateCode));

        Assert.Equal(Money.FromDecimalExact(9.00m), res.TotalTax.Cgst);
        Assert.Equal(Money.FromDecimalExact(9.00m), res.TotalTax.Sgst);
    }

    // =========================================================================
    // DEC-M224-02 — Fractional Quantities & Inclusive Additional Charges
    // =========================================================================

    [Theory]
    [InlineData(2, RoundingMode.AwayFromZero, 12.41)] // 1.2345 * 10.05 = 12.406725 -> 12.41
    [InlineData(2, RoundingMode.Floor, 12.40)]        // 12.406725 -> 12.40
    [InlineData(4, RoundingMode.AwayFromZero, 12.4067)]
    [InlineData(4, RoundingMode.Ceiling, 12.4068)]
    public void DecM224_02_FractionalQuantityGross_UsesContext1RoundingPolicy(
        int displayScale,
        RoundingMode mode,
        decimal expectedGross)
    {
        RoundingPolicySnapshot policy = new(
            displayScale, mode, RoundingMode.AwayFromZero, RoundingMode.AwayFromZero,
            InvoiceRoundOffMode.Disabled, Money.Zero);

        TaxableLineResult line = _engine.CalculateLine(
            new TaxableLineInput(
                1, ItemType.Goods, Quantity.FromPositiveDecimal(1.2345m, 4), Money.FromDecimalExact(10.05m),
                false, TaxCalculationMode.ActualTax, GstRateSpecification.NonTaxable(GstTaxType.NonGst), ItcEligibility.NotApplicable),
            SupplyClassification.IntraState,
            policy);

        Assert.Equal(Money.FromDecimalExact(expectedGross), line.GrossAmount);
        Assert.Equal(Money.FromDecimalExact(expectedGross), line.TaxableAmount);
    }

    [Fact]
    public void DecM224_02_InclusiveChargesAndInclusiveLineWithSpecificCess_UseExactBackCalculation()
    {
        RoundingPolicySnapshot policy = RoundingPolicySnapshot.DefaultInr;

        // Clean inclusive charge: ₹118.00 incl @ 18% IGST -> ₹100.00 + ₹18.00 = ₹118.00
        VoucherChargeResult exactCharge = _engine.CalculateCharge(
            new VoucherChargeInput("FREIGHT", Money.FromDecimalExact(118.00m), true, Gst18, ChargeCostTreatment.Expense, ItcEligibility.EligibleServices),
            SupplyClassification.InterState,
            policy);
        Assert.Equal(Money.FromDecimalExact(100.00m), exactCharge.TaxableAmount);
        Assert.Equal(Money.FromDecimalExact(18.00m), exactCharge.Tax.Igst);
        Assert.Equal(Money.FromDecimalExact(118.00m), exactCharge.TotalAmount);

        // Non-terminating inclusive charge: ₹100.00 incl @ 18% IGST -> 84.74576... -> Taxable ₹84.75, IGST ₹15.26, Total ₹100.01 (transparent, never falsifies tax)
        VoucherChargeResult fractionalCharge = _engine.CalculateCharge(
            new VoucherChargeInput("PACKING", Money.FromDecimalExact(100.00m), true, Gst18, ChargeCostTreatment.Expense, ItcEligibility.EligibleServices),
            SupplyClassification.InterState,
            policy);
        Assert.Equal(Money.FromDecimalExact(84.75m), fractionalCharge.TaxableAmount);
        Assert.Equal(Money.FromDecimalExact(15.26m), fractionalCharge.Tax.Igst);
        Assert.Equal(Money.FromDecimalExact(100.01m), fractionalCharge.TotalAmount);

        // Tax-inclusive line with specific per-unit cess (₹2/unit) + 18% IGST:
        // qty = 5, inclusive unit price = ₹120 (total incl = ₹600), specific cess = 5 × ₹2 = ₹10
        // exclBase = (600 - 10) / 1.18 = 590 / 1.18 = ₹500.00 -> IGST ₹90.00 + Cess ₹10.00 = ₹100.00 -> LineTotal = ₹600.00
        GstRateSpecification gst18SpecCess = GstRateSpecification.StandardGst(
            PercentageRate.FromPercentExact(18m), unitCessAmount: Money.FromDecimalExact(2m));
        TaxableLineResult inclCessLine = _engine.CalculateLine(
            new TaxableLineInput(
                1, ItemType.Goods, Quantity.FromPositiveDecimal(5m, 0), Money.FromDecimalExact(120m),
                true, TaxCalculationMode.ActualTax, gst18SpecCess, ItcEligibility.NotApplicable),
            SupplyClassification.InterState,
            policy);

        Assert.Equal(Money.FromDecimalExact(500.00m), inclCessLine.TaxableAmount);
        Assert.Equal(Money.FromDecimalExact(90.00m), inclCessLine.Tax.Igst);
        Assert.Equal(Money.FromDecimalExact(10.00m), inclCessLine.Tax.Cess);
        Assert.Equal(Money.FromDecimalExact(600.00m), inclCessLine.LineTotal);
    }

    // =========================================================================
    // DEC-M224-03 — MRP Deemed Tax (Exclusive, Inclusive, Floor Guard, Ad-Valorem + Specific Cess)
    // =========================================================================

    [Fact]
    public void DecM224_03_MrpDeemedTax_ExclusiveInclusiveCessAndGuards_MatchExactTicks()
    {
        RoundingPolicySnapshot policy = RoundingPolicySnapshot.DefaultInr;

        // MRP-EXCL-01: 10 × ₹80 excl, 10% disc, EffectiveMrp ₹118, 18% IGST
        TaxableLineResult mrpExcl = _engine.CalculateLine(
            new TaxableLineInput(
                1, ItemType.Goods, Quantity.FromPositiveDecimal(10m, 0), Money.FromDecimalExact(80m),
                IsTaxInclusive: false, TaxCalculationMode.MrpDeemedTax, Gst18, ItcEligibility.NotApplicable,
                DiscountRate: PercentageRate.FromBoundedPercent(10m),
                EffectiveMrp: Money.FromDecimalExact(118m)),
            SupplyClassification.InterState,
            policy);

        Assert.Equal(10_000_000L, mrpExcl.DeemedTaxableBase!.Value.ScaledValue);
        Assert.Equal(1_800_000L, mrpExcl.Tax.Igst.ScaledValue);
        Assert.Equal(8_000_000L, mrpExcl.GrossAmount.ScaledValue);
        Assert.Equal(800_000L, mrpExcl.DiscountAmount.ScaledValue);
        Assert.Equal(7_200_000L, mrpExcl.TaxableAmount.ScaledValue);
        Assert.Equal(9_000_000L, mrpExcl.LineTotal.ScaledValue);

        // MRP-INCL-01: 10 × ₹100 incl, 10% disc, EffectiveMrp ₹118, 18% IGST
        TaxableLineResult mrpIncl = _engine.CalculateLine(
            new TaxableLineInput(
                1, ItemType.Goods, Quantity.FromPositiveDecimal(10m, 0), Money.FromDecimalExact(100m),
                IsTaxInclusive: true, TaxCalculationMode.MrpDeemedTax, Gst18, ItcEligibility.NotApplicable,
                DiscountRate: PercentageRate.FromBoundedPercent(10m),
                EffectiveMrp: Money.FromDecimalExact(118m)),
            SupplyClassification.InterState,
            policy);

        Assert.Equal(10_000_000L, mrpIncl.DeemedTaxableBase!.Value.ScaledValue);
        Assert.Equal(1_800_000L, mrpIncl.Tax.Igst.ScaledValue);
        Assert.Equal(10_000_000L, mrpIncl.GrossAmount.ScaledValue);
        Assert.Equal(1_000_000L, mrpIncl.DiscountAmount.ScaledValue);
        Assert.Equal(9_000_000L, mrpIncl.LineTotal.ScaledValue);
        Assert.Equal(7_200_000L, mrpIncl.TaxableAmount.ScaledValue);

        // MRP-INCL-02: Floor violation (commercial LineTotal ₹150 < deemed tax ₹180) MUST throw
        Assert.Throws<InvalidOperationException>(() => _engine.CalculateLine(
            new TaxableLineInput(
                1, ItemType.Goods, Quantity.FromPositiveDecimal(10m, 0), Money.FromDecimalExact(15m),
                IsTaxInclusive: true, TaxCalculationMode.MrpDeemedTax, Gst18, ItcEligibility.NotApplicable,
                EffectiveMrp: Money.FromDecimalExact(118m)),
            SupplyClassification.InterState,
            policy));

        // MRP-CESS-01: 18% IGST + 12% ad-valorem Cess + ₹2/unit specific Cess, EffectiveMrp ₹132
        GstRateSpecification gstAndBothCess = GstRateSpecification.StandardGst(
            PercentageRate.FromPercentExact(18m),
            cessRate: PercentageRate.FromPercentExact(12m),
            unitCessAmount: Money.FromDecimalExact(2m));
        TaxableLineResult mrpCess = _engine.CalculateLine(
            new TaxableLineInput(
                1, ItemType.Goods, Quantity.FromPositiveDecimal(10m, 0), Money.FromDecimalExact(100m),
                IsTaxInclusive: false, TaxCalculationMode.MrpDeemedTax, gstAndBothCess, ItcEligibility.NotApplicable,
                EffectiveMrp: Money.FromDecimalExact(132m)),
            SupplyClassification.InterState,
            policy);

        Assert.Equal(10_000_000L, mrpCess.DeemedTaxableBase!.Value.ScaledValue);
        Assert.Equal(1_800_000L, mrpCess.Tax.Igst.ScaledValue);
        Assert.Equal(1_400_000L, mrpCess.Tax.Cess.ScaledValue); // 1,200,000 ad-valorem + 200,000 specific
        Assert.Equal(3_200_000L, mrpCess.Tax.TotalTax.ScaledValue);
        Assert.Equal(13_200_000L, mrpCess.LineTotal.ScaledValue);

        // EffectiveMrp < UnitCessAmount rejected
        Assert.Throws<InvalidOperationException>(() => _engine.CalculateLine(
            new TaxableLineInput(
                1, ItemType.Goods, Quantity.FromPositiveDecimal(1m, 0), Money.FromDecimalExact(100m),
                IsTaxInclusive: false, TaxCalculationMode.MrpDeemedTax, gstAndBothCess, ItcEligibility.NotApplicable,
                EffectiveMrp: Money.FromDecimalExact(1m)),
            SupplyClassification.InterState,
            policy));

        // Voucher-level lump-sum discount prohibited when any MRP line exists (TAX-RULE-02 #4)
        Assert.Throws<ArgumentException>(() => new VoucherGstCalculationRequest(
            VoucherType.Sale,
            GstRegistrationType.Regular,
            SupplyClassification.InterState,
            IsReverseCharge: false,
            Lines:
            [
                new TaxableLineInput(1, ItemType.Goods, Quantity.FromPositiveDecimal(1m, 0), Money.FromDecimalExact(100m),
                    false, TaxCalculationMode.MrpDeemedTax, Gst18, ItcEligibility.NotApplicable,
                    EffectiveMrp: Money.FromDecimalExact(118m))
            ],
            Charges: [],
            RoundingPolicy: policy,
            PlaceOfSupplyStateCode: "29",
            HasVoucherLumpSumDiscount: true));
    }

    // =========================================================================
    // DEC-M224-04 (Composition) & DEC-M224-05 (RCM Guards) & Validation / Overflow
    // =========================================================================

    [Fact]
    public void DecM224_04_CompositionAndUnregisteredRules_EnforceOutwardSaleOnlyAndAllowReturnsAndPurchases()
    {
        TaxableLineInput gstLine = new(
            1, ItemType.Goods, Quantity.FromPositiveDecimal(1m, 0), Money.FromDecimalExact(1_000m),
            false, TaxCalculationMode.ActualTax, Gst18, ItcEligibility.NotApplicable);
        TaxableLineInput nonGstLine = new(
            1, ItemType.Goods, Quantity.FromPositiveDecimal(1m, 0), Money.FromDecimalExact(1_000m),
            false, TaxCalculationMode.ActualTax, GstRateSpecification.NonTaxable(GstTaxType.NonGst), ItcEligibility.NotApplicable);

        // Composition & Unregistered outward Sale with GST -> REJECTED
        Assert.Throws<InvalidOperationException>(() => _engine.CalculateVoucher(new(
            VoucherType.Sale, GstRegistrationType.Composition, SupplyClassification.IntraState,
            false, [gstLine], [], RoundingPolicySnapshot.DefaultInr, PlaceOfSupplyStateCode: "27")));
        Assert.Throws<InvalidOperationException>(() => _engine.CalculateVoucher(new(
            VoucherType.Sale, GstRegistrationType.Unregistered, SupplyClassification.IntraState,
            false, [gstLine], [], RoundingPolicySnapshot.DefaultInr, PlaceOfSupplyStateCode: "27")));

        // Composition outward Sale with NonGst -> SUCCEEDS
        VoucherTaxSummaryResult compSale = _engine.CalculateVoucher(new(
            VoucherType.Sale, GstRegistrationType.Composition, SupplyClassification.IntraState,
            false, [nonGstLine], [], RoundingPolicySnapshot.DefaultInr, PlaceOfSupplyStateCode: "27"));
        Assert.Equal(TaxAmount.Zero, compSale.TotalTax);
        Assert.Equal(Money.FromDecimalExact(1_000m), compSale.GrandTotal);

        // DEC-M224-04 Option A: Composition SalesReturn referencing an earlier Regular sale with GST -> ALLOWED
        VoucherTaxSummaryResult compReturn = _engine.CalculateVoucher(new(
            VoucherType.SalesReturn, GstRegistrationType.Composition, SupplyClassification.IntraState,
            false, [gstLine], [], RoundingPolicySnapshot.DefaultInr, PlaceOfSupplyStateCode: "27"));
        Assert.Equal(Money.FromDecimalExact(180m), compReturn.TotalTax.TotalTax);

        // Composition inward Purchase with RCM -> ALLOWED
        VoucherTaxSummaryResult compPurRcm = _engine.CalculateVoucher(new(
            VoucherType.Purchase, GstRegistrationType.Composition, SupplyClassification.InterState,
            IsReverseCharge: true, [gstLine], [], RoundingPolicySnapshot.DefaultInr, PlaceOfSupplyStateCode: "29"));
        Assert.True(compPurRcm.IsReverseCharge);
        Assert.Equal(Money.FromDecimalExact(180m), compPurRcm.TotalTax.Igst);
    }

    [Fact]
    public void DecM224_05_RcmGuards_RequestValidation_DiscountLimits_AndOverflow_AreEnforced()
    {
        TaxableLineInput line1 = new(
            1, ItemType.Goods, Quantity.FromPositiveDecimal(1m, 0), Money.FromDecimalExact(100m),
            false, TaxCalculationMode.ActualTax, Gst18, ItcEligibility.NotApplicable);

        // DEC-M224-05: RCM rejected on Sale & SalesReturn; allowed on Purchase, PurchaseReturn, Expense
        Assert.Throws<ArgumentException>(() => new VoucherGstCalculationRequest(
            VoucherType.Sale, GstRegistrationType.Regular, SupplyClassification.InterState, true, [line1], [], RoundingPolicySnapshot.DefaultInr, PlaceOfSupplyStateCode: "29"));
        Assert.Throws<ArgumentException>(() => new VoucherGstCalculationRequest(
            VoucherType.SalesReturn, GstRegistrationType.Regular, SupplyClassification.InterState, true, [line1], [], RoundingPolicySnapshot.DefaultInr, PlaceOfSupplyStateCode: "29"));

        foreach (VoucherType inwardType in new[] { VoucherType.Purchase, VoucherType.PurchaseReturn, VoucherType.Expense })
        {
            VoucherTaxSummaryResult rcmRes = _engine.CalculateVoucher(new(
                inwardType, GstRegistrationType.Regular, SupplyClassification.InterState, true, [line1], [], RoundingPolicySnapshot.DefaultInr, PlaceOfSupplyStateCode: "29"));
            Assert.True(rcmRes.IsReverseCharge);
        }

        // UIN rejected as CompanyRegistrationType
        Assert.Throws<ArgumentOutOfRangeException>(() => new VoucherGstCalculationRequest(
            VoucherType.Sale, GstRegistrationType.Uin, SupplyClassification.IntraState, false, [line1], [], RoundingPolicySnapshot.DefaultInr, PlaceOfSupplyStateCode: "27"));

        // Duplicate LineNumber & empty lines rejected
        Assert.Throws<ArgumentException>(() => new VoucherGstCalculationRequest(
            VoucherType.Sale, GstRegistrationType.Regular, SupplyClassification.IntraState, false, [line1, line1], [], RoundingPolicySnapshot.DefaultInr, PlaceOfSupplyStateCode: "27"));
        Assert.Throws<ArgumentException>(() => new VoucherGstCalculationRequest(
            VoucherType.Sale, GstRegistrationType.Regular, SupplyClassification.IntraState, false, [], [], RoundingPolicySnapshot.DefaultInr, PlaceOfSupplyStateCode: "27"));

        // Explicit discount == gross allowed; > gross rejected
        TaxableLineResult fullDisc = _engine.CalculateLine(
            new TaxableLineInput(
                1, ItemType.Goods, Quantity.FromPositiveDecimal(1m, 0), Money.FromDecimalExact(100m),
                false, TaxCalculationMode.ActualTax, Gst18, ItcEligibility.NotApplicable,
                ExplicitDiscountAmount: Money.FromDecimalExact(100m)),
            SupplyClassification.IntraState,
            RoundingPolicySnapshot.DefaultInr);
        Assert.Equal(Money.Zero, fullDisc.TaxableAmount);
        Assert.Equal(TaxAmount.Zero, fullDisc.Tax);

        Assert.Throws<ArgumentOutOfRangeException>(() => _engine.CalculateLine(
            new TaxableLineInput(
                1, ItemType.Goods, Quantity.FromPositiveDecimal(1m, 0), Money.FromDecimalExact(100m),
                false, TaxCalculationMode.ActualTax, Gst18, ItcEligibility.NotApplicable,
                ExplicitDiscountAmount: Money.FromDecimalExact(100.01m)),
            SupplyClassification.IntraState,
            RoundingPolicySnapshot.DefaultInr));

        // Overflow boundary on line gross (Money.MaxValue × 2)
        Assert.Throws<OverflowException>(() => _engine.CalculateLine(
            new TaxableLineInput(
                1, ItemType.Goods, Quantity.FromPositiveDecimal(2m, 0), Money.MaxValue,
                false, TaxCalculationMode.ActualTax, GstRateSpecification.NonTaxable(GstTaxType.NonGst), ItcEligibility.NotApplicable),
            SupplyClassification.IntraState,
            RoundingPolicySnapshot.DefaultInr));

        // Defensive copy immutability & sequence equality on request
        List<TaxableLineInput> mutableLines = [line1];
        VoucherGstCalculationRequest req1 = new(
            VoucherType.Sale, GstRegistrationType.Regular, SupplyClassification.IntraState, false, mutableLines, [], RoundingPolicySnapshot.DefaultInr, PlaceOfSupplyStateCode: "27");
        mutableLines.Clear();
        Assert.Single(req1.Lines);

        VoucherGstCalculationRequest req2 = new(
            VoucherType.Sale, GstRegistrationType.Regular, SupplyClassification.IntraState, false, [line1], [], RoundingPolicySnapshot.DefaultInr, PlaceOfSupplyStateCode: "27");
        Assert.Equal(req1, req2);
        Assert.Equal(req1.GetHashCode(), req2.GetHashCode());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\r\n")]
    public void PlaceOfSupplyStateCode_IsMandatory_RejectsMissingEmptyAndWhitespace(string? invalidStateCode)
    {
        TaxableLineInput gstLine = new(
            1, ItemType.Goods, Quantity.FromPositiveDecimal(1m, 0), Money.FromDecimalExact(100m),
            false, TaxCalculationMode.ActualTax, Gst18, ItcEligibility.NotApplicable);

        if (invalidStateCode is null)
        {
            Assert.Throws<ArgumentNullException>(() => new VoucherGstCalculationRequest(
                VoucherType.Sale,
                GstRegistrationType.Regular,
                SupplyClassification.IntraState,
                IsReverseCharge: false,
                Lines: [gstLine],
                Charges: [],
                RoundingPolicy: RoundingPolicySnapshot.DefaultInr,
                PlaceOfSupplyStateCode: invalidStateCode!));
        }
        else
        {
            Assert.Throws<ArgumentException>(() => new VoucherGstCalculationRequest(
                VoucherType.Sale,
                GstRegistrationType.Regular,
                SupplyClassification.IntraState,
                IsReverseCharge: false,
                Lines: [gstLine],
                Charges: [],
                RoundingPolicy: RoundingPolicySnapshot.DefaultInr,
                PlaceOfSupplyStateCode: invalidStateCode));
        }
    }
}

