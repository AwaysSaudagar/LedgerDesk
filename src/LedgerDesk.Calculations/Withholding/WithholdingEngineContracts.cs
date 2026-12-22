using System.Collections.ObjectModel;
using LedgerDesk.Calculations.Contracts;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Calculations.Withholding;

/// <summary>
/// Reason why a withholding evaluation did not trigger a statutory recognition event (<c>DEC-M227-03</c>).
/// </summary>
public enum WithholdingNonTriggerReason
{
    None = 0,
    TriggerLegNotPresent = 1
}

/// <summary>
/// Statutory deposit schedule category governing government remittance due dates
/// (<c>TAX-SPEC-7.5.3 §7.1</c>, <c>TAX-06</c>, <c>UQ-TAX-05</c>).
/// </summary>
public enum WithholdingDepositCategory
{
    /// <summary>Ordinary monthly remittance schedule (7th of following month; April 30 for March non-Govt TDS; April 7 for March TCS).</summary>
    StandardNonGovernment = 0,

    /// <summary>Challan-cum-statement TDS category (30 days from end of month of recognition; TDS only).</summary>
    ChallanCumStatement = 1,

    /// <summary>Government deductor/collector remitting via book entry without challan (same day).</summary>
    GovernmentWithoutChallan = 2
}

/// <summary>
/// Statutory recognition unit scope used to derive deterministic idempotency keys (<c>TAX-04</c>).
/// </summary>
public enum WithholdingRecognitionUnitKind
{
    Voucher = 0,
    PaymentAllocation = 1,
    UnallocatedAdvance = 2
}

/// <summary>
/// Structured payer/collector entity &amp; turnover profile (<c>TAX-SPEC-7.5.3 §5</c>, <c>TAX-02</c>).
/// </summary>
public sealed record WithholdingPayerProfile
{
    public WithholdingPayerProfile(
        PartyEntityType EntityType,
        PriorFyTurnoverBand PriorFyTurnoverBand)
    {
        if (!Enum.IsDefined(EntityType))
        {
            throw new ArgumentOutOfRangeException(nameof(EntityType), EntityType, "Invalid payer entity type.");
        }

        if (!Enum.IsDefined(PriorFyTurnoverBand))
        {
            throw new ArgumentOutOfRangeException(nameof(PriorFyTurnoverBand), PriorFyTurnoverBand, "Invalid prior-FY turnover band.");
        }

        this.EntityType = EntityType;
        this.PriorFyTurnoverBand = PriorFyTurnoverBand;
    }

    public PartyEntityType EntityType { get; }

    public PriorFyTurnoverBand PriorFyTurnoverBand { get; }
}

/// <summary>
/// Structured payee/collectee entity, residency &amp; PAN profile (<c>TAX-SPEC-7.5.3 §5</c>, <c>TAX-02</c>).
/// </summary>
public sealed record WithholdingPayeeProfile
{
    public WithholdingPayeeProfile(
        PartyEntityType EntityType,
        ResidencyStatus ResidencyStatus,
        PanStatus PanStatus)
    {
        if (!Enum.IsDefined(EntityType))
        {
            throw new ArgumentOutOfRangeException(nameof(EntityType), EntityType, "Invalid payee entity type.");
        }

        if (!Enum.IsDefined(ResidencyStatus))
        {
            throw new ArgumentOutOfRangeException(nameof(ResidencyStatus), ResidencyStatus, "Invalid payee residency status.");
        }

        if (!Enum.IsDefined(PanStatus))
        {
            throw new ArgumentOutOfRangeException(nameof(PanStatus), PanStatus, "Invalid payee PAN status.");
        }

        this.EntityType = EntityType;
        this.ResidencyStatus = ResidencyStatus;
        this.PanStatus = PanStatus;
    }

    public PartyEntityType EntityType { get; }

    public ResidencyStatus ResidencyStatus { get; }

    public PanStatus PanStatus { get; }
}

