using System.Globalization;
using LedgerDesk.Domain.Common;

namespace LedgerDesk.Domain.Numeric;

/// <summary>
/// Immutable quantity value object persisted as a signed 64-bit integer scaled by 10,000
/// (1 storage tick = 0.0001 base units; NUM-SPEC-7.5.2 §1 &amp; §3).
/// Supports fractional quantities constrained to configured unit decimal precision (<c>0..4</c>).
/// </summary>
public readonly record struct Quantity : IComparable<Quantity>, IComparable
{
    public static readonly Quantity Zero = new(0L);
    public static readonly Quantity MinValue = new(long.MinValue);
    public static readonly Quantity MaxValue = new(long.MaxValue);

    private Quantity(long scaledValue)
    {
        ScaledValue = scaledValue;
    }

    /// <summary>Canonical signed 64-bit value scaled by <see cref="LedgerDeskConstants.QuantityScale"/> (10,000).</summary>
    public long ScaledValue { get; }

    public bool IsZero => ScaledValue == 0L;

    public bool IsPositive => ScaledValue > 0L;

    public bool IsNegative => ScaledValue < 0L;

    /// <summary>Creates a <see cref="Quantity"/> directly from a persisted 10,000-scaled integer.</summary>
    public static Quantity FromScaled(long scaledValue) => new(scaledValue);

    /// <summary>
    /// Converts a <see cref="decimal"/> quantity rounded explicitly to <paramref name="unitDecimalPlaces"/> (<c>0..4</c>).
    /// </summary>
    public static Quantity FromDecimal(
        decimal value,
        int unitDecimalPlaces = LedgerDeskConstants.MaxUnitDecimalPlaces,
        RoundingMode roundingMode = RoundingMode.AwayFromZero)
    {
        NumericRounding.ValidateDecimalPlaces(unitDecimalPlaces, nameof(unitDecimalPlaces));
        decimal rounded = NumericRounding.Round(value, unitDecimalPlaces, roundingMode);
        decimal scaled = rounded * LedgerDeskConstants.QuantityScale;
        return new Quantity(checked((long)scaled));
    }

    /// <summary>
    /// Converts a <see cref="decimal"/> quantity only if it fits within <paramref name="unitDecimalPlaces"/>
    /// without rounding loss.
    /// </summary>
    public static Quantity FromDecimalExact(
        decimal value,
        int unitDecimalPlaces = LedgerDeskConstants.MaxUnitDecimalPlaces)
    {
        NumericRounding.ValidateDecimalPlaces(unitDecimalPlaces, nameof(unitDecimalPlaces));
        decimal rounded = NumericRounding.Round(value, unitDecimalPlaces, RoundingMode.AwayFromZero);
        if (value != rounded)
        {
            throw new ArgumentOutOfRangeException(
                nameof(value),
                value,
                $"Quantity exceeds configured unit precision of {unitDecimalPlaces} decimal place(s) without explicit rounding.");
        }

        decimal scaled = value * LedgerDeskConstants.QuantityScale;
        return new Quantity(checked((long)scaled));
    }

    /// <summary>Creates a non-negative (<c>&gt;= 0</c>) quantity, rejecting negative inputs.</summary>
    public static Quantity FromNonNegativeDecimal(
        decimal value,
        int unitDecimalPlaces = LedgerDeskConstants.MaxUnitDecimalPlaces,
        RoundingMode roundingMode = RoundingMode.AwayFromZero)
    {
        if (value < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, "Quantity cannot be negative.");
        }

        return FromDecimal(value, unitDecimalPlaces, roundingMode);
    }

    /// <summary>Creates a strictly positive (<c>&gt; 0</c>) quantity, rejecting zero or negative inputs.</summary>
    public static Quantity FromPositiveDecimal(
        decimal value,
        int unitDecimalPlaces = LedgerDeskConstants.MaxUnitDecimalPlaces,
        RoundingMode roundingMode = RoundingMode.AwayFromZero)
    {
        if (value <= 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, "Quantity must be strictly positive.");
        }

        Quantity result = FromDecimal(value, unitDecimalPlaces, roundingMode);
        if (!result.IsPositive)
        {
            throw new ArgumentOutOfRangeException(
                nameof(value),
                value,
                $"Quantity rounded to zero at {unitDecimalPlaces} decimal place(s).");
        }

        return result;
    }

    /// <summary>Converts to an exact <see cref="decimal"/> representation.</summary>
    public decimal ToDecimal() => ScaledValue / (decimal)LedgerDeskConstants.QuantityScale;

    /// <summary>Returns the checked absolute quantity. Throws <see cref="OverflowException"/> for <see cref="MinValue"/>.</summary>
    public Quantity Abs() => ScaledValue < 0L ? Negate() : this;

    /// <summary>Returns the checked arithmetic negation. Throws <see cref="OverflowException"/> for <see cref="MinValue"/>.</summary>
    public Quantity Negate() => new(checked(-ScaledValue));

    /// <summary>Adds another <see cref="Quantity"/> using checked Int64 arithmetic.</summary>
    public Quantity Add(Quantity other) => new(checked(ScaledValue + other.ScaledValue));

    /// <summary>Subtracts another <see cref="Quantity"/> using checked Int64 arithmetic.</summary>
    public Quantity Subtract(Quantity other) => new(checked(ScaledValue - other.ScaledValue));

    /// <summary>
    /// Converts this quantity to another unit by multiplying with a strictly positive exact <paramref name="conversionFactor"/>.
    /// </summary>
    public Quantity ConvertUnit(
        decimal conversionFactor,
        int targetUnitDecimalPlaces = LedgerDeskConstants.MaxUnitDecimalPlaces,
        RoundingMode roundingMode = RoundingMode.AwayFromZero)
    {
        if (conversionFactor <= 0m)
        {
            throw new ArgumentOutOfRangeException(
                nameof(conversionFactor),
                conversionFactor,
                "Unit conversion factor must be strictly positive.");
        }

        NumericRounding.ValidateDecimalPlaces(targetUnitDecimalPlaces, nameof(targetUnitDecimalPlaces));
        decimal converted = ToDecimal() * conversionFactor;
        return FromDecimal(converted, targetUnitDecimalPlaces, roundingMode);
    }

    /// <summary>Formats the quantity for display using the unit's configured decimal precision (<c>0..4</c>).</summary>
    public string Format(
        int unitDecimalPlaces = LedgerDeskConstants.MaxUnitDecimalPlaces,
        IFormatProvider? formatProvider = null)
    {
        NumericRounding.ValidateDecimalPlaces(unitDecimalPlaces, nameof(unitDecimalPlaces));
        return ToDecimal().ToString($"N{unitDecimalPlaces}", formatProvider ?? CultureInfo.InvariantCulture);
    }

    public int CompareTo(Quantity other) => ScaledValue.CompareTo(other.ScaledValue);

    public int CompareTo(object? obj)
    {
        if (obj is null)
        {
            return 1;
        }

        return obj is Quantity other
            ? CompareTo(other)
            : throw new ArgumentException($"Object must be of type {nameof(Quantity)}.", nameof(obj));
    }

    public override string ToString() => ToDecimal().ToString("0.0000", CultureInfo.InvariantCulture);

    public static Quantity operator +(Quantity value) => value;

    public static Quantity operator -(Quantity value) => value.Negate();

    public static Quantity operator +(Quantity left, Quantity right) => left.Add(right);

    public static Quantity operator -(Quantity left, Quantity right) => left.Subtract(right);

    public static bool operator <(Quantity left, Quantity right) => left.ScaledValue < right.ScaledValue;

    public static bool operator <=(Quantity left, Quantity right) => left.ScaledValue <= right.ScaledValue;

    public static bool operator >(Quantity left, Quantity right) => left.ScaledValue > right.ScaledValue;

    public static bool operator >=(Quantity left, Quantity right) => left.ScaledValue >= right.ScaledValue;
}

