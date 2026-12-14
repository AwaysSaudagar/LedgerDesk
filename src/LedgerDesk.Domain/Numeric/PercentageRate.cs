using System.Globalization;
using LedgerDesk.Domain.Common;

namespace LedgerDesk.Domain.Numeric;

/// <summary>
/// Immutable non-negative percentage rate persisted as a signed 64-bit integer scaled by 10,000
/// (e.g., <c>18.00% = 180,000</c>; <c>0.25% = 2,500</c>; NUM-SPEC-7.5.2 §1 &amp; §2.1).
/// Explicitly distinct from true basis points (<c>18.00% = 1,800 bps</c>).
/// </summary>
public readonly record struct PercentageRate : IComparable<PercentageRate>, IComparable
{
    public static readonly PercentageRate Zero = new(0L);
    public static readonly PercentageRate OneHundredPercent = new(100L * LedgerDeskConstants.RateScale);
    public static readonly PercentageRate MaxValue = new(long.MaxValue);

    private PercentageRate(long scaledValue)
    {
        ScaledValue = scaledValue;
    }

    /// <summary>Canonical non-negative value equal to <c>percent * 10,000</c>.</summary>
    public long ScaledValue { get; }

    public bool IsZero => ScaledValue == 0L;

    /// <summary>Creates a <see cref="PercentageRate"/> directly from a persisted non-negative <c>*_percentage_scaled</c> integer.</summary>
    public static PercentageRate FromScaled(long scaledValue)
    {
        if (scaledValue < 0L)
        {
            throw new ArgumentOutOfRangeException(
                nameof(scaledValue),
                scaledValue,
                "Percentage rate cannot be negative.");
        }

        return new PercentageRate(scaledValue);
    }

    /// <summary>
    /// Converts a non-negative percentage value (e.g., <c>18m</c> for 18%) to <see cref="PercentageRate"/>
    /// using an explicit <see cref="RoundingMode"/>.
    /// </summary>
    public static PercentageRate FromPercent(decimal percent, RoundingMode roundingMode = RoundingMode.AwayFromZero)
    {
        if (percent < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(percent), percent, "Percentage rate cannot be negative.");
        }

        decimal scaled = percent * LedgerDeskConstants.RateScale;
        long ticks = NumericRounding.RoundToInt64(scaled, roundingMode);
        return FromScaled(ticks);
    }

    /// <summary>
    /// Converts a non-negative percentage value only if it fits within 4 decimal places without rounding loss.
    /// </summary>
    public static PercentageRate FromPercentExact(decimal percent)
    {
        if (percent < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(percent), percent, "Percentage rate cannot be negative.");
        }

        decimal scaled = percent * LedgerDeskConstants.RateScale;
        if (scaled != decimal.Truncate(scaled))
        {
            throw new ArgumentOutOfRangeException(
                nameof(percent),
                percent,
                $"Percentage rate exceeds canonical {LedgerDeskConstants.CanonicalScaleDecimals}-decimal storage precision without explicit rounding.");
        }

        return FromScaled(checked((long)scaled));
    }

    /// <summary>
    /// Converts a non-negative percentage bounded by an explicit upper limit (default <c>100%</c>, e.g., for discounts or TDS).
    /// </summary>
    public static PercentageRate FromBoundedPercent(
        decimal percent,
        decimal maxPercent = 100m,
        RoundingMode roundingMode = RoundingMode.AwayFromZero)
    {
        if (maxPercent < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPercent), maxPercent, "Maximum percent must be non-negative.");
        }

        if (percent < 0m || percent > maxPercent)
        {
            throw new ArgumentOutOfRangeException(
                nameof(percent),
                percent,
                $"Percentage rate must be between 0% and {maxPercent}%.");
        }

        return FromPercent(percent, roundingMode);
    }

    /// <summary>
    /// Converts true basis points (<c>18% = 1,800 bps</c>) into canonical <see cref="PercentageRate"/> (<c>180,000</c>).
    /// </summary>
    public static PercentageRate FromBasisPoints(long basisPoints)
    {
        if (basisPoints < 0L)
        {
            throw new ArgumentOutOfRangeException(nameof(basisPoints), basisPoints, "Basis points cannot be negative.");
        }

        long scaled = checked(basisPoints * LedgerDeskConstants.PercentageTicksPerBasisPoint);
        return new PercentageRate(scaled);
    }

    /// <summary>Returns the exact percentage value (e.g., <c>180,000 -> 18.0000m</c>).</summary>
    public decimal ToPercent() => ScaledValue / (decimal)LedgerDeskConstants.RateScale;

    /// <summary>Returns the exact fractional multiplier (e.g., <c>18% -> 0.18m</c>).</summary>
    public decimal ToFraction() => ScaledValue / LedgerDeskConstants.PercentageDivisor;

    /// <summary>Returns the equivalent true basis points as an exact decimal (e.g., <c>18% -> 1800m</c>).</summary>
    public decimal ToBasisPointsDecimal() => ScaledValue / (decimal)LedgerDeskConstants.PercentageTicksPerBasisPoint;

    /// <summary>
    /// Returns true basis points as an integer only when exact (zero fractional basis points).
    /// Throws <see cref="InvalidOperationException"/> if the rate contains sub-basis-point precision.
    /// </summary>
    public long ToBasisPointsExact()
    {
        if (ScaledValue % LedgerDeskConstants.PercentageTicksPerBasisPoint != 0L)
        {
            throw new InvalidOperationException(
                $"Percentage rate {ToPercent()}% cannot be represented as an exact integer number of basis points.");
        }

        return ScaledValue / LedgerDeskConstants.PercentageTicksPerBasisPoint;
    }

    /// <summary>
    /// Applies this percentage rate to <paramref name="amount"/> per NUM-SPEC-7.5.2 §2.1:
    /// <c>Round((decimal)amount.ScaledValue * (decimal)ScaledValue / 1,000,000m)</c>.
    /// </summary>
    public Money ApplyTo(Money amount, RoundingMode roundingMode = RoundingMode.AwayFromZero)
    {
        decimal resultTicks = ((decimal)amount.ScaledValue * ScaledValue) / LedgerDeskConstants.PercentageDivisor;
        long roundedTicks = NumericRounding.RoundToInt64(resultTicks, roundingMode);
        return Money.FromScaled(roundedTicks);
    }

    /// <summary>
    /// Applies this percentage rate to <paramref name="amount"/> and rounds the resulting monetary value
    /// to the specified <paramref name="resultDecimalPlaces"/> (<c>0..4</c>) using <paramref name="roundingMode"/>.
    /// </summary>
    public Money ApplyTo(
        Money amount,
        int resultDecimalPlaces,
        RoundingMode roundingMode = RoundingMode.AwayFromZero)
    {
        NumericRounding.ValidateDecimalPlaces(resultDecimalPlaces, nameof(resultDecimalPlaces));
        decimal exactCurrency = (amount.ToDecimal() * ScaledValue) / LedgerDeskConstants.PercentageDivisor;
        decimal rounded = NumericRounding.Round(exactCurrency, resultDecimalPlaces, roundingMode);
        return Money.FromDecimalExact(rounded);
    }

    /// <summary>Adds two rates using checked Int64 arithmetic.</summary>
    public PercentageRate Add(PercentageRate other) => new(checked(ScaledValue + other.ScaledValue));

    /// <summary>Subtracts <paramref name="other"/> using checked arithmetic; rejects negative results.</summary>
    public PercentageRate Subtract(PercentageRate other)
    {
        long diff = checked(ScaledValue - other.ScaledValue);
        if (diff < 0L)
        {
            throw new ArgumentOutOfRangeException(
                nameof(other),
                other,
                "Subtracting a larger percentage rate would produce an invalid negative rate.");
        }

        return new PercentageRate(diff);
    }

    /// <summary>Formats the percentage for display (e.g., <c>18.00%</c>).</summary>
    public string Format(int decimalPlaces = 2, IFormatProvider? formatProvider = null)
    {
        NumericRounding.ValidateDecimalPlaces(decimalPlaces, nameof(decimalPlaces));
        return $"{ToPercent().ToString($"F{decimalPlaces}", formatProvider ?? CultureInfo.InvariantCulture)}%";
    }

    public int CompareTo(PercentageRate other) => ScaledValue.CompareTo(other.ScaledValue);

    public int CompareTo(object? obj)
    {
        if (obj is null)
        {
            return 1;
        }

        return obj is PercentageRate other
            ? CompareTo(other)
            : throw new ArgumentException($"Object must be of type {nameof(PercentageRate)}.", nameof(obj));
    }

    public override string ToString() => $"{ToPercent().ToString("0.0000", CultureInfo.InvariantCulture)}%";

    public static PercentageRate operator +(PercentageRate left, PercentageRate right) => left.Add(right);

    public static PercentageRate operator -(PercentageRate left, PercentageRate right) => left.Subtract(right);

    public static bool operator <(PercentageRate left, PercentageRate right) => left.ScaledValue < right.ScaledValue;

    public static bool operator <=(PercentageRate left, PercentageRate right) => left.ScaledValue <= right.ScaledValue;

    public static bool operator >(PercentageRate left, PercentageRate right) => left.ScaledValue > right.ScaledValue;

    public static bool operator >=(PercentageRate left, PercentageRate right) => left.ScaledValue >= right.ScaledValue;
}