/// <summary>
/// Explicit caller-supplied Financial Year aggregate history separating ordinary prior withheld base from
/// prior withheld excess base to prevent duplicate withholding (<c>DEC-M227-04</c>, <c>DEC-M227-05</c>).
/// </summary>
public sealed record WithholdingFinancialYearContext
{
    public WithholdingFinancialYearContext(
        DateOnly FinancialYearStart,
        DateOnly FinancialYearEnd,
        Money PriorFinancialYearAggregateBase,
        Money PriorFinancialYearAlreadyWithheldBase,
        Money PriorFinancialYearAlreadyWithheldExcessBase = default)
    {
        if (FinancialYearStart > FinancialYearEnd)
        {
            throw new ArgumentException("FinancialYearStart cannot be later than FinancialYearEnd.", nameof(FinancialYearStart));
        }

        if (PriorFinancialYearAggregateBase.IsNegative)
        {
            throw new ArgumentOutOfRangeException(
                nameof(PriorFinancialYearAggregateBase),
                PriorFinancialYearAggregateBase,
                "PriorFinancialYearAggregateBase cannot be negative.");
        }

        if (PriorFinancialYearAlreadyWithheldBase.IsNegative
            || PriorFinancialYearAlreadyWithheldBase > PriorFinancialYearAggregateBase)
        {
            throw new ArgumentOutOfRangeException(
                nameof(PriorFinancialYearAlreadyWithheldBase),
                PriorFinancialYearAlreadyWithheldBase,
                "PriorFinancialYearAlreadyWithheldBase must be between 0 and PriorFinancialYearAggregateBase.");
        }

        if (PriorFinancialYearAlreadyWithheldExcessBase.IsNegative
            || PriorFinancialYearAlreadyWithheldExcessBase > PriorFinancialYearAlreadyWithheldBase)
        {
            throw new ArgumentOutOfRangeException(
                nameof(PriorFinancialYearAlreadyWithheldExcessBase),
                PriorFinancialYearAlreadyWithheldExcessBase,
                "PriorFinancialYearAlreadyWithheldExcessBase must be between 0 and PriorFinancialYearAlreadyWithheldBase.");
        }

        this.FinancialYearStart = FinancialYearStart;
        this.FinancialYearEnd = FinancialYearEnd;
        this.PriorFinancialYearAggregateBase = PriorFinancialYearAggregateBase;
        this.PriorFinancialYearAlreadyWithheldBase = PriorFinancialYearAlreadyWithheldBase;
        this.PriorFinancialYearAlreadyWithheldExcessBase = PriorFinancialYearAlreadyWithheldExcessBase;
    }

    public DateOnly FinancialYearStart { get; }

    public DateOnly FinancialYearEnd { get; }

    public Money PriorFinancialYearAggregateBase { get; }

    public Money PriorFinancialYearAlreadyWithheldBase { get; }

    public Money PriorFinancialYearAlreadyWithheldExcessBase { get; }
}

/// <summary>
/// Identifies the exact statutory recognition unit for deterministic <c>RecognitionIdempotencyKey</c> generation (<c>TAX-04</c>).
/// </summary>
public sealed record WithholdingRecognitionUnit
{
    public WithholdingRecognitionUnit(
        WithholdingRecognitionUnitKind UnitKind,
        long SourceId)
    {
        if (!Enum.IsDefined(UnitKind))
        {
            throw new ArgumentOutOfRangeException(nameof(UnitKind), UnitKind, "Invalid withholding recognition unit kind.");
        }

        if (SourceId <= 0L)
        {
            throw new ArgumentOutOfRangeException(nameof(SourceId), SourceId, "SourceId must be positive.");
        }

        this.UnitKind = UnitKind;
        this.SourceId = SourceId;
    }

    public WithholdingRecognitionUnitKind UnitKind { get; }

    public long SourceId { get; }
}

/// <summary>
/// Evaluation options defaulting to production-safe CA governance (<see cref="RequireApprovedRule"/> = <c>true</c>; <c>DEC-M227-01</c>).
/// </summary>
public sealed record WithholdingEvaluationOptions
{
    public WithholdingEvaluationOptions(
        bool RequireApprovedRule = true,
        int CurrencyDisplayScale = LedgerDeskConstants.DefaultCurrencyDisplayScale,
        WithholdingDepositCategory DepositCategory = WithholdingDepositCategory.StandardNonGovernment)
    {
        NumericRounding.ValidateDecimalPlaces(CurrencyDisplayScale, nameof(CurrencyDisplayScale));

        if (!Enum.IsDefined(DepositCategory))
        {
            throw new ArgumentOutOfRangeException(nameof(DepositCategory), DepositCategory, "Invalid deposit category.");
        }

        this.RequireApprovedRule = RequireApprovedRule;
        this.CurrencyDisplayScale = CurrencyDisplayScale;
        this.DepositCategory = DepositCategory;
    }

