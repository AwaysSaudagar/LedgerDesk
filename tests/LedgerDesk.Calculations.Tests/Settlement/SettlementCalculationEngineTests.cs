using LedgerDesk.Calculations.Contracts;
using LedgerDesk.Calculations.Settlement;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Domain.Numeric;
using Xunit;

namespace LedgerDesk.Calculations.Tests.Settlement;

public sealed class SettlementCalculationEngineTests
{
    private readonly SettlementCalculationEngine _engine = new();

    private static Money M(decimal amount) => Money.FromDecimalExact(amount);

    // =========================================================================
    // 1. Net AR / AP Calculation (NUM-SPEC-7.5.2 §5)
    // =========================================================================

    [Fact]
    public void CalculateNetPartyAmount_TstTdsSal01_DeductsCustomerTdsFromNetAr()
    {
        // TST-TDS-SAL-01: Taxable 10,000 + CGST 900 + SGST 900 = GrandTotal 11,800; TDS 200 -> Net AR = 11,600.
        TaxAmount tax = TaxAmount.ForIntraState(M(900m), M(900m));
        NetPartyAmountInput input = new(
            VoucherType: VoucherType.Sale,
            IsReverseCharge: false,
            TaxableTotal: M(10_000m),
            ChargesTaxableTotal: Money.Zero,
            TotalTax: tax,
            TdsAmount: M(200m),
            TcsAmount: Money.Zero,
            RoundOffAmount: Money.Zero);

        NetPartyAmountResult result = _engine.CalculateNetPartyAmount(input);

        Assert.Equal(M(11_800m), result.GrandTotal);
        Assert.Equal(M(11_600m), result.NetPartyAmount);
        Assert.Equal(Money.Zero, result.SupplierExcludedRcmTax);
        Assert.Equal(M(200m), result.AppliedTdsReduction);
        Assert.Equal(Money.Zero, result.AppliedTcsAddition);
    }

    [Fact]
    public void CalculateNetPartyAmount_TstSal01_IncludesCessAndPositiveRoundOff()
    {
        // TST-SAL-01: Taxable 2,025 + CGST 182.25 + SGST 182.25 + Cess 30 + RO +0.50 = 2,420.00.
        TaxAmount tax = TaxAmount.ForIntraState(M(182.25m), M(182.25m), M(30m));
        NetPartyAmountInput input = new(
            VoucherType: VoucherType.Sale,
            IsReverseCharge: false,
            TaxableTotal: M(2_025m),
            ChargesTaxableTotal: Money.Zero,
            TotalTax: tax,
            TdsAmount: Money.Zero,
            TcsAmount: Money.Zero,
            RoundOffAmount: M(0.50m));

        NetPartyAmountResult result = _engine.CalculateNetPartyAmount(input);

        Assert.Equal(M(2_420m), result.GrandTotal);
        Assert.Equal(M(2_420m), result.NetPartyAmount);
    }

    [Fact]
    public void CalculateNetPartyAmount_TstPur01_IncludesFreightChargesAndNegativeRoundOff()
    {
        // TST-PUR-01: Taxable 2,090 + Freight 100 + IGST (376.20 + 18 = 394.20) + RO -0.20 = 2,584.00.
        TaxAmount tax = TaxAmount.ForInterState(M(394.20m));
        NetPartyAmountInput input = new(
            VoucherType: VoucherType.Purchase,
            IsReverseCharge: false,
            TaxableTotal: M(2_090m),
            ChargesTaxableTotal: M(100m),
            TotalTax: tax,
            TdsAmount: Money.Zero,
            TcsAmount: Money.Zero,
            RoundOffAmount: M(-0.20m));

        NetPartyAmountResult result = _engine.CalculateNetPartyAmount(input);

        Assert.Equal(M(2_584m), result.GrandTotal);
        Assert.Equal(M(2_584m), result.NetPartyAmount);
    }

    [Fact]
    public void CalculateNetPartyAmount_TstRcmPur01And02_ExcludesRcmGstFromSupplierPayable()
    {
        // TST-RCM-PUR-01 / TST-RCM-PUR-02: Taxable 5,000 + RCM IGST 900 -> GrandTotal 5,900, Net AP 5,000.
        TaxAmount rcmTax = TaxAmount.ForInterState(M(900m));
        NetPartyAmountInput input = new(
            VoucherType: VoucherType.Purchase,
            IsReverseCharge: true,
            TaxableTotal: M(5_000m),
            ChargesTaxableTotal: Money.Zero,
            TotalTax: rcmTax,
            TdsAmount: Money.Zero,
            TcsAmount: Money.Zero,
            RoundOffAmount: Money.Zero);

        NetPartyAmountResult result = _engine.CalculateNetPartyAmount(input);

        Assert.Equal(M(5_900m), result.GrandTotal);
        Assert.Equal(M(5_000m), result.NetPartyAmount);
        Assert.Equal(M(900m), result.SupplierExcludedRcmTax);
        Assert.Equal(Money.Zero, result.AppliedTdsReduction);
    }

    [Fact]
    public void CalculateNetPartyAmount_RcmPurchaseWithTdsAndCharges_ExcludesBothFromSupplierAp()
    {
        TaxAmount rcmTax = TaxAmount.ForIntraState(M(900m), M(900m));
        NetPartyAmountInput input = new(
            VoucherType: VoucherType.Purchase,
            IsReverseCharge: true,
            TaxableTotal: M(9_500m),
            ChargesTaxableTotal: M(500m),
            TotalTax: rcmTax,
            TdsAmount: M(200m),
            TcsAmount: Money.Zero,
            RoundOffAmount: M(0.40m));

        NetPartyAmountResult result = _engine.CalculateNetPartyAmount(input);

        Assert.Equal(M(11_800.40m), result.GrandTotal);
        Assert.Equal(M(9_800.40m), result.NetPartyAmount);
        Assert.Equal(M(1_800m), result.SupplierExcludedRcmTax);
        Assert.Equal(M(200m), result.AppliedTdsReduction);
    }

    [Fact]
    public void CalculateNetPartyAmount_DebitTriggeredTcsVsReceiptOnlyTcs_AppliesOnlySuppliedEffectiveTcs()
    {
        // DebitOrReceiptEarlier TCS supplied as 100 -> adds to both GrandTotal and Net AR.
        NetPartyAmountInput debitTriggered = new(
            VoucherType: VoucherType.Sale,
            IsReverseCharge: false,
            TaxableTotal: M(10_000m),
            ChargesTaxableTotal: Money.Zero,
            TotalTax: TaxAmount.ForInterState(M(1_800m)),
            TdsAmount: Money.Zero,
            TcsAmount: M(100m),
            RoundOffAmount: Money.Zero);

        // ReceiptOnly TCS is NOT added to invoice AR (caller passes TcsAmount = 0 on invoice).
        NetPartyAmountInput receiptOnly = new(
            VoucherType: VoucherType.Sale,
            IsReverseCharge: false,
            TaxableTotal: M(10_000m),
            ChargesTaxableTotal: Money.Zero,
            TotalTax: TaxAmount.ForInterState(M(1_800m)),
            TdsAmount: Money.Zero,
            TcsAmount: Money.Zero,
            RoundOffAmount: Money.Zero);

        NetPartyAmountResult debitResult = _engine.CalculateNetPartyAmount(debitTriggered);
        NetPartyAmountResult receiptResult = _engine.CalculateNetPartyAmount(receiptOnly);

        Assert.Equal(M(11_900m), debitResult.GrandTotal);
        Assert.Equal(M(11_900m), debitResult.NetPartyAmount);
        Assert.Equal(M(100m), debitResult.AppliedTcsAddition);

        Assert.Equal(M(11_800m), receiptResult.GrandTotal);
        Assert.Equal(M(11_800m), receiptResult.NetPartyAmount);
        Assert.Equal(Money.Zero, receiptResult.AppliedTcsAddition);
    }

