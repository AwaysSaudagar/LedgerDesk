using LedgerDesk.Calculations.Contracts;
using LedgerDesk.Calculations.Withholding;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Numeric;
using Xunit;

namespace LedgerDesk.Calculations.Tests.Withholding;

/// <summary>
/// Deterministic unit tests for <see cref="WithholdingCalculationEngine"/>.
/// All rules constructed in this suite are synthetic, non-production test fixtures only (<c>TAX-GATE-01</c>).
/// </summary>
public sealed class WithholdingCalculationEngineTests
{
    private readonly WithholdingCalculationEngine _engine = new();

    private static Money M(decimal amount) => Money.FromDecimalExact(amount);

    private static PercentageRate R(decimal percent) => PercentageRate.FromPercentExact(percent);

    private static readonly DateOnly Fy2526Start = new(2025, 4, 1);
    private static readonly DateOnly Fy2526End = new(2026, 3, 31);
    private static readonly DateOnly Fy2627Start = new(2026, 4, 1);
    private static readonly DateOnly Fy2627End = new(2027, 3, 31);

    private static WithholdingRuleSnapshot CreateSyntheticRule(
        string ruleCode = "SYN_TDS_CONTR",
        StatutoryRegime regime = StatutoryRegime.ItAct2025,
        WithholdingTaxKind taxKind = WithholdingTaxKind.Tds,
        string sectionCode = "SYN-393",
        string nature = "SyntheticContractor",
        DateOnly? effectiveFrom = null,
        DateOnly? effectiveTo = null,
        WithholdingTriggerEventType trigger = WithholdingTriggerEventType.CreditOrPaymentEarlier,
        PanCondition panCondition = PanCondition.ValidPanFurnished,
        WithholdingThresholdType thresholdType = WithholdingThresholdType.None,
        WithholdingAggregationPeriod aggregationPeriod = WithholdingAggregationPeriod.None,
        Money? singleThreshold = null,
        Money? aggregateThreshold = null,
        WithholdingCalculationBase calculationBase = WithholdingCalculationBase.PreTaxTaxableValue,
        decimal ratePercent = 2m,
        WithholdingRoundingMethod roundingMethod = WithholdingRoundingMethod.NearestRupee,
        int ruleVersion = 1,
        WithholdingRuleReviewStatus reviewStatus = WithholdingRuleReviewStatus.ApprovedByCA,
        WithholdingPayerEligibility payerEligibility = WithholdingPayerEligibility.Any,
        WithholdingPayeeEligibility payeeEligibility = WithholdingPayeeEligibility.ResidentAny,
        bool surchargeApplicable = false,
        bool cessApplicable = false) =>
        new(
            RuleCode: ruleCode,
            StatutoryRegime: regime,
            TaxKind: taxKind,
            SectionCode: sectionCode,
            NatureClassification: nature,
            EffectiveFrom: effectiveFrom ?? (regime == StatutoryRegime.ItAct2025 ? new DateOnly(2026, 4, 1) : new DateOnly(2024, 4, 1)),
            EffectiveTo: effectiveTo ?? (regime == StatutoryRegime.ItAct1961 ? new DateOnly(2026, 3, 31) : null),
            TriggerEventType: trigger,
            PanCondition: panCondition,
            ThresholdType: thresholdType,
            AggregationPeriod: aggregationPeriod,
            SingleThreshold: singleThreshold ?? Money.Zero,
            AggregateThreshold: aggregateThreshold ?? Money.Zero,
            CalculationBase: calculationBase,
            Rate: R(ratePercent),
            RoundingMethod: roundingMethod,
            RuleVersion: ruleVersion,
            ReviewStatus: reviewStatus,
            PayerEligibility: payerEligibility,
            PayeeEligibility: payeeEligibility,
            SurchargeApplicable: surchargeApplicable,
            CessApplicable: cessApplicable);

    // =========================================================================
    // 1. Event-Date Contracts, PeriodEndOrPayment & Zero Document/Posting Fallback
    // =========================================================================

    [Fact]
    public void ResolveStatutoryRegime_SplitsStrictlyAt2026April01()
    {
        Assert.Equal(StatutoryRegime.ItAct1961, _engine.ResolveStatutoryRegime(new DateOnly(2026, 3, 31)));
        Assert.Equal(StatutoryRegime.ItAct2025, _engine.ResolveStatutoryRegime(new DateOnly(2026, 4, 1)));
    }

    [Fact]
    public void Evaluate_TstTdsCutover01_DocumentAndPostingDatesNeverOverrideStatutoryTriggerDate()
    {
        // March invoice dated 2026-03-28, credited 2026-04-02, paid 2026-04-10 -> recognition date is 2026-04-02 (IT_ACT_2025).
        WithholdingRuleSnapshot rule1961 = CreateSyntheticRule(ruleCode: "SYN_194C_1961", regime: StatutoryRegime.ItAct1961);
        WithholdingRuleSnapshot rule2025 = CreateSyntheticRule(ruleCode: "SYN_393_2025", regime: StatutoryRegime.ItAct2025);

        WithholdingFinancialYearContext fy2627 = new(Fy2627Start, Fy2627End, Money.Zero, Money.Zero);
        WithholdingRecognitionUnit unit = new(WithholdingRecognitionUnitKind.Voucher, 1001L);

        // Applying IT_ACT_1961 rule on 2026-04-02 credit MUST fail with WithholdingRuleEffectiveDateException.
        WithholdingEvaluationInput invalidRegimeInput = new(
            TaxKind: WithholdingTaxKind.Tds,
            SourceEventKind: WithholdingSourceEventKind.VoucherCredit,
            DocumentDate: new DateOnly(2026, 3, 28),
            PostingDate: new DateOnly(2026, 3, 31),
            StatutoryCreditOrDebitDate: new DateOnly(2026, 4, 2),
            PaymentOrReceiptDate: new DateOnly(2026, 4, 10),
            GrossEventAmount: M(11_800m),
            TaxableBase: M(10_000m),
            AlreadyWithheldBase: Money.Zero,
            PriorFinancialYearAggregateBase: Money.Zero,
            PayeePanStatus: PanStatus.Valid,
            Rule: rule1961);

        Assert.Throws<WithholdingRuleEffectiveDateException>(() =>
            _engine.Evaluate(new WithholdingEvaluationRequest(invalidRegimeInput, fy2627, unit, 10L)));

        // IT_ACT_2025 rule succeeds; varying DocumentDate/PostingDate leaves recognitionDate, regime, and dueDate identical.
        WithholdingEvaluationInput inputA = new(
            WithholdingTaxKind.Tds, WithholdingSourceEventKind.VoucherCredit,
            DocumentDate: new DateOnly(2026, 3, 28), PostingDate: new DateOnly(2026, 4, 3),
            StatutoryCreditOrDebitDate: new DateOnly(2026, 4, 2), PaymentOrReceiptDate: new DateOnly(2026, 4, 10),
            M(11_800m), M(10_000m), Money.Zero, Money.Zero, PanStatus.Valid, rule2025);

        WithholdingEvaluationInput inputB = new(
            WithholdingTaxKind.Tds, WithholdingSourceEventKind.VoucherCredit,
            DocumentDate: new DateOnly(2026, 2, 1), PostingDate: new DateOnly(2026, 4, 25),
            StatutoryCreditOrDebitDate: new DateOnly(2026, 4, 2), PaymentOrReceiptDate: new DateOnly(2026, 4, 10),
            M(11_800m), M(10_000m), Money.Zero, Money.Zero, PanStatus.Valid, rule2025);

        WithholdingEvaluationOutcome outcomeA = _engine.Evaluate(new WithholdingEvaluationRequest(inputA, fy2627, unit, 11L));
        WithholdingEvaluationOutcome outcomeB = _engine.Evaluate(new WithholdingEvaluationRequest(inputB, fy2627, unit, 11L));

        Assert.True(outcomeA.IsTriggerEventMatched);
        Assert.Equal(new DateOnly(2026, 4, 2), outcomeA.RecognitionResult!.WithholdingRecognitionDate);
        Assert.Equal(StatutoryRegime.ItAct2025, outcomeA.RecognitionResult.AppliedRegime);
        Assert.Equal(new DateOnly(2026, 5, 7), outcomeA.RecognitionResult.DepositDueDate);
        Assert.Equal(M(200m), outcomeA.RecognitionResult.WithholdingTaxAmount);
        Assert.Equal(outcomeA.RecognitionResult, outcomeB.RecognitionResult);
    }

