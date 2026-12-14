using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Calculations.Contracts;

/// <summary>
/// Immutable effective-dated TDS/TCS rule snapshot contract matching <c>withholding_tax_rules</c>
/// (<c>TAX-SPEC-7.5.3 §5</c>, <c>company-schema.sql</c>). Contains zero hardcoded statutory rate seed data.
/// </summary>
public sealed record WithholdingRuleSnapshot
{
    public WithholdingRuleSnapshot(
        string RuleCode,
        StatutoryRegime StatutoryRegime,
        WithholdingTaxKind TaxKind,
        string SectionCode,
        string NatureClassification,
        DateOnly EffectiveFrom,
        DateOnly? EffectiveTo,
        WithholdingTriggerEventType TriggerEventType,
        PanCondition PanCondition,
        WithholdingThresholdType ThresholdType,
        WithholdingAggregationPeriod AggregationPeriod,
        Money SingleThreshold,
        Money AggregateThreshold,
        WithholdingCalculationBase CalculationBase,
        PercentageRate Rate,
        WithholdingRoundingMethod RoundingMethod,
        int RuleVersion,
        WithholdingRuleReviewStatus ReviewStatus,
        string? TableItemRef = null,
        WithholdingPayerEligibility PayerEligibility = WithholdingPayerEligibility.Any,
        WithholdingPayeeEligibility PayeeEligibility = WithholdingPayeeEligibility.Any,
        bool SurchargeApplicable = false,
        bool CessApplicable = false)
    {
        this.RuleCode = Guard.NotNullOrWhiteSpace(RuleCode).Trim();
        this.SectionCode = Guard.NotNullOrWhiteSpace(SectionCode).Trim();
        this.NatureClassification = Guard.NotNullOrWhiteSpace(NatureClassification).Trim();
        this.TableItemRef = string.IsNullOrWhiteSpace(TableItemRef) ? null : TableItemRef.Trim();

        if (!Enum.IsDefined(StatutoryRegime))
        {
            throw new ArgumentOutOfRangeException(nameof(StatutoryRegime), StatutoryRegime, "Invalid statutory regime.");
        }

        if (!Enum.IsDefined(TaxKind))
        {
            throw new ArgumentOutOfRangeException(nameof(TaxKind), TaxKind, "Invalid withholding tax kind.");
        }

        if (!Enum.IsDefined(TriggerEventType))
        {
            throw new ArgumentOutOfRangeException(nameof(TriggerEventType), TriggerEventType, "Invalid withholding trigger event type.");
        }

        if (!IsTriggerCompatibleWithTaxKind(TaxKind, TriggerEventType))
        {
            throw new ArgumentException(
                $"TriggerEventType '{TriggerEventType}' is not valid for TaxKind '{TaxKind}' (company-schema.sql TAX-01/TAX-02 constraint).",
                nameof(TriggerEventType));
        }

        if (EffectiveTo.HasValue && EffectiveFrom > EffectiveTo.Value)
        {
            throw new ArgumentException("EffectiveFrom cannot be later than EffectiveTo.", nameof(EffectiveFrom));
        }

        if (!Enum.IsDefined(PanCondition))
        {
            throw new ArgumentOutOfRangeException(nameof(PanCondition), PanCondition, "Invalid PAN condition.");
        }

        if (!Enum.IsDefined(ThresholdType))
        {
            throw new ArgumentOutOfRangeException(nameof(ThresholdType), ThresholdType, "Invalid threshold type.");
        }

        if (!Enum.IsDefined(AggregationPeriod))
        {
            throw new ArgumentOutOfRangeException(nameof(AggregationPeriod), AggregationPeriod, "Invalid aggregation period.");
        }

        if (SingleThreshold.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(SingleThreshold), SingleThreshold, "SingleThreshold cannot be negative.");
        }