    [Fact]
    public void CalculateNetPartyAmount_IncrementalTdsAfterAdvance_DoesNotDoubleDeductAdvanceTds()
    {
        // TST-TDS-ADV-01 boundary: Invoice 1,00,000 + 18,000 GST = 1,18,000.
        // Advance of 40,000 already had TDS withheld; only incremental TDS on 60,000 (e.g. 2% = 1,200) is supplied.
        NetPartyAmountInput input = new(
            VoucherType: VoucherType.Purchase,
            IsReverseCharge: false,
            TaxableTotal: M(100_000m),
            ChargesTaxableTotal: Money.Zero,
            TotalTax: TaxAmount.ForInterState(M(18_000m)),
            TdsAmount: M(1_200m),
            TcsAmount: Money.Zero,
            RoundOffAmount: Money.Zero);

        NetPartyAmountResult result = _engine.CalculateNetPartyAmount(input);

        Assert.Equal(M(118_000m), result.GrandTotal);
        Assert.Equal(M(116_800m), result.NetPartyAmount);
        Assert.Equal(M(1_200m), result.AppliedTdsReduction);
    }

    [Fact]
    public void CalculateNetPartyAmount_CashExpenseWithoutParty_ReturnsZeroNetPartyAmount()
    {
        NetPartyAmountInput input = new(
            VoucherType: VoucherType.Expense,
            IsReverseCharge: false,
            TaxableTotal: M(500m),
            ChargesTaxableTotal: Money.Zero,
            TotalTax: TaxAmount.ForIntraState(M(45m), M(45m)),
            TdsAmount: Money.Zero,
            TcsAmount: Money.Zero,
            RoundOffAmount: Money.Zero,
            IsCashExpenseWithoutParty: true);

        NetPartyAmountResult result = _engine.CalculateNetPartyAmount(input);

        Assert.Equal(M(590m), result.GrandTotal);
        Assert.Equal(Money.Zero, result.NetPartyAmount);
        Assert.Equal(Money.Zero, _engine.CalculateSignedVoucherPartyImpact(VoucherType.Expense, result.NetPartyAmount));
    }

    [Fact]
    public void CalculateNetPartyAmount_CreditExpenseWithPartyAndRcmAndTds_ComputesNetPayable()
    {
        NetPartyAmountInput input = new(
            VoucherType: VoucherType.Expense,
            IsReverseCharge: true,
            TaxableTotal: M(5_000m),
            ChargesTaxableTotal: Money.Zero,
            TotalTax: TaxAmount.ForInterState(M(900m)),
            TdsAmount: M(100m),
            TcsAmount: Money.Zero,
            RoundOffAmount: Money.Zero,
            IsCashExpenseWithoutParty: false);

        NetPartyAmountResult result = _engine.CalculateNetPartyAmount(input);

        Assert.Equal(M(5_900m), result.GrandTotal);
        Assert.Equal(M(4_900m), result.NetPartyAmount);
        Assert.Equal(M(900m), result.SupplierExcludedRcmTax);
        Assert.Equal(M(100m), result.AppliedTdsReduction);
        Assert.Equal(M(-4_900m), _engine.CalculateSignedVoucherPartyImpact(VoucherType.Expense, result.NetPartyAmount));
    }

    [Fact]
    public void CalculateNetPartyAmount_SalesReturnAndPurchaseReturn_ProducePositiveSettlementAndOppositeSignedLedgerImpacts()
    {
        // TST-RET-01: Sales Return 484.00 -> positive voucher NetPartyAmount, Credits Customer AR (-484.00).
        NetPartyAmountResult salesReturn = _engine.CalculateNetPartyAmount(new NetPartyAmountInput(
            VoucherType: VoucherType.SalesReturn,
            IsReverseCharge: false,
            TaxableTotal: M(405m),
            ChargesTaxableTotal: Money.Zero,
            TotalTax: TaxAmount.ForIntraState(M(36.45m), M(36.45m), M(6m)),
            TdsAmount: Money.Zero,
            TcsAmount: Money.Zero,
            RoundOffAmount: M(0.10m)));

        // TST-RET-02: Purchase Return 247.00 -> positive voucher NetPartyAmount, Debits Supplier AP (+247.00).
        NetPartyAmountResult purchaseReturn = _engine.CalculateNetPartyAmount(new NetPartyAmountInput(
            VoucherType: VoucherType.PurchaseReturn,
            IsReverseCharge: false,
            TaxableTotal: M(209m),
            ChargesTaxableTotal: Money.Zero,
            TotalTax: TaxAmount.ForInterState(M(37.62m)),
            TdsAmount: Money.Zero,
            TcsAmount: Money.Zero,
            RoundOffAmount: M(0.38m)));

        Assert.Equal(M(484m), salesReturn.GrandTotal);
        Assert.Equal(M(484m), salesReturn.NetPartyAmount);
        Assert.Equal(M(-484m), _engine.CalculateSignedVoucherPartyImpact(VoucherType.SalesReturn, salesReturn.NetPartyAmount));

        Assert.Equal(M(247m), purchaseReturn.GrandTotal);
        Assert.Equal(M(247m), purchaseReturn.NetPartyAmount);
        Assert.Equal(M(247m), _engine.CalculateSignedVoucherPartyImpact(VoucherType.PurchaseReturn, purchaseReturn.NetPartyAmount));
    }

    [Theory]
    [InlineData(VoucherType.Sale)]
    [InlineData(VoucherType.SalesReturn)]
    public void CalculateNetPartyAmount_ReverseChargeOnOutwardVoucher_ThrowsInvalidOperationException(VoucherType voucherType)
    {
        NetPartyAmountInput input = new(
            VoucherType: voucherType,
            IsReverseCharge: true,
            TaxableTotal: M(1_000m),
            ChargesTaxableTotal: Money.Zero,
            TotalTax: TaxAmount.ForInterState(M(180m)),
            TdsAmount: Money.Zero,
            TcsAmount: Money.Zero,
            RoundOffAmount: Money.Zero);

        Assert.Throws<InvalidOperationException>(() => _engine.CalculateNetPartyAmount(input));
    }

