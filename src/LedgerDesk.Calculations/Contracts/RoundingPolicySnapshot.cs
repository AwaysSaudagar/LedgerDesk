using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Calculations.Contracts;

/// <summary>
/// Immutable rounding policy snapshot persisted per voucher so historical calculations
/// reproduce deterministically even after company configuration changes (<c>NUM-SPEC-7.5.2 §4 &amp; §6</c>).
/// </summary>
public sealed record RoundingPolicySnapshot
{
    private static readonly long[] AllowedMajorIncrementsScaled =
    [
        Money.FromDecimalExact(1m).ScaledValue,
        Money.FromDecimalExact(5m).ScaledValue,
        Money.FromDecimalExact(10m).ScaledValue,
        Money.FromDecimalExact(50m).ScaledValue,
        Money.FromDecimalExact(100m).ScaledValue,
        Money.FromDecimalExact(1_000m).ScaledValue
    ];

    public static readonly RoundingPolicySnapshot DefaultInr = new(
        CurrencyDisplayScale: LedgerDeskConstants.DefaultCurrencyDisplayScale,
        LineDiscountRounding: RoundingMode.AwayFromZero,
        LineTaxRounding: RoundingMode.AwayFromZero,
        ChargeRounding: RoundingMode.AwayFromZero,
        InvoiceRoundOffMode: InvoiceRoundOffMode.Nearest,
        InvoiceRoundOffIncrement: Money.FromDecimalExact(1m),
        SettlementToleranceTicks: LedgerDeskConstants.DefaultSettlementToleranceTicks);

    public RoundingPolicySnapshot(
        int CurrencyDisplayScale,
        RoundingMode LineDiscountRounding,
        RoundingMode LineTaxRounding,
        RoundingMode ChargeRounding,
        InvoiceRoundOffMode InvoiceRoundOffMode,
        Money InvoiceRoundOffIncrement,
        long SettlementToleranceTicks = LedgerDeskConstants.DefaultSettlementToleranceTicks)
    {
        NumericRounding.ValidateDecimalPlaces(CurrencyDisplayScale, nameof(CurrencyDisplayScale));

        if (!Enum.IsDefined(LineDiscountRounding))
        {
            throw new ArgumentOutOfRangeException(nameof(LineDiscountRounding), LineDiscountRounding, "Invalid line discount rounding mode.");
        }

        if (!Enum.IsDefined(LineTaxRounding))
        {
            throw new ArgumentOutOfRangeException(nameof(LineTaxRounding), LineTaxRounding, "Invalid line tax rounding mode.");
        }

        if (!Enum.IsDefined(ChargeRounding))
        {
            throw new ArgumentOutOfRangeException(nameof(ChargeRounding), ChargeRounding, "Invalid charge rounding mode.");
        }

        if (!Enum.IsDefined(InvoiceRoundOffMode))
        {
            throw new ArgumentOutOfRangeException(nameof(InvoiceRoundOffMode), InvoiceRoundOffMode, "Invalid invoice round-off mode.");
        }

        if (InvoiceRoundOffMode == InvoiceRoundOffMode.Disabled)
        {
            if (!InvoiceRoundOffIncrement.IsZero)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(InvoiceRoundOffIncrement),
                    InvoiceRoundOffIncrement,
                    "InvoiceRoundOffIncrement must be zero when InvoiceRoundOffMode is Disabled.");
            }
        }
        else if (!AllowedMajorIncrementsScaled.Contains(InvoiceRoundOffIncrement.ScaledValue))
        {
            throw new ArgumentOutOfRangeException(
                nameof(InvoiceRoundOffIncrement),
                InvoiceRoundOffIncrement,
                "Enabled InvoiceRoundOffIncrement must be one of the authoritative major increments: 1, 5, 10, 50, 100, or 1000.");
        }

        if (SettlementToleranceTicks is < LedgerDeskConstants.DefaultSettlementToleranceTicks or > LedgerDeskConstants.MaxSettlementToleranceTicks)
        {
            throw new ArgumentOutOfRangeException(
                nameof(SettlementToleranceTicks),
                SettlementToleranceTicks,
                $"Settlement tolerance ticks must be between {LedgerDeskConstants.DefaultSettlementToleranceTicks} and {LedgerDeskConstants.MaxSettlementToleranceTicks}.");
        }

        this.CurrencyDisplayScale = CurrencyDisplayScale;
        this.LineDiscountRounding = LineDiscountRounding;
        this.LineTaxRounding = LineTaxRounding;
        this.ChargeRounding = ChargeRounding;
        this.InvoiceRoundOffMode = InvoiceRoundOffMode;
        this.InvoiceRoundOffIncrement = InvoiceRoundOffIncrement;
        this.SettlementToleranceTicks = SettlementToleranceTicks;
    }

    public int CurrencyDisplayScale { get; }

    public RoundingMode LineDiscountRounding { get; }

    public RoundingMode LineTaxRounding { get; }

    public RoundingMode ChargeRounding { get; }

    public InvoiceRoundOffMode InvoiceRoundOffMode { get; }

    public Money InvoiceRoundOffIncrement { get; }

    public long SettlementToleranceTicks { get; }
}