    [Fact]
    public void PeriodEndOrPayment_HandlesBothDateOrderingsAndRejectsMissingPeriodEndWithoutFallback()
    {
        WithholdingRuleSnapshot periodRule = CreateSyntheticRule(
            ruleCode: "SYN_TDS_RENT_PE",
            trigger: WithholdingTriggerEventType.PeriodEndOrPayment,
            ratePercent: 5m);
        WithholdingFinancialYearContext fy2627 = new(Fy2627Start, Fy2627End, Money.Zero, Money.Zero);
        WithholdingRecognitionUnit unit = new(WithholdingRecognitionUnitKind.Voucher, 2001L);

        // Ordering 1: PaymentDate (2027-03-20) < PeriodEndDate (2027-03-31) -> picks 2027-03-20.
        Assert.Equal(
            new DateOnly(2027, 3, 20),
            _engine.ResolveRecognitionDate(
                WithholdingTriggerEventType.PeriodEndOrPayment,
                statutoryCreditOrDebitDate: new DateOnly(2027, 3, 1),
                paymentOrReceiptDate: new DateOnly(2027, 3, 20),
                periodEndDate: new DateOnly(2027, 3, 31)));

        // Ordering 2: PeriodEndDate (2027-03-31) < PaymentDate (2027-04-05) -> picks 2027-03-31.
        WithholdingEvaluationInput periodEarlierInput = new(
            WithholdingTaxKind.Tds, WithholdingSourceEventKind.VoucherCredit,
            DocumentDate: new DateOnly(2027, 3, 1), PostingDate: new DateOnly(2027, 3, 15),
            StatutoryCreditOrDebitDate: new DateOnly(2027, 3, 15), PaymentOrReceiptDate: new DateOnly(2027, 4, 5),
            M(60_000m), M(60_000m), Money.Zero, Money.Zero, PanStatus.Valid, periodRule);

        WithholdingEvaluationOutcome periodEarlierOutcome = _engine.Evaluate(new WithholdingEvaluationRequest(
            periodEarlierInput, fy2627, unit, 21L, PeriodEndDate: new DateOnly(2027, 3, 31)));

        Assert.True(periodEarlierOutcome.IsTriggerEventMatched);
        Assert.Equal(new DateOnly(2027, 3, 31), periodEarlierOutcome.RecognitionResult!.WithholdingRecognitionDate);
        Assert.Equal(new DateOnly(2027, 4, 30), periodEarlierOutcome.RecognitionResult.DepositDueDate);

        // PeriodEndDate alone (PaymentOrReceiptDate == null) -> picks PeriodEndDate.
        WithholdingEvaluationInput periodOnlyInput = new(
            WithholdingTaxKind.Tds, WithholdingSourceEventKind.VoucherCredit,
            DocumentDate: new DateOnly(2027, 3, 1), PostingDate: new DateOnly(2027, 3, 15),
            StatutoryCreditOrDebitDate: new DateOnly(2027, 3, 15), PaymentOrReceiptDate: null,
            M(60_000m), M(60_000m), Money.Zero, Money.Zero, PanStatus.Valid, periodRule);

        WithholdingEvaluationOutcome periodOnlyOutcome = _engine.Evaluate(new WithholdingEvaluationRequest(
            periodOnlyInput, fy2627, unit, 21L, PeriodEndDate: new DateOnly(2027, 3, 31)));
        Assert.Equal(new DateOnly(2027, 3, 31), periodOnlyOutcome.RecognitionResult!.WithholdingRecognitionDate);

        // Missing PeriodEndDate on VoucherCredit MUST throw ArgumentException (never falls back to Credit/Document/Posting date!).
        Assert.Throws<ArgumentException>(() => _engine.Evaluate(new WithholdingEvaluationRequest(
            periodOnlyInput, fy2627, unit, 21L, PeriodEndDate: null)));

        // Standalone ResolveRecognitionDate with both PeriodEndDate and PaymentOrReceiptDate null throws ArgumentException.
        Assert.Throws<ArgumentException>(() => _engine.ResolveRecognitionDate(
            WithholdingTriggerEventType.PeriodEndOrPayment,
            statutoryCreditOrDebitDate: new DateOnly(2027, 3, 15),
            paymentOrReceiptDate: null,
            periodEndDate: null));
    }

    [Fact]
    public void MissingRequiredTriggerDatesAndInvalidSourceEventKinds_AreRejectedWithoutFallback()
    {
        WithholdingRuleSnapshot tdsRule = CreateSyntheticRule();
        WithholdingRuleSnapshot tcsRule = CreateSyntheticRule(
            ruleCode: "SYN_TCS_REC", taxKind: WithholdingTaxKind.Tcs, trigger: WithholdingTriggerEventType.ReceiptOnly);
        WithholdingFinancialYearContext fy2627 = new(Fy2627Start, Fy2627End, Money.Zero, Money.Zero);
        WithholdingRecognitionUnit unit = new(WithholdingRecognitionUnitKind.Voucher, 1L);

        // VoucherCredit missing StatutoryCreditOrDebitDate (only PaymentDate present) -> rejected.
        WithholdingEvaluationInput missingCredit = new(
            WithholdingTaxKind.Tds, WithholdingSourceEventKind.VoucherCredit,
            new DateOnly(2026, 4, 1), new DateOnly(2026, 4, 1),
            StatutoryCreditOrDebitDate: null, PaymentOrReceiptDate: new DateOnly(2026, 4, 5),
            M(10_000m), M(10_000m), Money.Zero, Money.Zero, PanStatus.Valid, tdsRule);
        Assert.Throws<ArgumentException>(() => _engine.Evaluate(new WithholdingEvaluationRequest(missingCredit, fy2627, unit, 1L)));

        // AdvancePayment missing PaymentOrReceiptDate (only CreditDate present) -> rejected.
        WithholdingEvaluationInput missingPayment = new(
            WithholdingTaxKind.Tds, WithholdingSourceEventKind.AdvancePayment,
            new DateOnly(2026, 4, 1), new DateOnly(2026, 4, 1),
            StatutoryCreditOrDebitDate: new DateOnly(2026, 4, 5), PaymentOrReceiptDate: null,
            M(10_000m), M(10_000m), Money.Zero, Money.Zero, PanStatus.Valid, tdsRule);
        Assert.Throws<ArgumentException>(() => _engine.Evaluate(new WithholdingEvaluationRequest(missingPayment, fy2627, unit, 1L)));

        // PartialReceipt missing PaymentOrReceiptDate -> rejected.
        WithholdingEvaluationInput missingReceipt = new(
            WithholdingTaxKind.Tcs, WithholdingSourceEventKind.PartialReceipt,
            new DateOnly(2026, 4, 1), new DateOnly(2026, 4, 1),
            StatutoryCreditOrDebitDate: new DateOnly(2026, 4, 5), PaymentOrReceiptDate: null,
            M(10_000m), M(10_000m), Money.Zero, Money.Zero, PanStatus.Valid, tcsRule);
        Assert.Throws<ArgumentException>(() => _engine.Evaluate(new WithholdingEvaluationRequest(missingReceipt, fy2627, unit, 1L)));

        // CreditOrPaymentEarlier with both dates null throws ArgumentException.
        Assert.Throws<ArgumentException>(() => _engine.ResolveRecognitionDate(WithholdingTriggerEventType.CreditOrPaymentEarlier, null, null));

        // Reversal source event cannot be evaluated via Evaluate().
        WithholdingEvaluationInput reversalKind = new(
            WithholdingTaxKind.Tds, WithholdingSourceEventKind.Reversal,
            null, new DateOnly(2026, 4, 5), new DateOnly(2026, 4, 5), null,
            M(10_000m), M(10_000m), Money.Zero, Money.Zero, PanStatus.Valid, tdsRule);
        Assert.Throws<ArgumentOutOfRangeException>(() => _engine.Evaluate(new WithholdingEvaluationRequest(reversalKind, fy2627, unit, 1L)));
    }

    // =========================================================================
    // 2. Non-Triggering Events (DEC-M227-03), TST-TCS-394-01 & TST-TCS-HIST-206C1H
    // =========================================================================

