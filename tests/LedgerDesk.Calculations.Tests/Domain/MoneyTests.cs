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
    public void IsWithinTicks_HandlesExactBoundaryExtremeValuesAndInvalidTolerance()
    {
        Money a = Money.FromScaled(100_000L);
        Money b = Money.FromScaled(100_005L);

        Assert.True(a.IsWithinTicks(a, 0L));
        Assert.False(a.IsWithinTicks(b, 0L));
        Assert.True(a.IsWithinTicks(b, 5L));
        Assert.False(a.IsWithinTicks(b, 4L));
        Assert.False(Money.MaxValue.IsWithinTicks(Money.MinValue, LedgerDeskConstants.MaxSettlementToleranceTicks));
        Assert.Throws<ArgumentOutOfRangeException>(() => a.IsWithinTicks(b, -1L));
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