    public bool RequireApprovedRule { get; }

    public int CurrencyDisplayScale { get; }

    public WithholdingDepositCategory DepositCategory { get; }
}

/// <summary>
/// Immutable request wrapping M2.2.1 <see cref="WithholdingEvaluationInput"/> with FY aggregate history,
/// recognition unit identity, optional explicit <see cref="PeriodEndDate"/>, and governance options.
/// </summary>
public sealed record WithholdingEvaluationRequest
{
    public WithholdingEvaluationRequest(
        WithholdingEvaluationInput Input,
        WithholdingFinancialYearContext FinancialYearContext,
        WithholdingRecognitionUnit RecognitionUnit,
        long WithholdingRuleId,
        DateOnly? PeriodEndDate = null,
        WithholdingEvaluationOptions? Options = null)
    {
        Guard.NotNull(Input);
        Guard.NotNull(FinancialYearContext);
        Guard.NotNull(RecognitionUnit);

        if (WithholdingRuleId <= 0L)
        {
            throw new ArgumentOutOfRangeException(nameof(WithholdingRuleId), WithholdingRuleId, "WithholdingRuleId must be positive.");
        }

        this.Input = Input;
        this.FinancialYearContext = FinancialYearContext;
        this.RecognitionUnit = RecognitionUnit;
        this.WithholdingRuleId = WithholdingRuleId;
        this.PeriodEndDate = PeriodEndDate;
        this.Options = Options ?? new WithholdingEvaluationOptions();
    }

    public WithholdingEvaluationInput Input { get; }

    public WithholdingFinancialYearContext FinancialYearContext { get; }

    public WithholdingRecognitionUnit RecognitionUnit { get; }

    public long WithholdingRuleId { get; }

    public DateOnly? PeriodEndDate { get; }

    public WithholdingEvaluationOptions Options { get; }
}

/// <summary>
/// Immutable deposit due-date calculation result exposing statutory basis and provisional status for March TCS (<c>UQ-TAX-05</c>).
/// </summary>
public sealed record WithholdingDepositDueDateResult
{
    public WithholdingDepositDueDateResult(
        DateOnly DueDate,
        StatutoryRegime AppliedRegime,
        WithholdingDepositCategory DepositCategory,
        bool IsProvisionalPendingCaConfirmation,
        string DueDateRuleBasis)
    {
        if (!Enum.IsDefined(AppliedRegime))
        {
            throw new ArgumentOutOfRangeException(nameof(AppliedRegime), AppliedRegime, "Invalid statutory regime.");
        }

        if (!Enum.IsDefined(DepositCategory))
        {
            throw new ArgumentOutOfRangeException(nameof(DepositCategory), DepositCategory, "Invalid deposit category.");
        }

        this.DueDateRuleBasis = Guard.NotNullOrWhiteSpace(DueDateRuleBasis).Trim();
        this.DueDate = DueDate;
        this.AppliedRegime = AppliedRegime;
        this.DepositCategory = DepositCategory;
        this.IsProvisionalPendingCaConfirmation = IsProvisionalPendingCaConfirmation;
    }

    public DateOnly DueDate { get; }

    public StatutoryRegime AppliedRegime { get; }

    public WithholdingDepositCategory DepositCategory { get; }

    public bool IsProvisionalPendingCaConfirmation { get; }

    public string DueDateRuleBasis { get; }
}

