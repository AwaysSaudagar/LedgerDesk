using LedgerDesk.Calculations.Scaling;
using LedgerDesk.Domain.Common;
using Xunit;

namespace LedgerDesk.Calculations.Tests;

public sealed class Milestone1FoundationTests
{
    [Fact]
    public void CanonicalScales_AreAllTenThousand()
    {
        Assert.Equal(10_000L, LedgerDeskConstants.MoneyScale);
        Assert.Equal(10_000L, LedgerDeskConstants.QuantityScale);
        Assert.Equal(10_000L, LedgerDeskConstants.RateScale);
    }

    [Theory]
    [InlineData(0.0, 0L)]
    [InlineData(1.0, 10_000L)]
    [InlineData(100.25, 1_002_500L)]
    [InlineData(-42.1234, -421_234L)]
    public void ScaleConverter_RoundTripsExactFourDecimalValues(decimal input, long expectedScaled)
    {
        long scaled = ScaleConverter.ToMoneyScaled(input);
        Assert.Equal(expectedScaled, scaled);
        Assert.Equal(input, ScaleConverter.FromMoneyScaled(scaled));
    }

    [Fact]
    public void ScaleConverter_UsesMidpointAwayFromZeroByDefault()
    {
        Assert.Equal(1L, ScaleConverter.ToMoneyScaled(0.00005m));
        Assert.Equal(-1L, ScaleConverter.ToMoneyScaled(-0.00005m));
    }
}

