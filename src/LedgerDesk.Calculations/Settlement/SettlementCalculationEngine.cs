using LedgerDesk.Calculations.Contracts;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Calculations.Settlement;

/// <summary>
/// Pure, deterministic implementation of <see cref="ISettlementCalculationEngine"/>
/// (<c>NUM-SPEC-7.5.2 §5, §6, §6.1</c>; <c>DEC-M225-01</c> through <c>DEC-M225-03</c>).
/// Uses checked <see cref="long"/> arithmetic and exact <see cref="decimal"/> intermediates with zero floating-point math.
/// </summary>
public sealed class SettlementCalculationEngine : ISettlementCalculationEngine
{
    public NetPartyAmountResult CalculateNetPartyAmount(NetPartyAmountInput input)
    {
        Guard.NotNull(input);

        if (input.IsReverseCharge
            && input.VoucherType is not (VoucherType.Purchase or VoucherType.PurchaseReturn or VoucherType.Expense))
        {
            throw new InvalidOperationException(
                $"Reverse Charge (RCM) is only valid for inward Purchase, PurchaseReturn, and Expense vouchers, not '{input.VoucherType}'.");
        }

        if (input.IsCashExpenseWithoutParty && input.TdsAmount.IsPositive)
        {
            throw new InvalidOperationException(
                "A cash expense without a party cannot carry a party TDS reduction.");
        }

        decimal grandTotalTicks =
            (decimal)input.TaxableTotal.ScaledValue
            + input.ChargesTaxableTotal.ScaledValue
            + input.TotalTax.TotalTax.ScaledValue
            + input.TcsAmount.ScaledValue
            + input.RoundOffAmount.ScaledValue;

        if (grandTotalTicks < 0m)
        {
            throw new InvalidOperationException(
                "Statutory GrandTotal cannot be negative after applying RoundOffAmount.");
        }

        Money grandTotal = Money.FromScaled(checked((long)grandTotalTicks));
        Money supplierExcludedRcmTax = input.IsReverseCharge ? input.TotalTax.TotalTax : Money.Zero;
        Money appliedTcsAddition = input.TcsAmount;

        if (input.IsCashExpenseWithoutParty)
        {
            return new NetPartyAmountResult(
                GrandTotal: grandTotal,
                NetPartyAmount: Money.Zero,
                SupplierExcludedRcmTax: supplierExcludedRcmTax,
                AppliedTdsReduction: Money.Zero,
                AppliedTcsAddition: appliedTcsAddition);
        }

        Money appliedTdsReduction = input.TdsAmount;
        decimal netPartyTicks =
            grandTotalTicks
            - supplierExcludedRcmTax.ScaledValue
            - appliedTdsReduction.ScaledValue;

        if (netPartyTicks < 0m)
        {
            throw new InvalidOperationException(
                "NetPartyAmount cannot be negative; excluded RCM tax and TDS reduction cannot exceed GrandTotal.");
        }

        Money netPartyAmount = Money.FromScaled(checked((long)netPartyTicks));

        return new NetPartyAmountResult(
            GrandTotal: grandTotal,
            NetPartyAmount: netPartyAmount,
            SupplierExcludedRcmTax: supplierExcludedRcmTax,
            AppliedTdsReduction: appliedTdsReduction,
            AppliedTcsAddition: appliedTcsAddition);
    }

