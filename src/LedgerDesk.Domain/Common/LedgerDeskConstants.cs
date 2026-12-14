namespace LedgerDesk.Domain.Common;

/// <summary>
/// Canonical integer-scaling constants defined by the LedgerDesk numeric specification.
/// Monetary, quantity, and percentage-rate persistence always use signed 64-bit integers.
/// </summary>
public static class LedgerDeskConstants
{
    public const string ApplicationName = "LedgerDesk";
    public const long MoneyScale = 10_000L;
    public const long QuantityScale = 10_000L;
    public const long RateScale = 10_000L;
}

