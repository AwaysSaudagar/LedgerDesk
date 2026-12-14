namespace LedgerDesk.Domain.Numeric;

/// <summary>
/// Explicit rounding modes supported by LedgerDesk value objects and rounding boundaries (NUM-SPEC-7.5.2 §4).
/// </summary>
public enum RoundingMode
{
    /// <summary>Midpoint values round away from zero (default v1 commercial invoicing convention).</summary>
    AwayFromZero = 0,

    /// <summary>Midpoint values round to the nearest even digit (banker's rounding).</summary>
    ToEven = 1,

    /// <summary>Rounds downward toward negative infinity.</summary>
    Floor = 2,

    /// <summary>Rounds upward toward positive infinity.</summary>
    Ceiling = 3
}