    public SettlementStatusResult ClassifyVoucherSettlement(SettlementStatusInput input)
    {
        Guard.NotNull(input);

        // DEC-M225-03: Draft and Validated vouchers are excluded from settlement classification.
        if (input.DocumentStatus is DocumentStatus.Draft or DocumentStatus.Validated)
        {
            throw new InvalidOperationException(
                $"Vouchers in '{input.DocumentStatus}' status are excluded from settlement classification (DEC-M225-03).");
        }

        decimal totalSettledTicks =
            (decimal)input.AllocatedAmount.ScaledValue
            + input.SettlementDiscountAmount.ScaledValue
            + input.WriteOffAmount.ScaledValue;

        Money totalSettled = Money.FromScaled(checked((long)totalSettledTicks));

        // DEC-M225-02: Reversed or Cancelled vouchers must not retain active non-reversed allocations.
        if (input.DocumentStatus is DocumentStatus.Reversed or DocumentStatus.Cancelled)
        {
            if (totalSettled.IsPositive)
            {
                throw new InvalidOperationException(
                    $"Voucher in '{input.DocumentStatus}' status cannot retain active non-reversed allocations ({totalSettled}) (DEC-M225-02).");
            }

            return new SettlementStatusResult(
                PersistedStatus: PaymentSettlementStatus.Reversed,
                Classification: SettlementClassification.Reversed,
                TotalSettledAmount: Money.Zero,
                RemainingBalance: Money.Zero,
                ResidualTicksWithinTolerance: 0L);
        }

        // State 1: Posted zero-value / non-credit voucher.
        if (input.NetPartyAmount.IsZero)
        {
            if (totalSettled.IsPositive)
            {
                throw new InvalidOperationException(
                    $"Zero-value voucher cannot receive payment allocations, discounts, or write-offs ({totalSettled}).");
            }

            return new SettlementStatusResult(
                PersistedStatus: PaymentSettlementStatus.ZeroValue,
                Classification: SettlementClassification.ZeroValue,
                TotalSettledAmount: Money.Zero,
                RemainingBalance: Money.Zero,
                ResidualTicksWithinTolerance: 0L);
        }

        // Per-voucher allocation cap: settled total cannot exceed NetPartyAmount.
        if (totalSettled > input.NetPartyAmount)
        {
            throw new InvalidOperationException(
                $"Total settled amount ({totalSettled}) cannot exceed voucher NetPartyAmount ({input.NetPartyAmount}); excess cash must be held as payment-level OverpaymentAdvance.");
        }

        Money remainingBalance = input.NetPartyAmount - totalSettled;

        // State 2: Unpaid (N > 0 and A = 0).
        if (totalSettled.IsZero)
        {
            return new SettlementStatusResult(
                PersistedStatus: PaymentSettlementStatus.Unpaid,
                Classification: SettlementClassification.Unpaid,
                TotalSettledAmount: Money.Zero,
                RemainingBalance: input.NetPartyAmount,
                ResidualTicksWithinTolerance: 0L);
        }

        // State 4: Paid (N > 0 and A = N, B = 0 exact integer match).
        if (remainingBalance.IsZero)
        {
            return new SettlementStatusResult(
                PersistedStatus: PaymentSettlementStatus.Paid,
                Classification: SettlementClassification.Paid,
                TotalSettledAmount: totalSettled,
                RemainingBalance: Money.Zero,
                ResidualTicksWithinTolerance: 0L);
        }

        // State 3: Partial (N > 0 and 0 < A < N).
        // DEC-M225-01: Residual ticks within configured tolerance (0..10) keep the voucher Partial
        // until an explicit WriteOffAmount closes RemainingBalance to exact 0.
        bool isWithinTolerance = input.ToleranceTicks > LedgerDeskConstants.DefaultSettlementToleranceTicks
                                 && remainingBalance.IsWithinTicks(Money.Zero, input.ToleranceTicks);

        long residualTicksWithinTolerance = isWithinTolerance ? remainingBalance.ScaledValue : 0L;

        return new SettlementStatusResult(
            PersistedStatus: PaymentSettlementStatus.Partial,
            Classification: SettlementClassification.Partial,
            TotalSettledAmount: totalSettled,
            RemainingBalance: remainingBalance,
            ResidualTicksWithinTolerance: residualTicksWithinTolerance);
    }

