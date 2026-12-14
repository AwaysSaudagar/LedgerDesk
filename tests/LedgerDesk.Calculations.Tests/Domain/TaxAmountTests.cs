using System.Globalization;
using LedgerDesk.Domain.Numeric;
using Xunit;

namespace LedgerDesk.Calculations.Tests.Domain;

public sealed class TaxAmountTests
{
    [Fact]
    public void ZeroAndDefault_AreIdenticalAndValid()
    {
        TaxAmount defaultTax = default;

        Assert.Equal(TaxAmount.Zero, defaultTax);
        Assert.True(defaultTax.IsZero);
        Assert.False(defaultTax.IsIntraState);
        Assert.False(defaultTax.IsInterState);
        Assert.Equal(Money.Zero, defaultTax.TotalGst);
        Assert.Equal(Money.Zero, defaultTax.TotalCess);
        Assert.Equal(Money.Zero, defaultTax.TotalTax);
    }

    [Fact]
    public void IntraStateAndInterStateFactories_ComputeExactTotals()
    {
        TaxAmount intra = TaxAmount.ForIntraState(
            cgst: Money.FromDecimalExact(182.25m),
            sgst: Money.FromDecimalExact(182.25m),
            cess: Money.FromDecimalExact(30.00m),
            additionalCess: Money.FromDecimalExact(5.50m));

        Assert.True(intra.IsIntraState);
        Assert.False(intra.IsInterState);
        Assert.Equal(Money.FromDecimalExact(364.50m), intra.TotalGst);
        Assert.Equal(Money.FromDecimalExact(35.50m), intra.TotalCess);
        Assert.Equal(Money.FromDecimalExact(400.00m), intra.TotalTax);

        TaxAmount inter = TaxAmount.ForInterState(
            igst: Money.FromDecimalExact(376.20m),
            cess: Money.FromDecimalExact(10.00m));

        Assert.False(inter.IsIntraState);
        Assert.True(inter.IsInterState);
        Assert.Equal(Money.FromDecimalExact(376.20m), inter.TotalGst);
        Assert.Equal(Money.FromDecimalExact(386.20m), inter.TotalTax);
    }

    [Fact]
    public void Validation_RejectsNegativeComponentsAndMixedIntraInterStateGst()
    {
        Money neg = Money.FromDecimalExact(-0.01m);
        Money pos = Money.FromDecimalExact(10.00m);

        Assert.Throws<ArgumentOutOfRangeException>(() => TaxAmount.Create(neg, Money.Zero, Money.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => TaxAmount.Create(Money.Zero, neg, Money.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => TaxAmount.Create(Money.Zero, Money.Zero, neg));
        Assert.Throws<ArgumentOutOfRangeException>(() => TaxAmount.Create(Money.Zero, Money.Zero, Money.Zero, neg));
        Assert.Throws<ArgumentOutOfRangeException>(() => TaxAmount.Create(Money.Zero, Money.Zero, Money.Zero, Money.Zero, neg));

        // Cannot combine CGST/SGST with IGST
        Assert.Throws<ArgumentException>(() => TaxAmount.Create(pos, Money.Zero, pos));
        Assert.Throws<ArgumentException>(() => TaxAmount.Create(Money.Zero, pos, pos));
        Assert.Throws<ArgumentException>(() => TaxAmount.ForIntraState(pos, pos) + TaxAmount.ForInterState(pos));
    }

    [Fact]
    public void CheckedAdditionSubtractionComparisonAndOverflow_WorkConsistently()
    {
        TaxAmount line1 = TaxAmount.ForInterState(Money.FromDecimalExact(376.20m));
        TaxAmount freight = TaxAmount.ForInterState(Money.FromDecimalExact(18.00m));
        TaxAmount combined = line1 + freight;

        Assert.Equal(Money.FromDecimalExact(394.20m), combined.Igst);
        Assert.Equal(Money.FromDecimalExact(394.20m), combined.TotalTax);
        Assert.Equal(line1, combined - freight);
        Assert.True(freight < line1);
        Assert.True(combined > line1);
        Assert.Equal(1, combined.CompareTo(null));
        Assert.Throws<ArgumentException>(() => combined.CompareTo(Money.Zero));
        Assert.Contains("IGST=394.20", combined.FormatSummary(2, CultureInfo.InvariantCulture), StringComparison.Ordinal);

        // Underflow to negative component rejected
        Assert.Throws<ArgumentOutOfRangeException>(() => freight - line1);

        // Construction & addition overflow rejected
        Assert.Throws<OverflowException>(() => TaxAmount.ForIntraState(Money.MaxValue, Money.OneTick));
        Assert.Throws<OverflowException>(() => TaxAmount.ForInterState(Money.MaxValue) + TaxAmount.ForInterState(Money.OneTick));
    }
}