    [Fact]
    public void CalculateNetPartyAmount_CashExpenseWithoutPartyWithTds_ThrowsInvalidOperationException()
    {
        NetPartyAmountInput input = new(
            VoucherType: VoucherType.Expense,
            IsReverseCharge: false,
            TaxableTotal: M(1_000m),
            ChargesTaxableTotal: Money.Zero,
            TotalTax: TaxAmount.Zero,
            TdsAmount: M(100m),
            TcsAmount: Money.Zero,
            RoundOffAmount: Money.Zero,
            IsCashExpenseWithoutParty: true);

        Assert.Throws<InvalidOperationException>(() => _engine.CalculateNetPartyAmount(input));
    }

    [Fact]
    public void CalculateNetPartyAmount_NegativeGrandTotalOrNegativeNetPartyAmount_ThrowsInvalidOperationException()
    {
        NetPartyAmountInput negativeGrandTotal = new(
            VoucherType: VoucherType.Sale,
            IsReverseCharge: false,
            TaxableTotal: M(10m),
            ChargesTaxableTotal: Money.Zero,
            TotalTax: TaxAmount.Zero,
            TdsAmount: Money.Zero,
            TcsAmount: Money.Zero,
            RoundOffAmount: M(-20m));

        NetPartyAmountInput tdsExceedsGrandTotal = new(
            VoucherType: VoucherType.Sale,
            IsReverseCharge: false,
            TaxableTotal: M(100m),
            ChargesTaxableTotal: Money.Zero,
            TotalTax: TaxAmount.Zero,
            TdsAmount: M(150m),
            TcsAmount: Money.Zero,
            RoundOffAmount: Money.Zero);

        Assert.Throws<InvalidOperationException>(() => _engine.CalculateNetPartyAmount(negativeGrandTotal));
        Assert.Throws<InvalidOperationException>(() => _engine.CalculateNetPartyAmount(tdsExceedsGrandTotal));
    }

    [Fact]
    public void CalculateNetPartyAmount_GrandTotalInt64Overflow_ThrowsOverflowException()
    {
        NetPartyAmountInput overflowInput = new(
            VoucherType: VoucherType.Sale,
            IsReverseCharge: false,
            TaxableTotal: Money.MaxValue,
            ChargesTaxableTotal: Money.OneTick,
            TotalTax: TaxAmount.Zero,
            TdsAmount: Money.Zero,
            TcsAmount: Money.Zero,
            RoundOffAmount: Money.Zero);

        Assert.Throws<OverflowException>(() => _engine.CalculateNetPartyAmount(overflowInput));
    }

    // =========================================================================
    // 2. Voucher-Level Settlement Classification (NUM-SPEC-7.5.2 §6, DEC-M225-01..03)
    // =========================================================================

    [Fact]
    public void ClassifyVoucherSettlement_PostedZeroValue_ReturnsZeroValueAndRejectsAllocations()
    {
        SettlementStatusResult zeroResult = _engine.ClassifyVoucherSettlement(new SettlementStatusInput(
            DocumentStatus: DocumentStatus.Posted,
            NetPartyAmount: Money.Zero,
            AllocatedAmount: Money.Zero,
            SettlementDiscountAmount: Money.Zero,
            WriteOffAmount: Money.Zero));

        Assert.Equal(PaymentSettlementStatus.ZeroValue, zeroResult.PersistedStatus);
        Assert.Equal(SettlementClassification.ZeroValue, zeroResult.Classification);
        Assert.Equal(Money.Zero, zeroResult.TotalSettledAmount);
        Assert.Equal(Money.Zero, zeroResult.RemainingBalance);
        Assert.Equal(0L, zeroResult.ResidualTicksWithinTolerance);

        Assert.Throws<InvalidOperationException>(() => _engine.ClassifyVoucherSettlement(new SettlementStatusInput(
            DocumentStatus: DocumentStatus.Posted,
            NetPartyAmount: Money.Zero,
            AllocatedAmount: Money.OneTick,
            SettlementDiscountAmount: Money.Zero,
            WriteOffAmount: Money.Zero)));
    }

    [Fact]
    public void ClassifyVoucherSettlement_UnpaidPartialAndPaidTransitions_ReturnExactIntegerBalances()
    {
        // Unpaid
        SettlementStatusResult unpaid = _engine.ClassifyVoucherSettlement(new SettlementStatusInput(
            DocumentStatus: DocumentStatus.Posted,
            NetPartyAmount: M(11_600m),
            AllocatedAmount: Money.Zero,
            SettlementDiscountAmount: Money.Zero,
            WriteOffAmount: Money.Zero));

        Assert.Equal(PaymentSettlementStatus.Unpaid, unpaid.PersistedStatus);
        Assert.Equal(SettlementClassification.Unpaid, unpaid.Classification);
        Assert.Equal(Money.Zero, unpaid.TotalSettledAmount);
        Assert.Equal(M(11_600m), unpaid.RemainingBalance);

        // Partial
        SettlementStatusResult partial = _engine.ClassifyVoucherSettlement(new SettlementStatusInput(
            DocumentStatus: DocumentStatus.Posted,
            NetPartyAmount: M(11_600m),
            AllocatedAmount: M(6_000m),
            SettlementDiscountAmount: M(100m),
            WriteOffAmount: Money.Zero));

        Assert.Equal(PaymentSettlementStatus.Partial, partial.PersistedStatus);
        Assert.Equal(SettlementClassification.Partial, partial.Classification);
        Assert.Equal(M(6_100m), partial.TotalSettledAmount);
        Assert.Equal(M(5_500m), partial.RemainingBalance);
        Assert.Equal(0L, partial.ResidualTicksWithinTolerance);

        // Paid (TST-TDS-SAL-01: 11,600 receipt closes 11,600 Net AR)
        SettlementStatusResult paidTdsSale = _engine.ClassifyVoucherSettlement(new SettlementStatusInput(
            DocumentStatus: DocumentStatus.Posted,
            NetPartyAmount: M(11_600m),
            AllocatedAmount: M(11_600m),
            SettlementDiscountAmount: Money.Zero,
            WriteOffAmount: Money.Zero));

        Assert.Equal(PaymentSettlementStatus.Paid, paidTdsSale.PersistedStatus);
        Assert.Equal(SettlementClassification.Paid, paidTdsSale.Classification);
        Assert.Equal(M(11_600m), paidTdsSale.TotalSettledAmount);
        Assert.Equal(Money.Zero, paidTdsSale.RemainingBalance);

        // Paid (TST-PAYOUT-WO-01: 975 cash + 20 discount + 5 write-off = 1,000 AP)
        SettlementStatusResult paidWithWriteOff = _engine.ClassifyVoucherSettlement(new SettlementStatusInput(
            DocumentStatus: DocumentStatus.Posted,
            NetPartyAmount: M(1_000m),
            AllocatedAmount: M(975m),
            SettlementDiscountAmount: M(20m),
            WriteOffAmount: M(5m)));

        Assert.Equal(PaymentSettlementStatus.Paid, paidWithWriteOff.PersistedStatus);
        Assert.Equal(SettlementClassification.Paid, paidWithWriteOff.Classification);
        Assert.Equal(M(1_000m), paidWithWriteOff.TotalSettledAmount);
        Assert.Equal(Money.Zero, paidWithWriteOff.RemainingBalance);
    }