    public PaymentAllocationCalculationResult EvaluatePaymentAllocation(PaymentAllocationCalculationInput input)
    {
        Guard.NotNull(input);

        // DEC-M225-03: Draft and Validated payment documents are excluded from settlement evaluation.
        if (input.DocumentStatus is DocumentStatus.Draft or DocumentStatus.Validated)
        {
            throw new InvalidOperationException(
                $"Payments in '{input.DocumentStatus}' status are excluded from allocation evaluation (DEC-M225-03).");
        }

        if (input.DocumentStatus is DocumentStatus.Reversed or DocumentStatus.Cancelled)
        {
            int activeCount = 0;
            int reversedCount = 0;
            foreach (VoucherAllocationLineInput line in input.Allocations)
            {
                if (line.IsReversed)
                {
                    reversedCount++;
                }
                else
                {
                    activeCount++;
                }
            }

            if (activeCount > 0)
            {
                throw new InvalidOperationException(
                    $"Payment in '{input.DocumentStatus}' status cannot retain {activeCount} active non-reversed allocation(s) (DEC-M225-02).");
            }

            return new PaymentAllocationCalculationResult(
                PaymentType: input.PaymentType,
                Classification: SettlementClassification.Reversed,
                PaymentAmount: input.PaymentAmount,
                TotalCashAllocated: Money.Zero,
                TotalDiscountAmount: Money.Zero,
                TotalWriteOffAmount: Money.Zero,
                TotalVoucherSettlementAmount: Money.Zero,
                UnallocatedAdvanceAmount: Money.Zero,
                ActiveAllocations: [],
                ReversedAllocationCount: reversedCount);
        }

        HashSet<string> seenActiveVouchers = new(StringComparer.OrdinalIgnoreCase);
        List<VoucherAllocationLineResult> activeResults = [];
        int excludedReversedCount = 0;

        decimal totalCashTicks = 0m;
        decimal totalDiscountTicks = 0m;
        decimal totalWriteOffTicks = 0m;

        foreach (VoucherAllocationLineInput line in input.Allocations)
        {
            if (line.IsReversed)
            {
                excludedReversedCount++;
                continue;
            }

            if (!seenActiveVouchers.Add(line.VoucherKey))
            {
                throw new InvalidOperationException(
                    $"Duplicate active allocation detected for voucher '{line.VoucherKey}' within a single payment.");
            }

            decimal lineSettlementTicks =
                (decimal)line.AllocatedAmount.ScaledValue
                + line.DiscountAmount.ScaledValue
                + line.WriteOffAmount.ScaledValue;

            Money lineTotalSettlement = Money.FromScaled(checked((long)lineSettlementTicks));

            if (lineTotalSettlement.IsZero)
            {
                throw new InvalidOperationException(
                    $"Active allocation for voucher '{line.VoucherKey}' must have a positive total settlement amount.");
            }

            // Per-voucher cap: AllocatedAmount + DiscountAmount + WriteOffAmount <= RemainingVoucherBalance.
            if (lineTotalSettlement > line.RemainingVoucherBalance)
            {
                throw new InvalidOperationException(
                    $"Allocation settlement ({lineTotalSettlement}) exceeds RemainingVoucherBalance ({line.RemainingVoucherBalance}) for voucher '{line.VoucherKey}'.");
            }

            Money postRemaining = line.RemainingVoucherBalance - lineTotalSettlement;

            activeResults.Add(new VoucherAllocationLineResult(
                VoucherKey: line.VoucherKey,
                AllocatedAmount: line.AllocatedAmount,
                DiscountAmount: line.DiscountAmount,
                WriteOffAmount: line.WriteOffAmount,
                TotalVoucherSettlementAmount: lineTotalSettlement,
                PostAllocationRemainingBalance: postRemaining,
                IsVoucherClosed: postRemaining.IsZero));

            totalCashTicks += line.AllocatedAmount.ScaledValue;
            totalDiscountTicks += line.DiscountAmount.ScaledValue;
            totalWriteOffTicks += line.WriteOffAmount.ScaledValue;
        }

        Money totalCashAllocated = Money.FromScaled(checked((long)totalCashTicks));
        Money totalDiscountAmount = Money.FromScaled(checked((long)totalDiscountTicks));
        Money totalWriteOffAmount = Money.FromScaled(checked((long)totalWriteOffTicks));
        Money totalVoucherSettlementAmount = Money.FromScaled(checked((long)(totalCashTicks + totalDiscountTicks + totalWriteOffTicks)));

        if (totalCashAllocated > input.PaymentAmount)
        {
            throw new InvalidOperationException(
                $"Total cash allocated ({totalCashAllocated}) cannot exceed actual payment amount ({input.PaymentAmount}).");
        }

        // Unallocated advance is strictly actual cash payment minus actual cash allocated;
        // discounts and write-offs never consume cash.
        Money unallocatedAdvanceAmount = input.PaymentAmount - totalCashAllocated;

        SettlementClassification classification;
        if (unallocatedAdvanceAmount.IsPositive)
        {
            classification = SettlementClassification.OverpaymentAdvance;
        }
        else if (input.PaymentAmount.IsZero && totalVoucherSettlementAmount.IsZero)
        {
            classification = SettlementClassification.ZeroValue;
        }
        else
        {
            classification = SettlementClassification.Paid;
        }

        return new PaymentAllocationCalculationResult(
            PaymentType: input.PaymentType,
            Classification: classification,
            PaymentAmount: input.PaymentAmount,
            TotalCashAllocated: totalCashAllocated,
            TotalDiscountAmount: totalDiscountAmount,
            TotalWriteOffAmount: totalWriteOffAmount,
            TotalVoucherSettlementAmount: totalVoucherSettlementAmount,
            UnallocatedAdvanceAmount: unallocatedAdvanceAmount,
            ActiveAllocations: activeResults,
            ReversedAllocationCount: excludedReversedCount);
    }

