using System.Globalization;
using LedgerDesk.Calculations.Contracts;
using LedgerDesk.Calculations.Rounding;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Domain.Numeric;
using Xunit;

namespace LedgerDesk.Calculations.Tests.Rounding;

/// <summary>
/// Comprehensive deterministic test suite for <see cref="RoundingPolicyEngine"/>
/// covering Contexts 1, 2, 3, 4, 6, 7, and 8 of <c>NUM-SPEC-7.5.2 §4</c>.
/// Context 5 (largest-remainder freight allocation) is intentionally excluded until M2.2.3.
/// </summary>
public sealed class RoundingPolicyEngineTests
{
    private readonly RoundingPolicyEngine _engine = new();

    private static RoundingPolicySnapshot PolicyWith(
        int displayScale = 2,
        RoundingMode discountMode = RoundingMode.AwayFromZero,
        RoundingMode taxMode = RoundingMode.AwayFromZero,
        RoundingMode chargeMode = RoundingMode.AwayFromZero,
        InvoiceRoundOffMode roundOffMode = InvoiceRoundOffMode.Nearest,
        decimal increment = 1m) =>
        new(
            displayScale,
            discountMode,
            taxMode,
            chargeMode,
            roundOffMode,
            roundOffMode == InvoiceRoundOffMode.Disabled ? Money.Zero : Money.FromDecimalExact(increment),
            LedgerDeskConstants.DefaultSettlementToleranceTicks);

    // =========================================================================
    // Context 1 — Line-level discount
    // =========================================================================

    [Theory]
    [InlineData(10.10, 5.0, 2, RoundingMode.AwayFromZero, 0.51)] // exact 0.505 midpoint
    [InlineData(10.10, 5.0, 2, RoundingMode.ToEven, 0.50)]       // exact 0.505 -> even 0.50
    [InlineData(10.30, 5.0, 2, RoundingMode.ToEven, 0.52)]       // exact 0.515 -> even 0.52
    [InlineData(10.10, 5.0, 2, RoundingMode.Floor, 0.50)]        // exact 0.505 -> floor 0.50
    [InlineData(10.02, 5.0, 2, RoundingMode.Ceiling, 0.51)]      // exact 0.501 -> ceiling 0.51
    [InlineData(10.00, 5.0, 2, RoundingMode.Ceiling, 0.50)]      // exact 0.500 -> ceiling 0.50
    [InlineData(0.00, 10.0, 2, RoundingMode.AwayFromZero, 0.00)] // zero gross
    [InlineData(100.00, 0.0, 2, RoundingMode.AwayFromZero, 0.00)] // zero rate
    [InlineData(100.00, 100.0, 2, RoundingMode.AwayFromZero, 100.00)] // 100% boundary
    public void Context1_CalculateLineDiscount_AppliesEveryRoundingModeDeterministically(
        decimal gross,
        decimal discountPercent,
        int displayScale,
        RoundingMode mode,
        decimal expected)
    {
        RoundingPolicySnapshot policy = PolicyWith(displayScale: displayScale, discountMode: mode);
        Money result = _engine.CalculateLineDiscount(
            Money.FromDecimalExact(gross),
            PercentageRate.FromPercentExact(discountPercent),
            policy);

        Assert.Equal(Money.FromDecimalExact(expected), result);
    }

    [Theory]
    [InlineData(0, 12.5, RoundingMode.AwayFromZero, 13.0)]
    [InlineData(1, 12.35, RoundingMode.AwayFromZero, 12.4)]
    [InlineData(2, 12.345, RoundingMode.AwayFromZero, 12.35)]
    [InlineData(3, 12.3455, RoundingMode.AwayFromZero, 12.346)]
    [InlineData(4, 12.34565, RoundingMode.AwayFromZero, 12.3457)]
    [InlineData(4, 12.34565, RoundingMode.ToEven, 12.3456)]
    public void Context1_RoundLineDiscount_SupportsZeroThroughFourCurrencyDecimals(
        int displayScale,
        decimal exactDiscount,
        RoundingMode mode,
        decimal expected)
    {
        RoundingPolicySnapshot policy = PolicyWith(displayScale: displayScale, discountMode: mode);
        Money result = _engine.RoundLineDiscount(exactDiscount, policy);

        Assert.Equal(Money.FromDecimalExact(expected), result);
    }