    [Fact]
    public void ClassifyVoucherSettlement_DecM22501_DustResidualWithinToleranceRemainsPartialUntilExplicitWriteOff()
    {
        Money netAr = M(100.0005m); // 1,000,005 ticks
        Money paidCash = M(100.0000m); // 1,000,000 ticks -> 5 ticks residual

        // With 10-tick tolerance configured, voucher MUST remain Partial with ResidualTicksWithinTolerance = 5.
        SettlementStatusResult dustPartial = _engine.ClassifyVoucherSettlement(new SettlementStatusInput(
            DocumentStatus: DocumentStatus.Posted,
            NetPartyAmount: netAr,
            AllocatedAmount: paidCash,
            SettlementDiscountAmount: Money.Zero,
            WriteOffAmount: Money.Zero,
            ToleranceTicks: LedgerDeskConstants.MaxSettlementToleranceTicks));

        Assert.Equal(PaymentSettlementStatus.Partial, dustPartial.PersistedStatus);
        Assert.Equal(SettlementClassification.Partial, dustPartial.Classification);
        Assert.Equal(Money.FromScaled(5L), dustPartial.RemainingBalance);
        Assert.Equal(5L, dustPartial.ResidualTicksWithinTolerance);

        // Exact upper tolerance boundary (10 ticks) also remains Partial with ResidualTicksWithinTolerance = 10.
        SettlementStatusResult boundary10 = _engine.ClassifyVoucherSettlement(new SettlementStatusInput(
            DocumentStatus: DocumentStatus.Posted,
            NetPartyAmount: M(100.0010m),
            AllocatedAmount: paidCash,
            SettlementDiscountAmount: Money.Zero,
            WriteOffAmount: Money.Zero,
            ToleranceTicks: 10L));

        Assert.Equal(PaymentSettlementStatus.Partial, boundary10.PersistedStatus);
        Assert.Equal(Money.FromScaled(10L), boundary10.RemainingBalance);
        Assert.Equal(10L, boundary10.ResidualTicksWithinTolerance);

        // Just beyond tolerance (11 ticks) remains Partial with ResidualTicksWithinTolerance = 0.
        SettlementStatusResult beyond11 = _engine.ClassifyVoucherSettlement(new SettlementStatusInput(
            DocumentStatus: DocumentStatus.Posted,
            NetPartyAmount: M(100.0011m),
            AllocatedAmount: paidCash,
            SettlementDiscountAmount: Money.Zero,
            WriteOffAmount: Money.Zero,
            ToleranceTicks: 10L));

        Assert.Equal(PaymentSettlementStatus.Partial, beyond11.PersistedStatus);
        Assert.Equal(Money.FromScaled(11L), beyond11.RemainingBalance);
        Assert.Equal(0L, beyond11.ResidualTicksWithinTolerance);

        // Default tolerance (0 ticks) does not flag dust residual.
        SettlementStatusResult zeroTolerance = _engine.ClassifyVoucherSettlement(new SettlementStatusInput(
            DocumentStatus: DocumentStatus.Posted,
            NetPartyAmount: netAr,
            AllocatedAmount: paidCash,
            SettlementDiscountAmount: Money.Zero,
            WriteOffAmount: Money.Zero,
            ToleranceTicks: 0L));

        Assert.Equal(PaymentSettlementStatus.Partial, zeroTolerance.PersistedStatus);
        Assert.Equal(Money.FromScaled(5L), zeroTolerance.RemainingBalance);
        Assert.Equal(0L, zeroTolerance.ResidualTicksWithinTolerance);

        // Explicit 5-tick write-off closes the voucher cleanly to Paid.
        SettlementStatusResult closedWithWriteOff = _engine.ClassifyVoucherSettlement(new SettlementStatusInput(
            DocumentStatus: DocumentStatus.Posted,
            NetPartyAmount: netAr,
            AllocatedAmount: paidCash,
            SettlementDiscountAmount: Money.Zero,
            WriteOffAmount: Money.FromScaled(5L),
            ToleranceTicks: 10L));

        Assert.Equal(PaymentSettlementStatus.Paid, closedWithWriteOff.PersistedStatus);
        Assert.Equal(SettlementClassification.Paid, closedWithWriteOff.Classification);
        Assert.Equal(netAr, closedWithWriteOff.TotalSettledAmount);
        Assert.Equal(Money.Zero, closedWithWriteOff.RemainingBalance);
        Assert.Equal(0L, closedWithWriteOff.ResidualTicksWithinTolerance);
    }

    [Theory]
    [InlineData(DocumentStatus.Draft)]
    [InlineData(DocumentStatus.Validated)]
    public void ClassifyVoucherSettlement_DecM22503_RejectsDraftAndValidatedVouchers(DocumentStatus status)
    {
        SettlementStatusInput input = new(
            DocumentStatus: status,
            NetPartyAmount: M(1_000m),
            AllocatedAmount: Money.Zero,
            SettlementDiscountAmount: Money.Zero,
            WriteOffAmount: Money.Zero);

        Assert.Throws<InvalidOperationException>(() => _engine.ClassifyVoucherSettlement(input));
    }

    [Theory]
    [InlineData(DocumentStatus.Reversed)]
    [InlineData(DocumentStatus.Cancelled)]
    public void ClassifyVoucherSettlement_DecM22502_ReversedOrCancelledAllowsZeroAndRejectsActiveAllocations(DocumentStatus status)
    {
        SettlementStatusResult reversed = _engine.ClassifyVoucherSettlement(new SettlementStatusInput(
            DocumentStatus: status,
            NetPartyAmount: M(1_000m),
            AllocatedAmount: Money.Zero,
            SettlementDiscountAmount: Money.Zero,
            WriteOffAmount: Money.Zero));

        Assert.Equal(PaymentSettlementStatus.Reversed, reversed.PersistedStatus);
        Assert.Equal(SettlementClassification.Reversed, reversed.Classification);
        Assert.Equal(Money.Zero, reversed.TotalSettledAmount);
        Assert.Equal(Money.Zero, reversed.RemainingBalance);

        // Active cash allocation rejected.
        Assert.Throws<InvalidOperationException>(() => _engine.ClassifyVoucherSettlement(new SettlementStatusInput(
            DocumentStatus: status,
            NetPartyAmount: M(1_000m),
            AllocatedAmount: M(100m),
            SettlementDiscountAmount: Money.Zero,
            WriteOffAmount: Money.Zero)));

        // Active discount rejected.
        Assert.Throws<InvalidOperationException>(() => _engine.ClassifyVoucherSettlement(new SettlementStatusInput(
            DocumentStatus: status,
            NetPartyAmount: M(1_000m),
            AllocatedAmount: Money.Zero,
            SettlementDiscountAmount: M(10m),
            WriteOffAmount: Money.Zero)));

        // Active write-off rejected.
        Assert.Throws<InvalidOperationException>(() => _engine.ClassifyVoucherSettlement(new SettlementStatusInput(
            DocumentStatus: status,
            NetPartyAmount: M(1_000m),
            AllocatedAmount: Money.Zero,
            SettlementDiscountAmount: Money.Zero,
            WriteOffAmount: Money.OneTick)));
    }

