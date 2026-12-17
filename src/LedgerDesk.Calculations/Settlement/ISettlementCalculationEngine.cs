using LedgerDesk.Calculations.Contracts;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Calculations.Settlement;

/// <summary>
/// Pure, deterministic Net AR/AP calculator and 7-state integer-tick settlement classification engine
/// (<c>NUM-SPEC-7.5.2 §5, §6, §6.1</c>).
/// Strictly separates voucher-level settlement, payment-level allocation, and normal-side-aware party balance evaluation.
/// </summary>
public interface ISettlementCalculationEngine
{
    /// <summary>
    /// Separates Statutory Invoice Gross (<c>GrandTotal</c>) from Collectible AR / Payable AP (<c>NetPartyAmount</c>),
    /// excluding RCM GST from supplier payable and deducting caller-supplied effective TDS (<c>NUM-SPEC-7.5.2 §5</c>).
    /// </summary>
    NetPartyAmountResult CalculateNetPartyAmount(NetPartyAmountInput input);

    /// <summary>
    /// Classifies a single posted, reversed, or cancelled voucher using exact integer-tick arithmetic
    /// (<c>DEC-M225-01</c>, <c>DEC-M225-02</c>, <c>DEC-M225-03</c>, <c>NUM-SPEC-7.5.2 §6</c>).
    /// </summary>
    SettlementStatusResult ClassifyVoucherSettlement(SettlementStatusInput input);

    /// <summary>
    /// Evaluates payment-level allocations across one or more vouchers, separating actual cash allocated from
    /// settlement discounts, write-offs, and unallocated cash advance (<c>NUM-SPEC-7.5.2 §6 &amp; §6.1</c>).
    /// </summary>
    PaymentAllocationCalculationResult EvaluatePaymentAllocation(PaymentAllocationCalculationInput input);

    /// <summary>
    /// Evaluates a party's signed aggregate balance against its normal account side using the signed convention
    /// (Debit &gt; 0, Credit &lt; 0, Zero = 0; <c>NUM-SPEC-7.5.2 §6.1</c>).
    /// </summary>
    PartyBalanceEvaluationResult EvaluatePartyBalance(PartyBalanceEvaluationInput input);

    /// <summary>
    /// Aggregates signed party-ledger entries using exact <see cref="decimal"/> accumulation and checked Int64 conversion,
    /// then evaluates the party's normal-side-aware balance standing (<c>NUM-SPEC-7.5.2 §2.3 &amp; §6.1</c>).
    /// </summary>
    PartyBalanceEvaluationResult EvaluatePartyBalance(AccountNormalSide normalSide, IEnumerable<Money> signedLedgerEntries);

    /// <summary>
    /// Returns the signed party-ledger impact of a voucher's non-negative <paramref name="netPartyAmount"/>
    /// (Debit &gt; 0, Credit &lt; 0). SalesReturn credits AR (-); PurchaseReturn debits AP (+).
    /// </summary>
    Money CalculateSignedVoucherPartyImpact(VoucherType voucherType, Money netPartyAmount);

    /// <summary>
    /// Returns the signed party-ledger impact of a payment/receipt settlement amount (Debit &gt; 0, Credit &lt; 0).
    /// Receipt credits Customer AR (-); Payment debits Supplier AP (+).
    /// </summary>
    Money CalculateSignedPaymentPartyImpact(PaymentType paymentType, Money settlementAmount);
}