        if (AggregateThreshold.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(AggregateThreshold), AggregateThreshold, "AggregateThreshold cannot be negative.");
        }

        if (!Enum.IsDefined(CalculationBase))
        {
            throw new ArgumentOutOfRangeException(nameof(CalculationBase), CalculationBase, "Invalid calculation base.");
        }

        if (!Enum.IsDefined(RoundingMethod))
        {
            throw new ArgumentOutOfRangeException(nameof(RoundingMethod), RoundingMethod, "Invalid withholding rounding method.");
        }

        if (RuleVersion < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(RuleVersion), RuleVersion, "RuleVersion must be at least 1.");
        }

        if (!Enum.IsDefined(ReviewStatus))
        {
            throw new ArgumentOutOfRangeException(nameof(ReviewStatus), ReviewStatus, "Invalid rule review status.");
        }

        if (!Enum.IsDefined(PayerEligibility))
        {
            throw new ArgumentOutOfRangeException(nameof(PayerEligibility), PayerEligibility, "Invalid payer eligibility.");
        }

        if (!Enum.IsDefined(PayeeEligibility))
        {
            throw new ArgumentOutOfRangeException(nameof(PayeeEligibility), PayeeEligibility, "Invalid payee eligibility.");
        }

        this.StatutoryRegime = StatutoryRegime;
        this.TaxKind = TaxKind;
        this.EffectiveFrom = EffectiveFrom;
        this.EffectiveTo = EffectiveTo;
        this.TriggerEventType = TriggerEventType;
        this.PanCondition = PanCondition;
        this.ThresholdType = ThresholdType;
        this.AggregationPeriod = AggregationPeriod;
        this.SingleThreshold = SingleThreshold;
        this.AggregateThreshold = AggregateThreshold;
        this.CalculationBase = CalculationBase;
        this.Rate = Rate;
        this.RoundingMethod = RoundingMethod;
        this.RuleVersion = RuleVersion;
        this.ReviewStatus = ReviewStatus;
        this.PayerEligibility = PayerEligibility;
        this.PayeeEligibility = PayeeEligibility;
        this.SurchargeApplicable = SurchargeApplicable;
        this.CessApplicable = CessApplicable;
    }

    public string RuleCode { get; }

    public StatutoryRegime StatutoryRegime { get; }

    public WithholdingTaxKind TaxKind { get; }

    public string SectionCode { get; }

    public string? TableItemRef { get; }

    public string NatureClassification { get; }

    public DateOnly EffectiveFrom { get; }

    public DateOnly? EffectiveTo { get; }

    public WithholdingTriggerEventType TriggerEventType { get; }

    public PanCondition PanCondition { get; }

    public WithholdingThresholdType ThresholdType { get; }

    public WithholdingAggregationPeriod AggregationPeriod { get; }

    public Money SingleThreshold { get; }

    public Money AggregateThreshold { get; }

    public WithholdingCalculationBase CalculationBase { get; }

    public PercentageRate Rate { get; }

    public WithholdingRoundingMethod RoundingMethod { get; }

    public int RuleVersion { get; }

    public WithholdingRuleReviewStatus ReviewStatus { get; }

    public WithholdingPayerEligibility PayerEligibility { get; }

    public WithholdingPayeeEligibility PayeeEligibility { get; }

    public bool SurchargeApplicable { get; }

    public bool CessApplicable { get; }

    public bool IsEffectiveOn(DateOnly recognitionDate) =>
        recognitionDate >= EffectiveFrom && (!EffectiveTo.HasValue || recognitionDate <= EffectiveTo.Value);

    private static bool IsTriggerCompatibleWithTaxKind(WithholdingTaxKind taxKind, WithholdingTriggerEventType trigger) =>
        taxKind switch
        {
            WithholdingTaxKind.Tds => trigger is WithholdingTriggerEventType.CreditOrPaymentEarlier
                or WithholdingTriggerEventType.PaymentOnly
                or WithholdingTriggerEventType.PeriodEndOrPayment,
            WithholdingTaxKind.Tcs => trigger is WithholdingTriggerEventType.DebitOrReceiptEarlier
                or WithholdingTriggerEventType.ReceiptOnly,
            _ => false
        };
}

/// <summary>
/// Immutable event-date-driven withholding evaluation input contract (<c>TAX-SPEC-7.5.3 §4</c>).
/// Separates document date, posting date, credit/debit date, and payment/receipt date explicitly.
/// </summary>
public sealed record WithholdingEvaluationInput
{
    public WithholdingEvaluationInput(
        WithholdingTaxKind TaxKind,
        WithholdingSourceEventKind SourceEventKind,
        DateOnly? DocumentDate,
        DateOnly PostingDate,
        DateOnly? StatutoryCreditOrDebitDate,
        DateOnly? PaymentOrReceiptDate,
        Money GrossEventAmount,
        Money TaxableBase,
        Money AlreadyWithheldBase,
        Money PriorFinancialYearAggregateBase,
        PanStatus PayeePanStatus,
        WithholdingRuleSnapshot Rule)
    {
        if (!Enum.IsDefined(TaxKind))
        {
            throw new ArgumentOutOfRangeException(nameof(TaxKind), TaxKind, "Invalid withholding tax kind.");
        }

        if (!Enum.IsDefined(SourceEventKind))
        {
            throw new ArgumentOutOfRangeException(nameof(SourceEventKind), SourceEventKind, "Invalid source event kind.");
        }

        if (!StatutoryCreditOrDebitDate.HasValue && !PaymentOrReceiptDate.HasValue)
        {
            throw new ArgumentException("At least one statutory trigger date (StatutoryCreditOrDebitDate or PaymentOrReceiptDate) must be supplied.");
        }

        if (GrossEventAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(GrossEventAmount), GrossEventAmount, "GrossEventAmount cannot be negative.");
        }