/// <summary>
/// Immutable withholding evaluation outcome distinguishing non-triggering events (<c>DEC-M227-03</c>)
/// from triggered evaluations and surfacing explicit <see cref="ExcessAlreadyWithheldBase"/> (<c>DEC-M227-05</c>).
/// </summary>
public sealed record WithholdingEvaluationOutcome
{
    public WithholdingEvaluationOutcome(
        bool IsTriggerEventMatched,
        WithholdingNonTriggerReason NonTriggerReason,
        WithholdingEvaluationResult? RecognitionResult,
        WithholdingDepositDueDateResult? DepositDueDateDetails,
        Money SelectedBase,
        Money CurrentIncrementalBase,
        Money ExcessAlreadyWithheldBase,
        Money NewCumulativeFinancialYearBase)
    {
        if (!Enum.IsDefined(NonTriggerReason))
        {
            throw new ArgumentOutOfRangeException(nameof(NonTriggerReason), NonTriggerReason, "Invalid non-trigger reason.");
        }

        if (IsTriggerEventMatched)
        {
            if (NonTriggerReason != WithholdingNonTriggerReason.None)
            {
                throw new ArgumentException("NonTriggerReason must be None when IsTriggerEventMatched is true.", nameof(NonTriggerReason));
            }

            Guard.NotNull(RecognitionResult);
            Guard.NotNull(DepositDueDateDetails);
        }
        else
        {
            if (NonTriggerReason == WithholdingNonTriggerReason.None)
            {
                throw new ArgumentException("NonTriggerReason must be specified when IsTriggerEventMatched is false.", nameof(NonTriggerReason));
            }

            if (RecognitionResult is not null || DepositDueDateDetails is not null)
            {
                throw new ArgumentException("RecognitionResult and DepositDueDateDetails must be null for non-triggering outcomes.");
            }
        }

        if (SelectedBase.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(SelectedBase), SelectedBase, "SelectedBase cannot be negative.");
        }

        if (CurrentIncrementalBase.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(CurrentIncrementalBase), CurrentIncrementalBase, "CurrentIncrementalBase cannot be negative.");
        }

        if (ExcessAlreadyWithheldBase.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(ExcessAlreadyWithheldBase), ExcessAlreadyWithheldBase, "ExcessAlreadyWithheldBase cannot be negative.");
        }

        if (NewCumulativeFinancialYearBase.IsNegative)
        {
            throw new ArgumentOutOfRangeException(
                nameof(NewCumulativeFinancialYearBase),
                NewCumulativeFinancialYearBase,
                "NewCumulativeFinancialYearBase cannot be negative.");
        }

        this.IsTriggerEventMatched = IsTriggerEventMatched;
        this.NonTriggerReason = NonTriggerReason;
        this.RecognitionResult = RecognitionResult;
        this.DepositDueDateDetails = DepositDueDateDetails;
        this.SelectedBase = SelectedBase;
        this.CurrentIncrementalBase = CurrentIncrementalBase;
        this.ExcessAlreadyWithheldBase = ExcessAlreadyWithheldBase;
        this.NewCumulativeFinancialYearBase = NewCumulativeFinancialYearBase;
    }

    public bool IsTriggerEventMatched { get; }

    public WithholdingNonTriggerReason NonTriggerReason { get; }

    public WithholdingEvaluationResult? RecognitionResult { get; }

    public WithholdingDepositDueDateResult? DepositDueDateDetails { get; }

    public Money SelectedBase { get; }

    public Money CurrentIncrementalBase { get; }

    public Money ExcessAlreadyWithheldBase { get; }

    public Money NewCumulativeFinancialYearBase { get; }
}

/// <summary>
/// Immutable structured rule-selection request (<c>TAX-02</c>, <c>DEC-M227-01</c>, <c>DEC-M227-02</c>).
/// </summary>
public sealed record WithholdingRuleSelectionRequest
{
    public WithholdingRuleSelectionRequest(
        WithholdingTaxKind TaxKind,
        string NatureClassification,
        DateOnly RecognitionDate,
        WithholdingPayerProfile PayerProfile,
        WithholdingPayeeProfile PayeeProfile,
        IReadOnlyList<WithholdingRuleSnapshot> CandidateRules,
        string? SectionCode = null,
        bool RequireApprovedRule = true)
    {
        if (!Enum.IsDefined(TaxKind))
        {
            throw new ArgumentOutOfRangeException(nameof(TaxKind), TaxKind, "Invalid withholding tax kind.");
        }

        this.NatureClassification = Guard.NotNullOrWhiteSpace(NatureClassification).Trim();
        this.SectionCode = string.IsNullOrWhiteSpace(SectionCode) ? null : SectionCode.Trim();

        Guard.NotNull(PayerProfile);
        Guard.NotNull(PayeeProfile);
        Guard.NotNull(CandidateRules);

        List<WithholdingRuleSnapshot> copy = new(CandidateRules.Count);
        foreach (WithholdingRuleSnapshot rule in CandidateRules)
        {
            copy.Add(Guard.NotNull(rule));
        }

        this.TaxKind = TaxKind;
        this.RecognitionDate = RecognitionDate;
        this.PayerProfile = PayerProfile;
        this.PayeeProfile = PayeeProfile;
        this.CandidateRules = new ReadOnlyCollection<WithholdingRuleSnapshot>(copy);
        this.RequireApprovedRule = RequireApprovedRule;
    }

