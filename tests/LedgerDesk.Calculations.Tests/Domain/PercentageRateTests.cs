using System.Globalization;
using LedgerDesk.Domain.Common;
using LedgerDesk.Domain.Numeric;
using Xunit;

namespace LedgerDesk.Calculations.Tests.Domain;

public sealed class PercentageRateTests
{
    [Theory]
    [InlineData(0.0, 0L, 0.0)]
    [InlineData(0.25, 2_500L, 0.0025)]
    [InlineData(5.0, 50_000L, 0.05)]
    [InlineData(18.0, 180_000L, 0.18)]
    [InlineData(100.0, 1_000_000L, 1.0)]
    [InlineData(204.0, 2_040_000L, 2.04)]
    public void ExactIntegerRepresentation_PercentAndFraction_MatchCanonicalScale(
        decimal percent,
        long expectedScaled,
        decimal expectedFraction)
    {
        PercentageRate fromPercent = PercentageRate.FromPercentExact(percent);
        PercentageRate fromScaled = PercentageRate.FromScaled(expectedScaled);

        Assert.Equal(expectedScaled, fromPercent.ScaledValue);
        Assert.Equal(fromScaled, fromPercent);
        Assert.Equal(percent, fromPercent.ToPercent());
        Assert.Equal(expectedFraction, fromPercent.ToFraction());
    }

    [Fact]
    public void BasisPointsDistinction_IsExplicitAndExact()
    {
        // NUM-SPEC-7.5.2 §1: 18% = 180,000 percentage_scaled, while 18% = 1,800 true basis points
        PercentageRate eighteenPercent = PercentageRate.FromPercentExact(18m);
        PercentageRate fromBps = PercentageRate.FromBasisPoints(1_800L);

        Assert.Equal(180_000L, eighteenPercent.ScaledValue);
        Assert.Equal(eighteenPercent, fromBps);
        Assert.Equal(1_800L, eighteenPercent.ToBasisPointsExact());
        Assert.Equal(1_800m, eighteenPercent.ToBasisPointsDecimal());

        // Sub-basis-point rate (0.005% = 0.5 bps = 50 percentage_scaled ticks)
        PercentageRate halfBps = PercentageRate.FromPercentExact(0.005m);
        Assert.Equal(50L, halfBps.ScaledValue);
        Assert.Equal(0.5m, halfBps.ToBasisPointsDecimal());
        Assert.Throws<InvalidOperationException>(() => halfBps.ToBasisPointsExact());
    }

    [Fact]
    public void InvalidRatesAndBounds_AreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => PercentageRate.FromScaled(-1L));
        Assert.Throws<ArgumentOutOfRangeException>(() => PercentageRate.FromPercent(-0.01m));
        Assert.Throws<ArgumentOutOfRangeException>(() => PercentageRate.FromPercentExact(-1m));
        Assert.Throws<ArgumentOutOfRangeException>(() => PercentageRate.FromPercentExact(18.12345m));
        Assert.Throws<ArgumentOutOfRangeException>(() => PercentageRate.FromBasisPoints(-1L));
        Assert.Throws<ArgumentOutOfRangeException>(() => PercentageRate.FromBoundedPercent(-0.1m));
        Assert.Throws<ArgumentOutOfRangeException>(() => PercentageRate.FromBoundedPercent(100.01m));
        Assert.Throws<ArgumentOutOfRangeException>(() => PercentageRate.FromBoundedPercent(10m, maxPercent: -1m));
        Assert.Throws<ArgumentOutOfRangeException>(() => PercentageRate.FromPercentExact(5m) - PercentageRate.FromPercentExact(18m));
    }

    [Fact]
    public void ApplyTo_ComputesExactPercentageAndSupportsExplicitRounding()
    {
        // NUM-SPEC-7.5.2 §2.1 verification: ₹2,090.00 × 18% = ₹376.2000 (3,762,000 ticks)
        Money baseAmount = Money.FromDecimalExact(2_090.00m);
        PercentageRate gst18 = PercentageRate.FromPercentExact(18m);

        Money tax = gst18.ApplyTo(baseAmount);
        Assert.Equal(3_762_000L, tax.ScaledValue);
        Assert.Equal(Money.FromDecimalExact(376.20m), tax);

        // Midpoint rounding at 2 currency decimals: ₹10.05 × 5% = ₹0.5025 -> 0.50 (AwayFromZero / ToEven) vs 0.51 (Ceiling)
        Money smallBase = Money.FromDecimalExact(10.10m);
        PercentageRate fivePercent = PercentageRate.FromPercentExact(5m);
        // 10.10 * 5% = 0.505 -> AwayFromZero = 0.51, ToEven = 0.50, Floor = 0.50, Ceiling = 0.51
        Assert.Equal(Money.FromDecimalExact(0.51m), fivePercent.ApplyTo(smallBase, 2, RoundingMode.AwayFromZero));
        Assert.Equal(Money.FromDecimalExact(0.50m), fivePercent.ApplyTo(smallBase, 2, RoundingMode.ToEven));
        Assert.Equal(Money.FromDecimalExact(0.50m), fivePercent.ApplyTo(smallBase, 2, RoundingMode.Floor));
        Assert.Equal(Money.FromDecimalExact(0.51m), fivePercent.ApplyTo(smallBase, 2, RoundingMode.Ceiling));
    }

    [Fact]
    public void OverflowAndComparison_BehaveSafely()
    {
        PercentageRate low = PercentageRate.FromPercentExact(5m);
        PercentageRate high = PercentageRate.FromPercentExact(18m);

        Assert.Equal(PercentageRate.FromPercentExact(23m), low + high);
        Assert.Equal(PercentageRate.FromPercentExact(13m), high - low);
        Assert.True(low < high);
        Assert.True(high >= low);
        Assert.Equal("18.00%", high.Format(2, CultureInfo.InvariantCulture));
        Assert.Equal(1, high.CompareTo(null));
        Assert.Throws<ArgumentException>(() => high.CompareTo(18m));

        Assert.Throws<OverflowException>(() => PercentageRate.MaxValue + PercentageRate.FromScaled(1L));
        Assert.Throws<OverflowException>(() => PercentageRate.FromBasisPoints(long.MaxValue));
        Assert.Throws<OverflowException>(() => PercentageRate.FromPercent(LedgerDeskConstants.MaxScaledDecimal + 1m));
        Assert.Throws<OverflowException>(() => PercentageRate.FromPercentExact(200m).ApplyTo(Money.MaxValue));
    }
}

