using System.Globalization;

namespace LedgerDesk.Domain.Numeric;

/// <summary>
/// Immutable GST &amp; Cess tax breakdown tuple (<c>Cgst</c>, <c>Sgst</c>, <c>Igst</c>, <c>Cess</c>, <c>AdditionalCess</c>)
/// defined by NUM-SPEC-7.5.2 §3. Enforces non-negative components, intra-state vs. inter-state GST exclusivity,
/// and checked total-tax overflow safety at construction time.
/// </summary>
public readonly record struct TaxAmount : IComparable<TaxAmount>, IComparable
{
    public static readonly TaxAmount Zero = new(Money.Zero, Money.Zero, Money.Zero, Money.Zero, Money.Zero);

    private TaxAmount(Money cgst, Money sgst, Money igst, Money cess, Money additionalCess)
    {
        ValidateComponent(cgst, nameof(cgst));
        ValidateComponent(sgst, nameof(sgst));
        ValidateComponent(igst, nameof(igst));
        ValidateComponent(cess, nameof(cess));
        ValidateComponent(additionalCess, nameof(additionalCess));

        bool hasIntraState = !cgst.IsZero || !sgst.IsZero;
        bool hasInterState = !igst.IsZero;
        if (hasIntraState && hasInterState)
        {
            throw new ArgumentException(
                "A single TaxAmount cannot combine intra-state (CGST/SGST) and inter-state (IGST) components.");
        }

        // Verify checked summation cannot overflow Int64 at construction time
        _ = checked(cgst.ScaledValue + sgst.ScaledValue + igst.ScaledValue + cess.ScaledValue + additionalCess.ScaledValue);

        Cgst = cgst;
        Sgst = sgst;
        Igst = igst;
        Cess = cess;
        AdditionalCess = additionalCess;
    }

    public Money Cgst { get; }

    public Money Sgst { get; }

    public Money Igst { get; }

    public Money Cess { get; }

    public Money AdditionalCess { get; }

    public Money TotalGst => Money.FromScaled(checked(Cgst.ScaledValue + Sgst.ScaledValue + Igst.ScaledValue));

    public Money TotalCess => Money.FromScaled(checked(Cess.ScaledValue + AdditionalCess.ScaledValue));

    public Money TotalTax => Money.FromScaled(checked(TotalGst.ScaledValue + TotalCess.ScaledValue));

    public bool IsZero => TotalTax.IsZero;

    public bool IsIntraState => !Cgst.IsZero || !Sgst.IsZero;

    public bool IsInterState => !Igst.IsZero;

    /// <summary>Creates a validated <see cref="TaxAmount"/> from explicit tax components.</summary>
    public static TaxAmount Create(
        Money cgst,
        Money sgst,
        Money igst,
        Money cess = default,
        Money additionalCess = default) =>
        new(cgst, sgst, igst, cess, additionalCess);

    /// <summary>Creates a validated intra-state (<c>CGST + SGST + optional Cess</c>) tax breakdown.</summary>
    public static TaxAmount ForIntraState(
        Money cgst,
        Money sgst,
        Money cess = default,
        Money additionalCess = default) =>
        new(cgst, sgst, Money.Zero, cess, additionalCess);

    /// <summary>Creates a validated inter-state (<c>IGST + optional Cess</c>) tax breakdown.</summary>
    public static TaxAmount ForInterState(
        Money igst,
        Money cess = default,
        Money additionalCess = default) =>
        new(Money.Zero, Money.Zero, igst, cess, additionalCess);

    /// <summary>Adds two compatible <see cref="TaxAmount"/> instances component-by-component using checked arithmetic.</summary>
    public TaxAmount Add(TaxAmount other) =>
        new(
            Cgst + other.Cgst,
            Sgst + other.Sgst,
            Igst + other.Igst,
            Cess + other.Cess,
            AdditionalCess + other.AdditionalCess);

    /// <summary>Subtracts <paramref name="other"/> component-by-component; rejects negative resulting components.</summary>
    public TaxAmount Subtract(TaxAmount other) =>
        new(
            Cgst - other.Cgst,
            Sgst - other.Sgst,
            Igst - other.Igst,
            Cess - other.Cess,
            AdditionalCess - other.AdditionalCess);

    public int CompareTo(TaxAmount other)
    {
        int cmp = TotalTax.CompareTo(other.TotalTax);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = Cgst.CompareTo(other.Cgst);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = Sgst.CompareTo(other.Sgst);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = Igst.CompareTo(other.Igst);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = Cess.CompareTo(other.Cess);
        return cmp != 0 ? cmp : AdditionalCess.CompareTo(other.AdditionalCess);
    }

    public int CompareTo(object? obj)
    {
        if (obj is null)
        {
            return 1;
        }

        return obj is TaxAmount other
            ? CompareTo(other)
            : throw new ArgumentException($"Object must be of type {nameof(TaxAmount)}.", nameof(obj));
    }

    public string FormatSummary(int displayScale = 2, IFormatProvider? formatProvider = null)
    {
        IFormatProvider provider = formatProvider ?? CultureInfo.InvariantCulture;
        return $"CGST={Cgst.Format(displayScale, formatProvider: provider)}, " +
               $"SGST={Sgst.Format(displayScale, formatProvider: provider)}, " +
               $"IGST={Igst.Format(displayScale, formatProvider: provider)}, " +
               $"Cess={Cess.Format(displayScale, formatProvider: provider)}, " +
               $"AddCess={AdditionalCess.Format(displayScale, formatProvider: provider)}, " +
               $"Total={TotalTax.Format(displayScale, formatProvider: provider)}";
    }

    public override string ToString() => FormatSummary(displayScale: 4, formatProvider: CultureInfo.InvariantCulture);

    public static TaxAmount operator +(TaxAmount left, TaxAmount right) => left.Add(right);

    public static TaxAmount operator -(TaxAmount left, TaxAmount right) => left.Subtract(right);

    public static bool operator <(TaxAmount left, TaxAmount right) => left.CompareTo(right) < 0;

    public static bool operator <=(TaxAmount left, TaxAmount right) => left.CompareTo(right) <= 0;

    public static bool operator >(TaxAmount left, TaxAmount right) => left.CompareTo(right) > 0;

    public static bool operator >=(TaxAmount left, TaxAmount right) => left.CompareTo(right) >= 0;

    private static void ValidateComponent(Money component, string parameterName)
    {
        if (component.IsNegative)
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                component,
                "TaxAmount components cannot be negative.");
        }
    }
}