    public WithholdingTaxKind TaxKind { get; }

    public string NatureClassification { get; }

    public DateOnly RecognitionDate { get; }

    public WithholdingPayerProfile PayerProfile { get; }

    public WithholdingPayeeProfile PayeeProfile { get; }

    public IReadOnlyList<WithholdingRuleSnapshot> CandidateRules { get; }

    public string? SectionCode { get; }

    public bool RequireApprovedRule { get; }

    public bool Equals(WithholdingRuleSelectionRequest? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return other is not null
               && TaxKind == other.TaxKind
               && string.Equals(NatureClassification, other.NatureClassification, StringComparison.Ordinal)
               && RecognitionDate == other.RecognitionDate
               && PayerProfile == other.PayerProfile
               && PayeeProfile == other.PayeeProfile
               && string.Equals(SectionCode, other.SectionCode, StringComparison.Ordinal)
               && RequireApprovedRule == other.RequireApprovedRule
               && CandidateRules.SequenceEqual(other.CandidateRules);
    }

    public override int GetHashCode()
    {
        HashCode hash = new();
        hash.Add(TaxKind);
        hash.Add(NatureClassification);
        hash.Add(RecognitionDate);
        hash.Add(PayerProfile);
        hash.Add(PayeeProfile);
        hash.Add(SectionCode);
        hash.Add(RequireApprovedRule);
        foreach (WithholdingRuleSnapshot rule in CandidateRules)
        {
            hash.Add(rule);
        }

        return hash.ToHashCode();
    }
}

/// <summary>
/// Immutable snapshot of a posted withholding event required to derive an append-only reversal event (<c>TAX-03</c>).
/// </summary>
public sealed record WithholdingPostedEventSnapshot
{
    public WithholdingPostedEventSnapshot(
        long WithholdingEventId,
        WithholdingTaxKind TaxKind,
        WithholdingEventKind EventKind,
        DateOnly WithholdingRecognitionDate,
        long WithholdingRuleId,
        string RuleCodeSnapshot,
        StatutoryRegime StatutoryRegimeSnapshot,
        PercentageRate AppliedRateSnapshot,
        Money NetWithholdingBase,
        Money WithholdingTaxAmount)
    {
        if (WithholdingEventId <= 0L)
        {
            throw new ArgumentOutOfRangeException(nameof(WithholdingEventId), WithholdingEventId, "WithholdingEventId must be positive.");
        }

        if (!Enum.IsDefined(TaxKind))
        {
            throw new ArgumentOutOfRangeException(nameof(TaxKind), TaxKind, "Invalid withholding tax kind.");
        }

        if (!Enum.IsDefined(EventKind))
        {
            throw new ArgumentOutOfRangeException(nameof(EventKind), EventKind, "Invalid withholding event kind.");
        }

        if (WithholdingRuleId <= 0L)
        {
            throw new ArgumentOutOfRangeException(nameof(WithholdingRuleId), WithholdingRuleId, "WithholdingRuleId must be positive.");
        }

        this.RuleCodeSnapshot = Guard.NotNullOrWhiteSpace(RuleCodeSnapshot).Trim();

        if (!Enum.IsDefined(StatutoryRegimeSnapshot))
        {
            throw new ArgumentOutOfRangeException(nameof(StatutoryRegimeSnapshot), StatutoryRegimeSnapshot, "Invalid statutory regime snapshot.");
        }

        if (NetWithholdingBase.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(NetWithholdingBase), NetWithholdingBase, "NetWithholdingBase cannot be negative.");
        }