    [Fact]
    public void Context1_LineDiscount_RejectsInvalidInputsAndPreventsOverflow()
    {
        RoundingPolicySnapshot policy = RoundingPolicySnapshot.DefaultInr;

        Assert.Throws<ArgumentNullException>(() => _engine.CalculateLineDiscount(Money.Zero, PercentageRate.Zero, null!));
        Assert.Throws<ArgumentNullException>(() => _engine.RoundLineDiscount(0m, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => _engine.CalculateLineDiscount(Money.FromDecimalExact(-1m), PercentageRate.FromPercentExact(5m), policy));
        Assert.Throws<ArgumentOutOfRangeException>(() => _engine.CalculateLineDiscount(Money.FromDecimalExact(100m), PercentageRate.FromPercentExact(100.01m), policy));
        Assert.Throws<ArgumentOutOfRangeException>(() => _engine.RoundLineDiscount(-0.0001m, policy));
        Assert.Throws<OverflowException>(() => _engine.RoundLineDiscount(LedgerDeskConstants.MaxScaledDecimal + 1m, policy));
    }

    // =========================================================================
    // Context 2 — Line-level GST component rounding
    // =========================================================================

    [Theory]
    [InlineData(RoundingMode.AwayFromZero, 10.125, 10.13)]
    [InlineData(RoundingMode.ToEven, 10.125, 10.12)]
    [InlineData(RoundingMode.ToEven, 10.135, 10.14)]
    [InlineData(RoundingMode.Floor, 10.1299, 10.12)]
    [InlineData(RoundingMode.Ceiling, 10.1201, 10.13)]
    public void Context2_LineTaxRounding_PreservesCgstSgstIgstSeparationAcrossModes(
        RoundingMode taxMode,
        decimal exactComponent,
        decimal expectedRounded)
    {
        RoundingPolicySnapshot policy = PolicyWith(displayScale: 2, taxMode: taxMode);

        TaxAmount intra = _engine.RoundIntraStateLineTax(exactComponent, exactComponent, 0.005m, 0m, policy);
        Assert.Equal(Money.FromDecimalExact(expectedRounded), intra.Cgst);
        Assert.Equal(Money.FromDecimalExact(expectedRounded), intra.Sgst);
        Assert.Equal(Money.Zero, intra.Igst);
        Assert.True(intra.IsIntraState);

        TaxAmount inter = _engine.RoundInterStateLineTax(exactComponent, 0m, 0m, policy);
        Assert.Equal(Money.Zero, inter.Cgst);
        Assert.Equal(Money.Zero, inter.Sgst);
        Assert.Equal(Money.FromDecimalExact(expectedRounded), inter.Igst);
        Assert.True(inter.IsInterState);
    }

    [Fact]
    public void Context2_CalculateLineTaxComponent_HandlesBoundariesErrorsAndOverflow()
    {
        RoundingPolicySnapshot policy = RoundingPolicySnapshot.DefaultInr;

        // TST-SAL-01: ₹2,025.00 × 9% = ₹182.25
        Money cgst = _engine.CalculateLineTaxComponent(
            Money.FromDecimalExact(2_025m),
            PercentageRate.FromPercentExact(9m),
            policy);
        Assert.Equal(Money.FromDecimalExact(182.25m), cgst);

        Assert.Throws<ArgumentNullException>(() => _engine.CalculateLineTaxComponent(Money.Zero, PercentageRate.Zero, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => _engine.CalculateLineTaxComponent(Money.FromDecimalExact(-1m), PercentageRate.FromPercentExact(9m), policy));
        Assert.Throws<ArgumentOutOfRangeException>(() => _engine.RoundLineTaxComponent(-0.01m, policy));
        Assert.Throws<OverflowException>(() => _engine.CalculateLineTaxComponent(Money.MaxValue, PercentageRate.FromPercentExact(200m), policy));
    }

    // =========================================================================
    // Context 3 — Voucher tax aggregation (EXACT sum, ZERO second rounding)
    // =========================================================================

    [Fact]
    public void Context3_AggregateTaxesExactly_PerformsZeroSecondRoundingAndReconcilesLinesAndCharges()
    {
        // Deliberately use 4-decimal sub-paise ticks (0.0004 + 0.0004 + 0.0004 = 0.0012) to prove ZERO second rounding occurs
        TaxAmount line1 = TaxAmount.ForIntraState(
            cgst: Money.FromDecimalExact(10.0004m),
            sgst: Money.FromDecimalExact(10.0004m),
            cess: Money.FromDecimalExact(1.0001m));
        TaxAmount line2 = TaxAmount.ForIntraState(
            cgst: Money.FromDecimalExact(20.0004m),
            sgst: Money.FromDecimalExact(20.0004m),
            cess: Money.FromDecimalExact(2.0001m));
        TaxAmount chargeTax = TaxAmount.ForIntraState(
            cgst: Money.FromDecimalExact(5.0004m),
            sgst: Money.FromDecimalExact(5.0004m),
            additionalCess: Money.FromDecimalExact(0.5003m));

        TaxAmount total = _engine.AggregateTaxesExactly([line1, line2], [chargeTax]);

        Assert.Equal(Money.FromDecimalExact(35.0012m), total.Cgst);
        Assert.Equal(Money.FromDecimalExact(35.0012m), total.Sgst);
        Assert.Equal(Money.Zero, total.Igst);
        Assert.Equal(Money.FromDecimalExact(3.0002m), total.Cess);
        Assert.Equal(Money.FromDecimalExact(0.5003m), total.AdditionalCess);
        Assert.Equal(Money.FromDecimalExact(73.5029m), total.TotalTax);

        // Voucher contract overload reconciles TST-PUR-01 line IGST ₹376.20 + freight IGST ₹18.00 = ₹394.20
        TaxableLineResult purLine = new(
            1, TaxCalculationMode.ActualTax, Money.FromDecimalExact(2_200m), Money.FromDecimalExact(110m),
            Money.FromDecimalExact(2_090m), TaxAmount.ForInterState(Money.FromDecimalExact(376.20m)), Money.FromDecimalExact(2_466.20m));
        VoucherChargeResult purFreight = new(
            "FREIGHT", Money.FromDecimalExact(100m), TaxAmount.ForInterState(Money.FromDecimalExact(18.00m)),
            Money.FromDecimalExact(118m), ChargeCostTreatment.CapitalizeToInventory, ItcEligibility.EligibleServices);

        TaxAmount voucherTotal = _engine.AggregateVoucherTaxesExactly([purLine], [purFreight]);
        Assert.Equal(TaxAmount.ForInterState(Money.FromDecimalExact(394.20m)), voucherTotal);

        // Empty aggregation yields TaxAmount.Zero; mixing intra & inter throws; overflow throws
        Assert.Equal(TaxAmount.Zero, _engine.AggregateTaxesExactly([]));
        Assert.Throws<ArgumentException>(() => _engine.AggregateTaxesExactly([line1], [purFreight.Tax]));
        Assert.Throws<OverflowException>(() => _engine.AggregateTaxesExactly([
            TaxAmount.ForInterState(Money.MaxValue),
            TaxAmount.ForInterState(Money.OneTick)
        ]));
    }

    // =========================================================================
    // Context 4 — Additional charges
    // =========================================================================

    [Theory]
    [InlineData(RoundingMode.AwayFromZero, 100.005, 100.01)]
    [InlineData(RoundingMode.ToEven, 100.005, 100.00)]
    [InlineData(RoundingMode.Floor, 100.0099, 100.00)]
    [InlineData(RoundingMode.Ceiling, 100.0001, 100.01)]
    public void Context4_AdditionalChargeRounding_AppliesChargeRoundingPolicy(
        RoundingMode chargeMode,
        decimal exactAmount,
        decimal expected)
    {
        RoundingPolicySnapshot policy = PolicyWith(displayScale: 2, chargeMode: chargeMode);
        Money rounded = _engine.RoundChargeAmount(exactAmount, policy);
        Assert.Equal(Money.FromDecimalExact(expected), rounded);

        TaxAmount chargeInter = _engine.RoundInterStateChargeTax(exactAmount, 0m, 0m, policy);
        Assert.Equal(Money.FromDecimalExact(expected), chargeInter.Igst);

        TaxAmount chargeIntra = _engine.RoundIntraStateChargeTax(exactAmount, exactAmount, 0m, 0m, policy);
        Assert.Equal(Money.FromDecimalExact(expected), chargeIntra.Cgst);
        Assert.Equal(Money.FromDecimalExact(expected), chargeIntra.Sgst);
    }

    [Fact]
    public void Context4_ChargeTaxCalculation_MatchesFreightFixtureAndValidatesBounds()
    {
        RoundingPolicySnapshot policy = RoundingPolicySnapshot.DefaultInr;
        // TST-PUR-01: Freight ₹100.00 × 18% = ₹18.00
        Money freightIgst = _engine.CalculateChargeTaxComponent(
            Money.FromDecimalExact(100m),
            PercentageRate.FromPercentExact(18m),
            policy);
        Assert.Equal(Money.FromDecimalExact(18.00m), freightIgst);

        Assert.Throws<ArgumentOutOfRangeException>(() => _engine.RoundChargeAmount(-0.01m, policy));
        Assert.Throws<ArgumentOutOfRangeException>(() => _engine.CalculateChargeTaxComponent(Money.FromDecimalExact(-1m), PercentageRate.FromPercentExact(18m), policy));
        Assert.Throws<OverflowException>(() => _engine.RoundChargeAmount(LedgerDeskConstants.MaxScaledDecimal + 1m, policy));
    }

    // =========================================================================
    // Context 6 — Final invoice round-off (all modes, increments, boundaries, negatives)
    // =========================================================================

    [Theory]
    [InlineData(2_584.20, 1, InvoiceRoundOffMode.Nearest, 2_584.00, -0.20)] // TST-PUR-01
    [InlineData(2_419.50, 1, InvoiceRoundOffMode.Nearest, 2_420.00, 0.50)]  // TST-SAL-01 (exact midpoint)
    [InlineData(483.90, 1, InvoiceRoundOffMode.Nearest, 484.00, 0.10)]      // TST-RET-01
    [InlineData(246.62, 1, InvoiceRoundOffMode.Nearest, 247.00, 0.38)]      // TST-RET-02
    [InlineData(100.4999, 1, InvoiceRoundOffMode.Nearest, 100.00, -0.4999)] // 1 tick below midpoint
    [InlineData(100.5000, 1, InvoiceRoundOffMode.Nearest, 101.00, 0.5000)]  // exact midpoint
    [InlineData(100.5001, 1, InvoiceRoundOffMode.Nearest, 101.00, 0.4999)]  // 1 tick above midpoint
    [InlineData(102.4999, 5, InvoiceRoundOffMode.Nearest, 100.00, -2.4999)] // inc 5 below midpoint
    [InlineData(102.5000, 5, InvoiceRoundOffMode.Nearest, 105.00, 2.5000)]  // inc 5 exact midpoint
    [InlineData(104.9999, 10, InvoiceRoundOffMode.Nearest, 100.00, -4.9999)]
    [InlineData(105.0000, 10, InvoiceRoundOffMode.Nearest, 110.00, 5.0000)]
    [InlineData(124.9999, 50, InvoiceRoundOffMode.Nearest, 100.00, -24.9999)]
    [InlineData(125.0000, 50, InvoiceRoundOffMode.Nearest, 150.00, 25.0000)]
    [InlineData(149.9999, 100, InvoiceRoundOffMode.Nearest, 100.00, -49.9999)]
    [InlineData(150.0000, 100, InvoiceRoundOffMode.Nearest, 200.00, 50.0000)]
    [InlineData(1_499.9999, 1_000, InvoiceRoundOffMode.Nearest, 1_000.00, -499.9999)]
    [InlineData(1_500.0000, 1_000, InvoiceRoundOffMode.Nearest, 2_000.00, 500.0000)]
    [InlineData(100.9999, 1, InvoiceRoundOffMode.Floor, 100.00, -0.9999)]
    [InlineData(100.0001, 1, InvoiceRoundOffMode.Ceiling, 101.00, 0.9999)]
    [InlineData(100.0000, 10, InvoiceRoundOffMode.Floor, 100.00, 0.00)]
    [InlineData(100.0000, 10, InvoiceRoundOffMode.Ceiling, 100.00, 0.00)]
    [InlineData(0.0000, 100, InvoiceRoundOffMode.Ceiling, 0.00, 0.00)]
    public void Context6_ApplyInvoiceRoundOff_HandlesAllIncrementsModesBoundariesAndFixtures(
        decimal preRound,
        decimal increment,
        InvoiceRoundOffMode mode,
        decimal expectedRounded,
        decimal expectedResidual)
    {
        RoundingPolicySnapshot policy = PolicyWith(roundOffMode: mode, increment: increment);
        InvoiceRoundOffResult result = _engine.ApplyInvoiceRoundOff(Money.FromDecimalExact(preRound), policy);

        Assert.Equal(Money.FromDecimalExact(preRound), result.PreRoundTotal);
        Assert.Equal(Money.FromDecimalExact(expectedRounded), result.RoundedTotal);
        Assert.Equal(Money.FromDecimalExact(expectedResidual), result.RoundOffResidual);
        Assert.Equal(result.RoundedTotal, result.PreRoundTotal + result.RoundOffResidual);
    }

    [Theory]
    [InlineData(-483.90, 1, InvoiceRoundOffMode.Nearest, -484.00, -0.10)]
    [InlineData(-100.5000, 1, InvoiceRoundOffMode.Nearest, -101.00, -0.5000)] // symmetric midpoint away from zero
    [InlineData(-100.4999, 1, InvoiceRoundOffMode.Nearest, -100.00, 0.4999)]
    [InlineData(-102.5000, 5, InvoiceRoundOffMode.Nearest, -105.00, -2.5000)]
    [InlineData(-100.0001, 5, InvoiceRoundOffMode.Floor, -105.00, -4.9999)]   // mathematical floor toward -infinity
    [InlineData(-104.9999, 5, InvoiceRoundOffMode.Ceiling, -100.00, 4.9999)]  // mathematical ceiling toward +infinity
    [InlineData(-100.0000, 5, InvoiceRoundOffMode.Floor, -100.00, 0.00)]
    [InlineData(-100.0000, 5, InvoiceRoundOffMode.Ceiling, -100.00, 0.00)]
    public void Context6_ApplyInvoiceRoundOff_HandlesNegativeCreditNoteAmountsDeterministically(
        decimal preRound,
        decimal increment,
        InvoiceRoundOffMode mode,
        decimal expectedRounded,
        decimal expectedResidual)
    {
        RoundingPolicySnapshot policy = PolicyWith(roundOffMode: mode, increment: increment);
        InvoiceRoundOffResult result = _engine.ApplyInvoiceRoundOff(Money.FromDecimalExact(preRound), policy);

        Assert.Equal(Money.FromDecimalExact(expectedRounded), result.RoundedTotal);
        Assert.Equal(Money.FromDecimalExact(expectedResidual), result.RoundOffResidual);
        Assert.Equal(result.RoundedTotal, result.PreRoundTotal + result.RoundOffResidual);
    }

    [Fact]
    public void Context6_DisabledModeOverflowAndResultInvariant_AreEnforced()
    {
        RoundingPolicySnapshot disabled = PolicyWith(roundOffMode: InvoiceRoundOffMode.Disabled, increment: 0m);
        Money exact = Money.FromDecimalExact(1_234.5678m);
        InvoiceRoundOffResult disabledResult = _engine.ApplyInvoiceRoundOff(exact, disabled);

        Assert.Equal(exact, disabledResult.RoundedTotal);
        Assert.Equal(Money.Zero, disabledResult.RoundOffResidual);
        Assert.False(disabledResult.HasResidual);

        // Overflow at Int64 boundaries
        RoundingPolicySnapshot ceilOne = PolicyWith(roundOffMode: InvoiceRoundOffMode.Ceiling, increment: 1m);
        RoundingPolicySnapshot floorOne = PolicyWith(roundOffMode: InvoiceRoundOffMode.Floor, increment: 1m);
        Assert.Throws<OverflowException>(() => _engine.ApplyInvoiceRoundOff(Money.MaxValue, ceilOne));
        Assert.Throws<OverflowException>(() => _engine.ApplyInvoiceRoundOff(Money.MinValue, floorOne));

        // Direct InvoiceRoundOffResult rejects mismatched residual (cannot silently discard residual)
        Assert.Throws<ArgumentException>(() => new InvoiceRoundOffResult(
            Money.FromDecimalExact(100.40m),
            Money.FromDecimalExact(100.00m),
            Money.Zero));
    }

    // =========================================================================
    // Context 7 — General Ledger posting (ZERO rounding, exact 0-tick balance)
    // =========================================================================

    [Fact]
    public void Context7_JournalPosting_PreservesExactTicksAndRejectsOneTickImbalance()
    {
        Money subPaiseAmount = Money.FromDecimalExact(123.4567m);
        Money preserved = _engine.PreserveExactPostingAmount(subPaiseAmount);
        Assert.Equal(1_234_567L, preserved.ScaledValue);

        // TST-PUR-01 journal: Dr Inventory 2,190.00 + Dr Input IGST 394.20 == Cr AP 2,584.00 + Cr Round-Off 0.20
        Money[] debits = [Money.FromDecimalExact(2_190.00m), Money.FromDecimalExact(394.20m)];
        Money[] credits = [Money.FromDecimalExact(2_584.00m), Money.FromDecimalExact(0.20m)];
        Assert.True(_engine.IsJournalBalancedExactly(debits, credits));

        // 1-tick (₹0.0001) difference MUST fail balance check (zero tolerance / zero rounding)
        Money[] offByOneTick = [Money.FromDecimalExact(2_584.00m), Money.FromDecimalExact(0.2001m)];
        Assert.False(_engine.IsJournalBalancedExactly(debits, offByOneTick));

        // Extreme large sums accumulate in exact decimal without Int64 overflow or REAL precision loss
        Assert.True(_engine.IsJournalBalancedExactly([Money.MaxValue, Money.OneTick], [Money.MaxValue, Money.OneTick]));
        Assert.False(_engine.IsJournalBalancedExactly([Money.MaxValue, Money.OneTick], [Money.MaxValue, Money.Zero]));

        // Negative debit/credit rejected
        Assert.Throws<ArgumentOutOfRangeException>(() => _engine.IsJournalBalancedExactly([Money.FromDecimalExact(-1m)], [Money.Zero]));
        Assert.Throws<ArgumentOutOfRangeException>(() => _engine.IsJournalBalancedExactly([Money.Zero], [Money.FromDecimalExact(-1m)]));
    }

    // =========================================================================
    // Context 8 — Report and UI display formatting (non-mutating, 0..4 decimals)
    // =========================================================================

    [Theory]
    [InlineData(0, "1,235")]
    [InlineData(1, "1,234.6")]
    [InlineData(2, "1,234.57")]
    [InlineData(3, "1,234.568")]
    [InlineData(4, "1,234.5678")]
    public void Context8_FormatForDisplay_FormatsAcrossZeroToFourScalesWithoutAlteringMoney(
        int displayScale,
        string expectedFormatted)
    {
        Money original = Money.FromDecimalExact(1_234.5678m);
        long originalTicks = original.ScaledValue;
        RoundingPolicySnapshot policy = PolicyWith(displayScale: displayScale);

        string formatted = _engine.FormatForDisplay(original, policy, formatProvider: CultureInfo.InvariantCulture);

        Assert.Equal(expectedFormatted, formatted);
        Assert.Equal(originalTicks, original.ScaledValue);
    }

    [Fact]
    public void InvalidEnumsAndNullPolicies_AreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => NumericRounding.Round(1.235m, 2, (RoundingMode)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RoundingPolicySnapshot(
            2, (RoundingMode)99, RoundingMode.AwayFromZero, RoundingMode.AwayFromZero,
            InvoiceRoundOffMode.Nearest, Money.FromDecimalExact(1m)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RoundingPolicySnapshot(
            2, RoundingMode.AwayFromZero, RoundingMode.AwayFromZero, RoundingMode.AwayFromZero,
            (InvoiceRoundOffMode)99, Money.FromDecimalExact(1m)));
        Assert.Throws<ArgumentNullException>(() => _engine.ApplyInvoiceRoundOff(Money.Zero, null!));
        Assert.Throws<ArgumentNullException>(() => _engine.FormatForDisplay(Money.Zero, null!, formatProvider: CultureInfo.InvariantCulture));
    }
}