    [Fact]
    public void Evaluate_TstTcs39401AndPaymentOnly_DistinguishesDebitTriggerVsReceiptOnlyNonTrigger()
    {
        WithholdingRuleSnapshot scrapRule = CreateSyntheticRule(
            ruleCode: "SYN_TCS_SCRAP", taxKind: WithholdingTaxKind.Tcs,
            trigger: WithholdingTriggerEventType.DebitOrReceiptEarlier, ratePercent: 1m,
            calculationBase: WithholdingCalculationBase.PostTaxInvoiceTotal);
        WithholdingRuleSnapshot motorVehicleRule = CreateSyntheticRule(
            ruleCode: "SYN_TCS_MOTOR", taxKind: WithholdingTaxKind.Tcs,
            trigger: WithholdingTriggerEventType.ReceiptOnly, ratePercent: 1m,
            calculationBase: WithholdingCalculationBase.PostTaxInvoiceTotal);
        WithholdingRuleSnapshot paymentOnlyTdsRule = CreateSyntheticRule(
            ruleCode: "SYN_TDS_PAYONLY", taxKind: WithholdingTaxKind.Tds,
            trigger: WithholdingTriggerEventType.PaymentOnly, ratePercent: 10m);

        WithholdingFinancialYearContext fy2627 = new(Fy2627Start, Fy2627End, Money.Zero, Money.Zero);

        // Scrap DebitOrReceiptEarlier triggers on invoice debit 2026-04-10 (due 2026-05-07).
        WithholdingEvaluationOutcome scrapDebit = _engine.Evaluate(new WithholdingEvaluationRequest(
            new WithholdingEvaluationInput(
                WithholdingTaxKind.Tcs, WithholdingSourceEventKind.VoucherDebit,
                new DateOnly(2026, 4, 10), new DateOnly(2026, 4, 10),
                new DateOnly(2026, 4, 10), null,
                M(100_000m), M(100_000m), Money.Zero, Money.Zero, PanStatus.Valid, scrapRule),
            fy2627, new WithholdingRecognitionUnit(WithholdingRecognitionUnitKind.Voucher, 301L), 31L));

        Assert.True(scrapDebit.IsTriggerEventMatched);
        Assert.Equal(new DateOnly(2026, 4, 10), scrapDebit.RecognitionResult!.WithholdingRecognitionDate);
        Assert.Equal(new DateOnly(2026, 5, 7), scrapDebit.RecognitionResult.DepositDueDate);
        Assert.Equal(M(1_000m), scrapDebit.RecognitionResult.WithholdingTaxAmount);

        // Motor Vehicle ReceiptOnly on invoice debit 2026-04-10 MUST return non-triggering outcome (DEC-M227-03).
        WithholdingEvaluationOutcome motorInvoiceDebit = _engine.Evaluate(new WithholdingEvaluationRequest(
            new WithholdingEvaluationInput(
                WithholdingTaxKind.Tcs, WithholdingSourceEventKind.VoucherDebit,
                new DateOnly(2026, 4, 10), new DateOnly(2026, 4, 10),
                new DateOnly(2026, 4, 10), null,
                M(1_200_000m), M(1_000_000m), Money.Zero, Money.Zero, PanStatus.Valid, motorVehicleRule),
            fy2627, new WithholdingRecognitionUnit(WithholdingRecognitionUnitKind.Voucher, 302L), 32L));

        Assert.False(motorInvoiceDebit.IsTriggerEventMatched);
        Assert.Equal(WithholdingNonTriggerReason.TriggerLegNotPresent, motorInvoiceDebit.NonTriggerReason);
        Assert.Null(motorInvoiceDebit.RecognitionResult);
        Assert.Null(motorInvoiceDebit.DepositDueDateDetails);

        // Motor Vehicle 50% receipt on 2026-04-15 (due 2026-05-07) & 50% receipt on 2026-05-05 (due 2026-06-07).
        WithholdingEvaluationOutcome receipt1 = _engine.Evaluate(new WithholdingEvaluationRequest(
            new WithholdingEvaluationInput(
                WithholdingTaxKind.Tcs, WithholdingSourceEventKind.PartialReceipt,
                new DateOnly(2026, 4, 10), new DateOnly(2026, 4, 15),
                new DateOnly(2026, 4, 10), new DateOnly(2026, 4, 15),
                M(600_000m), M(600_000m), Money.Zero, Money.Zero, PanStatus.Valid, motorVehicleRule),
            fy2627, new WithholdingRecognitionUnit(WithholdingRecognitionUnitKind.PaymentAllocation, 401L), 32L));

        Assert.True(receipt1.IsTriggerEventMatched);
        Assert.Equal(new DateOnly(2026, 4, 15), receipt1.RecognitionResult!.WithholdingRecognitionDate);
        Assert.Equal(new DateOnly(2026, 5, 7), receipt1.RecognitionResult.DepositDueDate);
        Assert.Equal(M(6_000m), receipt1.RecognitionResult.WithholdingTaxAmount);

        WithholdingEvaluationOutcome receipt2 = _engine.Evaluate(new WithholdingEvaluationRequest(
            new WithholdingEvaluationInput(
                WithholdingTaxKind.Tcs, WithholdingSourceEventKind.PartialReceipt,
                new DateOnly(2026, 4, 10), new DateOnly(2026, 5, 5),
                new DateOnly(2026, 4, 10), new DateOnly(2026, 5, 5),
                M(600_000m), M(600_000m), Money.Zero, M(600_000m), PanStatus.Valid, motorVehicleRule),
            new WithholdingFinancialYearContext(Fy2627Start, Fy2627End, M(600_000m), M(600_000m)),
            new WithholdingRecognitionUnit(WithholdingRecognitionUnitKind.PaymentAllocation, 402L), 32L));

        Assert.Equal(new DateOnly(2026, 5, 5), receipt2.RecognitionResult!.WithholdingRecognitionDate);
        Assert.Equal(new DateOnly(2026, 6, 7), receipt2.RecognitionResult.DepositDueDate);
        Assert.Equal(M(6_000m), receipt2.RecognitionResult.WithholdingTaxAmount);

        // PaymentOnly TDS on VoucherCredit without payment date -> non-triggering outcome.
        WithholdingEvaluationOutcome creditOnlyPaymentTds = _engine.Evaluate(new WithholdingEvaluationRequest(
            new WithholdingEvaluationInput(
                WithholdingTaxKind.Tds, WithholdingSourceEventKind.VoucherCredit,
                new DateOnly(2026, 4, 10), new DateOnly(2026, 4, 10),
                new DateOnly(2026, 4, 10), null,
                M(50_000m), M(50_000m), Money.Zero, Money.Zero, PanStatus.Valid, paymentOnlyTdsRule),
            fy2627, new WithholdingRecognitionUnit(WithholdingRecognitionUnitKind.Voucher, 303L), 33L));

        Assert.False(creditOnlyPaymentTds.IsTriggerEventMatched);
        Assert.Equal(WithholdingNonTriggerReason.TriggerLegNotPresent, creditOnlyPaymentTds.NonTriggerReason);
    }

    [Fact]
    public void Evaluate_TstTcsHist206C1H_RecognizesBefore2025April01AndRejectsAfterOmission()
    {
        WithholdingRuleSnapshot hist206C1H = CreateSyntheticRule(
            ruleCode: "SYN_TCS_206C1H",
            regime: StatutoryRegime.ItAct1961,
            taxKind: WithholdingTaxKind.Tcs,
            sectionCode: "206C(1H)",
            effectiveFrom: new DateOnly(2020, 10, 1),
            effectiveTo: new DateOnly(2025, 3, 31),
            trigger: WithholdingTriggerEventType.ReceiptOnly,
            calculationBase: WithholdingCalculationBase.PostTaxInvoiceTotal,
            ratePercent: 0.1m,
            roundingMethod: WithholdingRoundingMethod.CurrencyDisplayScale);

        WithholdingFinancialYearContext fy2425 = new(new DateOnly(2024, 4, 1), new DateOnly(2025, 3, 31), Money.Zero, Money.Zero);
        WithholdingEvaluationOutcome feb2025 = _engine.Evaluate(new WithholdingEvaluationRequest(
            new WithholdingEvaluationInput(
                WithholdingTaxKind.Tcs, WithholdingSourceEventKind.PartialReceipt,
                new DateOnly(2025, 2, 10), new DateOnly(2025, 2, 15),
                null, new DateOnly(2025, 2, 15),
                M(11_800m), M(10_000m), Money.Zero, Money.Zero, PanStatus.Valid, hist206C1H),
            fy2425, new WithholdingRecognitionUnit(WithholdingRecognitionUnitKind.PaymentAllocation, 501L), 51L));

        Assert.True(feb2025.IsTriggerEventMatched);
        Assert.Equal(M(11.80m), feb2025.RecognitionResult!.WithholdingTaxAmount);
        Assert.Equal(new DateOnly(2025, 3, 7), feb2025.RecognitionResult.DepositDueDate);

        // Receipt on 2025-04-05 MUST be rejected per Finance Act 2025 omission.
        WithholdingFinancialYearContext fy2526 = new(Fy2526Start, Fy2526End, Money.Zero, Money.Zero);
        Assert.Throws<WithholdingRuleEffectiveDateException>(() => _engine.Evaluate(new WithholdingEvaluationRequest(
            new WithholdingEvaluationInput(
                WithholdingTaxKind.Tcs, WithholdingSourceEventKind.PartialReceipt,
                new DateOnly(2025, 3, 28), new DateOnly(2025, 4, 5),
                null, new DateOnly(2025, 4, 5),
                M(11_800m), M(10_000m), Money.Zero, Money.Zero, PanStatus.Valid, hist206C1H),
            fy2526, new WithholdingRecognitionUnit(WithholdingRecognitionUnitKind.PaymentAllocation, 502L), 51L)));
    }

    // =========================================================================
    // 3. Rule Selection Pipeline, PAN Validation & Governance Fail-Closed (DEC-M227-01, 02, 06)
    // =========================================================================

    [Fact]
    public void ResolveApplicableRule_AndEvaluate_RejectUnverifiedPanExplicitly()
    {
        WithholdingRuleSnapshot validRule = CreateSyntheticRule(panCondition: PanCondition.ValidPanFurnished, ratePercent: 2m);
        WithholdingRuleSnapshot noPanRule = CreateSyntheticRule(
            ruleCode: "SYN_TDS_NOPAN", panCondition: PanCondition.PanMissingOrInoperative, ratePercent: 20m);

        WithholdingPayerProfile payer = new(PartyEntityType.Company, PriorFyTurnoverBand.Above10Cr);
        WithholdingPayeeProfile unverifiedPayee = new(PartyEntityType.Company, ResidencyStatus.Resident, PanStatus.Unverified);

        // DEC-M227-02 Option B: Unverified PAN throws UnverifiedPanException (never auto-maps to PanMissingOrInoperative).
        UnverifiedPanException ex = Assert.Throws<UnverifiedPanException>(() => _engine.ResolveApplicableRule(
            new WithholdingRuleSelectionRequest(
                WithholdingTaxKind.Tds, "SyntheticContractor", new DateOnly(2026, 5, 1),
                payer, unverifiedPayee, [validRule, noPanRule])));
        Assert.IsAssignableFrom<ArgumentException>(ex);

        // Evaluate() also rejects Unverified PAN explicitly.
        Assert.Throws<UnverifiedPanException>(() => _engine.Evaluate(new WithholdingEvaluationRequest(
            new WithholdingEvaluationInput(
                WithholdingTaxKind.Tds, WithholdingSourceEventKind.VoucherCredit,
                null, new DateOnly(2026, 5, 1), new DateOnly(2026, 5, 1), null,
                M(10_000m), M(10_000m), Money.Zero, Money.Zero, PanStatus.Unverified, noPanRule),
            new WithholdingFinancialYearContext(Fy2627Start, Fy2627End, Money.Zero, Money.Zero),
            new WithholdingRecognitionUnit(WithholdingRecognitionUnitKind.Voucher, 1L), 1L)));

        // TST-TDS-PAN-01: Missing & Inoperative select PanMissingOrInoperative (20%); Valid selects ValidPanFurnished (2%).
        WithholdingRuleSnapshot missingSelected = _engine.ResolveApplicableRule(new WithholdingRuleSelectionRequest(
            WithholdingTaxKind.Tds, "SyntheticContractor", new DateOnly(2026, 5, 1),
            payer, new WithholdingPayeeProfile(PartyEntityType.Company, ResidencyStatus.Resident, PanStatus.Missing),
            [validRule, noPanRule]));
        Assert.Equal(R(20m), missingSelected.Rate);
        Assert.Equal(PanCondition.PanMissingOrInoperative, missingSelected.PanCondition);

        WithholdingRuleSnapshot inoperativeSelected = _engine.ResolveApplicableRule(new WithholdingRuleSelectionRequest(
            WithholdingTaxKind.Tds, "SyntheticContractor", new DateOnly(2026, 5, 1),
            payer, new WithholdingPayeeProfile(PartyEntityType.Company, ResidencyStatus.Resident, PanStatus.Inoperative),
            [validRule, noPanRule]));
        Assert.Equal(PanCondition.PanMissingOrInoperative, inoperativeSelected.PanCondition);
    }

