using LedgerDesk.Domain.Common;

namespace LedgerDesk.Domain.Numeric;

/// <summary>
/// Centralized exact <see cref="decimal"/> rounding helpers.
/// Never uses binary floating-point types (<c>float</c> or <c>double</c>).
/// </summary>
public static class NumericRounding
{
    private static readonly decimal[] PowersOfTen =
    [
        1m,
        10m,
        100m,
        1_000m,
        10_000m
    ];

    public static decimal Round(decimal value, int decimalPlaces, RoundingMode mode)
    {
        ValidateDecimalPlaces(decimalPlaces);

        return mode switch
        {
            RoundingMode.AwayFromZero => decimal.Round(value, decimalPlaces, MidpointRounding.AwayFromZero),
            RoundingMode.ToEven => decimal.Round(value, decimalPlaces, MidpointRounding.ToEven),
            RoundingMode.Floor => RoundDirectional(value, decimalPlaces, roundUp: false),
            RoundingMode.Ceiling => RoundDirectional(value, decimalPlaces, roundUp: true),
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported rounding mode.")
        };
    }

    public static long RoundToInt64(decimal value, RoundingMode mode)
    {
        decimal rounded = Round(value, decimalPlaces: 0, mode);
        return checked((long)rounded);
    }

    public static void ValidateDecimalPlaces(int decimalPlaces, string parameterName = "decimalPlaces")
    {
        if (decimalPlaces is < LedgerDeskConstants.MinUnitDecimalPlaces or > LedgerDeskConstants.MaxUnitDecimalPlaces)
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                decimalPlaces,
                $"Decimal places must be between {LedgerDeskConstants.MinUnitDecimalPlaces} and {LedgerDeskConstants.MaxUnitDecimalPlaces}.");
        }
    }

    private static decimal RoundDirectional(decimal value, int decimalPlaces, bool roundUp)
    {
        decimal factor = PowersOfTen[decimalPlaces];
        decimal shifted = value * factor;
        decimal integral = roundUp ? decimal.Ceiling(shifted) : decimal.Floor(shifted);
        return integral / factor;
    }
}

