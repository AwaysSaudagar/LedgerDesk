namespace LedgerDesk.Domain.Common;

/// <summary>
/// Canonical integer-scaling constants and numeric boundary limits defined by
/// <c>docs/accounting/numeric-and-rounding-spec.md</c> (NUM-SPEC-7.5.2).
/// Monetary, quantity, and percentage-rate persistence always use signed 64-bit integers.
/// </summary>
public static class LedgerDeskConstants
{
    public const string ApplicationName = "LedgerDesk";

    /// <summary>Canonical fixed scale for monetary values (10^4; 1 tick = 0.0001).</summary>
    public const long MoneyScale = 10_000L;

    /// <summary>Canonical fixed scale for quantities (10^4; 1 tick = 0.0001).</summary>
    public const long QuantityScale = 10_000L;

    /// <summary>Canonical fixed scale for percentage rates (10^4; 18.00% = 180,000).</summary>
    public const long RateScale = 10_000L;

    /// <summary>Divisor applied when multiplying a scaled monetary amount by a scaled percentage rate (100 * RateScale).</summary>
    public const decimal PercentageDivisor = 1_000_000m;

    /// <summary>Scale for true basis points where 18.00% = 1,800 bps (10^2). Distinct from RateScale.</summary>
    public const long BasisPointsScale = 100L;

    /// <summary>Conversion factor from true basis points (10^2) to percentage-scaled ticks (10^4).</summary>
    public const long PercentageTicksPerBasisPoint = RateScale / BasisPointsScale;

    /// <summary>Maximum decimal digits represented natively by the canonical 10,000 scale.</summary>
    public const int CanonicalScaleDecimals = 4;

    /// <summary>Minimum supported currency display decimal places.</summary>
    public const int MinCurrencyDisplayScale = 0;

    /// <summary>Maximum supported currency display decimal places.</summary>
    public const int MaxCurrencyDisplayScale = 4;

    /// <summary>Default currency display decimal places for v1 INR commercial billing.</summary>
    public const int DefaultCurrencyDisplayScale = 2;

    /// <summary>Minimum supported unit decimal precision for quantities.</summary>
    public const int MinUnitDecimalPlaces = 0;

    /// <summary>Maximum supported unit decimal precision for quantities.</summary>
    public const int MaxUnitDecimalPlaces = 4;

    /// <summary>Default exact integer settlement tolerance in storage ticks.</summary>
    public const long DefaultSettlementToleranceTicks = 0L;

    /// <summary>Maximum configurable dust close-out tolerance in integer storage ticks (0.0010).</summary>
    public const long MaxSettlementToleranceTicks = 10L;

    /// <summary>Minimum representable decimal value at scale 10,000 (-922,337,203,685,477.5808).</summary>
    public const decimal MinScaledDecimal = -922_337_203_685_477.5808m;

    /// <summary>Maximum representable decimal value at scale 10,000 (+922,337,203,685,477.5807).</summary>
    public const decimal MaxScaledDecimal = 922_337_203_685_477.5807m;
}