    [Fact]
    public void ClassifyVoucherSettlement_OverSettlementAndOverflow_ThrowExpectedExceptions()
    {
        // Total settled > NetPartyAmount rejected (excess belongs on payment as OverpaymentAdvance).
        Assert.Throws<InvalidOperationException>(() => _engine.ClassifyVoucherSettlement(new SettlementStatusInput(
            DocumentStatus: DocumentStatus.Posted,
            NetPartyAmount: M(1_000m),
            AllocatedAmount: M(990m),
            SettlementDiscountAmount: M(20m),
            WriteOffAmount: Money.Zero)));

        // Checked Int64 overflow when summing allocated + discount + write-off.
        Assert.Throws<OverflowException>(() => _engine.ClassifyVoucherSettlement(new SettlementStatusInput(
            DocumentStatus: DocumentStatus.Posted,
            NetPartyAmount: Money.MaxValue,
            AllocatedAmount: Money.MaxValue,
            SettlementDiscountAmount: Money.OneTick,
            WriteOffAmount: Money.Zero)));
    }

    // =========================================================================
    // 3. Payment-Level Allocation Evaluation (NUM-SPEC-7.5.2 §6 & §6.1)
    // =========================================================================

    [Fact]
    public void EvaluatePaymentAllocation_TstPayoutWo01_SeparatesCashFromDiscountAndWriteOff()
    {
        // TST-PAYOUT-WO-01: AP 1,000 -> Cash 975 + Discount 20 + Write-Off 5 = 1,000 settled; Unallocated = 0; Paid.
        PaymentAllocationCalculationInput input = new(
            PaymentType: PaymentType.Payment,
            DocumentStatus: DocumentStatus.Posted,
            PaymentAmount: M(975m),
            Allocations:
            [
                new VoucherAllocationLineInput(
                    VoucherKey: "PUR-001",
                    RemainingVoucherBalance: M(1_000m),
                    AllocatedAmount: M(975m),
                    DiscountAmount: M(20m),
                    WriteOffAmount: M(5m))
            ]);

        PaymentAllocationCalculationResult result = _engine.EvaluatePaymentAllocation(input);

        Assert.Equal(PaymentType.Payment, result.PaymentType);
        Assert.Equal(SettlementClassification.Paid, result.Classification);
        Assert.Equal(M(975m), result.PaymentAmount);
        Assert.Equal(M(975m), result.TotalCashAllocated);
        Assert.Equal(M(20m), result.TotalDiscountAmount);
        Assert.Equal(M(5m), result.TotalWriteOffAmount);
        Assert.Equal(M(1_000m), result.TotalVoucherSettlementAmount);
        Assert.Equal(Money.Zero, result.UnallocatedAdvanceAmount);
        Assert.Equal(0, result.ReversedAllocationCount);

        VoucherAllocationLineResult line = Assert.Single(result.ActiveAllocations);
        Assert.Equal("PUR-001", line.VoucherKey);
        Assert.Equal(M(1_000m), line.TotalVoucherSettlementAmount);
        Assert.Equal(Money.Zero, line.PostAllocationRemainingBalance);
        Assert.True(line.IsVoucherClosed);
    }

    [Fact]
    public void EvaluatePaymentAllocation_UnallocatedAdvanceUsesActualCashOnly_NotDiscountsOrWriteOffs()
    {
        // Actual cash received = 1,000. Allocated = 800 cash + 50 discount + 10 write-off = 860 voucher settlement.
        // Unallocated advance MUST be 1,000 - 800 = 200 (NOT 1,000 - 860 = 140).
        PaymentAllocationCalculationInput input = new(
            PaymentType: PaymentType.Receipt,
            DocumentStatus: DocumentStatus.Posted,
            PaymentAmount: M(1_000m),
            Allocations:
            [
                new VoucherAllocationLineInput(
                    VoucherKey: "SAL-001",
                    RemainingVoucherBalance: M(860m),
                    AllocatedAmount: M(800m),
                    DiscountAmount: M(50m),
                    WriteOffAmount: M(10m))
            ]);

        PaymentAllocationCalculationResult result = _engine.EvaluatePaymentAllocation(input);

        Assert.Equal(SettlementClassification.OverpaymentAdvance, result.Classification);
        Assert.Equal(M(800m), result.TotalCashAllocated);
        Assert.Equal(M(50m), result.TotalDiscountAmount);
        Assert.Equal(M(10m), result.TotalWriteOffAmount);
        Assert.Equal(M(860m), result.TotalVoucherSettlementAmount);
        Assert.Equal(M(200m), result.UnallocatedAdvanceAmount);
        Assert.True(Assert.Single(result.ActiveAllocations).IsVoucherClosed);
    }

    [Fact]
    public void EvaluatePaymentAllocation_TstBal01B_AlphaOverpaymentProducesExact84UnallocatedAdvance()
    {
        // TST-BAL-01B: Remaining AR after return = 2,420 - 484 = 1,936.
        // Customer sends 2,000 cash + 20 settlement discount -> 1,916 cash + 20 discount closes 1,936 invoice; 84 cash unallocated.
        PaymentAllocationCalculationInput input = new(
            PaymentType: PaymentType.Receipt,
            DocumentStatus: DocumentStatus.Posted,
            PaymentAmount: M(2_000m),
            Allocations:
            [
                new VoucherAllocationLineInput(
                    VoucherKey: "SAL-ALPHA-01",
                    RemainingVoucherBalance: M(1_936m),
                    AllocatedAmount: M(1_916m),
                    DiscountAmount: M(20m))
            ]);

        PaymentAllocationCalculationResult result = _engine.EvaluatePaymentAllocation(input);

        Assert.Equal(SettlementClassification.OverpaymentAdvance, result.Classification);
        Assert.Equal(M(1_916m), result.TotalCashAllocated);
        Assert.Equal(M(20m), result.TotalDiscountAmount);
        Assert.Equal(M(1_936m), result.TotalVoucherSettlementAmount);
        Assert.Equal(M(84m), result.UnallocatedAdvanceAmount);
    }