        if (TaxableBase.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(TaxableBase), TaxableBase, "TaxableBase cannot be negative.");
        }

        if (AlreadyWithheldBase.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(AlreadyWithheldBase), AlreadyWithheldBase, "AlreadyWithheldBase cannot be negative.");
        }

        if (PriorFinancialYearAggregateBase.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(PriorFinancialYearAggregateBase), PriorFinancialYearAggregateBase, "PriorFinancialYearAggregateBase cannot be negative.");
        }

        if (!Enum.IsDefined(PayeePanStatus))
        {
            throw new ArgumentOutOfRangeException(nameof(PayeePanStatus), PayeePanStatus, "Invalid payee PAN status.");
        }

        Guard.NotNull(Rule);
        if (Rule.TaxKind != TaxKind)
        {
            throw new ArgumentException($"Rule TaxKind '{Rule.TaxKind}' does not match evaluation TaxKind '{TaxKind}'.", nameof(Rule));
        }

        this.TaxKind = TaxKind;
        this.SourceEventKind = SourceEventKind;
        this.DocumentDate = DocumentDate;
        this.PostingDate = PostingDate;
        this.StatutoryCreditOrDebitDate = StatutoryCreditOrDebitDate;
        this.PaymentOrReceiptDate = PaymentOrReceiptDate;
        this.GrossEventAmount = GrossEventAmount;
        this.TaxableBase = TaxableBase;
        this.AlreadyWithheldBase = AlreadyWithheldBase;
        this.PriorFinancialYearAggregateBase = PriorFinancialYearAggregateBase;
        this.PayeePanStatus = PayeePanStatus;
        this.Rule = Rule;
    }

    public WithholdingTaxKind TaxKind { get; }

    public WithholdingSourceEventKind SourceEventKind { get; }

    public DateOnly? DocumentDate { get; }

    public DateOnly PostingDate { get; }

    public DateOnly? StatutoryCreditOrDebitDate { get; }

    public DateOnly? PaymentOrReceiptDate { get; }

    public Money GrossEventAmount { get; }

    public Money TaxableBase { get; }

    public Money AlreadyWithheldBase { get; }

    public Money PriorFinancialYearAggregateBase { get; }

    public PanStatus PayeePanStatus { get; }

    public WithholdingRuleSnapshot Rule { get; }
}

/// <summary>
/// Immutable withholding evaluation result contract (<c>TAX-SPEC-7.5.3 §4–§5</c>).
/// </summary>
public sealed record WithholdingEvaluationResult
{
    public WithholdingEvaluationResult(
        WithholdingTaxKind TaxKind,
        DateOnly WithholdingRecognitionDate,
        DateOnly DepositDueDate,
        string AppliedRuleCode,
        StatutoryRegime AppliedRegime,
        PercentageRate AppliedRate,
        Money NetWithholdingBase,
        Money WithholdingTaxAmount,
        bool IsThresholdCrossed,
        string RecognitionIdempotencyKey)
    {
        if (!Enum.IsDefined(TaxKind))
        {
            throw new ArgumentOutOfRangeException(nameof(TaxKind), TaxKind, "Invalid withholding tax kind.");
        }

        if (DepositDueDate < WithholdingRecognitionDate)
        {
            throw new ArgumentException("DepositDueDate cannot precede WithholdingRecognitionDate.", nameof(DepositDueDate));
        }

        this.AppliedRuleCode = Guard.NotNullOrWhiteSpace(AppliedRuleCode).Trim();

        if (!Enum.IsDefined(AppliedRegime))
        {
            throw new ArgumentOutOfRangeException(nameof(AppliedRegime), AppliedRegime, "Invalid statutory regime.");
        }

        if (NetWithholdingBase.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(NetWithholdingBase), NetWithholdingBase, "NetWithholdingBase cannot be negative.");
        }

        if (WithholdingTaxAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(WithholdingTaxAmount), WithholdingTaxAmount, "WithholdingTaxAmount cannot be negative.");
        }

        this.RecognitionIdempotencyKey = Guard.NotNullOrWhiteSpace(RecognitionIdempotencyKey).Trim();
        if (this.RecognitionIdempotencyKey.Length < 8)
        {
            throw new ArgumentOutOfRangeException(
                nameof(RecognitionIdempotencyKey),
                RecognitionIdempotencyKey,
                "RecognitionIdempotencyKey must be at least 8 characters (company-schema.sql TAX-04).");
        }

        this.TaxKind = TaxKind;
        this.WithholdingRecognitionDate = WithholdingRecognitionDate;
        this.DepositDueDate = DepositDueDate;
        this.AppliedRegime = AppliedRegime;
        this.AppliedRate = AppliedRate;
        this.NetWithholdingBase = NetWithholdingBase;
        this.WithholdingTaxAmount = WithholdingTaxAmount;
        this.IsThresholdCrossed = IsThresholdCrossed;
    }

    public WithholdingTaxKind TaxKind { get; }

    public DateOnly WithholdingRecognitionDate { get; }

    public DateOnly DepositDueDate { get; }

    public string AppliedRuleCode { get; }

    public StatutoryRegime AppliedRegime { get; }

    public PercentageRate AppliedRate { get; }

    public Money NetWithholdingBase { get; }

    public Money WithholdingTaxAmount { get; }

    public bool IsThresholdCrossed { get; }

    public string RecognitionIdempotencyKey { get; }
}
