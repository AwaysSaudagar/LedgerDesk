using LedgerDesk.Calculations.Contracts;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Domain.Numeric;
using Xunit;

namespace LedgerDesk.Calculations.Tests.Contracts;

public sealed class RoundingPolicyAndGstContractsTests
{
    [Fact]
    public void RoundingPolicySnapshot_ValidatesDefaultsIncrementsAndBounds()
    {
        RoundingPolicySnapshot def = RoundingPolicySnapshot.DefaultInr;
        Assert.Equal(2, def.CurrencyDisplayScale);
        Assert.Equal(RoundingMode.AwayFromZero, def.LineDiscountRounding);
        Assert.Equal(InvoiceRoundOffMode.Nearest, def.InvoiceRoundOffMode);
        Assert.Equal(Money.FromDecimalExact(1m), def.InvoiceRoundOffIncrement);
        Assert.Equal(0L, def.SettlementToleranceTicks);

        // Disabled requires zero increment
        RoundingPolicySnapshot disabled = new(
            2, RoundingMode.ToEven, RoundingMode.Floor, RoundingMode.Ceiling,
            InvoiceRoundOffMode.Disabled, Money.Zero, 10L);
        Assert.Equal(10L, disabled.SettlementToleranceTicks);
        Assert.Throws<ArgumentOutOfRangeException>(() => new RoundingPolicySnapshot(
            2, RoundingMode.AwayFromZero, RoundingMode.AwayFromZero, RoundingMode.AwayFromZero,
            InvoiceRoundOffMode.Disabled, Money.FromDecimalExact(1m)));

        // Non-authoritative increment rejected
        Assert.Throws<ArgumentOutOfRangeException>(() => new RoundingPolicySnapshot(
            2, RoundingMode.AwayFromZero, RoundingMode.AwayFromZero, RoundingMode.AwayFromZero,
            InvoiceRoundOffMode.Nearest, Money.FromDecimalExact(25m)));

        // Tolerance out of 0..10 range rejected
        Assert.Throws<ArgumentOutOfRangeException>(() => new RoundingPolicySnapshot(
            2, RoundingMode.AwayFromZero, RoundingMode.AwayFromZero, RoundingMode.AwayFromZero,
            InvoiceRoundOffMode.Nearest, Money.FromDecimalExact(5m), -1L));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RoundingPolicySnapshot(
            2, RoundingMode.AwayFromZero, RoundingMode.AwayFromZero, RoundingMode.AwayFromZero,
            InvoiceRoundOffMode.Nearest, Money.FromDecimalExact(5m), LedgerDeskConstants.MaxSettlementToleranceTicks + 1L));