    [Fact]
    public void EvaluatePaymentAllocation_MultiVoucherAndPureAdvance_ComputeExactRemainingBalances()
    {
        // Multi-voucher allocation: 1,500 cash -> 600 full on INV-1 (550 cash + 50 disc), 700 partial on INV-2 -> 250 unallocated advance.
        PaymentAllocationCalculationResult multi = _engine.EvaluatePaymentAllocation(new PaymentAllocationCalculationInput(
            PaymentType: PaymentType.Receipt,
            DocumentStatus: DocumentStatus.Posted,
            PaymentAmount: M(1_500m),
            Allocations:
            [
                new VoucherAllocationLineInput("INV-1", M(600m), M(550m), M(50m)),
                new VoucherAllocationLineInput("INV-2", M(1_000m), M(700m))
            ]));

        Assert.Equal(SettlementClassification.OverpaymentAdvance, multi.Classification);
        Assert.Equal(M(1_250m), multi.TotalCashAllocated);
        Assert.Equal(M(50m), multi.TotalDiscountAmount);
        Assert.Equal(M(1_300m), multi.TotalVoucherSettlementAmount);
        Assert.Equal(M(250m), multi.UnallocatedAdvanceAmount);
        Assert.Equal(2, multi.ActiveAllocations.Count);
        Assert.True(multi.ActiveAllocations[0].IsVoucherClosed);
        Assert.False(multi.ActiveAllocations[1].IsVoucherClosed);
        Assert.Equal(M(300m), multi.ActiveAllocations[1].PostAllocationRemainingBalance);

        // Pure unallocated advance payment (no allocations).
        PaymentAllocationCalculationResult pureAdvance = _engine.EvaluatePaymentAllocation(new PaymentAllocationCalculationInput(
            PaymentType: PaymentType.Payment,
            DocumentStatus: DocumentStatus.Posted,
            PaymentAmount: M(40_000m),
            Allocations: []));

        Assert.Equal(SettlementClassification.OverpaymentAdvance, pureAdvance.Classification);
        Assert.Equal(Money.Zero, pureAdvance.TotalCashAllocated);
        Assert.Equal(M(40_000m), pureAdvance.UnallocatedAdvanceAmount);
        Assert.Empty(pureAdvance.ActiveAllocations);
    }

    [Fact]
    public void EvaluatePaymentAllocation_ReversedAllocationsAreExcludedFromTotalsCapsAndDuplicateChecks()
    {
        // Old reversed allocation on INV-1 (even with large amounts) must not contribute or block an active re-allocation on INV-1.
        PaymentAllocationCalculationInput input = new(
            PaymentType: PaymentType.Receipt,
            DocumentStatus: DocumentStatus.Posted,
            PaymentAmount: M(500m),
            Allocations:
            [
                new VoucherAllocationLineInput("INV-1", M(500m), M(500m), IsReversed: true),
                new VoucherAllocationLineInput("INV-2", M(100m), M(90m), M(10m), IsReversed: true),
                new VoucherAllocationLineInput("INV-1", M(500m), M(400m), M(25m), M(5m), IsReversed: false)
            ]);

        PaymentAllocationCalculationResult result = _engine.EvaluatePaymentAllocation(input);

        Assert.Equal(SettlementClassification.OverpaymentAdvance, result.Classification);
        Assert.Equal(M(400m), result.TotalCashAllocated);
        Assert.Equal(M(25m), result.TotalDiscountAmount);
        Assert.Equal(M(5m), result.TotalWriteOffAmount);
        Assert.Equal(M(430m), result.TotalVoucherSettlementAmount);
        Assert.Equal(M(100m), result.UnallocatedAdvanceAmount);
        Assert.Equal(2, result.ReversedAllocationCount);

        VoucherAllocationLineResult active = Assert.Single(result.ActiveAllocations);
        Assert.Equal("INV-1", active.VoucherKey);
        Assert.Equal(M(70m), active.PostAllocationRemainingBalance);
    }

    [Theory]
    [InlineData(DocumentStatus.Reversed)]
    [InlineData(DocumentStatus.Cancelled)]
    public void EvaluatePaymentAllocation_ReversedOrCancelledPayment_RequiresZeroActiveAllocations(DocumentStatus status)
    {
        // Valid: only reversed allocations remain.
        PaymentAllocationCalculationResult reversed = _engine.EvaluatePaymentAllocation(new PaymentAllocationCalculationInput(
            PaymentType: PaymentType.Receipt,
            DocumentStatus: status,
            PaymentAmount: M(500m),
            Allocations:
            [
                new VoucherAllocationLineInput("INV-1", M(500m), M(500m), IsReversed: true)
            ]));

        Assert.Equal(SettlementClassification.Reversed, reversed.Classification);
        Assert.Equal(Money.Zero, reversed.TotalCashAllocated);
        Assert.Equal(Money.Zero, reversed.UnallocatedAdvanceAmount);
        Assert.Empty(reversed.ActiveAllocations);
        Assert.Equal(1, reversed.ReversedAllocationCount);

        // Invalid: active non-reversed allocation still attached.
        Assert.Throws<InvalidOperationException>(() => _engine.EvaluatePaymentAllocation(new PaymentAllocationCalculationInput(
            PaymentType: PaymentType.Receipt,
            DocumentStatus: status,
            PaymentAmount: M(500m),
            Allocations:
            [
                new VoucherAllocationLineInput("INV-1", M(500m), M(500m), IsReversed: false)
            ])));
    }

    [Theory]
    [InlineData(DocumentStatus.Draft)]
    [InlineData(DocumentStatus.Validated)]
    public void EvaluatePaymentAllocation_DraftAndValidatedPayments_AreRejected(DocumentStatus status)
    {
        PaymentAllocationCalculationInput input = new(
            PaymentType: PaymentType.Receipt,
            DocumentStatus: status,
            PaymentAmount: M(500m),
            Allocations: []);

        Assert.Throws<InvalidOperationException>(() => _engine.EvaluatePaymentAllocation(input));
    }

    [Fact]
    public void EvaluatePaymentAllocation_InconsistentCapsDuplicateVouchersZeroLinesAndOverflow_AreRejected()
    {
        // Per-voucher cap violated: Allocated + Discount + WriteOff (1,005) > Remaining (1,000).
        Assert.Throws<InvalidOperationException>(() => _engine.EvaluatePaymentAllocation(new PaymentAllocationCalculationInput(
            PaymentType: PaymentType.Payment,
            DocumentStatus: DocumentStatus.Posted,
            PaymentAmount: M(1_000m),
            Allocations:
            [
                new VoucherAllocationLineInput("PUR-1", M(1_000m), M(980m), M(20m), M(5m))
            ])));

        // Total cash allocated (600) exceeds actual payment amount (500).
        Assert.Throws<InvalidOperationException>(() => _engine.EvaluatePaymentAllocation(new PaymentAllocationCalculationInput(
            PaymentType: PaymentType.Receipt,
            DocumentStatus: DocumentStatus.Posted,
            PaymentAmount: M(500m),
            Allocations:
            [
                new VoucherAllocationLineInput("INV-1", M(400m), M(350m)),
                new VoucherAllocationLineInput("INV-2", M(400m), M(250m))
            ])));

        // Duplicate active voucher key (case-insensitive).
        Assert.Throws<InvalidOperationException>(() => _engine.EvaluatePaymentAllocation(new PaymentAllocationCalculationInput(
            PaymentType: PaymentType.Receipt,
            DocumentStatus: DocumentStatus.Posted,
            PaymentAmount: M(500m),
            Allocations:
            [
                new VoucherAllocationLineInput("INV-1", M(400m), M(100m)),
                new VoucherAllocationLineInput("inv-1", M(400m), M(100m))
            ])));

        // Active line with zero total settlement.
        Assert.Throws<InvalidOperationException>(() => _engine.EvaluatePaymentAllocation(new PaymentAllocationCalculationInput(
            PaymentType: PaymentType.Receipt,
            DocumentStatus: DocumentStatus.Posted,
            PaymentAmount: M(500m),
            Allocations:
            [
                new VoucherAllocationLineInput("INV-1", M(400m), Money.Zero, Money.Zero, Money.Zero)
            ])));

        // Int64 overflow across multiple active lines.
        Assert.Throws<OverflowException>(() => _engine.EvaluatePaymentAllocation(new PaymentAllocationCalculationInput(
            PaymentType: PaymentType.Receipt,
            DocumentStatus: DocumentStatus.Posted,
            PaymentAmount: Money.MaxValue,
            Allocations:
            [
                new VoucherAllocationLineInput("INV-1", Money.MaxValue, Money.MaxValue),
                new VoucherAllocationLineInput("INV-2", Money.MaxValue, Money.OneTick)
            ])));
    }

