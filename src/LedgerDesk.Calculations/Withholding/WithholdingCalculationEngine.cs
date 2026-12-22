using System.Globalization;
using LedgerDesk.Calculations.Contracts;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Calculations.Withholding;

/// <summary>
/// Pure, deterministic implementation of <see cref="IWithholdingCalculationEngine"/>
/// (<c>TAX-SPEC-7.5.3 §4–§5, §7</c>; <c>DEC-M227-01</c> through <c>DEC-M227-06</c>).
/// Zero hardcoded statutory rate tables, zero floating-point math, zero persistence or GL side effects.
/// </summary>
public sealed class WithholdingCalculationEngine : IWithholdingCalculationEngine
{
    public static readonly DateOnly ItAct2025EffectiveDate = new(2026, 4, 1);

    private const decimal TaxRateMoneyDivisor = LedgerDeskConstants.MoneyScale * LedgerDeskConstants.PercentageDivisor;

    public StatutoryRegime ResolveStatutoryRegime(DateOnly withholdingRecognitionDate) =>
        withholdingRecognitionDate >= ItAct2025EffectiveDate
            ? StatutoryRegime.ItAct2025
            : StatutoryRegime.ItAct1961;

    public DateOnly? ResolveRecognitionDate(
        WithholdingTriggerEventType triggerEventType,
        DateOnly? statutoryCreditOrDebitDate,
        DateOnly? paymentOrReceiptDate,
        DateOnly? periodEndDate = null)
    {
        if (!Enum.IsDefined(triggerEventType))
        {
            throw new ArgumentOutOfRangeException(nameof(triggerEventType), triggerEventType, "Invalid withholding trigger event type.");
        }

        return triggerEventType switch
        {
            WithholdingTriggerEventType.CreditOrPaymentEarlier or WithholdingTriggerEventType.DebitOrReceiptEarlier =>
                ResolveEarlierRequiredDate(
                    statutoryCreditOrDebitDate,
                    paymentOrReceiptDate,
                    $"Trigger '{triggerEventType}' requires at least one of StatutoryCreditOrDebitDate or PaymentOrReceiptDate."),

            WithholdingTriggerEventType.PaymentOnly or WithholdingTriggerEventType.ReceiptOnly =>
                paymentOrReceiptDate,

            WithholdingTriggerEventType.PeriodEndOrPayment =>
                ResolveEarlierRequiredDate(
                    periodEndDate,
                    paymentOrReceiptDate,
                    "Trigger 'PeriodEndOrPayment' requires at least one of PeriodEndDate or PaymentOrReceiptDate (never falls back to StatutoryCreditOrDebitDate, DocumentDate, or PostingDate)."),

            _ => throw new ArgumentOutOfRangeException(nameof(triggerEventType), triggerEventType, "Unsupported withholding trigger event type.")
        };
    }

