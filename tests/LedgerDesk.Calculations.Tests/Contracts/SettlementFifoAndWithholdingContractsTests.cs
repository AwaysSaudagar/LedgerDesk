using LedgerDesk.Calculations.Contracts;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Domain.Numeric;
using Xunit;

namespace LedgerDesk.Calculations.Tests.Contracts;

public sealed class SettlementFifoAndWithholdingContractsTests
{
    [Fact]
    public void SettlementContracts_ValidateInvariantsAndToleranceBounds()
    {
        NetPartyAmountInput rcmPurchase = new(
            VoucherType.Purchase,
            IsReverseCharge: true,
            TaxableTotal: Money.FromDecimalExact(5_000m),
            ChargesTaxableTotal: Money.Zero,
            TotalTax: TaxAmount.ForInterState(Money.FromDecimalExact(900m)),
            TdsAmount: Money.Zero,
            TcsAmount: Money.Zero,
            RoundOffAmount: Money.Zero);
        Assert.True(rcmPurchase.IsReverseCharge);

        // IsCashExpenseWithoutParty invalid on Sale
        Assert.Throws<ArgumentException>(() => new NetPartyAmountInput(
            VoucherType.Sale, false, Money.FromDecimalExact(100m), Money.Zero, TaxAmount.Zero,
            Money.Zero, Money.Zero, Money.Zero, IsCashExpenseWithoutParty: true));

        // SettlementStatusInput tolerance bounds (0..10)
        SettlementStatusInput validSettlement = new(
            DocumentStatus.Posted, Money.FromDecimalExact(1_000m),
            Money.FromDecimalExact(975m), Money.FromDecimalExact(20m), Money.FromDecimalExact(5m),
            ToleranceTicks: 10L);
        Assert.Equal(10L, validSettlement.ToleranceTicks);

        Assert.Throws<ArgumentOutOfRangeException>(() => new SettlementStatusInput(
            DocumentStatus.Posted, Money.FromDecimalExact(1_000m), Money.Zero, Money.Zero, Money.Zero, -1L));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SettlementStatusInput(
            DocumentStatus.Posted, Money.FromDecimalExact(1_000m), Money.Zero, Money.Zero, Money.Zero, LedgerDeskConstants.MaxSettlementToleranceTicks + 1L));