        if (WithholdingTaxAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(WithholdingTaxAmount), WithholdingTaxAmount, "WithholdingTaxAmount cannot be negative.");
        }

        this.WithholdingEventId = WithholdingEventId;
        this.TaxKind = TaxKind;
        this.EventKind = EventKind;
        this.WithholdingRecognitionDate = WithholdingRecognitionDate;
        this.WithholdingRuleId = WithholdingRuleId;
        this.StatutoryRegimeSnapshot = StatutoryRegimeSnapshot;
        this.AppliedRateSnapshot = AppliedRateSnapshot;
        this.NetWithholdingBase = NetWithholdingBase;
        this.WithholdingTaxAmount = WithholdingTaxAmount;
    }

    public long WithholdingEventId { get; }

    public WithholdingTaxKind TaxKind { get; }

    public WithholdingEventKind EventKind { get; }

    public DateOnly WithholdingRecognitionDate { get; }

    public long WithholdingRuleId { get; }

    public string RuleCodeSnapshot { get; }

    public StatutoryRegime StatutoryRegimeSnapshot { get; }

    public PercentageRate AppliedRateSnapshot { get; }

    public Money NetWithholdingBase { get; }

    public Money WithholdingTaxAmount { get; }
}

/// <summary>
/// Immutable append-only reversal descriptor referencing an original posted withholding event (<c>TAX-03</c>).
/// </summary>
public sealed record WithholdingReversalResult
{
    public WithholdingReversalResult(
        long ReversedEventId,
        WithholdingTaxKind TaxKind,
        WithholdingEventKind EventKind,
        DateOnly ReversalDate,
        long WithholdingRuleId,
        string RuleCodeSnapshot,
        StatutoryRegime StatutoryRegimeSnapshot,
        PercentageRate AppliedRateSnapshot,
        Money ReversedNetWithholdingBase,
        Money ReversedWithholdingTaxAmount,
        string ReversalIdempotencyKey)
    {
        if (ReversedEventId <= 0L)
        {
            throw new ArgumentOutOfRangeException(nameof(ReversedEventId), ReversedEventId, "ReversedEventId must be positive.");
        }

        if (!Enum.IsDefined(TaxKind))
        {
            throw new ArgumentOutOfRangeException(nameof(TaxKind), TaxKind, "Invalid withholding tax kind.");
        }

        if (EventKind != WithholdingEventKind.Reversal)
        {
            throw new ArgumentOutOfRangeException(nameof(EventKind), EventKind, "EventKind must be Reversal.");
        }

        if (WithholdingRuleId <= 0L)
        {
            throw new ArgumentOutOfRangeException(nameof(WithholdingRuleId), WithholdingRuleId, "WithholdingRuleId must be positive.");
        }

        this.RuleCodeSnapshot = Guard.NotNullOrWhiteSpace(RuleCodeSnapshot).Trim();

        if (!Enum.IsDefined(StatutoryRegimeSnapshot))
        {
            throw new ArgumentOutOfRangeException(nameof(StatutoryRegimeSnapshot), StatutoryRegimeSnapshot, "Invalid statutory regime snapshot.");
        }

        if (ReversedNetWithholdingBase.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(ReversedNetWithholdingBase), ReversedNetWithholdingBase, "ReversedNetWithholdingBase cannot be negative.");
        }

        if (ReversedWithholdingTaxAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(ReversedWithholdingTaxAmount), ReversedWithholdingTaxAmount, "ReversedWithholdingTaxAmount cannot be negative.");
        }

        this.ReversalIdempotencyKey = Guard.NotNullOrWhiteSpace(ReversalIdempotencyKey).Trim();
        if (this.ReversalIdempotencyKey.Length < 8)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ReversalIdempotencyKey),
                ReversalIdempotencyKey,
                "ReversalIdempotencyKey must be at least 8 characters.");
        }

        this.ReversedEventId = ReversedEventId;
        this.TaxKind = TaxKind;
        this.EventKind = EventKind;
        this.ReversalDate = ReversalDate;
        this.WithholdingRuleId = WithholdingRuleId;
        this.StatutoryRegimeSnapshot = StatutoryRegimeSnapshot;
        this.AppliedRateSnapshot = AppliedRateSnapshot;
        this.ReversedNetWithholdingBase = ReversedNetWithholdingBase;
        this.ReversedWithholdingTaxAmount = ReversedWithholdingTaxAmount;
    }

    public long ReversedEventId { get; }

    public WithholdingTaxKind TaxKind { get; }

    public WithholdingEventKind EventKind { get; }

    public DateOnly ReversalDate { get; }

    public long WithholdingRuleId { get; }

    public string RuleCodeSnapshot { get; }

    public StatutoryRegime StatutoryRegimeSnapshot { get; }

    public PercentageRate AppliedRateSnapshot { get; }

    public Money ReversedNetWithholdingBase { get; }

    public Money ReversedWithholdingTaxAmount { get; }

    public string ReversalIdempotencyKey { get; }
}

