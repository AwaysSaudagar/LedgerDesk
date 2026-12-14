using System.Globalization;
using LedgerDesk.Domain.Common;
using LedgerDesk.Domain.Numeric;
using Xunit;

namespace LedgerDesk.Calculations.Tests.Domain;

public sealed class MoneyTests
{
    [Theory]
    [InlineData(0.0, 0L)]
    [InlineData(0.0001, 1L)]
    [InlineData(1.0, 10_000L)]
    [InlineData(100.00, 1_000_000L)]
    [InlineData(-42.5678, -425_678L)]
    public void ExactIntegerRepresentation_AndRoundTrip_MatchCanonicalScale(decimal input, long expectedScaled)
    {
        Money fromDecimal = Money.FromDecimalExact(input);
        Money fromScaled = Money.FromScaled(expectedScaled);

        Assert.Equal(expectedScaled, fromDecimal.ScaledValue);
        Assert.Equal(fromScaled, fromDecimal);
        Assert.Equal(input, fromDecimal.ToDecimal());
        Assert.Equal(input, fromScaled.ToDecimal());
    }

    [Fact]
    public void FromDecimalExact_RejectsPrecisionBeyondFourDecimalPlaces()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Money.FromDecimalExact(1.00001m));
        Assert.Throws<ArgumentOutOfRangeException>(() => Money.FromDecimalExact(-0.00005m));
    }

    [Theory]
    [InlineData(0.00005, RoundingMode.AwayFromZero, 1L)]
    [InlineData(-0.00005, RoundingMode.AwayFromZero, -1L)]
    [InlineData(0.00005, RoundingMode.ToEven, 0L)]
    [InlineData(0.00015, RoundingMode.ToEven, 2L)]
    [InlineData(0.00001, RoundingMode.Ceiling, 1L)]
    [InlineData(-0.00001, RoundingMode.Ceiling, 0L)]
    [InlineData(0.00009, RoundingMode.Floor, 0L)]
    [InlineData(-0.00001, RoundingMode.Floor, -1L)]
    public void FromDecimal_AppliesExplicitRoundingModeAtFourDecimalBoundary(
        decimal input,
        RoundingMode mode,
        long expectedTicks)
    {
        Money result = Money.FromDecimal(input, mode);
        Assert.Equal(expectedTicks, result.ScaledValue);
    }

    [Theory]
    [InlineData(10.125, 2, RoundingMode.AwayFromZero, 10.13)]
    [InlineData(-10.125, 2, RoundingMode.AwayFromZero, -10.13)]
    [InlineData(10.125, 2, RoundingMode.ToEven, 10.12)]
    [InlineData(10.135, 2, RoundingMode.ToEven, 10.14)]
    [InlineData(10.121, 2, RoundingMode.Ceiling, 10.13)]
    [InlineData(-10.129, 2, RoundingMode.Ceiling, -10.12)]
    [InlineData(10.129, 2, RoundingMode.Floor, 10.12)]
    [InlineData(-10.121, 2, RoundingMode.Floor, -10.13)]
    public void RoundTo_RoundsExplicitlyAcrossAllFourModes(
        decimal input,
        int decimals,
        RoundingMode mode,
        decimal expected)
    {
        Money rounded = Money.FromDecimalExact(input).RoundTo(decimals, mode);
        Assert.Equal(Money.FromDecimalExact(expected), rounded);
    }

    [Fact]
    public void RoundTo_AndFormat_RejectInvalidDecimalPlaces()
    {
        Money value = Money.FromDecimalExact(100m);

        Assert.Throws<ArgumentOutOfRangeException>(() => value.RoundTo(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => value.RoundTo(5));
        Assert.Throws<ArgumentOutOfRangeException>(() => value.Format(-1, formatProvider: CultureInfo.InvariantCulture));
        Assert.Throws<ArgumentOutOfRangeException>(() => value.Format(5, formatProvider: CultureInfo.InvariantCulture));
    }

    [Fact]
    public void AdditionSubtractionNegationAbs_SupportPositiveZeroAndNegativeAmounts()
    {
        Money a = Money.FromDecimalExact(250.75m);
        Money b = Money.FromDecimalExact(100.25m);
        Money negative = Money.FromDecimalExact(-50.50m);

        Assert.Equal(Money.FromDecimalExact(351.00m), a + b);
        Assert.Equal(Money.FromDecimalExact(150.50m), a - b);
        Assert.Equal(Money.FromDecimalExact(-150.50m), b - a);
        Assert.Equal(Money.FromDecimalExact(50.50m), -negative);
        Assert.Equal(Money.FromDecimalExact(50.50m), negative.Abs());
        Assert.Equal(Money.Zero, a - a);
        Assert.True(Money.Zero.IsZero);
        Assert.True(a.IsPositive);
        Assert.True(negative.IsNegative);
    }

    [Fact]
    public void EqualityAndComparison_AreConsistent()
    {
        Money low = Money.FromDecimalExact(-10.00m);
        Money zero = Money.Zero;
        Money highA = Money.FromDecimalExact(10.00m);
        Money highB = Money.FromScaled(100_000L);

        Assert.Equal(highA, highB);
        Assert.Equal(highA.GetHashCode(), highB.GetHashCode());
        Assert.True(low < zero);
        Assert.True(zero <= highA);
        Assert.True(highA > low);
        Assert.True(highA >= highB);
        Assert.Equal(0, highA.CompareTo(highB));
        Assert.Equal(1, highA.CompareTo(null));
        Assert.Throws<ArgumentException>(() => highA.CompareTo("not-money"));
    }

    [Fact]
    public void CheckedArithmetic_ThrowsOverflowExceptionAtInt64Boundaries()
    {
        Assert.Equal(LedgerDeskConstants.MaxScaledDecimal, Money.MaxValue.ToDecimal());
        Assert.Equal(LedgerDeskConstants.MinScaledDecimal, Money.MinValue.ToDecimal());
        Assert.Equal(Money.MaxValue, Money.FromDecimalExact(LedgerDeskConstants.MaxScaledDecimal));
        Assert.Equal(Money.MinValue, Money.FromDecimalExact(LedgerDeskConstants.MinScaledDecimal));

        Assert.Throws<OverflowException>(() => Money.MaxValue + Money.OneTick);
        Assert.Throws<OverflowException>(() => Money.MinValue - Money.OneTick);
        Assert.Throws<OverflowException>(() => -Money.MinValue);
        Assert.Throws<OverflowException>(() => Money.MinValue.Abs());
        Assert.Throws<OverflowException>(() => Money.FromDecimal(LedgerDeskConstants.MaxScaledDecimal + 0.0001m));
        Assert.Throws<OverflowException>(() => Money.FromDecimal(LedgerDeskConstants.MinScaledDecimal - 0.0001m));
        Assert.Throws<OverflowException>(() => Money.FromDecimal(decimal.MaxValue));
        Assert.Throws<OverflowException>(() => Money.Sum([Money.MaxValue, Money.OneTick]));
    }

    [Fact]
    public void IsWithinTicks_EnforcesZeroToTenTickRange_AndBoundaryDifferences()
    {
        Money baseAmount = Money.FromScaled(100_000L);
        Money plusOneTick = Money.FromScaled(100_001L);
        Money plusFiveTicks = Money.FromScaled(100_005L);
        Money plusSixTicks = Money.FromScaled(100_006L);
        Money plusTenTicks = Money.FromScaled(100_010L);
        Money minusTenTicks = Money.FromScaled(99_990L);
        Money plusElevenTicks = Money.FromScaled(100_011L);
        Money minusElevenTicks = Money.FromScaled(99_989L);

        // Out-of-range tolerances rejected (-1 and 11 ticks)
        Assert.Throws<ArgumentOutOfRangeException>(() => baseAmount.IsWithinTicks(baseAmount, -1L));
        Assert.Throws<ArgumentOutOfRangeException>(() => baseAmount.IsWithinTicks(baseAmount, LedgerDeskConstants.MaxSettlementToleranceTicks + 1L));

        // 0 ticks: exact match only
        Assert.True(baseAmount.IsWithinTicks(baseAmount, 0L));
        Assert.False(baseAmount.IsWithinTicks(plusOneTick, 0L));

        // Interior tolerance (5 ticks): exact boundary vs. just beyond
        Assert.True(baseAmount.IsWithinTicks(plusFiveTicks, 5L));
        Assert.False(baseAmount.IsWithinTicks(plusSixTicks, 5L));

        // Maximum allowed tolerance (10 ticks): exact boundary vs. just beyond (both directions)
        Assert.True(baseAmount.IsWithinTicks(plusTenTicks, LedgerDeskConstants.MaxSettlementToleranceTicks));
        Assert.True(baseAmount.IsWithinTicks(minusTenTicks, LedgerDeskConstants.MaxSettlementToleranceTicks));
        Assert.False(baseAmount.IsWithinTicks(plusElevenTicks, LedgerDeskConstants.MaxSettlementToleranceTicks));
        Assert.False(baseAmount.IsWithinTicks(minusElevenTicks, LedgerDeskConstants.MaxSettlementToleranceTicks));

        // Extreme values do not overflow during comparison
        Assert.False(Money.MaxValue.IsWithinTicks(Money.MinValue, LedgerDeskConstants.MaxSettlementToleranceTicks));
    }

    [Fact]
    public void Format_DisplaysRequestedScaleWithoutAlteringPersistedValue()
    {
        Money value = Money.FromDecimalExact(1234.5678m);

        Assert.Equal("1,234.57", value.Format(2, formatProvider: CultureInfo.InvariantCulture));
        Assert.Equal("₹1,234.5678", value.Format(4, "₹", CultureInfo.InvariantCulture));
        Assert.Equal("1,235", value.Format(0, formatProvider: CultureInfo.InvariantCulture));
        Assert.Equal(12_345_678L, value.ScaledValue);
    }
}

