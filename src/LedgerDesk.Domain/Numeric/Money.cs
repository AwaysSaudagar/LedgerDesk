using System.Globalization;
using LedgerDesk.Domain.Common;

namespace LedgerDesk.Domain.Numeric;

/// <summary>
/// Immutable monetary value object persisted as a signed 64-bit integer scaled by 10,000
/// (1 storage tick = 0.0001 currency units; NUM-SPEC-7.5.2 §1–§3).
/// All arithmetic uses checked integer and exact <see cref="decimal"/> operations.
/// No implicit conversions exist to prevent hidden rounding or precision loss.
/// </summary>
public readonly record struct Money : IComparable<Money>, IComparable
{
    public static readonly Money Zero = new(0L);
    public static readonly Money OneTick = new(1L);
    public static readonly Money MinValue = new(long.MinValue);
    public static readonly Money MaxValue = new(long.MaxValue);

    private Money(long scaledValue)
    {
        ScaledValue = scaledValue;
    }

    /// <summary>Canonical signed 64-bit value scaled by <see cref="LedgerDeskConstants.MoneyScale"/> (10,000).</summary>
    public long ScaledValue { get; }

    public bool IsZero => ScaledValue == 0L;

    public bool IsPositive => ScaledValue > 0L;

    public bool IsNegative => ScaledValue < 0L;

    /// <summary>Creates a <see cref="Money"/> directly from a persisted 10,000-scaled integer.</summary>
    public static Money FromScaled(long scaledValue) => new(scaledValue);

    /// <summary>
    /// Converts a <see cref="decimal"/> currency amount to 10,000-scaled <see cref="Money"/>
    /// using an explicit <see cref="RoundingMode"/>. Throws <see cref="OverflowException"/> if out of Int64 range.
    /// </summary>
    public static Money FromDecimal(decimal amount, RoundingMode roundingMode = RoundingMode.AwayFromZero)
    {
        decimal scaled = amount * LedgerDeskConstants.MoneyScale;
        long ticks = NumericRounding.RoundToInt64(scaled, roundingMode);
        return new Money(ticks);
    }

    /// <summary>
    /// Converts a <see cref="decimal"/> currency amount to <see cref="Money"/> only if it has at most
    /// 4 decimal places (zero rounding loss). Throws <see cref="ArgumentOutOfRangeException"/> if finer precision is supplied.
    /// </summary>
    public static Money FromDecimalExact(decimal amount)
    {
        decimal scaled = amount * LedgerDeskConstants.MoneyScale;
        if (scaled != decimal.Truncate(scaled))
        {
            throw new ArgumentOutOfRangeException(
                nameof(amount),
                amount,
                $"Monetary value exceeds canonical {LedgerDeskConstants.CanonicalScaleDecimals}-decimal storage precision without explicit rounding.");
        }

        return new Money(checked((long)scaled));
    }

    /// <summary>Converts to an exact <see cref="decimal"/> representation.</summary>
    public decimal ToDecimal() => ScaledValue / (decimal)LedgerDeskConstants.MoneyScale;

    /// <summary>Returns the absolute value using checked arithmetic. Throws <see cref="OverflowException"/> for <see cref="MinValue"/>.</summary>
    public Money Abs() => ScaledValue < 0L ? Negate() : this;

    /// <summary>Returns the checked arithmetic negation. Throws <see cref="OverflowException"/> for <see cref="MinValue"/>.</summary>
    public Money Negate() => new(checked(-ScaledValue));

    /// <summary>Adds another <see cref="Money"/> using checked Int64 arithmetic.</summary>
    public Money Add(Money other) => new(checked(ScaledValue + other.ScaledValue));

    /// <summary>Subtracts another <see cref="Money"/> using checked Int64 arithmetic.</summary>
    public Money Subtract(Money other) => new(checked(ScaledValue - other.ScaledValue));

    /// <summary>
    /// Multiplies this unit monetary amount by a <see cref="Quantity"/> using exact <see cref="decimal"/>
    /// intermediate arithmetic per NUM-SPEC-7.5.2 §2.2.
    /// </summary>
    public Money MultiplyBy(Quantity quantity, RoundingMode roundingMode = RoundingMode.AwayFromZero)
    {
        decimal productTicks = ((decimal)ScaledValue * quantity.ScaledValue) / LedgerDeskConstants.QuantityScale;
        long roundedTicks = NumericRounding.RoundToInt64(productTicks, roundingMode);
        return new Money(roundedTicks);
    }

    /// <summary>
    /// Rounds this monetary amount to the specified decimal precision (<c>0..4</c>) using an explicit <see cref="RoundingMode"/>.
    /// </summary>
    public Money RoundTo(int decimalPlaces, RoundingMode roundingMode = RoundingMode.AwayFromZero)
    {
        NumericRounding.ValidateDecimalPlaces(decimalPlaces);
        decimal rounded = NumericRounding.Round(ToDecimal(), decimalPlaces, roundingMode);
        return FromDecimalExact(rounded);
    }

    /// <summary>
    /// Checks whether this amount is within an explicit integer tick tolerance in the authoritative range
    /// <c>0..10</c> ticks (<see cref="LedgerDeskConstants.DefaultSettlementToleranceTicks"/> to
    /// <see cref="LedgerDeskConstants.MaxSettlementToleranceTicks"/>) of <paramref name="other"/>
    /// without risk of Int64 subtraction overflow (NUM-SPEC-7.5.2 §6).
    /// </summary>
    public bool IsWithinTicks(Money other, long toleranceTicks)
    {
        if (toleranceTicks is < LedgerDeskConstants.DefaultSettlementToleranceTicks or > LedgerDeskConstants.MaxSettlementToleranceTicks)
        {
            throw new ArgumentOutOfRangeException(
                nameof(toleranceTicks),
                toleranceTicks,
                $"Settlement tolerance ticks must be between {LedgerDeskConstants.DefaultSettlementToleranceTicks} and {LedgerDeskConstants.MaxSettlementToleranceTicks}.");
        }

        decimal diff = Math.Abs((decimal)ScaledValue - other.ScaledValue);
        return diff <= toleranceTicks;
    }

    /// <summary>
    /// Accumulates a sequence of <see cref="Money"/> values in exact <see cref="decimal"/> precision
    /// and converts back via checked Int64 conversion (NUM-SPEC-7.5.2 §2.3).
    /// </summary>
    public static Money Sum(IEnumerable<Money> values)
    {
        Guard.NotNull(values);

        decimal totalTicks = 0m;
        foreach (Money value in values)
        {
            totalTicks += value.ScaledValue;
        }

        return new Money(checked((long)totalTicks));
    }

    /// <summary>
    /// Formats the monetary amount for UI/report display using a validated display scale (<c>0..4</c>).
    /// Display formatting never modifies the persisted <see cref="ScaledValue"/>.
    /// </summary>
    public string Format(
        int displayScale = LedgerDeskConstants.DefaultCurrencyDisplayScale,
        string? currencySymbol = null,
        IFormatProvider? formatProvider = null)
    {
        NumericRounding.ValidateDecimalPlaces(displayScale, nameof(displayScale));
        IFormatProvider provider = formatProvider ?? CultureInfo.InvariantCulture;
        string numeric = ToDecimal().ToString($"N{displayScale}", provider);
        return string.IsNullOrEmpty(currencySymbol) ? numeric : $"{currencySymbol}{numeric}";
    }

    public int CompareTo(Money other) => ScaledValue.CompareTo(other.ScaledValue);

    public int CompareTo(object? obj)
    {
        if (obj is null)
        {
            return 1;
        }

        return obj is Money other
            ? CompareTo(other)
            : throw new ArgumentException($"Object must be of type {nameof(Money)}.", nameof(obj));
    }

    public override string ToString() => ToDecimal().ToString("0.0000", CultureInfo.InvariantCulture);

    public static Money operator +(Money value) => value;

    public static Money operator -(Money value) => value.Negate();

    public static Money operator +(Money left, Money right) => left.Add(right);

    public static Money operator -(Money left, Money right) => left.Subtract(right);

    public static bool operator <(Money left, Money right) => left.ScaledValue < right.ScaledValue;

    public static bool operator <=(Money left, Money right) => left.ScaledValue <= right.ScaledValue;

    public static bool operator >(Money left, Money right) => left.ScaledValue > right.ScaledValue;

    public static bool operator >=(Money left, Money right) => left.ScaledValue >= right.ScaledValue;
}