    [Fact]
    public void ResolveApplicableRule_EnforcesStrictOrdering_IneligibleDraftIgnored_NewerApplicableDraftFailsClosed()
    {
        WithholdingPayerProfile payer = new(PartyEntityType.Company, PriorFyTurnoverBand.Above10Cr);
        WithholdingPayeeProfile residentPayee = new(PartyEntityType.Company, ResidencyStatus.Resident, PanStatus.Valid);
        DateOnly evalDate = new(2026, 6, 15);

        // 1. Ineligible Draft rule (NonResident) MUST NOT throw UnapprovedWithholdingRuleException when no eligible rule exists.
        WithholdingRuleSnapshot ineligibleDraft = CreateSyntheticRule(
            ruleCode: "SYN_NR_DRAFT",
            payeeEligibility: WithholdingPayeeEligibility.NonResident,
            reviewStatus: WithholdingRuleReviewStatus.Draft);

        InvalidOperationException noEligibleEx = Assert.Throws<InvalidOperationException>(() => _engine.ResolveApplicableRule(
            new WithholdingRuleSelectionRequest(
                WithholdingTaxKind.Tds, "SyntheticContractor", evalDate,
                payer, residentPayee, [ineligibleDraft], RequireApprovedRule: true)));
        Assert.IsNotType<UnapprovedWithholdingRuleException>(noEligibleEx);

        // 2. Approved v1 + Ineligible Draft v2 -> Ineligible Draft discarded at Stage 2, Approved v1 succeeds.
        WithholdingRuleSnapshot approvedV1 = CreateSyntheticRule(
            ruleCode: "SYN_CONTR", ruleVersion: 1, reviewStatus: WithholdingRuleReviewStatus.ApprovedByCA, ratePercent: 2m);
        WithholdingRuleSnapshot ineligibleDraftV2 = CreateSyntheticRule(
            ruleCode: "SYN_CONTR", ruleVersion: 2, payeeEligibility: WithholdingPayeeEligibility.NonResident, reviewStatus: WithholdingRuleReviewStatus.Draft);

        WithholdingRuleSnapshot selectedWithIneligibleDraft = _engine.ResolveApplicableRule(new WithholdingRuleSelectionRequest(
            WithholdingTaxKind.Tds, "SyntheticContractor", evalDate,
            payer, residentPayee, [approvedV1, ineligibleDraftV2], RequireApprovedRule: true));
        Assert.Equal(1, selectedWithIneligibleDraft.RuleVersion);

        // 3. Approved v1 + Future-dated Draft v2 (effective 2027-04-01) -> Future Draft discarded at Stage 3, Approved v1 succeeds.
        WithholdingRuleSnapshot futureDraftV2 = CreateSyntheticRule(
            ruleCode: "SYN_CONTR", ruleVersion: 2, effectiveFrom: new DateOnly(2027, 4, 1), reviewStatus: WithholdingRuleReviewStatus.Draft);
        WithholdingRuleSnapshot selectedWithFutureDraft = _engine.ResolveApplicableRule(new WithholdingRuleSelectionRequest(
            WithholdingTaxKind.Tds, "SyntheticContractor", evalDate,
            payer, residentPayee, [approvedV1, futureDraftV2], RequireApprovedRule: true));
        Assert.Equal(1, selectedWithFutureDraft.RuleVersion);

        // 4. Approved v1 + Superseded v2 -> Superseded excluded unconditionally at Stage 4, Approved v1 succeeds.
        WithholdingRuleSnapshot supersededV2 = CreateSyntheticRule(
            ruleCode: "SYN_CONTR", ruleVersion: 2, reviewStatus: WithholdingRuleReviewStatus.Superseded);
        WithholdingRuleSnapshot selectedWithSupersededV2 = _engine.ResolveApplicableRule(new WithholdingRuleSelectionRequest(
            WithholdingTaxKind.Tds, "SyntheticContractor", evalDate,
            payer, residentPayee, [approvedV1, supersededV2], RequireApprovedRule: true));
        Assert.Equal(1, selectedWithSupersededV2.RuleVersion);

        // 5. CRITICAL FAIL-CLOSED CASE: Approved v1 + applicable, effective Draft v2 -> MUST throw UnapprovedWithholdingRuleException
        //    (NEVER silently fall back to older Approved v1!).
        WithholdingRuleSnapshot applicableDraftV2 = CreateSyntheticRule(
            ruleCode: "SYN_CONTR", ruleVersion: 2, reviewStatus: WithholdingRuleReviewStatus.Draft, ratePercent: 5m);

        UnapprovedWithholdingRuleException draftBlockEx = Assert.Throws<UnapprovedWithholdingRuleException>(() =>
            _engine.ResolveApplicableRule(new WithholdingRuleSelectionRequest(
                WithholdingTaxKind.Tds, "SyntheticContractor", evalDate,
                payer, residentPayee, [approvedV1, applicableDraftV2], RequireApprovedRule: true)));
        Assert.Equal(2, draftBlockEx.RuleVersion);
        Assert.Equal(WithholdingRuleReviewStatus.Draft, draftBlockEx.ReviewStatus);

        // Same fail-closed check for PendingProfessionalReview v2.
        WithholdingRuleSnapshot applicablePendingV2 = CreateSyntheticRule(
            ruleCode: "SYN_CONTR", ruleVersion: 2, reviewStatus: WithholdingRuleReviewStatus.PendingProfessionalReview, ratePercent: 5m);
        Assert.Throws<UnapprovedWithholdingRuleException>(() =>
            _engine.ResolveApplicableRule(new WithholdingRuleSelectionRequest(
                WithholdingTaxKind.Tds, "SyntheticContractor", evalDate,
                payer, residentPayee, [approvedV1, applicablePendingV2], RequireApprovedRule: true)));

        // Explicit opt-out (RequireApprovedRule = false) selects highest version v2 cleanly for synthetic testing.
        WithholdingRuleSnapshot optedInV2 = _engine.ResolveApplicableRule(new WithholdingRuleSelectionRequest(
            WithholdingTaxKind.Tds, "SyntheticContractor", evalDate,
            payer, residentPayee, [approvedV1, applicableDraftV2], RequireApprovedRule: false));
        Assert.Equal(2, optedInV2.RuleVersion);
    }

    [Fact]
    public void ResolveApplicableRule_RejectsEqualHighestVersionAndCrossRuleCodeAmbiguityAndSurchargeCess()
    {
        WithholdingPayerProfile payer = new(PartyEntityType.Company, PriorFyTurnoverBand.Above10Cr);
        WithholdingPayeeProfile payee = new(PartyEntityType.Company, ResidencyStatus.Resident, PanStatus.Valid);
        DateOnly evalDate = new(2026, 6, 15);

        // Equal highest version ambiguity (two rules sharing RuleCode and RuleVersion = 2).
        WithholdingRuleSnapshot dupV2A = CreateSyntheticRule(ruleCode: "SYN_CONTR", ruleVersion: 2, ratePercent: 2m);
        WithholdingRuleSnapshot dupV2B = CreateSyntheticRule(ruleCode: "SYN_CONTR", ruleVersion: 2, ratePercent: 5m);
        Assert.Throws<AmbiguousWithholdingRuleException>(() => _engine.ResolveApplicableRule(
            new WithholdingRuleSelectionRequest(WithholdingTaxKind.Tds, "SyntheticContractor", evalDate, payer, payee, [dupV2A, dupV2B])));

        // Cross-RuleCode ambiguity (two distinct RuleCodes both applicable).
        WithholdingRuleSnapshot codeA = CreateSyntheticRule(ruleCode: "SYN_CONTR_A", ruleVersion: 2);
        WithholdingRuleSnapshot codeB = CreateSyntheticRule(ruleCode: "SYN_CONTR_B", ruleVersion: 1);
        Assert.Throws<AmbiguousWithholdingRuleException>(() => _engine.ResolveApplicableRule(
            new WithholdingRuleSelectionRequest(WithholdingTaxKind.Tds, "SyntheticContractor", evalDate, payer, payee, [codeA, codeB])));

        // DEC-M227-06: SurchargeApplicable / CessApplicable fail closed with NotSupportedException.
        WithholdingRuleSnapshot withSurcharge = CreateSyntheticRule(ruleCode: "SYN_SUR", surchargeApplicable: true);
        WithholdingRuleSnapshot withCess = CreateSyntheticRule(ruleCode: "SYN_CESS", cessApplicable: true);

        Assert.Throws<NotSupportedException>(() => _engine.ResolveApplicableRule(
            new WithholdingRuleSelectionRequest(WithholdingTaxKind.Tds, "SyntheticContractor", evalDate, payer, payee, [withSurcharge])));
        Assert.Throws<NotSupportedException>(() => _engine.ResolveApplicableRule(
            new WithholdingRuleSelectionRequest(WithholdingTaxKind.Tds, "SyntheticContractor", evalDate, payer, payee, [withCess])));

        WithholdingFinancialYearContext fy2627 = new(Fy2627Start, Fy2627End, Money.Zero, Money.Zero);
        WithholdingRecognitionUnit unit = new(WithholdingRecognitionUnitKind.Voucher, 1L);
        Assert.Throws<NotSupportedException>(() => _engine.Evaluate(new WithholdingEvaluationRequest(
            new WithholdingEvaluationInput(
                WithholdingTaxKind.Tds, WithholdingSourceEventKind.VoucherCredit,
                null, evalDate, evalDate, null, M(10_000m), M(10_000m), Money.Zero, Money.Zero, PanStatus.Valid, withSurcharge),
            fy2627, unit, 1L)));
    }