    public WithholdingDepositDueDateResult CalculateDepositDueDate(
        WithholdingTaxKind taxKind,
        DateOnly recognitionDate,
        WithholdingDepositCategory depositCategory = WithholdingDepositCategory.StandardNonGovernment)
    {
        if (!Enum.IsDefined(taxKind))
        {
            throw new ArgumentOutOfRangeException(nameof(taxKind), taxKind, "Invalid withholding tax kind.");
        }

        if (!Enum.IsDefined(depositCategory))
        {
            throw new ArgumentOutOfRangeException(nameof(depositCategory), depositCategory, "Invalid deposit category.");
        }

        if (taxKind == WithholdingTaxKind.Tcs && depositCategory == WithholdingDepositCategory.ChallanCumStatement)
        {
            throw new ArgumentException(
                "ChallanCumStatement deposit schedule is valid only for specified TDS sections, not TCS.",
                nameof(depositCategory));
        }

        StatutoryRegime regime = ResolveStatutoryRegime(recognitionDate);

        if (depositCategory == WithholdingDepositCategory.GovernmentWithoutChallan)
        {
            string basis = regime == StatutoryRegime.ItAct2025
                ? "ITRules2026.Rule218.GovtBookEntrySameDay"
                : "ITRules1962.Rule30_37CA.GovtBookEntrySameDay";

            return new WithholdingDepositDueDateResult(
                DueDate: recognitionDate,
                AppliedRegime: regime,
                DepositCategory: depositCategory,
                IsProvisionalPendingCaConfirmation: false,
                DueDateRuleBasis: basis);
        }

        if (depositCategory == WithholdingDepositCategory.ChallanCumStatement)
        {
            DateOnly endOfMonth = new(
                recognitionDate.Year,
                recognitionDate.Month,
                DateTime.DaysInMonth(recognitionDate.Year, recognitionDate.Month));
            DateOnly dueDate = endOfMonth.AddDays(30);
            string basis = regime == StatutoryRegime.ItAct2025
                ? "ITRules2026.Rule218_3.ChallanCumStatement30Days"
                : "ITRules1962.Rule30.ChallanCumStatement30Days";

            return new WithholdingDepositDueDateResult(
                DueDate: dueDate,
                AppliedRegime: regime,
                DepositCategory: depositCategory,
                IsProvisionalPendingCaConfirmation: false,
                DueDateRuleBasis: basis);
        }

        // StandardNonGovernment schedule.
        if (taxKind == WithholdingTaxKind.Tds)
        {
            if (recognitionDate.Month == 3)
            {
                DateOnly marchDue = new(recognitionDate.Year, 4, 30);
                string basis = regime == StatutoryRegime.ItAct2025
                    ? "ITRules2026.Rule218.MarchTdsApril30"
                    : "ITRules1962.Rule30.MarchTdsApril30";

                return new WithholdingDepositDueDateResult(
                    DueDate: marchDue,
                    AppliedRegime: regime,
                    DepositCategory: depositCategory,
                    IsProvisionalPendingCaConfirmation: false,
                    DueDateRuleBasis: basis);
            }

            DateOnly nextMonthSeventh = GetSeventhOfFollowingMonth(recognitionDate);
            string stdBasis = regime == StatutoryRegime.ItAct2025
                ? "ITRules2026.Rule218.StandardSeventh"
                : "ITRules1962.Rule30.StandardSeventh";

            return new WithholdingDepositDueDateResult(
                DueDate: nextMonthSeventh,
                AppliedRegime: regime,
                DepositCategory: depositCategory,
                IsProvisionalPendingCaConfirmation: false,
                DueDateRuleBasis: stdBasis);
        }

        // StandardNonGovernment TCS schedule.
        DateOnly tcsDueDate = GetSeventhOfFollowingMonth(recognitionDate);
        bool isProvisionalMarchTcs = regime == StatutoryRegime.ItAct2025 && recognitionDate.Month == 3;
        string tcsBasis = regime == StatutoryRegime.ItAct1961
            ? "ITRules1962.Rule37CA.TcsSeventh"
            : isProvisionalMarchTcs
                ? "ITRules2026.Rule218.MarchTcsProvisionalApril7_UQ_TAX_05"
                : "ITRules2026.Rule218.TcsStandardSeventh";

        return new WithholdingDepositDueDateResult(
            DueDate: tcsDueDate,
            AppliedRegime: regime,
            DepositCategory: depositCategory,
            IsProvisionalPendingCaConfirmation: isProvisionalMarchTcs,
            DueDateRuleBasis: tcsBasis);
    }

    public string BuildRecognitionIdempotencyKey(
        WithholdingRecognitionUnit unit,
        WithholdingTaxKind taxKind,
        long withholdingRuleId)
    {
        Guard.NotNull(unit);

        if (!Enum.IsDefined(taxKind))
        {
            throw new ArgumentOutOfRangeException(nameof(taxKind), taxKind, "Invalid withholding tax kind.");
        }

        if (withholdingRuleId <= 0L)
        {
            throw new ArgumentOutOfRangeException(nameof(withholdingRuleId), withholdingRuleId, "WithholdingRuleId must be positive.");
        }

        string taxCode = FormatTaxKindCode(taxKind);
        string sourceId = unit.SourceId.ToString(CultureInfo.InvariantCulture);
        string ruleId = withholdingRuleId.ToString(CultureInfo.InvariantCulture);

        return unit.UnitKind switch
        {
            WithholdingRecognitionUnitKind.Voucher => $"Voucher:{sourceId}:{taxCode}:Rule:{ruleId}:Recognition",
            WithholdingRecognitionUnitKind.PaymentAllocation => $"PaymentAlloc:{sourceId}:{taxCode}:Rule:{ruleId}:Recognition",
            WithholdingRecognitionUnitKind.UnallocatedAdvance => $"AdvancePayment:{sourceId}:{taxCode}:Rule:{ruleId}:Recognition",
            _ => throw new ArgumentOutOfRangeException(nameof(unit), unit.UnitKind, "Unsupported withholding recognition unit kind.")
        };
    }

    public Money RoundWithholdingTax(
        decimal exactTaxAmount,
        WithholdingRoundingMethod roundingMethod,
        int currencyDisplayScale = LedgerDeskConstants.DefaultCurrencyDisplayScale)
    {
        if (exactTaxAmount < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(exactTaxAmount), exactTaxAmount, "Withholding tax amount cannot be negative.");
        }

        if (!Enum.IsDefined(roundingMethod))
        {
            throw new ArgumentOutOfRangeException(nameof(roundingMethod), roundingMethod, "Invalid withholding rounding method.");
        }

        NumericRounding.ValidateDecimalPlaces(currencyDisplayScale, nameof(currencyDisplayScale));