        SettlementStatusResult res1 = new(
            PaymentSettlementStatus.Paid, SettlementClassification.Paid,
            Money.FromDecimalExact(1_000m), Money.Zero, ResidualTicksWithinTolerance: 0L);
        SettlementStatusResult res2 = new(
            PaymentSettlementStatus.Paid, SettlementClassification.Paid,
            Money.FromDecimalExact(1_000m), Money.Zero, ResidualTicksWithinTolerance: 0L);
        Assert.Equal(res1, res2);
        Assert.Throws<ArgumentOutOfRangeException>(() => new SettlementStatusResult(
            PaymentSettlementStatus.Paid, SettlementClassification.Paid,
            Money.FromDecimalExact(1_000m), Money.Zero, ResidualTicksWithinTolerance: 11L));
    }

    [Fact]
    public void FifoContracts_EnforceLotBoundsItemMatchingDefensiveImmutabilityAndEquality()
    {
        FifoLotSnapshot lot1 = new(
            StockLotId: 1L,
            ItemId: 10L,
            ReceivedDate: new DateOnly(2026, 4, 1),
            OriginalQuantity: Quantity.FromPositiveDecimal(20m, 0),
            RemainingQuantity: Quantity.FromNonNegativeDecimal(15m, 0),
            UnitCost: Money.FromDecimalExact(104.50m));

        // Remaining > Original rejected
        Assert.Throws<ArgumentOutOfRangeException>(() => new FifoLotSnapshot(
            1L, 10L, new DateOnly(2026, 4, 1),
            Quantity.FromPositiveDecimal(10m, 0),
            Quantity.FromPositiveDecimal(11m, 0),
            Money.FromDecimalExact(100m)));

        // Consumption allocation restorable balance
        FifoConsumptionAllocationSnapshot alloc = new(
            LotAllocationId: 42L,
            StockLotId: 1L,
            AllocatedQuantity: Quantity.FromPositiveDecimal(5m, 0),
            AlreadyRestoredQuantity: Quantity.FromNonNegativeDecimal(2m, 0),
            UnitCost: Money.FromDecimalExact(104.50m));
        Assert.Equal(Quantity.FromPositiveDecimal(3m, 0), alloc.RestorableQuantity);
        Assert.Throws<ArgumentOutOfRangeException>(() => new FifoConsumptionAllocationSnapshot(
            42L, 1L, Quantity.FromPositiveDecimal(5m, 0), Quantity.FromPositiveDecimal(6m, 0), Money.FromDecimalExact(104.50m)));

        // Outbound request defensive copy + sequence equality + item mismatch check
        List<FifoLotSnapshot> callerLots = [lot1];
        FifoOutboundRequest req1 = new(10L, new DateOnly(2026, 4, 10), Quantity.FromPositiveDecimal(5m, 0), callerLots);
        callerLots.Clear();
        Assert.Single(req1.OpenLots);

        FifoOutboundRequest req2 = new(10L, new DateOnly(2026, 4, 10), Quantity.FromPositiveDecimal(5m, 0), [lot1]);
        Assert.Equal(req1, req2);
        Assert.Equal(req1.GetHashCode(), req2.GetHashCode());

        Assert.Throws<ArgumentException>(() => new FifoOutboundRequest(
            99L, new DateOnly(2026, 4, 10), Quantity.FromPositiveDecimal(5m, 0), [lot1]));
        Assert.Throws<ArgumentException>(() => new FifoPurchaseReturnRequest(
            99L, new DateOnly(2026, 4, 10), Quantity.FromPositiveDecimal(2m, 0), lot1));

        // Sales return request & valuation result
        List<FifoConsumptionAllocationSnapshot> callerAllocs = [alloc];
        FifoSalesReturnRequest retReq = new(10L, new DateOnly(2026, 4, 12), Quantity.FromPositiveDecimal(3m, 0), callerAllocs);
        callerAllocs.Clear();
        Assert.Single(retReq.OriginalSaleAllocations);

        FifoAllocationLineResult allocLine = new(
            1L, StockAllocationKind.Consumption, Quantity.FromPositiveDecimal(5m, 0),
            Money.FromDecimalExact(104.50m), Money.FromDecimalExact(522.50m));
        FifoValuationResult val1 = new(10L, Quantity.FromPositiveDecimal(5m, 0), Money.FromDecimalExact(522.50m), [allocLine]);
        FifoValuationResult val2 = new(10L, Quantity.FromPositiveDecimal(5m, 0), Money.FromDecimalExact(522.50m), [allocLine]);
        Assert.Equal(val1, val2);
        Assert.Equal(val1.GetHashCode(), val2.GetHashCode());
        Assert.Throws<ArgumentException>(() => new FifoValuationResult(
            10L, Quantity.FromPositiveDecimal(5m, 0), Money.FromDecimalExact(522.50m), []));
    }

    [Fact]
    public void WithholdingContracts_EnforceRegimeWindowTriggerCompatibilityAndDates()
    {
        // Draft test-only rule fixture (never production statutory seed data)
        WithholdingRuleSnapshot tds2025Draft = new(
            RuleCode: "TEST_TDS_393_CONTRACTOR",
            StatutoryRegime: StatutoryRegime.ItAct2025,
            TaxKind: WithholdingTaxKind.Tds,
            SectionCode: "393(1)",
            NatureClassification: "Test contractor services",
            EffectiveFrom: new DateOnly(2026, 4, 1),
            EffectiveTo: null,
            TriggerEventType: WithholdingTriggerEventType.CreditOrPaymentEarlier,
            PanCondition: PanCondition.ValidPanFurnished,
            ThresholdType: WithholdingThresholdType.SingleOrAnnualAggregate,
            AggregationPeriod: WithholdingAggregationPeriod.FinancialYear,
            SingleThreshold: Money.FromDecimalExact(30_000m),
            AggregateThreshold: Money.FromDecimalExact(100_000m),
            CalculationBase: WithholdingCalculationBase.PreTaxTaxableValue,
            Rate: PercentageRate.FromPercentExact(2m),
            RoundingMethod: WithholdingRoundingMethod.NearestRupee,
            RuleVersion: 1,
            ReviewStatus: WithholdingRuleReviewStatus.Draft,
            TableItemRef: "TEST-SL-1");

        Assert.False(tds2025Draft.IsEffectiveOn(new DateOnly(2026, 3, 31)));
        Assert.True(tds2025Draft.IsEffectiveOn(new DateOnly(2026, 4, 1)));

        // TaxKind <-> TriggerEventType mismatch rejected (TDS + ReceiptOnly, TCS + CreditOrPaymentEarlier)
        Assert.Throws<ArgumentException>(() => new WithholdingRuleSnapshot(
            "BAD_TDS", StatutoryRegime.ItAct2025, WithholdingTaxKind.Tds, "393", "Test",
            new DateOnly(2026, 4, 1), null, WithholdingTriggerEventType.ReceiptOnly,
            PanCondition.ValidPanFurnished, WithholdingThresholdType.None, WithholdingAggregationPeriod.None,
            Money.Zero, Money.Zero, WithholdingCalculationBase.PreTaxTaxableValue,
            PercentageRate.FromPercentExact(2m), WithholdingRoundingMethod.NearestRupee, 1, WithholdingRuleReviewStatus.Draft));

        Assert.Throws<ArgumentException>(() => new WithholdingRuleSnapshot(
            "BAD_TCS", StatutoryRegime.ItAct2025, WithholdingTaxKind.Tcs, "394", "Test",
            new DateOnly(2026, 4, 1), null, WithholdingTriggerEventType.CreditOrPaymentEarlier,
            PanCondition.ValidPanFurnished, WithholdingThresholdType.None, WithholdingAggregationPeriod.None,
            Money.Zero, Money.Zero, WithholdingCalculationBase.PostTaxInvoiceTotal,
            PercentageRate.FromPercentExact(1m), WithholdingRoundingMethod.NearestRupee, 1, WithholdingRuleReviewStatus.Draft));

        // EffectiveFrom > EffectiveTo rejected
        Assert.Throws<ArgumentException>(() => new WithholdingRuleSnapshot(
            "BAD_WIN", StatutoryRegime.ItAct1961, WithholdingTaxKind.Tds, "194C", "Test",
            new DateOnly(2026, 4, 1), new DateOnly(2026, 3, 31), WithholdingTriggerEventType.CreditOrPaymentEarlier,
            PanCondition.ValidPanFurnished, WithholdingThresholdType.None, WithholdingAggregationPeriod.None,
            Money.Zero, Money.Zero, WithholdingCalculationBase.PreTaxTaxableValue,
            PercentageRate.FromPercentExact(2m), WithholdingRoundingMethod.NearestRupee, 1, WithholdingRuleReviewStatus.Draft));

        // Evaluation input requires at least one statutory trigger date and matching TaxKind
        WithholdingEvaluationInput validInput = new(
            WithholdingTaxKind.Tds,
            WithholdingSourceEventKind.VoucherCredit,
            DocumentDate: new DateOnly(2026, 3, 28),
            PostingDate: new DateOnly(2026, 4, 2),
            StatutoryCreditOrDebitDate: new DateOnly(2026, 4, 2),
            PaymentOrReceiptDate: null,
            GrossEventAmount: Money.FromDecimalExact(59_000m),
            TaxableBase: Money.FromDecimalExact(50_000m),
            AlreadyWithheldBase: Money.Zero,
            PriorFinancialYearAggregateBase: Money.Zero,
            PayeePanStatus: PanStatus.Valid,
            Rule: tds2025Draft);
        Assert.Equal(new DateOnly(2026, 4, 2), validInput.StatutoryCreditOrDebitDate);

        Assert.Throws<ArgumentException>(() => new WithholdingEvaluationInput(
            WithholdingTaxKind.Tds, WithholdingSourceEventKind.VoucherCredit,
            new DateOnly(2026, 4, 1), new DateOnly(2026, 4, 1), null, null,
            Money.FromDecimalExact(10_000m), Money.FromDecimalExact(10_000m), Money.Zero, Money.Zero,
            PanStatus.Valid, tds2025Draft));

        Assert.Throws<ArgumentException>(() => new WithholdingEvaluationInput(
            WithholdingTaxKind.Tcs, WithholdingSourceEventKind.VoucherDebit,
            new DateOnly(2026, 4, 1), new DateOnly(2026, 4, 1), new DateOnly(2026, 4, 1), null,
            Money.FromDecimalExact(10_000m), Money.FromDecimalExact(10_000m), Money.Zero, Money.Zero,
            PanStatus.Valid, tds2025Draft));

        // Evaluation result validates deposit date >= recognition date and idempotency key length >= 8
        WithholdingEvaluationResult evalRes = new(
            WithholdingTaxKind.Tds,
            WithholdingRecognitionDate: new DateOnly(2026, 4, 2),
            DepositDueDate: new DateOnly(2026, 5, 7),
            AppliedRuleCode: "TEST_TDS_393_CONTRACTOR",
            AppliedRegime: StatutoryRegime.ItAct2025,
            AppliedRate: PercentageRate.FromPercentExact(2m),
            NetWithholdingBase: Money.FromDecimalExact(50_000m),
            WithholdingTaxAmount: Money.FromDecimalExact(1_000m),
            IsThresholdCrossed: true,
            RecognitionIdempotencyKey: "Voucher:101:TDS:Rule:1:Recognition");
        Assert.Equal(Money.FromDecimalExact(1_000m), evalRes.WithholdingTaxAmount);

        Assert.Throws<ArgumentException>(() => new WithholdingEvaluationResult(
            WithholdingTaxKind.Tds, new DateOnly(2026, 4, 2), new DateOnly(2026, 4, 1),
            "TEST_TDS", StatutoryRegime.ItAct2025, PercentageRate.FromPercentExact(2m),
            Money.FromDecimalExact(50_000m), Money.FromDecimalExact(1_000m), true, "Voucher:101:TDS:Rule:1:Recognition"));

        Assert.Throws<ArgumentOutOfRangeException>(() => new WithholdingEvaluationResult(
            WithholdingTaxKind.Tds, new DateOnly(2026, 4, 2), new DateOnly(2026, 5, 7),
            "TEST_TDS", StatutoryRegime.ItAct2025, PercentageRate.FromPercentExact(2m),
            Money.FromDecimalExact(50_000m), Money.FromDecimalExact(1_000m), true, "short"));
    }
}