    // =========================================================================
    // 4. Normal-Side-Aware Party Balance Evaluation (NUM-SPEC-7.5.2 §6.1)
    // =========================================================================

    [Fact]
    public void EvaluatePartyBalance_TstBal01_CustomerAlphaDebitBalanceIsOrdinaryReceivableNotState6()
    {
        // TST-BAL-01 Alpha (Customer, Debit normal): +2,420 Sale - 1,000 Cash - 20 Disc - 484 SalesReturn = +916.00 Dr.
        Money[] entries =
        [
            _engine.CalculateSignedVoucherPartyImpact(VoucherType.Sale, M(2_420m)),
            _engine.CalculateSignedPaymentPartyImpact(PaymentType.Receipt, M(1_000m)),
            _engine.CalculateSignedPaymentPartyImpact(PaymentType.Receipt, M(20m)),
            _engine.CalculateSignedVoucherPartyImpact(VoucherType.SalesReturn, M(484m))
        ];

        PartyBalanceEvaluationResult result = _engine.EvaluatePartyBalance(AccountNormalSide.Debit, entries);

        Assert.Equal(AccountNormalSide.Debit, result.NormalSide);
        Assert.Equal(M(916m), result.SignedNetBalance);
        Assert.Equal(M(916m), result.AbsoluteBalance);
        Assert.Equal(AccountNormalSide.Debit, result.BalanceSide);
        Assert.Equal(PartyBalanceStanding.OrdinaryReceivable, result.Standing);
        Assert.False(result.IsOppositeSideAdvance);
        Assert.Null(result.SettlementState);
    }

    [Fact]
    public void EvaluatePartyBalance_TstBal01B_CustomerAlphaCreditAdvanceIsState6()
    {
        // TST-BAL-01B Alpha (Customer, Debit normal): +2,420 Sale - 2,000 Cash - 20 Disc - 484 SalesReturn = -84.00 Cr.
        Money[] entries =
        [
            _engine.CalculateSignedVoucherPartyImpact(VoucherType.Sale, M(2_420m)),
            _engine.CalculateSignedPaymentPartyImpact(PaymentType.Receipt, M(2_000m)),
            _engine.CalculateSignedPaymentPartyImpact(PaymentType.Receipt, M(20m)),
            _engine.CalculateSignedVoucherPartyImpact(VoucherType.SalesReturn, M(484m))
        ];

        PartyBalanceEvaluationResult result = _engine.EvaluatePartyBalance(AccountNormalSide.Debit, entries);

        Assert.Equal(AccountNormalSide.Debit, result.NormalSide);
        Assert.Equal(M(-84m), result.SignedNetBalance);
        Assert.Equal(M(84m), result.AbsoluteBalance);
        Assert.Equal(AccountNormalSide.Credit, result.BalanceSide);
        Assert.Equal(PartyBalanceStanding.CustomerCreditAdvance, result.Standing);
        Assert.True(result.IsOppositeSideAdvance);
        Assert.Equal(SettlementClassification.CreditBalance, result.SettlementState);
    }

    [Fact]
    public void EvaluatePartyBalance_TstBal01_SupplierBetaCreditBalanceIsOrdinaryPayableNotState6()
    {
        // TST-BAL-01 Beta (Supplier, Credit normal): -2,584 Purchase + 1,584 Payment + 247 PurchaseReturn = -753.00 Cr.
        // A -753.00 Cr supplier balance is ordinary AP and MUST NOT be classified as State 6 CreditBalance.
        Money[] entries =
        [
            _engine.CalculateSignedVoucherPartyImpact(VoucherType.Purchase, M(2_584m)),
            _engine.CalculateSignedPaymentPartyImpact(PaymentType.Payment, M(1_584m)),
            _engine.CalculateSignedVoucherPartyImpact(VoucherType.PurchaseReturn, M(247m))
        ];

        PartyBalanceEvaluationResult result = _engine.EvaluatePartyBalance(AccountNormalSide.Credit, entries);

        Assert.Equal(AccountNormalSide.Credit, result.NormalSide);
        Assert.Equal(M(-753m), result.SignedNetBalance);
        Assert.Equal(M(753m), result.AbsoluteBalance);
        Assert.Equal(AccountNormalSide.Credit, result.BalanceSide);
        Assert.Equal(PartyBalanceStanding.OrdinaryPayable, result.Standing);
        Assert.False(result.IsOppositeSideAdvance);
        Assert.Null(result.SettlementState);
    }

    [Fact]
    public void EvaluatePartyBalance_SupplierDebitBalanceIsSupplierDebitAdvanceState6()
    {
        // Supplier (Credit normal): -1,000 Purchase + 1,200 Payment = +200.00 Dr (Supplier Debit Advance -> State 6).
        Money[] entries =
        [
            _engine.CalculateSignedVoucherPartyImpact(VoucherType.Purchase, M(1_000m)),
            _engine.CalculateSignedPaymentPartyImpact(PaymentType.Payment, M(1_200m))
        ];

        PartyBalanceEvaluationResult result = _engine.EvaluatePartyBalance(AccountNormalSide.Credit, entries);

        Assert.Equal(AccountNormalSide.Credit, result.NormalSide);
        Assert.Equal(M(200m), result.SignedNetBalance);
        Assert.Equal(M(200m), result.AbsoluteBalance);
        Assert.Equal(AccountNormalSide.Debit, result.BalanceSide);
        Assert.Equal(PartyBalanceStanding.SupplierDebitAdvance, result.Standing);
        Assert.True(result.IsOppositeSideAdvance);
        Assert.Equal(SettlementClassification.CreditBalance, result.SettlementState);
    }