        return roundingMethod switch
        {
            WithholdingRoundingMethod.CurrencyDisplayScale =>
                Money.FromDecimalExact(NumericRounding.Round(exactTaxAmount, currencyDisplayScale, RoundingMode.AwayFromZero)),

            WithholdingRoundingMethod.NearestRupee =>
                Money.FromDecimalExact(NumericRounding.Round(exactTaxAmount, 0, RoundingMode.AwayFromZero)),

            WithholdingRoundingMethod.FloorRupee =>
                Money.FromDecimalExact(NumericRounding.Round(exactTaxAmount, 0, RoundingMode.Floor)),

            WithholdingRoundingMethod.CeilingRupee =>
                Money.FromDecimalExact(NumericRounding.Round(exactTaxAmount, 0, RoundingMode.Ceiling)),

            // Statutory Section 288B: ignore paise, then round to nearest Rs. 10 (>= 5 rounds up).
            WithholdingRoundingMethod.Section288BNearestTen =>
                RoundSection288B(exactTaxAmount),

            _ => throw new ArgumentOutOfRangeException(nameof(roundingMethod), roundingMethod, "Unsupported withholding rounding method.")
        };
    }

    public WithholdingRuleSnapshot ResolveApplicableRule(WithholdingRuleSelectionRequest request)
    {
        Guard.NotNull(request);

        // Step 0 (DEC-M227-02): Reject Unverified PAN explicitly before any filtering.
        PanCondition requiredPanCondition = ResolveRequiredPanCondition(request.PayeeProfile.PanStatus, nameof(request));
        StatutoryRegime expectedRegime = ResolveStatutoryRegime(request.RecognitionDate);

        // Stage 1: TaxKind, NatureClassification, and optional SectionCode identity filter.
        List<WithholdingRuleSnapshot> identityMatches = [];
        foreach (WithholdingRuleSnapshot candidate in request.CandidateRules)
        {
            if (candidate.TaxKind != request.TaxKind)
            {
                continue;
            }

            if (!string.Equals(candidate.NatureClassification, request.NatureClassification, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (request.SectionCode is not null
                && !string.Equals(candidate.SectionCode, request.SectionCode, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            identityMatches.Add(candidate);
        }

        // Stage 2: Payer, Payee, and PAN eligibility filter (strictly BEFORE governance).
        List<WithholdingRuleSnapshot> eligibleMatches = [];
        foreach (WithholdingRuleSnapshot candidate in identityMatches)
        {
            if (!MatchesPayerEligibility(candidate.PayerEligibility, request.PayerProfile))
            {
                continue;
            }

            if (!MatchesPayeeEligibility(candidate.PayeeEligibility, request.PayeeProfile))
            {
                continue;
            }

            if (candidate.PanCondition != requiredPanCondition)
            {
                continue;
            }

            eligibleMatches.Add(candidate);
        }

        if (eligibleMatches.Count == 0)
        {
            throw new InvalidOperationException(
                $"No eligible {request.TaxKind} withholding rule matched nature '{request.NatureClassification}' for the supplied payer, payee, and PAN profile.");
        }

        // Stage 3: Statutory regime and effective-date window filter (strictly BEFORE governance).
        List<WithholdingRuleSnapshot> effectiveMatches = [];
        foreach (WithholdingRuleSnapshot candidate in eligibleMatches)
        {
            if (candidate.StatutoryRegime == expectedRegime && candidate.IsEffectiveOn(request.RecognitionDate))
            {
                effectiveMatches.Add(candidate);
            }
        }

        if (effectiveMatches.Count == 0)
        {
            throw new WithholdingRuleEffectiveDateException(
                eligibleMatches[0].RuleCode,
                request.RecognitionDate,
                expectedRegime);
        }

        // Stage 4: Exclude Superseded rules unconditionally (DEC-M227-01).
        List<WithholdingRuleSnapshot> nonSuperseded = [];
        foreach (WithholdingRuleSnapshot candidate in effectiveMatches)
        {
            if (candidate.ReviewStatus != WithholdingRuleReviewStatus.Superseded)
            {
                nonSuperseded.Add(candidate);
            }
        }

        if (nonSuperseded.Count == 0)
        {
            throw new InvalidOperationException(
                $"All effective {request.TaxKind} withholding rules for nature '{request.NatureClassification}' on {request.RecognitionDate:yyyy-MM-dd} are Superseded.");
        }

        // Stage 5: Cross-RuleCode ambiguity check & highest applicable version selection (BEFORE approval gate).
        HashSet<string> distinctRuleCodes = new(StringComparer.OrdinalIgnoreCase);
        foreach (WithholdingRuleSnapshot candidate in nonSuperseded)
        {
            distinctRuleCodes.Add(candidate.RuleCode);
        }

        if (distinctRuleCodes.Count > 1)
        {
            throw new AmbiguousWithholdingRuleException(
                $"Multiple distinct applicable withholding rules ({string.Join(", ", distinctRuleCodes.Order(StringComparer.OrdinalIgnoreCase))}) matched nature '{request.NatureClassification}' on {request.RecognitionDate:yyyy-MM-dd}.");
        }

        int maxVersion = nonSuperseded.Max(static r => r.RuleVersion);
        List<WithholdingRuleSnapshot> highestVersionMatches = nonSuperseded
            .Where(r => r.RuleVersion == maxVersion)
            .ToList();

        if (highestVersionMatches.Count > 1)
        {
            throw new AmbiguousWithholdingRuleException(
                $"Multiple applicable candidates share highest RuleVersion {maxVersion} for rule '{highestVersionMatches[0].RuleCode}' on {request.RecognitionDate:yyyy-MM-dd}.");
        }

        WithholdingRuleSnapshot selectedRule = highestVersionMatches[0];

        // Stage 6: Governance approval gate on the highest applicable version (DEC-M227-01; fail closed, never fall back to v1).
        if (request.RequireApprovedRule && selectedRule.ReviewStatus != WithholdingRuleReviewStatus.ApprovedByCA)
        {
            throw new UnapprovedWithholdingRuleException(
                selectedRule.RuleCode,
                selectedRule.RuleVersion,
                selectedRule.ReviewStatus);
        }

        // Stage 7: Surcharge / Cess fail-closed guard (DEC-M227-06).
        ValidateNoSurchargeOrCess(selectedRule);

        // Stage 8: Fail-closed ThresholdType / AggregationPeriod compatibility validation.
        ValidateAggregationPeriod(selectedRule);

        return selectedRule;
    }

    public WithholdingEvaluationOutcome Evaluate(WithholdingEvaluationRequest request)
    {
        Guard.NotNull(request);

        WithholdingEvaluationInput input = request.Input;
        WithholdingRuleSnapshot rule = input.Rule;
        WithholdingFinancialYearContext fyContext = request.FinancialYearContext;
        WithholdingEvaluationOptions options = request.Options;

        // DEC-M227-02: Explicit Unverified PAN rejection & PAN-condition consistency.
        PanCondition requiredPanCondition = ResolveRequiredPanCondition(input.PayeePanStatus, nameof(request));
        if (rule.PanCondition != requiredPanCondition)
        {
            throw new InvalidOperationException(
                $"Rule '{rule.RuleCode}' requires PanCondition '{rule.PanCondition}', which conflicts with payee PanStatus '{input.PayeePanStatus}'.");
        }

        // DEC-M227-01: Governance gate.
        if (rule.ReviewStatus == WithholdingRuleReviewStatus.Superseded)
        {
            throw new InvalidOperationException(
                $"Superseded withholding rule '{rule.RuleCode}' (version {rule.RuleVersion}) cannot be used for new recognition events.");
        }

        if (options.RequireApprovedRule && rule.ReviewStatus != WithholdingRuleReviewStatus.ApprovedByCA)
        {
            throw new UnapprovedWithholdingRuleException(rule.RuleCode, rule.RuleVersion, rule.ReviewStatus);
        }

        // DEC-M227-06: Fail closed on surcharge/cess flags.
        ValidateNoSurchargeOrCess(rule);

        // Fail-closed ThresholdType / AggregationPeriod validation for directly supplied rules.
        ValidateAggregationPeriod(rule);

        // Consistency check between FinancialYearContext and WithholdingEvaluationInput.
        if (fyContext.PriorFinancialYearAggregateBase != input.PriorFinancialYearAggregateBase)
        {
            throw new ArgumentException(
                $"FinancialYearContext.PriorFinancialYearAggregateBase ({fyContext.PriorFinancialYearAggregateBase}) must match Input.PriorFinancialYearAggregateBase ({input.PriorFinancialYearAggregateBase}).",
                nameof(request));
        }

        // Validate source event kind & mandatory statutory trigger dates (zero DocumentDate/PostingDate fallback).
        ValidateSourceEventAndTriggerDates(input, rule, request.PeriodEndDate);

        // Select base and incremental/excess-already-withheld figures.
        Money selectedBase = SelectCalculationBase(input, rule.CalculationBase);
        Money currentIncrementalBase;
        Money excessAlreadyWithheldBase;

        if (input.AlreadyWithheldBase >= selectedBase)
        {
            currentIncrementalBase = Money.Zero;
            excessAlreadyWithheldBase = input.AlreadyWithheldBase - selectedBase;
        }
        else
        {
            currentIncrementalBase = selectedBase - input.AlreadyWithheldBase;
            excessAlreadyWithheldBase = Money.Zero;
        }

        DateOnly? recognitionDate = ResolveRecognitionDate(
            rule.TriggerEventType,
            input.StatutoryCreditOrDebitDate,
            input.PaymentOrReceiptDate,
            request.PeriodEndDate);

        // DEC-M227-03: Non-triggering outcome when cash-only leg is absent on a non-cash invoice event.
        if (!recognitionDate.HasValue)
        {
            return new WithholdingEvaluationOutcome(
                IsTriggerEventMatched: false,
                NonTriggerReason: WithholdingNonTriggerReason.TriggerLegNotPresent,
                RecognitionResult: null,
                DepositDueDateDetails: null,
                SelectedBase: selectedBase,
                CurrentIncrementalBase: currentIncrementalBase,
                ExcessAlreadyWithheldBase: excessAlreadyWithheldBase,
                NewCumulativeFinancialYearBase: fyContext.PriorFinancialYearAggregateBase);
        }

        DateOnly resolvedDate = recognitionDate.Value;

        if (resolvedDate < fyContext.FinancialYearStart || resolvedDate > fyContext.FinancialYearEnd)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                resolvedDate,
                $"Resolved WithholdingRecognitionDate ({resolvedDate:yyyy-MM-dd}) falls outside FinancialYearContext [{fyContext.FinancialYearStart:yyyy-MM-dd}..{fyContext.FinancialYearEnd:yyyy-MM-dd}].");
        }

        // Validate statutory regime and effective-date window strictly on resolvedDate.
        StatutoryRegime expectedRegime = ResolveStatutoryRegime(resolvedDate);
        if (rule.StatutoryRegime != expectedRegime || !rule.IsEffectiveOn(resolvedDate))
        {
            throw new WithholdingRuleEffectiveDateException(rule.RuleCode, resolvedDate, expectedRegime);
        }

        Money newCumulativeFyBase = fyContext.PriorFinancialYearAggregateBase + currentIncrementalBase;

        // Evaluate threshold crossing (DEC-M227-05 strict '>') and net withholding base (DEC-M227-04).
        (bool isThresholdCrossed, Money netWithholdingBase) = ComputeThresholdAndNetBase(
            rule: rule,
            selectedBase: selectedBase,
            currentIncrementalBase: currentIncrementalBase,
            transactionAlreadyWithheldBase: input.AlreadyWithheldBase,
            fyContext: fyContext,
            newCumulativeFyBase: newCumulativeFyBase);

        Money taxAmount = Money.Zero;
        if (isThresholdCrossed && netWithholdingBase.IsPositive && !rule.Rate.IsZero)
        {
            decimal exactTaxRupees = ((decimal)netWithholdingBase.ScaledValue * rule.Rate.ScaledValue) / TaxRateMoneyDivisor;
            taxAmount = RoundWithholdingTax(exactTaxRupees, rule.RoundingMethod, options.CurrencyDisplayScale);
        }

        WithholdingDepositDueDateResult dueDateDetails = CalculateDepositDueDate(
            input.TaxKind,
            resolvedDate,
            options.DepositCategory);

        string idempotencyKey = BuildRecognitionIdempotencyKey(
            request.RecognitionUnit,
            input.TaxKind,
            request.WithholdingRuleId);

        WithholdingEvaluationResult recognitionResult = new(
            TaxKind: input.TaxKind,
            WithholdingRecognitionDate: resolvedDate,
            DepositDueDate: dueDateDetails.DueDate,
            AppliedRuleCode: rule.RuleCode,
            AppliedRegime: expectedRegime,
            AppliedRate: rule.Rate,
            NetWithholdingBase: netWithholdingBase,
            WithholdingTaxAmount: taxAmount,
            IsThresholdCrossed: isThresholdCrossed,
            RecognitionIdempotencyKey: idempotencyKey);

        return new WithholdingEvaluationOutcome(
            IsTriggerEventMatched: true,
            NonTriggerReason: WithholdingNonTriggerReason.None,
            RecognitionResult: recognitionResult,
            DepositDueDateDetails: dueDateDetails,
            SelectedBase: selectedBase,
            CurrentIncrementalBase: currentIncrementalBase,
            ExcessAlreadyWithheldBase: excessAlreadyWithheldBase,
            NewCumulativeFinancialYearBase: newCumulativeFyBase);
    }

    public WithholdingReversalResult EvaluateReversal(
        WithholdingPostedEventSnapshot originalEvent,
        DateOnly reversalDate,
        bool isAlreadyReversed = false)
    {
        Guard.NotNull(originalEvent);

        if (isAlreadyReversed)
        {
            throw new InvalidOperationException(
                $"Withholding event {originalEvent.WithholdingEventId} has already been reversed; duplicate reversal is prohibited (TAX-03).");
        }

        if (originalEvent.EventKind == WithholdingEventKind.Reversal)
        {
            throw new InvalidOperationException(
                $"Withholding event {originalEvent.WithholdingEventId} is already a Reversal event and cannot be reversed again.");
        }

        if (reversalDate < originalEvent.WithholdingRecognitionDate)
        {
            throw new InvalidOperationException(
                $"ReversalDate ({reversalDate:yyyy-MM-dd}) cannot precede original WithholdingRecognitionDate ({originalEvent.WithholdingRecognitionDate:yyyy-MM-dd}).");
        }

        string taxCode = FormatTaxKindCode(originalEvent.TaxKind);
        string key = string.Create(
            CultureInfo.InvariantCulture,
            $"Reversal:{originalEvent.WithholdingEventId}:{taxCode}:Rule:{originalEvent.WithholdingRuleId}");

        return new WithholdingReversalResult(
            ReversedEventId: originalEvent.WithholdingEventId,
            TaxKind: originalEvent.TaxKind,
            EventKind: WithholdingEventKind.Reversal,
            ReversalDate: reversalDate,
            WithholdingRuleId: originalEvent.WithholdingRuleId,
            RuleCodeSnapshot: originalEvent.RuleCodeSnapshot,
            StatutoryRegimeSnapshot: originalEvent.StatutoryRegimeSnapshot,
            AppliedRateSnapshot: originalEvent.AppliedRateSnapshot,
            ReversedNetWithholdingBase: originalEvent.NetWithholdingBase,
            ReversedWithholdingTaxAmount: originalEvent.WithholdingTaxAmount,
            ReversalIdempotencyKey: key);
    }

    private static (bool IsThresholdCrossed, Money NetWithholdingBase) ComputeThresholdAndNetBase(
        WithholdingRuleSnapshot rule,
        Money selectedBase,
        Money currentIncrementalBase,
        Money transactionAlreadyWithheldBase,
        WithholdingFinancialYearContext fyContext,
        Money newCumulativeFyBase)
    {
        if (rule.CalculationBase == WithholdingCalculationBase.ExcessOverThreshold)
        {
            return ComputeExcessOverThresholdBase(
                rule,
                selectedBase,
                transactionAlreadyWithheldBase,
                fyContext,
                newCumulativeFyBase);
        }

        bool singleCrossed = selectedBase > rule.SingleThreshold;
        bool aggregateCrossed = newCumulativeFyBase > rule.AggregateThreshold;

        bool isCrossed = rule.ThresholdType switch
        {
            WithholdingThresholdType.None => true,
            WithholdingThresholdType.SingleTransaction => singleCrossed,
            WithholdingThresholdType.AnnualAggregate => aggregateCrossed,
            WithholdingThresholdType.SingleOrAnnualAggregate => singleCrossed || aggregateCrossed,
            _ => throw new ArgumentOutOfRangeException(nameof(rule), rule.ThresholdType, "Unsupported threshold type.")
        };

        if (!isCrossed)
        {
            return (false, Money.Zero);
        }

        // DEC-M227-04 Option A: Cumulative catch-up on untaxed prior FY base when annual aggregate crosses.
        if (rule.ThresholdType is WithholdingThresholdType.AnnualAggregate or WithholdingThresholdType.SingleOrAnnualAggregate
            && aggregateCrossed)
        {
            Money priorUntaxedFyBase = fyContext.PriorFinancialYearAggregateBase - fyContext.PriorFinancialYearAlreadyWithheldBase;
            Money netBase = priorUntaxedFyBase + currentIncrementalBase;
            return (true, netBase);
        }

        return (true, currentIncrementalBase);
    }

    private static (bool IsThresholdCrossed, Money NetWithholdingBase) ComputeExcessOverThresholdBase(
        WithholdingRuleSnapshot rule,
        Money selectedBase,
        Money transactionAlreadyWithheldBase,
        WithholdingFinancialYearContext fyContext,
        Money newCumulativeFyBase)
    {
        if (rule.ThresholdType == WithholdingThresholdType.None)
        {
            throw new InvalidOperationException(
                $"Rule '{rule.RuleCode}' specifies CalculationBase 'ExcessOverThreshold' without a threshold (ThresholdType is None).");
        }

        if (rule.ThresholdType is WithholdingThresholdType.AnnualAggregate or WithholdingThresholdType.SingleOrAnnualAggregate)
        {
            Money priorCumulativeExcess = fyContext.PriorFinancialYearAggregateBase > rule.AggregateThreshold
                ? fyContext.PriorFinancialYearAggregateBase - rule.AggregateThreshold
                : Money.Zero;

            if (fyContext.PriorFinancialYearAlreadyWithheldExcessBase > priorCumulativeExcess)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(fyContext),
                    fyContext.PriorFinancialYearAlreadyWithheldExcessBase,
                    $"PriorFinancialYearAlreadyWithheldExcessBase ({fyContext.PriorFinancialYearAlreadyWithheldExcessBase}) cannot exceed prior cumulative excess ({priorCumulativeExcess}) above AggregateThreshold ({rule.AggregateThreshold}).");
            }
        }

        bool singleCrossed = rule.ThresholdType is WithholdingThresholdType.SingleTransaction or WithholdingThresholdType.SingleOrAnnualAggregate
                             && selectedBase > rule.SingleThreshold;

        bool aggregateCrossed = rule.ThresholdType is WithholdingThresholdType.AnnualAggregate or WithholdingThresholdType.SingleOrAnnualAggregate
                                && newCumulativeFyBase > rule.AggregateThreshold;

        if (!singleCrossed && !aggregateCrossed)
        {
            return (false, Money.Zero);
        }

        Money singleRemainingExcess = Money.Zero;
        if (singleCrossed)
        {
            Money transactionExcess = selectedBase - rule.SingleThreshold;
            singleRemainingExcess = transactionExcess > transactionAlreadyWithheldBase
                ? transactionExcess - transactionAlreadyWithheldBase
                : Money.Zero;
        }

        Money aggregateRemainingExcess = Money.Zero;
        if (aggregateCrossed)
        {
            Money newCumulativeExcess = newCumulativeFyBase - rule.AggregateThreshold;
            aggregateRemainingExcess = newCumulativeExcess > fyContext.PriorFinancialYearAlreadyWithheldExcessBase
                ? newCumulativeExcess - fyContext.PriorFinancialYearAlreadyWithheldExcessBase
                : Money.Zero;
        }

        // Separate single-only, aggregate-only, and simultaneous crossing branches cleanly.
        Money netExcessBase = (singleCrossed, aggregateCrossed) switch
        {
            (true, false) => singleRemainingExcess,
            (false, true) => aggregateRemainingExcess,
            (true, true) => aggregateRemainingExcess >= singleRemainingExcess ? aggregateRemainingExcess : singleRemainingExcess,
            _ => Money.Zero
        };

        return (true, netExcessBase);
    }

    private static Money SelectCalculationBase(WithholdingEvaluationInput input, WithholdingCalculationBase calculationBase) =>
        calculationBase switch
        {
            WithholdingCalculationBase.PreTaxTaxableValue => input.TaxableBase,
            WithholdingCalculationBase.PostTaxInvoiceTotal => input.GrossEventAmount,
            WithholdingCalculationBase.WholeAdvancePayment => input.GrossEventAmount,
            WithholdingCalculationBase.ExcessOverThreshold =>
                input.SourceEventKind is WithholdingSourceEventKind.AdvancePayment or WithholdingSourceEventKind.AdvanceReceipt
                    ? input.GrossEventAmount
                    : input.TaxableBase,
            _ => throw new ArgumentOutOfRangeException(nameof(calculationBase), calculationBase, "Unsupported withholding calculation base.")
        };

    private static void ValidateSourceEventAndTriggerDates(
        WithholdingEvaluationInput input,
        WithholdingRuleSnapshot rule,
        DateOnly? periodEndDate)
    {
        if (input.SourceEventKind is WithholdingSourceEventKind.Reversal or WithholdingSourceEventKind.Adjustment)
        {
            throw new ArgumentOutOfRangeException(
                nameof(input),
                input.SourceEventKind,
                "Reversal and Adjustment source events cannot be evaluated as Recognition events; use EvaluateReversal for reversals.");
        }

        bool isTdsSource = input.SourceEventKind is WithholdingSourceEventKind.VoucherCredit
            or WithholdingSourceEventKind.AdvancePayment
            or WithholdingSourceEventKind.PartialPayment;

        bool isTcsSource = input.SourceEventKind is WithholdingSourceEventKind.VoucherDebit
            or WithholdingSourceEventKind.AdvanceReceipt
            or WithholdingSourceEventKind.PartialReceipt;

        if ((input.TaxKind == WithholdingTaxKind.Tds && !isTdsSource)
            || (input.TaxKind == WithholdingTaxKind.Tcs && !isTcsSource))
        {
            throw new ArgumentException(
                $"SourceEventKind '{input.SourceEventKind}' is incompatible with TaxKind '{input.TaxKind}'.",
                nameof(input));
        }

        if (input.SourceEventKind is WithholdingSourceEventKind.VoucherCredit or WithholdingSourceEventKind.VoucherDebit
            && !input.StatutoryCreditOrDebitDate.HasValue)
        {
            throw new ArgumentException(
                $"SourceEventKind '{input.SourceEventKind}' requires StatutoryCreditOrDebitDate (never falls back to DocumentDate or PostingDate).",
                nameof(input));
        }

        if (input.SourceEventKind is WithholdingSourceEventKind.AdvancePayment
                or WithholdingSourceEventKind.PartialPayment
                or WithholdingSourceEventKind.AdvanceReceipt
                or WithholdingSourceEventKind.PartialReceipt
            && !input.PaymentOrReceiptDate.HasValue)
        {
            throw new ArgumentException(
                $"SourceEventKind '{input.SourceEventKind}' requires PaymentOrReceiptDate (never falls back to DocumentDate or PostingDate).",
                nameof(input));
        }

        if (rule.TriggerEventType == WithholdingTriggerEventType.PeriodEndOrPayment
            && input.SourceEventKind == WithholdingSourceEventKind.VoucherCredit
            && !periodEndDate.HasValue)
        {
            throw new ArgumentException(
                "Trigger 'PeriodEndOrPayment' on a VoucherCredit event requires an explicit PeriodEndDate (never falls back to StatutoryCreditOrDebitDate, DocumentDate, or PostingDate).",
                nameof(periodEndDate));
        }
    }

    private static DateOnly ResolveEarlierRequiredDate(DateOnly? first, DateOnly? second, string missingMessage)
    {
        if (first.HasValue && second.HasValue)
        {
            return first.Value <= second.Value ? first.Value : second.Value;
        }

        if (first.HasValue)
        {
            return first.Value;
        }

        if (second.HasValue)
        {
            return second.Value;
        }

        throw new ArgumentException(missingMessage);
    }

    private static PanCondition ResolveRequiredPanCondition(PanStatus panStatus, string paramName) =>
        panStatus switch
        {
            PanStatus.Valid => PanCondition.ValidPanFurnished,
            PanStatus.Missing or PanStatus.Inoperative => PanCondition.PanMissingOrInoperative,
            PanStatus.Unverified => throw new UnverifiedPanException(
                "Payee PAN status is Unverified; verify PAN status explicitly before evaluating withholding (DEC-M227-02).",
                paramName),
            _ => throw new ArgumentOutOfRangeException(paramName, panStatus, "Invalid payee PAN status.")
        };

    private static bool MatchesPayerEligibility(WithholdingPayerEligibility eligibility, WithholdingPayerProfile payer) =>
        eligibility switch
        {
            WithholdingPayerEligibility.Any => true,
            WithholdingPayerEligibility.CompanyOrFirm =>
                payer.EntityType is PartyEntityType.Company or PartyEntityType.Firm or PartyEntityType.Llp,
            WithholdingPayerEligibility.IndividualOrHuf =>
                payer.EntityType is PartyEntityType.Individual or PartyEntityType.Huf,
            WithholdingPayerEligibility.SpecifiedAuditTurnover =>
                payer.EntityType is PartyEntityType.Company or PartyEntityType.Firm or PartyEntityType.Llp or PartyEntityType.Government
                || (payer.EntityType is PartyEntityType.Individual or PartyEntityType.Huf
                    && payer.PriorFyTurnoverBand is PriorFyTurnoverBand.AuditApplicableBelow10Cr or PriorFyTurnoverBand.Above10Cr),
            WithholdingPayerEligibility.TurnoverAbove10Cr or WithholdingPayerEligibility.SellerTurnoverAbove10Cr =>
                payer.PriorFyTurnoverBand == PriorFyTurnoverBand.Above10Cr,
            _ => false
        };

    private static bool MatchesPayeeEligibility(WithholdingPayeeEligibility eligibility, WithholdingPayeeProfile payee) =>
        eligibility switch
        {
            WithholdingPayeeEligibility.Any => true,
            WithholdingPayeeEligibility.ResidentAny =>
                payee.ResidencyStatus == ResidencyStatus.Resident,
            WithholdingPayeeEligibility.ResidentIndividualOrHuf =>
                payee.ResidencyStatus == ResidencyStatus.Resident
                && payee.EntityType is PartyEntityType.Individual or PartyEntityType.Huf,
            WithholdingPayeeEligibility.ResidentOtherThanIndHuf =>
                payee.ResidencyStatus == ResidencyStatus.Resident
                && payee.EntityType is not (PartyEntityType.Individual or PartyEntityType.Huf),
            WithholdingPayeeEligibility.NonResident =>
                payee.ResidencyStatus == ResidencyStatus.NonResident,
            _ => false
        };

    private static void ValidateNoSurchargeOrCess(WithholdingRuleSnapshot rule)
    {
        if (rule.SurchargeApplicable || rule.CessApplicable)
        {
            throw new NotSupportedException(
                $"Withholding rule '{rule.RuleCode}' has SurchargeApplicable={rule.SurchargeApplicable} / CessApplicable={rule.CessApplicable}; surcharge and cess calculations are not supported in M2.2.7 (DEC-M227-06).");
        }
    }

    private static void ValidateAggregationPeriod(WithholdingRuleSnapshot rule)
    {
        WithholdingAggregationPeriod expectedPeriod = rule.ThresholdType switch
        {
            WithholdingThresholdType.None => WithholdingAggregationPeriod.None,
            WithholdingThresholdType.SingleTransaction => WithholdingAggregationPeriod.PerTransaction,
            WithholdingThresholdType.AnnualAggregate => WithholdingAggregationPeriod.FinancialYear,
            WithholdingThresholdType.SingleOrAnnualAggregate => WithholdingAggregationPeriod.FinancialYear,
            _ => throw new ArgumentOutOfRangeException(nameof(rule), rule.ThresholdType, "Unsupported withholding threshold type.")
        };

        if (rule.AggregationPeriod != expectedPeriod)
        {
            throw new InvalidOperationException(
                $"Withholding rule '{rule.RuleCode}' (version {rule.RuleVersion}) has incompatible ThresholdType/AggregationPeriod: ThresholdType '{rule.ThresholdType}' requires AggregationPeriod '{expectedPeriod}', but rule specifies '{rule.AggregationPeriod}'.");
        }
    }

    private static Money RoundSection288B(decimal exactTaxAmount)
    {
        decimal wholeRupees = decimal.Truncate(exactTaxAmount);
        decimal remainder = wholeRupees % 10m;
        decimal roundedRupees = remainder >= 5m
            ? wholeRupees + (10m - remainder)
            : wholeRupees - remainder;
        return Money.FromDecimalExact(roundedRupees);
    }

    private static DateOnly GetSeventhOfFollowingMonth(DateOnly date)
    {
        DateOnly firstOfNextMonth = new DateOnly(date.Year, date.Month, 1).AddMonths(1);
        return new DateOnly(firstOfNextMonth.Year, firstOfNextMonth.Month, 7);
    }

    private static string FormatTaxKindCode(WithholdingTaxKind taxKind) =>
        taxKind switch
        {
            WithholdingTaxKind.Tds => "TDS",
            WithholdingTaxKind.Tcs => "TCS",
            _ => throw new ArgumentOutOfRangeException(nameof(taxKind), taxKind, "Invalid withholding tax kind.")
        };
}