        // Display scale out of 0..4 rejected
        Assert.Throws<ArgumentOutOfRangeException>(() => new RoundingPolicySnapshot(
            5, RoundingMode.AwayFromZero, RoundingMode.AwayFromZero, RoundingMode.AwayFromZero,
            InvoiceRoundOffMode.Nearest, Money.FromDecimalExact(1m)));
    }

    [Fact]
    public void GstRateSpecification_EnforcesSplitAndNonTaxableInvariants()
    {
        GstRateSpecification gst18 = GstRateSpecification.StandardGst(PercentageRate.FromPercentExact(18m));
        Assert.Equal(PercentageRate.FromPercentExact(9m), gst18.CgstRate);
        Assert.Equal(PercentageRate.FromPercentExact(9m), gst18.SgstRate);
        Assert.Equal(PercentageRate.FromPercentExact(18m), gst18.IgstRate);

        GstRateSpecification exempt = GstRateSpecification.NonTaxable(GstTaxType.Exempt);
        Assert.Equal(PercentageRate.Zero, exempt.TotalRate);

        // Mismatched CGST + SGST != TotalRate
        Assert.Throws<ArgumentException>(() => new GstRateSpecification(
            GstTaxType.Gst,
            PercentageRate.FromPercentExact(18m),
            PercentageRate.FromPercentExact(8m),
            PercentageRate.FromPercentExact(9m),
            PercentageRate.FromPercentExact(18m)));

        // Mismatched IGST != TotalRate
        Assert.Throws<ArgumentException>(() => new GstRateSpecification(
            GstTaxType.Gst,
            PercentageRate.FromPercentExact(18m),
            PercentageRate.FromPercentExact(9m),
            PercentageRate.FromPercentExact(9m),
            PercentageRate.FromPercentExact(12m)));

        // Non-zero rate on Exempt rejected
        Assert.Throws<ArgumentException>(() => new GstRateSpecification(
            GstTaxType.Exempt,
            PercentageRate.FromPercentExact(5m),
            PercentageRate.Zero,
            PercentageRate.Zero,
            PercentageRate.Zero));

        // Negative UnitCessAmount rejected
        Assert.Throws<ArgumentOutOfRangeException>(() => GstRateSpecification.StandardGst(
            PercentageRate.FromPercentExact(18m),
            unitCessAmount: Money.FromDecimalExact(-1m)));

        // Odd storage tick rate cannot split symmetrically
        Assert.Throws<ArgumentOutOfRangeException>(() => GstRateSpecification.StandardGst(PercentageRate.FromScaled(1L)));
    }

    [Fact]
    public void TaxableLineInput_AndVoucherChargeInput_ValidateInputsAndRejectConflicts()
    {
        GstRateSpecification gst18 = GstRateSpecification.StandardGst(PercentageRate.FromPercentExact(18m));

        TaxableLineInput validLine = new(
            LineNumber: 1,
            ItemType: ItemType.Goods,
            Quantity: Quantity.FromPositiveDecimal(20m, 0),
            UnitPrice: Money.FromDecimalExact(110m),
            IsTaxInclusive: false,
            TaxCalculationMode: TaxCalculationMode.ActualTax,
            RateSpecification: gst18,
            ItcEligibility: ItcEligibility.EligibleInputs,
            DiscountRate: PercentageRate.FromBoundedPercent(5m));

        Assert.Equal(1, validLine.LineNumber);

        // Both discount rate and explicit discount rejected
        Assert.Throws<ArgumentException>(() => new TaxableLineInput(
            1, ItemType.Goods, Quantity.FromPositiveDecimal(1m, 0), Money.FromDecimalExact(100m),
            false, TaxCalculationMode.ActualTax, gst18, ItcEligibility.NotApplicable,
            DiscountRate: PercentageRate.FromBoundedPercent(5m),
            ExplicitDiscountAmount: Money.FromDecimalExact(5m)));

        // Discount rate > 100% rejected
        Assert.Throws<ArgumentOutOfRangeException>(() => new TaxableLineInput(
            1, ItemType.Goods, Quantity.FromPositiveDecimal(1m, 0), Money.FromDecimalExact(100m),
            false, TaxCalculationMode.ActualTax, gst18, ItcEligibility.NotApplicable,
            DiscountRate: PercentageRate.FromPercentExact(101m)));

        // MrpDeemedTax without positive EffectiveMrp rejected
        Assert.Throws<ArgumentOutOfRangeException>(() => new TaxableLineInput(
            1, ItemType.Goods, Quantity.FromPositiveDecimal(1m, 0), Money.FromDecimalExact(100m),
            false, TaxCalculationMode.MrpDeemedTax, gst18, ItcEligibility.NotApplicable,
            EffectiveMrp: null));

        // Zero quantity and negative unit price rejected
        Assert.Throws<ArgumentOutOfRangeException>(() => new TaxableLineInput(
            1, ItemType.Goods, Quantity.Zero, Money.FromDecimalExact(100m),
            false, TaxCalculationMode.ActualTax, gst18, ItcEligibility.NotApplicable));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TaxableLineInput(
            1, ItemType.Goods, Quantity.FromPositiveDecimal(1m, 0), Money.FromDecimalExact(-1m),
            false, TaxCalculationMode.ActualTax, gst18, ItcEligibility.NotApplicable));

        // Charge validation
        VoucherChargeInput freight = new(
            "FREIGHT", Money.FromDecimalExact(100m), false, gst18,
            ChargeCostTreatment.CapitalizeToInventory, ItcEligibility.EligibleServices);
        Assert.Equal("FREIGHT", freight.ChargeCode);
        Assert.Throws<ArgumentException>(() => new VoucherChargeInput(
            "   ", Money.FromDecimalExact(100m), false, gst18,
            ChargeCostTreatment.Expense, ItcEligibility.NotApplicable));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VoucherChargeInput(
            "FREIGHT", Money.FromDecimalExact(-1m), false, gst18,
            ChargeCostTreatment.Expense, ItcEligibility.NotApplicable));
    }

    [Fact]
    public void TaxResults_EnforceInvariantsDefensiveImmutabilityAndSequenceEquality()
    {
        TaxAmount lineTax = TaxAmount.ForInterState(Money.FromDecimalExact(376.20m));
        TaxableLineResult line = new(
            LineNumber: 1,
            TaxCalculationMode: TaxCalculationMode.ActualTax,
            GrossAmount: Money.FromDecimalExact(2_200m),
            DiscountAmount: Money.FromDecimalExact(110m),
            TaxableAmount: Money.FromDecimalExact(2_090m),
            Tax: lineTax,
            LineTotal: Money.FromDecimalExact(2_466.20m));

        // ActualTax rejects mismatched LineTotal or supplied DeemedTaxableBase
        Assert.Throws<ArgumentException>(() => new TaxableLineResult(
            1, TaxCalculationMode.ActualTax, Money.FromDecimalExact(100m), Money.Zero,
            Money.FromDecimalExact(100m), TaxAmount.Zero, Money.FromDecimalExact(101m)));
        Assert.Throws<ArgumentException>(() => new TaxableLineResult(
            1, TaxCalculationMode.ActualTax, Money.FromDecimalExact(100m), Money.Zero,
            Money.FromDecimalExact(100m), TaxAmount.Zero, Money.FromDecimalExact(100m),
            DeemedTaxableBase: Money.FromDecimalExact(100m)));

        // MrpDeemedTax rejects commercial total below deemed tax (TAX-RULE-02 #4)
        Assert.Throws<ArgumentException>(() => new TaxableLineResult(
            1, TaxCalculationMode.MrpDeemedTax, Money.FromDecimalExact(50m), Money.Zero,
            Money.FromDecimalExact(50m), TaxAmount.ForInterState(Money.FromDecimalExact(60m)),
            Money.FromDecimalExact(50m), DeemedTaxableBase: Money.FromDecimalExact(333.33m)));

        VoucherChargeResult charge = new(
            "FREIGHT", Money.FromDecimalExact(100m),
            TaxAmount.ForInterState(Money.FromDecimalExact(18m)),
            Money.FromDecimalExact(118m),
            ChargeCostTreatment.CapitalizeToInventory, ItcEligibility.EligibleServices);

        List<TaxableLineResult> mutableLines = [line];
        List<VoucherChargeResult> mutableCharges = [charge];

        VoucherTaxSummaryResult summary1 = new(
            SupplyClassification.InterState,
            IsReverseCharge: false,
            mutableLines,
            mutableCharges,
            Money.FromDecimalExact(2_090m),
            Money.FromDecimalExact(100m),
            TaxAmount.ForInterState(Money.FromDecimalExact(394.20m)),
            Money.FromDecimalExact(-0.20m),
            Money.FromDecimalExact(2_584m));

        // Mutating caller lists must NOT mutate summary1 (defensive copy immutability)
        mutableLines.Clear();
        mutableCharges.Clear();
        Assert.Single(summary1.Lines);
        Assert.Single(summary1.Charges);

        VoucherTaxSummaryResult summary2 = new(
            SupplyClassification.InterState,
            IsReverseCharge: false,
            [line],
            [charge],
            Money.FromDecimalExact(2_090m),
            Money.FromDecimalExact(100m),
            TaxAmount.ForInterState(Money.FromDecimalExact(394.20m)),
            Money.FromDecimalExact(-0.20m),
            Money.FromDecimalExact(2_584m));

        Assert.Equal(summary1, summary2);
        Assert.Equal(summary1.GetHashCode(), summary2.GetHashCode());

        // IntraState with IGST rejected; empty lines rejected
        Assert.Throws<ArgumentException>(() => new VoucherTaxSummaryResult(
            SupplyClassification.IntraState, false, [line], [],
            Money.FromDecimalExact(2_090m), Money.Zero,
            TaxAmount.ForInterState(Money.FromDecimalExact(376.20m)), Money.Zero, Money.FromDecimalExact(2_466.20m)));
        Assert.Throws<ArgumentException>(() => new VoucherTaxSummaryResult(
            SupplyClassification.InterState, false, [], [],
            Money.Zero, Money.Zero, TaxAmount.Zero, Money.Zero, Money.Zero));
    }
}

