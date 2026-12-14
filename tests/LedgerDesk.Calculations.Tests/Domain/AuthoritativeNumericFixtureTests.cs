using System.Reflection;
using LedgerDesk.Domain.Numeric;
using Xunit;

namespace LedgerDesk.Calculations.Tests.Domain;

/// <summary>
/// Verifies authoritative numeric fixtures from NUM-SPEC-7.5.2 and TEST-SPEC-7.5.3
/// using Domain value objects only, plus reflection checks confirming no implicit conversions exist.
/// </summary>
public sealed class AuthoritativeNumericFixtureTests
{
    [Fact]
    public void NumSpec_Section2_QuantityTimesPrice_AndPercentageMultiplication_MatchExactTicks()
    {
        // NUM-SPEC-7.5.2 §2.2: 20.0000 × ₹110.0000 = ₹2,200.0000 (22,000,000 ticks)
        Quantity qty = Quantity.FromPositiveDecimal(20m, unitDecimalPlaces: 0);
        Money unitPrice = Money.FromDecimalExact(110.00m);
        Money gross = unitPrice.MultiplyBy(qty);
        Assert.Equal(22_000_000L, gross.ScaledValue);

        // 5% discount = ₹110.0000; Taxable = ₹2,090.0000
        PercentageRate discountRate = PercentageRate.FromBoundedPercent(5m);
        Money discount = discountRate.ApplyTo(gross, resultDecimalPlaces: 2);
        Money taxable = gross - discount;
        Assert.Equal(1_100_000L, discount.ScaledValue);
        Assert.Equal(20_900_000L, taxable.ScaledValue);

        // NUM-SPEC-7.5.2 §2.1: ₹2,090.00 × 18% = ₹376.2000 (3,762,000 ticks)
        PercentageRate igstRate = PercentageRate.FromPercentExact(18m);
        Money igst = igstRate.ApplyTo(taxable);
        Assert.Equal(3_762_000L, igst.ScaledValue);
    }

    [Fact]
    public void TstPur01_NumericComposition_MatchesAuthoritativeFixture()
    {
        // TST-PUR-01: 20 × ₹110, 5% disc (₹110), Taxable ₹2,090, IGST 18% ₹376.20,
        // Freight ₹100 + IGST ₹18, Round-Off -₹0.20 => Grand Total = ₹2,584.00
        Money lineGross = Money.FromDecimalExact(110.00m).MultiplyBy(Quantity.FromPositiveDecimal(20m, 0));
        Money discount = PercentageRate.FromBoundedPercent(5m).ApplyTo(lineGross, 2);
        Money taxable = lineGross - discount;
        TaxAmount lineTax = TaxAmount.ForInterState(PercentageRate.FromPercentExact(18m).ApplyTo(taxable, 2));

        Money freight = Money.FromDecimalExact(100.00m);
        TaxAmount freightTax = TaxAmount.ForInterState(PercentageRate.FromPercentExact(18m).ApplyTo(freight, 2));

        TaxAmount totalTax = lineTax + freightTax;
        Money preRound = taxable + freight + totalTax.TotalTax;
        Money roundOff = Money.FromDecimalExact(-0.20m);
        Money grandTotal = preRound + roundOff;

        Assert.Equal(Money.FromDecimalExact(394.20m), totalTax.TotalTax);
        Assert.Equal(Money.FromDecimalExact(2_584.20m), preRound);
        Assert.Equal(Money.FromDecimalExact(2_584.00m), grandTotal);
    }

    [Fact]
    public void TstSal01_AndTstRet01_IntraStateTaxAndTotals_MatchAuthoritativeFixtures()
    {
        // TST-SAL-01: 15 × ₹150, 10% disc, Taxable ₹2,025, CGST 9% ₹182.25, SGST 9% ₹182.25, Cess ₹30, RO +₹0.50 => ₹2,420.00
        Money salGross = Money.FromDecimalExact(150.00m).MultiplyBy(Quantity.FromPositiveDecimal(15m, 0));
        Money salDisc = PercentageRate.FromBoundedPercent(10m).ApplyTo(salGross, 2);
        Money salTaxable = salGross - salDisc;
        TaxAmount salTax = TaxAmount.ForIntraState(
            cgst: PercentageRate.FromPercentExact(9m).ApplyTo(salTaxable, 2),
            sgst: PercentageRate.FromPercentExact(9m).ApplyTo(salTaxable, 2),
            cess: Money.FromDecimalExact(30.00m));
        Money salGrandTotal = salTaxable + salTax.TotalTax + Money.FromDecimalExact(0.50m);

        Assert.Equal(Money.FromDecimalExact(2_025.00m), salTaxable);
        Assert.Equal(Money.FromDecimalExact(182.25m), salTax.Cgst);
        Assert.Equal(Money.FromDecimalExact(182.25m), salTax.Sgst);
        Assert.Equal(Money.FromDecimalExact(394.50m), salTax.TotalTax);
        Assert.Equal(Money.FromDecimalExact(2_420.00m), salGrandTotal);

        // TST-RET-01: 3 × ₹150, 10% disc, Taxable ₹405, CGST ₹36.45, SGST ₹36.45, Cess ₹6, RO +₹0.10 => ₹484.00
        Money retGross = Money.FromDecimalExact(150.00m).MultiplyBy(Quantity.FromPositiveDecimal(3m, 0));
        Money retDisc = PercentageRate.FromBoundedPercent(10m).ApplyTo(retGross, 2);
        Money retTaxable = retGross - retDisc;
        TaxAmount retTax = TaxAmount.ForIntraState(
            cgst: PercentageRate.FromPercentExact(9m).ApplyTo(retTaxable, 2),
            sgst: PercentageRate.FromPercentExact(9m).ApplyTo(retTaxable, 2),
            cess: Money.FromDecimalExact(6.00m));
        Money retGrandTotal = retTaxable + retTax.TotalTax + Money.FromDecimalExact(0.10m);

        Assert.Equal(Money.FromDecimalExact(405.00m), retTaxable);
        Assert.Equal(Money.FromDecimalExact(484.00m), retGrandTotal);
    }

    [Fact]
    public void DomainNumericValueObjects_ExposeZeroImplicitConversions()
    {
        Type[] valueObjects = [typeof(Money), typeof(Quantity), typeof(PercentageRate), typeof(TaxAmount)];

        foreach (Type vo in valueObjects)
        {
            MethodInfo[] implicitOps = vo
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Where(static m => string.Equals(m.Name, "op_Implicit", StringComparison.Ordinal))
                .ToArray();

            Assert.True(
                implicitOps.Length == 0,
                $"{vo.Name} must not declare implicit conversion operators that could hide rounding or precision loss.");
        }
    }
}