    public PartyBalanceEvaluationResult EvaluatePartyBalance(PartyBalanceEvaluationInput input)
    {
        Guard.NotNull(input);

        // Checked absolute value: throws OverflowException for Money.MinValue.
        Money absoluteBalance = input.SignedNetBalance.Abs();

        // Zero aggregate balance is always Zero, never Paid (NUM-SPEC-7.5.2 §6.1).
        if (input.SignedNetBalance.IsZero)
        {
            return new PartyBalanceEvaluationResult(
                NormalSide: input.NormalSide,
                SignedNetBalance: Money.Zero,
                AbsoluteBalance: Money.Zero,
                BalanceSide: null,
                Standing: PartyBalanceStanding.Zero,
                IsOppositeSideAdvance: false,
                SettlementState: null);
        }

        AccountNormalSide balanceSide = input.SignedNetBalance.IsPositive
            ? AccountNormalSide.Debit
            : AccountNormalSide.Credit;

        if (input.NormalSide == AccountNormalSide.Debit)
        {
            if (input.SignedNetBalance.IsPositive)
            {
                // Customer Debit balance -> Ordinary AR (not State 6).
                return new PartyBalanceEvaluationResult(
                    NormalSide: AccountNormalSide.Debit,
                    SignedNetBalance: input.SignedNetBalance,
                    AbsoluteBalance: absoluteBalance,
                    BalanceSide: AccountNormalSide.Debit,
                    Standing: PartyBalanceStanding.OrdinaryReceivable,
                    IsOppositeSideAdvance: false,
                    SettlementState: null);
            }

            // Customer Credit balance -> Customer Credit Advance (State 6).
            return new PartyBalanceEvaluationResult(
                NormalSide: AccountNormalSide.Debit,
                SignedNetBalance: input.SignedNetBalance,
                AbsoluteBalance: absoluteBalance,
                BalanceSide: AccountNormalSide.Credit,
                Standing: PartyBalanceStanding.CustomerCreditAdvance,
                IsOppositeSideAdvance: true,
                SettlementState: SettlementClassification.CreditBalance);
        }

        // Supplier (NormalSide == AccountNormalSide.Credit).
        if (input.SignedNetBalance.IsNegative)
        {
            // Supplier Credit balance -> Ordinary AP (not State 6).
            return new PartyBalanceEvaluationResult(
                NormalSide: AccountNormalSide.Credit,
                SignedNetBalance: input.SignedNetBalance,
                AbsoluteBalance: absoluteBalance,
                BalanceSide: AccountNormalSide.Credit,
                Standing: PartyBalanceStanding.OrdinaryPayable,
                IsOppositeSideAdvance: false,
                SettlementState: null);
        }

        // Supplier Debit balance -> Supplier Debit Advance (State 6).
        return new PartyBalanceEvaluationResult(
            NormalSide: AccountNormalSide.Credit,
            SignedNetBalance: input.SignedNetBalance,
            AbsoluteBalance: absoluteBalance,
            BalanceSide: AccountNormalSide.Debit,
            Standing: PartyBalanceStanding.SupplierDebitAdvance,
            IsOppositeSideAdvance: true,
            SettlementState: SettlementClassification.CreditBalance);
    }

    public PartyBalanceEvaluationResult EvaluatePartyBalance(
        AccountNormalSide normalSide,
        IEnumerable<Money> signedLedgerEntries)
    {
        if (!Enum.IsDefined(normalSide))
        {
            throw new ArgumentOutOfRangeException(nameof(normalSide), normalSide, "Invalid account normal side.");
        }

        Guard.NotNull(signedLedgerEntries);

        Money signedNetBalance = Money.Sum(signedLedgerEntries);
        return EvaluatePartyBalance(new PartyBalanceEvaluationInput(normalSide, signedNetBalance));
    }

    public Money CalculateSignedVoucherPartyImpact(VoucherType voucherType, Money netPartyAmount)
    {
        if (!Enum.IsDefined(voucherType))
        {
            throw new ArgumentOutOfRangeException(nameof(voucherType), voucherType, "Invalid voucher type.");
        }

        if (netPartyAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(netPartyAmount), netPartyAmount, "NetPartyAmount cannot be negative.");
        }

        return voucherType switch
        {
            VoucherType.Sale => netPartyAmount,                  // Debits Customer AR (+)
            VoucherType.SalesReturn => netPartyAmount.Negate(),  // Credits Customer AR (-)
            VoucherType.Purchase => netPartyAmount.Negate(),     // Credits Supplier AP (-)
            VoucherType.PurchaseReturn => netPartyAmount,        // Debits Supplier AP (+)
            VoucherType.Expense => netPartyAmount.Negate(),      // Credits Party AP (-); 0 for cash expense without party
            _ => throw new ArgumentOutOfRangeException(nameof(voucherType), voucherType, "Unsupported voucher type.")
        };
    }

    public Money CalculateSignedPaymentPartyImpact(PaymentType paymentType, Money settlementAmount)
    {
        if (!Enum.IsDefined(paymentType))
        {
            throw new ArgumentOutOfRangeException(nameof(paymentType), paymentType, "Invalid payment type.");
        }

        if (settlementAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(settlementAmount), settlementAmount, "SettlementAmount cannot be negative.");
        }

        return paymentType switch
        {
            PaymentType.Receipt => settlementAmount.Negate(),    // Credits Customer AR (-)
            PaymentType.Payment => settlementAmount,             // Debits Supplier AP (+)
            _ => throw new ArgumentOutOfRangeException(nameof(paymentType), paymentType, "Unsupported payment type.")
        };
    }
}