    // =========================================================================
    // 4. ExcessOverThreshold Worked Suite & SingleOrAnnualAggregate Separation
    // =========================================================================

    [Fact]
    public void Evaluate_ExcessOverThresholdAnnualAggregate_MatchesAllSixWorkedExamples()
    {
        WithholdingRuleSnapshot excessRule = CreateSyntheticRule(
            ruleCode: "SYN_194Q_EXCESS",
            thresholdType: WithholdingThresholdType.AnnualAggregate,
            aggregationPeriod: WithholdingAggregationPeriod.FinancialYear,
            aggregateThreshold: M(5_000_000m),
            calculationBase: WithholdingCalculationBase.ExcessOverThreshold,
            ratePercent: 0.10m,
            roundingMethod: WithholdingRoundingMethod.CurrencyDisplayScale);

        DateOnly dt = new(2026, 8, 10);
        WithholdingRecognitionUnit unit = new(WithholdingRecognitionUnitKind.Voucher, 601L);

        // Example 1: Below threshold (40L + 5L = 45L <= 50L -> 0).
        WithholdingEvaluationOutcome ex1 = _engine.Evaluate(new WithholdingEvaluationRequest(
            new WithholdingEvaluationInput(WithholdingTaxKind.Tds, WithholdingSourceEventKind.VoucherCredit,
                dt, dt, dt, null, M(500_000m), M(500_000m), Money.Zero, M(4_000_000m), PanStatus.Valid, excessRule),
            new WithholdingFinancialYearContext(Fy2627Start, Fy2627End, M(4_000_000m), Money.Zero, Money.Zero),
            unit, 61L));
        Assert.False(ex1.RecognitionResult!.IsThresholdCrossed);
        Assert.Equal(Money.Zero, ex1.RecognitionResult.NetWithholdingBase);
        Assert.Equal(Money.Zero, ex1.RecognitionResult.WithholdingTaxAmount);

        // Example 2: Threshold-equal (40L + 10L = 50L == 50L; strict '>' -> 0).
        WithholdingEvaluationOutcome ex2 = _engine.Evaluate(new WithholdingEvaluationRequest(
            new WithholdingEvaluationInput(WithholdingTaxKind.Tds, WithholdingSourceEventKind.VoucherCredit,
                dt, dt, dt, null, M(1_000_000m), M(1_000_000m), Money.Zero, M(4_000_000m), PanStatus.Valid, excessRule),
            new WithholdingFinancialYearContext(Fy2627Start, Fy2627End, M(4_000_000m), Money.Zero, Money.Zero),
            unit, 61L));
        Assert.False(ex2.RecognitionResult!.IsThresholdCrossed);
        Assert.Equal(Money.Zero, ex2.RecognitionResult.WithholdingTaxAmount);

        // Example 3: First crossing above threshold WITH ordinary prior withheld (48L prior, 4L ordinary prior withheld,
        // 0 prior excess withheld, +5L -> 53L -> 3L excess -> Rs. 300.00; ordinary 4L does NOT contaminate excess!).
        WithholdingEvaluationOutcome ex3 = _engine.Evaluate(new WithholdingEvaluationRequest(
            new WithholdingEvaluationInput(WithholdingTaxKind.Tds, WithholdingSourceEventKind.VoucherCredit,
                dt, dt, dt, null, M(500_000m), M(500_000m), Money.Zero, M(4_800_000m), PanStatus.Valid, excessRule),
            new WithholdingFinancialYearContext(Fy2627Start, Fy2627End, M(4_800_000m), M(400_000m), Money.Zero),
            unit, 61L));
        Assert.True(ex3.RecognitionResult!.IsThresholdCrossed);
        Assert.Equal(M(300_000m), ex3.RecognitionResult.NetWithholdingBase);
        Assert.Equal(M(300m), ex3.RecognitionResult.WithholdingTaxAmount);

        // Example 4: Prior excess fully withheld (53L prior, 3L prior withheld & 3L prior excess withheld, +2L -> 2L new excess -> Rs. 200.00).
        WithholdingEvaluationOutcome ex4 = _engine.Evaluate(new WithholdingEvaluationRequest(
            new WithholdingEvaluationInput(WithholdingTaxKind.Tds, WithholdingSourceEventKind.VoucherCredit,
                dt, dt, dt, null, M(200_000m), M(200_000m), Money.Zero, M(5_300_000m), PanStatus.Valid, excessRule),
            new WithholdingFinancialYearContext(Fy2627Start, Fy2627End, M(5_300_000m), M(300_000m), M(300_000m)),
            unit, 61L));
        Assert.Equal(M(200_000m), ex4.RecognitionResult!.NetWithholdingBase);
        Assert.Equal(M(200m), ex4.RecognitionResult.WithholdingTaxAmount);

        // Example 5: Prior excess fully withheld + fully advance-covered invoice (AlreadyWithheld = 2L -> 0 incremental -> Rs. 0.00).
        WithholdingEvaluationOutcome ex5 = _engine.Evaluate(new WithholdingEvaluationRequest(
            new WithholdingEvaluationInput(WithholdingTaxKind.Tds, WithholdingSourceEventKind.VoucherCredit,
                dt, dt, dt, null, M(200_000m), M(200_000m), M(200_000m), M(5_300_000m), PanStatus.Valid, excessRule),
            new WithholdingFinancialYearContext(Fy2627Start, Fy2627End, M(5_300_000m), M(300_000m), M(300_000m)),
            unit, 61L));
        Assert.Equal(Money.Zero, ex5.RecognitionResult!.NetWithholdingBase);
        Assert.Equal(Money.Zero, ex5.RecognitionResult.WithholdingTaxAmount);

        // Example 6: Prior excess partially withheld (55L prior -> 5L prior excess, only 2L withheld; +4L -> 9L - 2L = 7L -> Rs. 700.00).
        WithholdingEvaluationOutcome ex6 = _engine.Evaluate(new WithholdingEvaluationRequest(
            new WithholdingEvaluationInput(WithholdingTaxKind.Tds, WithholdingSourceEventKind.VoucherCredit,
                dt, dt, dt, null, M(400_000m), M(400_000m), Money.Zero, M(5_500_000m), PanStatus.Valid, excessRule),
            new WithholdingFinancialYearContext(Fy2627Start, Fy2627End, M(5_500_000m), M(200_000m), M(200_000m)),
            unit, 61L));
        Assert.Equal(M(700_000m), ex6.RecognitionResult!.NetWithholdingBase);
        Assert.Equal(M(700m), ex6.RecognitionResult.WithholdingTaxAmount);
    }

    [Fact]
    public void Evaluate_SingleOrAnnualAggregateExcessOverThreshold_SeparatesSingleVsAggregateVsBothCrossings()
    {
        WithholdingRuleSnapshot dualRule = CreateSyntheticRule(
            ruleCode: "SYN_DUAL_EXCESS",
            thresholdType: WithholdingThresholdType.SingleOrAnnualAggregate,
            aggregationPeriod: WithholdingAggregationPeriod.FinancialYear,
            singleThreshold: M(30_000m),
            aggregateThreshold: M(100_000m),
            calculationBase: WithholdingCalculationBase.ExcessOverThreshold,
            ratePercent: 1m,
            roundingMethod: WithholdingRoundingMethod.CurrencyDisplayScale);

        DateOnly dt = new(2026, 7, 15);
        WithholdingRecognitionUnit unit = new(WithholdingRecognitionUnitKind.Voucher, 701L);

        // Case 1: Single crossed (40k > 30k), Annual Aggregate NOT crossed (20k + 40k = 60k <= 100k) -> 40k - 30k = 10k -> Rs. 100.
        WithholdingEvaluationOutcome singleOnly = _engine.Evaluate(new WithholdingEvaluationRequest(
            new WithholdingEvaluationInput(WithholdingTaxKind.Tds, WithholdingSourceEventKind.VoucherCredit,
                dt, dt, dt, null, M(40_000m), M(40_000m), Money.Zero, M(20_000m), PanStatus.Valid, dualRule),
            new WithholdingFinancialYearContext(Fy2627Start, Fy2627End, M(20_000m), Money.Zero, Money.Zero),
            unit, 71L));
        Assert.True(singleOnly.RecognitionResult!.IsThresholdCrossed);
        Assert.Equal(M(10_000m), singleOnly.RecognitionResult.NetWithholdingBase);
        Assert.Equal(M(100m), singleOnly.RecognitionResult.WithholdingTaxAmount);

        // Case 1B: Single crossed with transaction-level AlreadyWithheld = 3,000 -> (40k - 30k) - 3k = 7k -> Rs. 70.
        WithholdingEvaluationOutcome singleWithPriorTxWithholding = _engine.Evaluate(new WithholdingEvaluationRequest(
            new WithholdingEvaluationInput(WithholdingTaxKind.Tds, WithholdingSourceEventKind.VoucherCredit,
                dt, dt, dt, null, M(40_000m), M(40_000m), M(3_000m), M(20_000m), PanStatus.Valid, dualRule),
            new WithholdingFinancialYearContext(Fy2627Start, Fy2627End, M(20_000m), Money.Zero, Money.Zero),
            unit, 71L));
        Assert.Equal(M(7_000m), singleWithPriorTxWithholding.RecognitionResult!.NetWithholdingBase);
        Assert.Equal(M(70m), singleWithPriorTxWithholding.RecognitionResult.WithholdingTaxAmount);

        // Case 2: Annual Aggregate crossed (84k + 28k = 112k > 100k), Single NOT crossed (28k <= 30k) -> 12k -> Rs. 120.
        WithholdingEvaluationOutcome aggregateOnly = _engine.Evaluate(new WithholdingEvaluationRequest(
            new WithholdingEvaluationInput(WithholdingTaxKind.Tds, WithholdingSourceEventKind.VoucherCredit,
                dt, dt, dt, null, M(28_000m), M(28_000m), Money.Zero, M(84_000m), PanStatus.Valid, dualRule),
            new WithholdingFinancialYearContext(Fy2627Start, Fy2627End, M(84_000m), Money.Zero, Money.Zero),
            unit, 71L));
        Assert.True(aggregateOnly.RecognitionResult!.IsThresholdCrossed);
        Assert.Equal(M(12_000m), aggregateOnly.RecognitionResult.NetWithholdingBase);
        Assert.Equal(M(120m), aggregateOnly.RecognitionResult.WithholdingTaxAmount);

        // Case 3: Both crossed simultaneously (80k + 50k = 130k > 100k AND 50k > 30k) -> MAX(Agg 30k, Single 20k) = 30k -> Rs. 300.
        WithholdingEvaluationOutcome bothCrossed = _engine.Evaluate(new WithholdingEvaluationRequest(
            new WithholdingEvaluationInput(WithholdingTaxKind.Tds, WithholdingSourceEventKind.VoucherCredit,
                dt, dt, dt, null, M(50_000m), M(50_000m), Money.Zero, M(80_000m), PanStatus.Valid, dualRule),
            new WithholdingFinancialYearContext(Fy2627Start, Fy2627End, M(80_000m), Money.Zero, Money.Zero),
            unit, 71L));
        Assert.Equal(M(30_000m), bothCrossed.RecognitionResult!.NetWithholdingBase);
        Assert.Equal(M(300m), bothCrossed.RecognitionResult.WithholdingTaxAmount);
    }