/// <summary>
/// Explicit validation exception raised when a payee carries <see cref="PanStatus.Unverified"/> (<c>DEC-M227-02</c>).
/// Never auto-classifies unverified PANs as Missing or Inoperative.
/// </summary>
public sealed class UnverifiedPanException : ArgumentException
{
    public UnverifiedPanException()
        : base("Payee PAN status is Unverified; verify PAN status explicitly before evaluating withholding (DEC-M227-02).")
    {
    }

    public UnverifiedPanException(string message)
        : base(message)
    {
    }

    public UnverifiedPanException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public UnverifiedPanException(string message, string? paramName)
        : base(message, paramName)
    {
    }
}

/// <summary>
/// Raised when no withholding rule matches the resolved statutory regime and effective-date window
/// on <c>withholding_recognition_date</c> (<c>WHT_RULE_EFFECTIVE_DATE_MISMATCH</c>, <c>TAX-01</c>).
/// </summary>
public sealed class WithholdingRuleEffectiveDateException : InvalidOperationException
{
    public WithholdingRuleEffectiveDateException()
        : base("Withholding rule is not effective for the resolved statutory regime and recognition date.")
    {
    }

    public WithholdingRuleEffectiveDateException(string message)
        : base(message)
    {
    }

    public WithholdingRuleEffectiveDateException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public WithholdingRuleEffectiveDateException(string ruleCode, DateOnly recognitionDate, StatutoryRegime expectedRegime)
        : base($"Rule '{ruleCode}' is not effective on {recognitionDate:yyyy-MM-dd} under statutory regime '{expectedRegime}' (WHT_RULE_EFFECTIVE_DATE_MISMATCH).")
    {
        RuleCode = ruleCode;
        RecognitionDate = recognitionDate;
        ExpectedRegime = expectedRegime;
    }

    public string? RuleCode { get; }

    public DateOnly RecognitionDate { get; }

    public StatutoryRegime ExpectedRegime { get; }
}

/// <summary>
/// Raised when the highest applicable withholding rule is <see cref="WithholdingRuleReviewStatus.Draft"/> or
/// <see cref="WithholdingRuleReviewStatus.PendingProfessionalReview"/> while <c>RequireApprovedRule</c> is enabled
/// (<c>DEC-M227-01</c>, <c>TAX-GATE-01</c>).
/// </summary>
public sealed class UnapprovedWithholdingRuleException : InvalidOperationException
{
    public UnapprovedWithholdingRuleException()
        : base("Withholding rule requires ApprovedByCA review status before production evaluation (TAX-GATE-01).")
    {
    }

    public UnapprovedWithholdingRuleException(string message)
        : base(message)
    {
    }

    public UnapprovedWithholdingRuleException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public UnapprovedWithholdingRuleException(string ruleCode, int ruleVersion, WithholdingRuleReviewStatus reviewStatus)
        : base($"Applicable withholding rule '{ruleCode}' (version {ruleVersion}) has review status '{reviewStatus}'; ApprovedByCA is required (TAX-GATE-01).")
    {
        RuleCode = ruleCode;
        RuleVersion = ruleVersion;
        ReviewStatus = reviewStatus;
    }

    public string? RuleCode { get; }

    public int RuleVersion { get; }

    public WithholdingRuleReviewStatus ReviewStatus { get; }
}

/// <summary>
/// Raised when rule selection yields multiple distinct applicable <c>RuleCode</c>s or multiple candidates
/// sharing the same highest applicable <c>RuleVersion</c>.
/// </summary>
public sealed class AmbiguousWithholdingRuleException : InvalidOperationException
{
    public AmbiguousWithholdingRuleException()
        : base("Multiple applicable withholding rules matched ambiguously.")
    {
    }

    public AmbiguousWithholdingRuleException(string message)
        : base(message)
    {
    }

    public AmbiguousWithholdingRuleException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

