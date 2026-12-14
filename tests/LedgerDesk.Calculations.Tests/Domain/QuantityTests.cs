using System.Globalization;
using LedgerDesk.Domain.Common;
using LedgerDesk.Domain.Numeric;
using Xunit;

namespace LedgerDesk.Calculations.Tests.Domain;

public sealed class QuantityTests
{
    [Theory]
    [InlineData(0.0, 0L)]
    [InlineData(1.0, 10_000L)]
    [InlineData(1.25, 12_500L)]
    [InlineData(20.0, 200_000L)]
    [InlineData(-3.125, -31_250L)]
    public void ExactIntegerRepresentation_AndRoundTrip_MatchCanonicalScale(decimal input, long expectedScaled)
    {
        Quantity fromDecimal = Quantity.FromDecimalExact(input);
        Quantity fromScaled = Quantity.FromScaled(expectedScaled);

        Assert.Equal(expectedScaled, fromDecimal.ScaledValue);
        Assert.Equal(fromScaled, fromDecimal);
        Assert.Equal(input, fromDecimal.ToDecimal());
        Assert.Equal(input, fromScaled.ToDecimal());
    }

    [Fact]
    public void UnitDecimalPrecision_ValidationAndRounding_Enforced()
    {
        Assert.Equal(Quantity.FromScaled(12_300L), Quantity.FromDecimal(1.234m, unitDecimalPlaces: 2));
        Assert.Equal(Quantity.FromScaled(12_400L), Quantity.FromDecimal(1.235m, unitDecimalPlaces: 2, RoundingMode.AwayFromZero));
        Assert.Equal(Quantity.FromScaled(12_400L), Quantity.FromDecimal(1.235m, unitDecimalPlaces: 2, RoundingMode.ToEven));

        Assert.Throws<ArgumentOutOfRangeException>(() => Quantity.FromDecimalExact(1.234m, unitDecimalPlaces: 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => Quantity.FromDecimal(1m, unitDecimalPlaces: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Quantity.FromDecimal(1m, unitDecimalPlaces: 5));
        Assert.Throws<ArgumentOutOfRangeException>(() => Quantity.Zero.Format(5, CultureInfo.InvariantCulture));
    }

    [Fact]
    public void PositiveAndNonNegativeFactories_RejectInvalidInputs()
    {
        Assert.Equal(Quantity.Zero, Quantity.FromNonNegativeDecimal(0m));
        Assert.Throws<ArgumentOutOfRangeException>(() => Quantity.FromNonNegativeDecimal(-0.0001m));

        Assert.Equal(Quantity.FromScaled(1L), Quantity.FromPositiveDecimal(0.0001m));
        Assert.Throws<ArgumentOutOfRangeException>(() => Quantity.FromPositiveDecimal(0m));
        Assert.Throws<ArgumentOutOfRangeException>(() => Quantity.FromPositiveDecimal(-1m));
        Assert.Throws<ArgumentOutOfRangeException>(() => Quantity.FromPositiveDecimal(0.001m, unitDecimalPlaces: 0));
    }

    [Fact]
    public void CheckedArithmetic_Comparison_AndOverflow_BehaveSafely()
    {
        Quantity q1 = Quantity.FromDecimalExact(10m);
        Quantity q2 = Quantity.FromDecimalExact(15m);
        Quantity delta = q1 - q2;

        Assert.Equal(Quantity.FromDecimalExact(-5m), delta);
        Assert.True(delta.IsNegative);
        Assert.Equal(Quantity.FromDecimalExact(5m), delta.Abs());
        Assert.Equal(Quantity.FromDecimalExact(25m), q1 + q2);
        Assert.True(delta < q1);
        Assert.True(q2 > q1);
        Assert.Equal(1, q2.CompareTo(null));
        Assert.Throws<ArgumentException>(() => q2.CompareTo(15m));

        Assert.Throws<OverflowException>(() => Quantity.MaxValue + Quantity.FromScaled(1L));
        Assert.Throws<OverflowException>(() => Quantity.MinValue - Quantity.FromScaled(1L));
        Assert.Throws<OverflowException>(() => -Quantity.MinValue);
        Assert.Throws<OverflowException>(() => Quantity.MinValue.Abs());
        Assert.Throws<OverflowException>(() => Quantity.FromDecimal(LedgerDeskConstants.MaxScaledDecimal + 1m));
    }

    [Fact]
    public void ConvertUnit_ScalesUsingExactDecimal_AndRejectsNonPositiveFactor()
    {
        Quantity dozens = Quantity.FromDecimalExact(2.5m, unitDecimalPlaces: 2);
        Quantity pieces = dozens.ConvertUnit(12m, targetUnitDecimalPlaces: 0);

        Assert.Equal(Quantity.FromDecimalExact(30m, unitDecimalPlaces: 0), pieces);
        Assert.Equal("30", pieces.Format(0, CultureInfo.InvariantCulture));

        Quantity kg = Quantity.FromDecimalExact(1.25m, unitDecimalPlaces: 3);
        Quantity grams = kg.ConvertUnit(1000m, targetUnitDecimalPlaces: 0);
        Assert.Equal(Quantity.FromDecimalExact(1250m, unitDecimalPlaces: 0), grams);

        Assert.Throws<ArgumentOutOfRangeException>(() => kg.ConvertUnit(0m));
        Assert.Throws<ArgumentOutOfRangeException>(() => kg.ConvertUnit(-10m));
        Assert.Throws<OverflowException>(() => Quantity.MaxValue.ConvertUnit(2m));
    }
}

