using LedgerDesk.Calculations.Contracts;
using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Calculations.Rounding;

/// <summary>
/// Centralized, deterministic rounding policy engine driven by <see cref="RoundingPolicySnapshot"/>.
/// Implements Contexts 1, 2, 3, 4, 6, 7, and 8 of <c>NUM-SPEC-7.5.2 §4</c>.
/// Context 5 (multi-item largest-remainder freight allocation) is intentionally reserved for M2.2.3.
/// </summary>
public interface IRoundingPolicyEngine
{
    // Context 1 — Line-level discount
    Money CalculateLineDiscount(Money grossAmount, PercentageRate discountRate, RoundingPolicySnapshot policy);

    Money RoundLineDiscount(decimal exactDiscountAmount, RoundingPolicySnapshot policy);

    // Context 2 — Line-level GST component rounding (no statutory rates or full GST engine)
    Money RoundLineTaxComponent(decimal exactTaxComponent, RoundingPolicySnapshot policy);

    Money CalculateLineTaxComponent(Money taxableBase, PercentageRate componentRate, RoundingPolicySnapshot policy);

    TaxAmount RoundIntraStateLineTax(
        decimal exactCgst,
        decimal exactSgst,
        decimal exactCess,
        decimal exactAdditionalCess,
        RoundingPolicySnapshot policy);

    TaxAmount RoundInterStateLineTax(
        decimal exactIgst,
        decimal exactCess,
        decimal exactAdditionalCess,
        RoundingPolicySnapshot policy);

    // Context 3 — Voucher tax aggregation (exact sum, zero second rounding)
    TaxAmount AggregateTaxesExactly(IEnumerable<TaxAmount> lineTaxes, IEnumerable<TaxAmount>? chargeTaxes = null);

    TaxAmount AggregateVoucherTaxesExactly(
        IReadOnlyList<TaxableLineResult> lines,
        IReadOnlyList<VoucherChargeResult>? charges = null);

    // Context 4 — Additional charges (separate from Context 5 multi-item allocation)
    Money RoundChargeAmount(decimal exactChargeAmount, RoundingPolicySnapshot policy);

    Money CalculateChargeTaxComponent(Money chargeTaxableAmount, PercentageRate componentRate, RoundingPolicySnapshot policy);

    TaxAmount RoundIntraStateChargeTax(
        decimal exactCgst,
        decimal exactSgst,
        decimal exactCess,
        decimal exactAdditionalCess,
        RoundingPolicySnapshot policy);

    TaxAmount RoundInterStateChargeTax(
        decimal exactIgst,
        decimal exactCess,
        decimal exactAdditionalCess,
        RoundingPolicySnapshot policy);

    // Context 6 — Final invoice round-off (Disabled, Nearest, Floor, Ceiling)
    InvoiceRoundOffResult ApplyInvoiceRoundOff(Money preRoundTotal, RoundingPolicySnapshot policy);

    // Context 7 — General Ledger posting (zero rounding, exact 0-tick balance check)
    Money PreserveExactPostingAmount(Money persistedAmount);

    bool IsJournalBalancedExactly(IEnumerable<Money> debits, IEnumerable<Money> credits);

    // Context 8 — Report and UI display formatting (non-mutating)
    string FormatForDisplay(
        Money amount,
        RoundingPolicySnapshot policy,
        string? currencySymbol = null,
        IFormatProvider? formatProvider = null);
}