    [Fact]
    public void FinancialYearContext_EnforcesAllThreePriorWithheldInvariants()
    {
        // Invariant 1: PriorAlreadyWithheldBase > PriorAggregateBase rejected.
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new WithholdingFinancialYearContext(Fy2627Start, Fy2627End, M(100_000m), M(100_001m)));

        // Invariant 2: PriorAlreadyWithheldExcessBase > PriorAlreadyWithheldBase rejected.
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new WithholdingFinancialYearContext(Fy2627Start, Fy2627End, M(5_500_000m), M(200_000m), M(300_000m)));

        // Invariant 3: PriorAlreadyWithheldExcessBase > MAX(0, PriorAggregate - AggregateThreshold) rejected in Evaluate.
        WithholdingRuleSnapshot excessRule = CreateSyntheticRule(
            ruleCode: "SYN_194Q_GUARD",
            thresholdType: WithholdingThresholdType.AnnualAggregate,
            aggregationPeriod: WithholdingAggregationPeriod.FinancialYear,
            aggregateThreshold: M(5_000_000m),
            calculationBase: WithholdingCalculationBase.ExcessOverThreshold,
            ratePercent: 0.1m);

        DateOnly dt = new(2026, 8, 1);
        Assert.Throws<ArgumentOutOfRangeException>(() => _engine.Evaluate(new WithholdingEvaluationRequest(
            new WithholdingEvaluationInput(WithholdingTaxKind.Tds, WithholdingSourceEventKind.VoucherCredit,
                dt, dt, dt, null, M(100_000m), M(100_000m), Money.Zero, M(5_200_000m), PanStatus.Valid, excessRule),
            // Prior excess is only 200k, yet caller claims 250k of excess was withheld (even though <= 300k total withheld).
            new WithholdingFinancialYearContext(Fy2627Start, Fy2627End, M(5_200_000m), M(300_000m), M(250_000m)),
            new WithholdingRecognitionUnit(WithholdingRecognitionUnitKind.Voucher, 1L), 1L)));

        // ExcessOverThreshold with ThresholdType.None rejected.
        WithholdingRuleSnapshot invalidExcessRule = CreateSyntheticRule(
            ruleCode: "SYN_BAD_EXCESS", thresholdType: WithholdingThresholdType.None,
            calculationBase: WithholdingCalculationBase.ExcessOverThreshold);
        Assert.Throws<InvalidOperationException>(() => _engine.Evaluate(new WithholdingEvaluationRequest(
            new WithholdingEvaluationInput(WithholdingTaxKind.Tds, WithholdingSourceEventKind.VoucherCredit,
                dt, dt, dt, null, M(100_000m), M(100_000m), Money.Zero, Money.Zero, PanStatus.Valid, invalidExcessRule),
            new WithholdingFinancialYearContext(Fy2627Start, Fy2627End, Money.Zero, Money.Zero),
            new WithholdingRecognitionUnit(WithholdingRecognitionUnitKind.Voucher, 1L), 1L)));
    }

    // =========================================================================
    // 5. Ordinary Annual Aggregate Catch-Up, Advances & Duplicate Protection (DEC-M227-04, 05)
    // =========================================================================

    [Fact]
    public void Evaluate_TstTdsAdv01AndTstTdsThresh01_PreventsDuplicateWithholdingAcrossAdvancesAndCatchUp()
    {
        // TST-TDS-ADV-01 Step 1: Advance 40,000 paid 2026-03-30 (IT_ACT_1961, WholeAdvancePayment, due 2026-04-30).
        WithholdingRuleSnapshot advRule1961 = CreateSyntheticRule(
            ruleCode: "SYN_194C_ADV", regime: StatutoryRegime.ItAct1961,
            calculationBase: WithholdingCalculationBase.WholeAdvancePayment, ratePercent: 2m);
        WithholdingEvaluationOutcome step1 = _engine.Evaluate(new WithholdingEvaluationRequest(
            new WithholdingEvaluationInput(
                WithholdingTaxKind.Tds, WithholdingSourceEventKind.AdvancePayment,
                null, new DateOnly(2026, 3, 30), null, new DateOnly(2026, 3, 30),
                M(40_000m), M(40_000m), Money.Zero, Money.Zero, PanStatus.Valid, advRule1961),
            new WithholdingFinancialYearContext(Fy2526Start, Fy2526End, Money.Zero, Money.Zero),
            new WithholdingRecognitionUnit(WithholdingRecognitionUnitKind.UnallocatedAdvance, 801L), 81L));

        Assert.Equal(StatutoryRegime.ItAct1961, step1.RecognitionResult!.AppliedRegime);
        Assert.Equal(new DateOnly(2026, 4, 30), step1.RecognitionResult.DepositDueDate);
        Assert.Equal(M(40_000m), step1.RecognitionResult.NetWithholdingBase);
        Assert.Equal(M(800m), step1.RecognitionResult.WithholdingTaxAmount);

        // TST-TDS-ADV-01 Step 2: Invoice 1,00,000 credited 2026-04-05 (IT_ACT_2025) with AlreadyWithheldBase = 40,000 -> incremental 60,000.
        WithholdingRuleSnapshot invRule2025 = CreateSyntheticRule(
            ruleCode: "SYN_393_INV", regime: StatutoryRegime.ItAct2025,
            calculationBase: WithholdingCalculationBase.PreTaxTaxableValue, ratePercent: 2m);
        WithholdingEvaluationOutcome step2 = _engine.Evaluate(new WithholdingEvaluationRequest(
            new WithholdingEvaluationInput(
                WithholdingTaxKind.Tds, WithholdingSourceEventKind.VoucherCredit,
                new DateOnly(2026, 4, 5), new DateOnly(2026, 4, 5), new DateOnly(2026, 4, 5), null,
                M(118_000m), M(100_000m), M(40_000m), Money.Zero, PanStatus.Valid, invRule2025),
            new WithholdingFinancialYearContext(Fy2627Start, Fy2627End, Money.Zero, Money.Zero),
            new WithholdingRecognitionUnit(WithholdingRecognitionUnitKind.Voucher, 802L), 82L));

        Assert.Equal(StatutoryRegime.ItAct2025, step2.RecognitionResult!.AppliedRegime);
        Assert.Equal(new DateOnly(2026, 5, 7), step2.RecognitionResult.DepositDueDate);
        Assert.Equal(M(60_000m), step2.RecognitionResult.NetWithholdingBase);
        Assert.Equal(M(1_200m), step2.RecognitionResult.WithholdingTaxAmount);

        // TST-TDS-THRESH-01: Single 30k / Aggregate 100k.
        WithholdingRuleSnapshot threshRule = CreateSyntheticRule(
            ruleCode: "SYN_THRESH",
            thresholdType: WithholdingThresholdType.SingleOrAnnualAggregate,
            aggregationPeriod: WithholdingAggregationPeriod.FinancialYear,
            singleThreshold: M(30_000m),
            aggregateThreshold: M(100_000m),
            ratePercent: 2m);

        DateOnly dt = new(2026, 5, 10);
        WithholdingRecognitionUnit u = new(WithholdingRecognitionUnitKind.Voucher, 901L);

        // Invoice 3 (56k + 28k = 84k <= 100k) -> Rs. 0.
        WithholdingEvaluationOutcome inv3 = _engine.Evaluate(new WithholdingEvaluationRequest(
            new WithholdingEvaluationInput(WithholdingTaxKind.Tds, WithholdingSourceEventKind.VoucherCredit,
                dt, dt, dt, null, M(28_000m), M(28_000m), Money.Zero, M(56_000m), PanStatus.Valid, threshRule),
            new WithholdingFinancialYearContext(Fy2627Start, Fy2627End, M(56_000m), Money.Zero), u, 91L));
        Assert.False(inv3.RecognitionResult!.IsThresholdCrossed);
        Assert.Equal(Money.Zero, inv3.RecognitionResult.WithholdingTaxAmount);

        // Invoice 4 (84k + 28k = 112k > 100k, PriorWithheld = 0) -> catches up on full 112k -> Rs. 2,240.
        WithholdingEvaluationOutcome inv4 = _engine.Evaluate(new WithholdingEvaluationRequest(
            new WithholdingEvaluationInput(WithholdingTaxKind.Tds, WithholdingSourceEventKind.VoucherCredit,
                dt, dt, dt, null, M(28_000m), M(28_000m), Money.Zero, M(84_000m), PanStatus.Valid, threshRule),
            new WithholdingFinancialYearContext(Fy2627Start, Fy2627End, M(84_000m), Money.Zero), u, 91L));
        Assert.True(inv4.RecognitionResult!.IsThresholdCrossed);
        Assert.Equal(M(112_000m), inv4.RecognitionResult.NetWithholdingBase);
        Assert.Equal(M(2_240m), inv4.RecognitionResult.WithholdingTaxAmount);

        // Invoice 5 (112k already withheld + 28k new) -> taxes ONLY 28k (zero duplicate withholding on prior 112k!).
        WithholdingEvaluationOutcome inv5 = _engine.Evaluate(new WithholdingEvaluationRequest(
            new WithholdingEvaluationInput(WithholdingTaxKind.Tds, WithholdingSourceEventKind.VoucherCredit,
                dt, dt, dt, null, M(28_000m), M(28_000m), Money.Zero, M(112_000m), PanStatus.Valid, threshRule),
            new WithholdingFinancialYearContext(Fy2627Start, Fy2627End, M(112_000m), M(112_000m)), u, 91L));
        Assert.Equal(M(28_000m), inv5.RecognitionResult!.NetWithholdingBase);
        Assert.Equal(M(560m), inv5.RecognitionResult.WithholdingTaxAmount);

        // Mixed single + aggregate: Inv 1 (35k) was already taxed; Inv 2+3 (56k) untaxed; Inv 4 (28k) crosses 100k -> catches up ONLY on 56k + 28k = 84k!
        WithholdingEvaluationOutcome mixedCrossing = _engine.Evaluate(new WithholdingEvaluationRequest(
            new WithholdingEvaluationInput(WithholdingTaxKind.Tds, WithholdingSourceEventKind.VoucherCredit,
                dt, dt, dt, null, M(28_000m), M(28_000m), Money.Zero, M(91_000m), PanStatus.Valid, threshRule),
            new WithholdingFinancialYearContext(Fy2627Start, Fy2627End, M(91_000m), M(35_000m)), u, 91L));
        Assert.Equal(M(84_000m), mixedCrossing.RecognitionResult!.NetWithholdingBase);
        Assert.Equal(M(1_680m), mixedCrossing.RecognitionResult.WithholdingTaxAmount);

        // DEC-M227-05: AlreadyWithheldBase > SelectedBase clamps NetWithholdingBase to 0 and exposes ExcessAlreadyWithheldBase.
        WithholdingEvaluationOutcome excessAdvance = _engine.Evaluate(new WithholdingEvaluationRequest(
            new WithholdingEvaluationInput(WithholdingTaxKind.Tds, WithholdingSourceEventKind.VoucherCredit,
                dt, dt, dt, null, M(118_000m), M(100_000m), M(110_000m), Money.Zero, PanStatus.Valid, invRule2025),
            new WithholdingFinancialYearContext(Fy2627Start, Fy2627End, Money.Zero, Money.Zero), u, 82L));
        Assert.Equal(Money.Zero, excessAdvance.CurrentIncrementalBase);
        Assert.Equal(M(10_000m), excessAdvance.ExcessAlreadyWithheldBase);
        Assert.Equal(Money.Zero, excessAdvance.RecognitionResult!.WithholdingTaxAmount);
    }

    // =========================================================================
    // 6. Deposit Due Dates, Rounding, Idempotency Keys, Reversals & Overflow
    // =========================================================================

    [Fact]
    public void CalculateDepositDueDate_CoversBothRegimesProvisionalMarchTcsAndRejectsInvalidCombinations()
    {
        // March TDS -> April 30 (both regimes, non-provisional).
        WithholdingDepositDueDateResult marchTds1961 = _engine.CalculateDepositDueDate(WithholdingTaxKind.Tds, new DateOnly(2026, 3, 30));
        WithholdingDepositDueDateResult marchTds2025 = _engine.CalculateDepositDueDate(WithholdingTaxKind.Tds, new DateOnly(2027, 3, 15));
        Assert.Equal(new DateOnly(2026, 4, 30), marchTds1961.DueDate);
        Assert.False(marchTds1961.IsProvisionalPendingCaConfirmation);
        Assert.Equal(new DateOnly(2027, 4, 30), marchTds2025.DueDate);
        Assert.False(marchTds2025.IsProvisionalPendingCaConfirmation);

        // Year-end rollover: Dec 2026 -> Jan 7, 2027.
        Assert.Equal(new DateOnly(2027, 1, 7), _engine.CalculateDepositDueDate(WithholdingTaxKind.Tds, new DateOnly(2026, 12, 20)).DueDate);

        // March TCS under IT_ACT_1961 (Rule 37CA) -> April 7, NOT provisional.
        WithholdingDepositDueDateResult marchTcs1961 = _engine.CalculateDepositDueDate(WithholdingTaxKind.Tcs, new DateOnly(2026, 3, 25));
        Assert.Equal(new DateOnly(2026, 4, 7), marchTcs1961.DueDate);
        Assert.Equal(StatutoryRegime.ItAct1961, marchTcs1961.AppliedRegime);
        Assert.False(marchTcs1961.IsProvisionalPendingCaConfirmation);

        // March TCS under IT_ACT_2025 (Rule 218) -> conservative April 7 with explicit provisional flag (UQ-TAX-05).
        WithholdingDepositDueDateResult marchTcs2025 = _engine.CalculateDepositDueDate(WithholdingTaxKind.Tcs, new DateOnly(2027, 3, 25));
        Assert.Equal(new DateOnly(2027, 4, 7), marchTcs2025.DueDate);
        Assert.Equal(StatutoryRegime.ItAct2025, marchTcs2025.AppliedRegime);
        Assert.True(marchTcs2025.IsProvisionalPendingCaConfirmation);
        Assert.Contains("UQ_TAX_05", marchTcs2025.DueDateRuleBasis, StringComparison.Ordinal);

        // Challan-cum-statement TDS -> 30 days from month-end (2026-04-15 -> 2026-04-30 + 30 = 2026-05-30).
        WithholdingDepositDueDateResult challanCum = _engine.CalculateDepositDueDate(
            WithholdingTaxKind.Tds, new DateOnly(2026, 4, 15), WithholdingDepositCategory.ChallanCumStatement);
        Assert.Equal(new DateOnly(2026, 5, 30), challanCum.DueDate);
        Assert.False(challanCum.IsProvisionalPendingCaConfirmation);

        // Government without challan -> same day.
        WithholdingDepositDueDateResult govt = _engine.CalculateDepositDueDate(
            WithholdingTaxKind.Tcs, new DateOnly(2026, 5, 12), WithholdingDepositCategory.GovernmentWithoutChallan);
        Assert.Equal(new DateOnly(2026, 5, 12), govt.DueDate);

        // Invalid combination: TCS + ChallanCumStatement rejected.
        Assert.Throws<ArgumentException>(() => _engine.CalculateDepositDueDate(
            WithholdingTaxKind.Tcs, new DateOnly(2026, 5, 12), WithholdingDepositCategory.ChallanCumStatement));
    }

    [Fact]
    public void RoundWithholdingTax_SupportsAllFiveMethodsIncludingSection288B()
    {
        Assert.Equal(M(124.57m), _engine.RoundWithholdingTax(124.565m, WithholdingRoundingMethod.CurrencyDisplayScale, 2));
        Assert.Equal(M(125m), _engine.RoundWithholdingTax(124.50m, WithholdingRoundingMethod.NearestRupee));
        Assert.Equal(M(124m), _engine.RoundWithholdingTax(124.99m, WithholdingRoundingMethod.FloorRupee));
        Assert.Equal(M(125m), _engine.RoundWithholdingTax(124.01m, WithholdingRoundingMethod.CeilingRupee));

        // Statutory Section 288B: ignore paise, then nearest Rs. 10 (>= 5 rounds up).
        Assert.Equal(M(120m), _engine.RoundWithholdingTax(124.99m, WithholdingRoundingMethod.Section288BNearestTen));
        Assert.Equal(M(130m), _engine.RoundWithholdingTax(125.00m, WithholdingRoundingMethod.Section288BNearestTen));
        Assert.Equal(Money.Zero, _engine.RoundWithholdingTax(4.99m, WithholdingRoundingMethod.Section288BNearestTen));
        Assert.Equal(M(10m), _engine.RoundWithholdingTax(5.00m, WithholdingRoundingMethod.Section288BNearestTen));
    }

    [Fact]
    public void IdempotencyKeys_Reversals_AndCheckedInt64OverflowBoundaries()
    {
        // TAX-04 / TST-WHT-MULTI-ALLOC deterministic keys.
        string allocAKey = _engine.BuildRecognitionIdempotencyKey(
            new WithholdingRecognitionUnit(WithholdingRecognitionUnitKind.PaymentAllocation, 100L), WithholdingTaxKind.Tds, 11L);
        string allocBKey = _engine.BuildRecognitionIdempotencyKey(
            new WithholdingRecognitionUnit(WithholdingRecognitionUnitKind.PaymentAllocation, 101L), WithholdingTaxKind.Tds, 12L);
        string voucherKey = _engine.BuildRecognitionIdempotencyKey(
            new WithholdingRecognitionUnit(WithholdingRecognitionUnitKind.Voucher, 55L), WithholdingTaxKind.Tcs, 21L);
        string advanceKey = _engine.BuildRecognitionIdempotencyKey(
            new WithholdingRecognitionUnit(WithholdingRecognitionUnitKind.UnallocatedAdvance, 77L), WithholdingTaxKind.Tds, 11L);

        Assert.Equal("PaymentAlloc:100:TDS:Rule:11:Recognition", allocAKey);
        Assert.Equal("PaymentAlloc:101:TDS:Rule:12:Recognition", allocBKey);
        Assert.NotEqual(allocAKey, allocBKey);
        Assert.Equal("Voucher:55:TCS:Rule:21:Recognition", voucherKey);
        Assert.Equal("AdvancePayment:77:TDS:Rule:11:Recognition", advanceKey);

        // TAX-03 Reversal evaluation & guards.
        WithholdingPostedEventSnapshot posted = new(
            500L, WithholdingTaxKind.Tds, WithholdingEventKind.Recognition, new DateOnly(2026, 4, 10),
            11L, "SYN_393", StatutoryRegime.ItAct2025, R(2m), M(10_000m), M(200m));

        WithholdingReversalResult reversal = _engine.EvaluateReversal(posted, new DateOnly(2026, 4, 12));
        Assert.Equal(500L, reversal.ReversedEventId);
        Assert.Equal(WithholdingEventKind.Reversal, reversal.EventKind);
        Assert.Equal(M(200m), reversal.ReversedWithholdingTaxAmount);
        Assert.Equal("Reversal:500:TDS:Rule:11", reversal.ReversalIdempotencyKey);

        Assert.Throws<InvalidOperationException>(() => _engine.EvaluateReversal(posted, new DateOnly(2026, 4, 12), isAlreadyReversed: true));
        Assert.Throws<InvalidOperationException>(() => _engine.EvaluateReversal(posted, new DateOnly(2026, 4, 9)));
        WithholdingPostedEventSnapshot alreadyReversal = new(
            501L, WithholdingTaxKind.Tds, WithholdingEventKind.Reversal, new DateOnly(2026, 4, 12),
            11L, "SYN_393", StatutoryRegime.ItAct2025, R(2m), M(10_000m), M(200m));
        Assert.Throws<InvalidOperationException>(() => _engine.EvaluateReversal(alreadyReversal, new DateOnly(2026, 4, 13)));

        // Checked Int64 overflow when PriorFinancialYearAggregateBase + CurrentIncrementalBase exceeds Money.MaxValue.
        WithholdingRuleSnapshot rule = CreateSyntheticRule();
        DateOnly dt = new(2026, 5, 1);
        Assert.Throws<OverflowException>(() => _engine.Evaluate(new WithholdingEvaluationRequest(
            new WithholdingEvaluationInput(WithholdingTaxKind.Tds, WithholdingSourceEventKind.VoucherCredit,
                dt, dt, dt, null, Money.OneTick, Money.OneTick, Money.Zero, Money.MaxValue, PanStatus.Valid, rule),
            new WithholdingFinancialYearContext(Fy2627Start, Fy2627End, Money.MaxValue, Money.Zero),
            new WithholdingRecognitionUnit(WithholdingRecognitionUnitKind.Voucher, 1L), 1L)));

        // Checked Int64 overflow in RoundWithholdingTax when decimal exceeds Money.MaxValue.
        Assert.Throws<OverflowException>(() => _engine.RoundWithholdingTax(1_000_000_000_000_000m, WithholdingRoundingMethod.NearestRupee));
    }

    // =========================================================================
    // 7. Fail-Closed ThresholdType / AggregationPeriod Validation
    // =========================================================================

    [Theory]
    [InlineData(WithholdingThresholdType.None, WithholdingAggregationPeriod.None)]
    [InlineData(WithholdingThresholdType.SingleTransaction, WithholdingAggregationPeriod.PerTransaction)]
    [InlineData(WithholdingThresholdType.AnnualAggregate, WithholdingAggregationPeriod.FinancialYear)]
    [InlineData(WithholdingThresholdType.SingleOrAnnualAggregate, WithholdingAggregationPeriod.FinancialYear)]
    public void ThresholdTypeAndAggregationPeriod_ValidCombinations_AreAcceptedInResolveAndEvaluate(
        WithholdingThresholdType thresholdType,
        WithholdingAggregationPeriod aggregationPeriod)
    {
        WithholdingRuleSnapshot rule = CreateSyntheticRule(
            ruleCode: "SYN_VALID_AGG",
            thresholdType: thresholdType,
            aggregationPeriod: aggregationPeriod,
            singleThreshold: M(30_000m),
            aggregateThreshold: M(100_000m),
            ratePercent: 2m);

        DateOnly dt = new(2026, 6, 15);
        WithholdingPayerProfile payer = new(PartyEntityType.Company, PriorFyTurnoverBand.Above10Cr);
        WithholdingPayeeProfile payee = new(PartyEntityType.Company, ResidencyStatus.Resident, PanStatus.Valid);

        WithholdingRuleSnapshot resolved = _engine.ResolveApplicableRule(new WithholdingRuleSelectionRequest(
            WithholdingTaxKind.Tds, "SyntheticContractor", dt, payer, payee, [rule]));
        Assert.Equal(rule, resolved);

        WithholdingEvaluationOutcome outcome = _engine.Evaluate(new WithholdingEvaluationRequest(
            new WithholdingEvaluationInput(
                WithholdingTaxKind.Tds, WithholdingSourceEventKind.VoucherCredit,
                dt, dt, dt, null, M(120_000m), M(120_000m), Money.Zero, Money.Zero, PanStatus.Valid, rule),
            new WithholdingFinancialYearContext(Fy2627Start, Fy2627End, Money.Zero, Money.Zero),
            new WithholdingRecognitionUnit(WithholdingRecognitionUnitKind.Voucher, 9901L), 991L));

        Assert.True(outcome.IsTriggerEventMatched);
        Assert.True(outcome.RecognitionResult!.IsThresholdCrossed);
        Assert.Equal(M(2_400m), outcome.RecognitionResult.WithholdingTaxAmount);
    }

    [Theory]
    [InlineData(WithholdingThresholdType.None, WithholdingAggregationPeriod.PerTransaction)]
    [InlineData(WithholdingThresholdType.None, WithholdingAggregationPeriod.FinancialYear)]
    [InlineData(WithholdingThresholdType.SingleTransaction, WithholdingAggregationPeriod.None)]
    [InlineData(WithholdingThresholdType.SingleTransaction, WithholdingAggregationPeriod.FinancialYear)]
    [InlineData(WithholdingThresholdType.AnnualAggregate, WithholdingAggregationPeriod.None)]
    [InlineData(WithholdingThresholdType.AnnualAggregate, WithholdingAggregationPeriod.PerTransaction)]
    [InlineData(WithholdingThresholdType.SingleOrAnnualAggregate, WithholdingAggregationPeriod.None)]
    [InlineData(WithholdingThresholdType.SingleOrAnnualAggregate, WithholdingAggregationPeriod.PerTransaction)]
    public void ThresholdTypeAndAggregationPeriod_InvalidCombinations_AreRejectedInResolveAndEvaluate(
        WithholdingThresholdType thresholdType,
        WithholdingAggregationPeriod aggregationPeriod)
    {
        WithholdingRuleSnapshot invalidRule = CreateSyntheticRule(
            ruleCode: "SYN_INVALID_AGG",
            thresholdType: thresholdType,
            aggregationPeriod: aggregationPeriod,
            singleThreshold: M(30_000m),
            aggregateThreshold: M(100_000m),
            ratePercent: 2m);

        DateOnly dt = new(2026, 6, 15);
        WithholdingPayerProfile payer = new(PartyEntityType.Company, PriorFyTurnoverBand.Above10Cr);
        WithholdingPayeeProfile payee = new(PartyEntityType.Company, ResidencyStatus.Resident, PanStatus.Valid);

        InvalidOperationException resolveEx = Assert.Throws<InvalidOperationException>(() => _engine.ResolveApplicableRule(
            new WithholdingRuleSelectionRequest(
                WithholdingTaxKind.Tds, "SyntheticContractor", dt, payer, payee, [invalidRule])));
        Assert.Contains(thresholdType.ToString(), resolveEx.Message, StringComparison.Ordinal);
        Assert.Contains(aggregationPeriod.ToString(), resolveEx.Message, StringComparison.Ordinal);

        InvalidOperationException evaluateEx = Assert.Throws<InvalidOperationException>(() => _engine.Evaluate(
            new WithholdingEvaluationRequest(
                new WithholdingEvaluationInput(
                    WithholdingTaxKind.Tds, WithholdingSourceEventKind.VoucherCredit,
                    dt, dt, dt, null, M(120_000m), M(120_000m), Money.Zero, Money.Zero, PanStatus.Valid, invalidRule),
                new WithholdingFinancialYearContext(Fy2627Start, Fy2627End, Money.Zero, Money.Zero),
                new WithholdingRecognitionUnit(WithholdingRecognitionUnitKind.Voucher, 9902L), 992L)));
        Assert.Contains(thresholdType.ToString(), evaluateEx.Message, StringComparison.Ordinal);
        Assert.Contains(aggregationPeriod.ToString(), evaluateEx.Message, StringComparison.Ordinal);
    }
}