    [Fact]
    public void EvaluatePartyBalance_ZeroAggregateBalanceFromOffsettingDocuments_IsZeroNeverPaid()
    {
        // Customer: Sale +1,000 offset by unlinked SalesReturn -1,000 -> aggregate balance 0, NOT Paid.
        PartyBalanceEvaluationResult customerOffset = _engine.EvaluatePartyBalance(
            AccountNormalSide.Debit,
            [
                _engine.CalculateSignedVoucherPartyImpact(VoucherType.Sale, M(1_000m)),
                _engine.CalculateSignedVoucherPartyImpact(VoucherType.SalesReturn, M(1_000m))
            ]);

        Assert.Equal(PartyBalanceStanding.Zero, customerOffset.Standing);
        Assert.Equal(Money.Zero, customerOffset.SignedNetBalance);
        Assert.Equal(Money.Zero, customerOffset.AbsoluteBalance);
        Assert.Null(customerOffset.BalanceSide);
        Assert.False(customerOffset.IsOppositeSideAdvance);
        Assert.Null(customerOffset.SettlementState);

        // Supplier: Purchase -1,000 offset by PurchaseReturn +1,000 -> aggregate balance 0, NOT Paid.
        PartyBalanceEvaluationResult supplierOffset = _engine.EvaluatePartyBalance(
            AccountNormalSide.Credit,
            [
                _engine.CalculateSignedVoucherPartyImpact(VoucherType.Purchase, M(1_000m)),
                _engine.CalculateSignedVoucherPartyImpact(VoucherType.PurchaseReturn, M(1_000m))
            ]);

        Assert.Equal(PartyBalanceStanding.Zero, supplierOffset.Standing);
        Assert.Equal(Money.Zero, supplierOffset.SignedNetBalance);
        Assert.Equal(Money.Zero, supplierOffset.AbsoluteBalance);
        Assert.Null(supplierOffset.BalanceSide);
        Assert.False(supplierOffset.IsOppositeSideAdvance);
        Assert.Null(supplierOffset.SettlementState);
    }

    [Fact]
    public void EvaluatePartyBalance_DirectZeroAndCheckedOverflowBoundaries_BehaveDeterministically()
    {
        // Direct zero for both normal sides.
        PartyBalanceEvaluationResult zeroCustomer = _engine.EvaluatePartyBalance(new PartyBalanceEvaluationInput(AccountNormalSide.Debit, Money.Zero));
        PartyBalanceEvaluationResult zeroSupplier = _engine.EvaluatePartyBalance(new PartyBalanceEvaluationInput(AccountNormalSide.Credit, Money.Zero));

        Assert.Equal(PartyBalanceStanding.Zero, zeroCustomer.Standing);
        Assert.Null(zeroCustomer.SettlementState);
        Assert.Equal(PartyBalanceStanding.Zero, zeroSupplier.Standing);
        Assert.Null(zeroSupplier.SettlementState);

        // Large cancelling entries accumulate cleanly in exact decimal to Zero without intermediate Int64 overflow.
        PartyBalanceEvaluationResult largeCancelling = _engine.EvaluatePartyBalance(
            AccountNormalSide.Debit,
            [Money.MaxValue, Money.FromScaled(-long.MaxValue)]);
        Assert.Equal(PartyBalanceStanding.Zero, largeCancelling.Standing);

        // Overflow on Money.MinValue.Abs().
        Assert.Throws<OverflowException>(() => _engine.EvaluatePartyBalance(
            new PartyBalanceEvaluationInput(AccountNormalSide.Credit, Money.MinValue)));

        // Overflow when net ledger sum exceeds Int64.MaxValue.
        Assert.Throws<OverflowException>(() => _engine.EvaluatePartyBalance(
            AccountNormalSide.Debit,
            [Money.MaxValue, Money.OneTick]));
    }

    // =========================================================================
    // 5. Contract Validation, Immutability & Guard Coverage
    // =========================================================================

    [Fact]
    public void ContractsAndGuards_RejectInvalidEnumsNullsAndNegativeAmounts()
    {
        Assert.Throws<ArgumentNullException>(() => _engine.CalculateNetPartyAmount(null!));
        Assert.Throws<ArgumentNullException>(() => _engine.ClassifyVoucherSettlement(null!));
        Assert.Throws<ArgumentNullException>(() => _engine.EvaluatePaymentAllocation(null!));
        Assert.Throws<ArgumentNullException>(() => _engine.EvaluatePartyBalance(null!));
        Assert.Throws<ArgumentNullException>(() => _engine.EvaluatePartyBalance(AccountNormalSide.Debit, null!));

        Assert.Throws<ArgumentOutOfRangeException>(() => _engine.EvaluatePartyBalance((AccountNormalSide)99, []));
        Assert.Throws<ArgumentOutOfRangeException>(() => _engine.CalculateSignedVoucherPartyImpact((VoucherType)99, M(10m)));
        Assert.Throws<ArgumentOutOfRangeException>(() => _engine.CalculateSignedVoucherPartyImpact(VoucherType.Sale, M(-1m)));
        Assert.Throws<ArgumentOutOfRangeException>(() => _engine.CalculateSignedPaymentPartyImpact((PaymentType)99, M(10m)));
        Assert.Throws<ArgumentOutOfRangeException>(() => _engine.CalculateSignedPaymentPartyImpact(PaymentType.Receipt, M(-1m)));

        Assert.Throws<ArgumentException>(() => new VoucherAllocationLineInput("   ", M(100m), M(50m)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VoucherAllocationLineInput("INV-1", M(-1m), M(50m)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VoucherAllocationLineInput("INV-1", M(100m), M(-1m)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VoucherAllocationLineInput("INV-1", M(100m), M(50m), M(-1m)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VoucherAllocationLineInput("INV-1", M(100m), M(50m), Money.Zero, M(-1m)));

        Assert.Throws<ArgumentOutOfRangeException>(() => new PaymentAllocationCalculationInput((PaymentType)99, DocumentStatus.Posted, M(100m), []));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PaymentAllocationCalculationInput(PaymentType.Receipt, (DocumentStatus)99, M(100m), []));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PaymentAllocationCalculationInput(PaymentType.Receipt, DocumentStatus.Posted, M(-1m), []));
        Assert.Throws<ArgumentNullException>(() => new PaymentAllocationCalculationInput(PaymentType.Receipt, DocumentStatus.Posted, M(100m), null!));

        Assert.Throws<ArgumentOutOfRangeException>(() => new PartyBalanceEvaluationInput((AccountNormalSide)99, Money.Zero));

        // Defensive copy & value equality verification.
        List<VoucherAllocationLineInput> sourceList = [new("INV-1", M(100m), M(100m))];
        PaymentAllocationCalculationInput snapshot1 = new(PaymentType.Receipt, DocumentStatus.Posted, M(100m), sourceList);
        sourceList.Add(new("INV-2", M(50m), M(50m)));
        PaymentAllocationCalculationInput snapshot2 = new(PaymentType.Receipt, DocumentStatus.Posted, M(100m), [new("INV-1", M(100m), M(100m))]);

        Assert.Single(snapshot1.Allocations);
        Assert.Equal(snapshot1, snapshot2);
        Assert.Equal(snapshot1.GetHashCode(), snapshot2.GetHashCode());
    }
}

