using LedgerDesk.Domain.Common;

namespace LedgerDesk.Calculations.Scaling;

/// <summary>
/// Pure, checked decimal-to-scaled-Int64 conversion helpers (scale = 10,000).
/// No floating-point arithmetic, I/O, or system-clock calls are permitted in this assembly.
/// </summary>
public static class ScaleConverter
{
    public static long ToMoneyScaled(decimal amount, MidpointRounding rounding = MidpointRounding.AwayFromZero)
    {
        decimal scaled = decimal.Round(amount * LedgerDeskConstants.MoneyScale, 0, rounding);
        return checked((long)scaled);
    }

    public static decimal FromMoneyScaled(long scaledAmount)
    {
        return scaledAmount / (decimal)LedgerDeskConstants.MoneyScale;
    }
}

