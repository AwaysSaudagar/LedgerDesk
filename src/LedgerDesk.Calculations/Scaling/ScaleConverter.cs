using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Calculations.Scaling;

/// <summary>
/// Compatibility helper delegating monetary scaling exclusively to <see cref="Money"/> (NUM-RULE-01 #4).
/// No floating-point arithmetic, I/O, or system-clock calls are permitted in this assembly.
/// </summary>
public static class ScaleConverter
{
    public static long ToMoneyScaled(decimal amount, MidpointRounding rounding = MidpointRounding.AwayFromZero)
    {
        RoundingMode mode = rounding switch
        {
            MidpointRounding.AwayFromZero => RoundingMode.AwayFromZero,
            MidpointRounding.ToEven => RoundingMode.ToEven,
            MidpointRounding.ToNegativeInfinity => RoundingMode.Floor,
            MidpointRounding.ToPositiveInfinity => RoundingMode.Ceiling,
            _ => throw new ArgumentOutOfRangeException(nameof(rounding), rounding, "Unsupported midpoint rounding mode.")
        };

        return Money.FromDecimal(amount, mode).ScaledValue;
    }

    public static decimal FromMoneyScaled(long scaledAmount)
    {
        return Money.FromScaled(scaledAmount).ToDecimal();
    }
}
