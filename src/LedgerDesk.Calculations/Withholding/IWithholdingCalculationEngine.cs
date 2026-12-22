using LedgerDesk.Calculations.Contracts;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Calculations.Withholding;

/// <summary>
/// Pure, deterministic event-date TDS/TCS statutory evaluation engine
/// (<c>TAX-SPEC-7.5.3 §4–§5, §7</c>; <c>DEC-M227-01</c> through <c>DEC-M227-06</c>).
/// Contains zero hardcoded statutory rate catalogs and makes no statutory filing compliance claims (<c>TAX-GATE-01</c>).
/// </summary>
public interface IWithholdingCalculationEngine
{
    /// <summary>
    /// Resolves the statutory regime strictly from <paramref name="withholdingRecognitionDate"/>
    /// (<c>&lt;= 2026-03-31</c> → <see cref="StatutoryRegime.ItAct1961"/>;
    /// <c>&gt;= 2026-04-01</c> → <see cref="StatutoryRegime.ItAct2025"/>).
    /// </summary>
    StatutoryRegime ResolveStatutoryRegime(DateOnly withholdingRecognitionDate);

    /// <summary>
    /// Resolves the statutory recognition date from explicit statutory trigger legs without ever falling back
    /// to <c>DocumentDate</c> or <c>PostingDate</c>. Returns <c>null</c> only when a cash-only trigger
    /// (<c>PaymentOnly</c> / <c>ReceiptOnly</c>) has no <paramref name="paymentOrReceiptDate"/>.
    /// </summary>
    DateOnly? ResolveRecognitionDate(
        WithholdingTriggerEventType triggerEventType,
        DateOnly? statutoryCreditOrDebitDate,
        DateOnly? paymentOrReceiptDate,
        DateOnly? periodEndDate = null);

    /// <summary>
    /// Computes the government remittance due date from <paramref name="recognitionDate"/> and
    /// <paramref name="depositCategory"/>, flagging March <c>IT_ACT_2025</c> TCS as provisional (<c>UQ-TAX-05</c>).
    /// </summary>
    WithholdingDepositDueDateResult CalculateDepositDueDate(
        WithholdingTaxKind taxKind,
        DateOnly recognitionDate,
        WithholdingDepositCategory depositCategory = WithholdingDepositCategory.StandardNonGovernment);

    /// <summary>
    /// Builds the deterministic <c>recognition_idempotency_key</c> matching <c>TAX-SPEC-7.5.3 §4.2 #4</c> (<c>TAX-04</c>).
    /// </summary>
    string BuildRecognitionIdempotencyKey(
        WithholdingRecognitionUnit unit,
        WithholdingTaxKind taxKind,
        long withholdingRuleId);

    /// <summary>
    /// Rounds an exact <see cref="decimal"/> withholding tax amount according to <paramref name="roundingMethod"/>
    /// (including statutory <see cref="WithholdingRoundingMethod.Section288BNearestTen"/>).
    /// </summary>
    Money RoundWithholdingTax(
        decimal exactTaxAmount,
        WithholdingRoundingMethod roundingMethod,
        int currencyDisplayScale = LedgerDeskConstants.DefaultCurrencyDisplayScale);

    /// <summary>
    /// Selects the single applicable withholding rule using strict ordered filtering:
    /// PAN validation → identity → eligibility → regime/effective window → Superseded exclusion →
    /// ambiguity &amp; highest version → governance approval gate (fail closed) → surcharge/cess guard.
    /// </summary>
    WithholdingRuleSnapshot ResolveApplicableRule(WithholdingRuleSelectionRequest request);

    /// <summary>
    /// Evaluates event-date TDS/TCS recognition, thresholds, duplicate-withholding protection,
    /// rounding, due dates, and idempotency keys.
    /// </summary>
    WithholdingEvaluationOutcome Evaluate(WithholdingEvaluationRequest request);

    /// <summary>
    /// Produces an immutable append-only reversal descriptor for a posted withholding event (<c>TAX-03</c>).
    /// </summary>
    WithholdingReversalResult EvaluateReversal(
        WithholdingPostedEventSnapshot originalEvent,
        DateOnly reversalDate,
        bool isAlreadyReversed = false);
}

