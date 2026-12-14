using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Calculations.Contracts;

/// <summary>
/// Immutable input contract for separating Statutory Invoice Gross from Net Collectible AR / Payable AP
/// (<c>NUM-SPEC-7.5.2 §5</c>, <c>ACCT-FIFO-SPEC-7.5.2 §3</c>).
/// </summary>
public sealed record NetPartyAmountInput
{
    public NetPartyAmountInput(
        VoucherType VoucherType,
        bool IsReverseCharge,
        Money TaxableTotal,
        Money ChargesTaxableTotal,
        TaxAmount TotalTax,
        Money TdsAmount,
        Money TcsAmount,
        Money RoundOffAmount,
        bool IsCashExpenseWithoutParty = false)
    {
        if (!Enum.IsDefined(VoucherType))
        {
            throw new ArgumentOutOfRangeException(nameof(VoucherType), VoucherType, "Invalid voucher type.");
        }

        if (TaxableTotal.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(TaxableTotal), TaxableTotal, "TaxableTotal cannot be negative.");
        }

        if (ChargesTaxableTotal.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(ChargesTaxableTotal), ChargesTaxableTotal, "ChargesTaxableTotal cannot be negative.");
        }

        if (TdsAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(TdsAmount), TdsAmount, "TdsAmount cannot be negative.");
        }

        if (TcsAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(TcsAmount), TcsAmount, "TcsAmount cannot be negative.");
        }

        if (IsCashExpenseWithoutParty && VoucherType != VoucherType.Expense)
        {
            throw new ArgumentException("IsCashExpenseWithoutParty is only valid for Expense vouchers.", nameof(IsCashExpenseWithoutParty));
        }

        this.VoucherType = VoucherType;
        this.IsReverseCharge = IsReverseCharge;
        this.TaxableTotal = TaxableTotal;
        this.ChargesTaxableTotal = ChargesTaxableTotal;
        this.TotalTax = TotalTax;
        this.TdsAmount = TdsAmount;
        this.TcsAmount = TcsAmount;
        this.RoundOffAmount = RoundOffAmount;
        this.IsCashExpenseWithoutParty = IsCashExpenseWithoutParty;
    }

    public VoucherType VoucherType { get; }

    public bool IsReverseCharge { get; }

    public Money TaxableTotal { get; }

    public Money ChargesTaxableTotal { get; }

    public TaxAmount TotalTax { get; }

    public Money TdsAmount { get; }

    public Money TcsAmount { get; }

    public Money RoundOffAmount { get; }

    public bool IsCashExpenseWithoutParty { get; }
}

/// <summary>
/// Immutable result contract capturing Statutory Gross vs. Net Party Settlement Amount (<c>NUM-SPEC-7.5.2 §5</c>).
/// </summary>
public sealed record NetPartyAmountResult
{
    public NetPartyAmountResult(
        Money GrandTotal,
        Money NetPartyAmount,
        Money SupplierExcludedRcmTax,
        Money AppliedTdsReduction,
        Money AppliedTcsAddition)
    {
        if (GrandTotal.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(GrandTotal), GrandTotal, "GrandTotal cannot be negative.");
        }

        if (NetPartyAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(NetPartyAmount), NetPartyAmount, "NetPartyAmount cannot be negative.");
        }

        if (SupplierExcludedRcmTax.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(SupplierExcludedRcmTax), SupplierExcludedRcmTax, "SupplierExcludedRcmTax cannot be negative.");
        }

        if (AppliedTdsReduction.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(AppliedTdsReduction), AppliedTdsReduction, "AppliedTdsReduction cannot be negative.");
        }

        if (AppliedTcsAddition.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(AppliedTcsAddition), AppliedTcsAddition, "AppliedTcsAddition cannot be negative.");
        }

        this.GrandTotal = GrandTotal;
        this.NetPartyAmount = NetPartyAmount;
        this.SupplierExcludedRcmTax = SupplierExcludedRcmTax;
        this.AppliedTdsReduction = AppliedTdsReduction;
        this.AppliedTcsAddition = AppliedTcsAddition;
    }

    public Money GrandTotal { get; }

    public Money NetPartyAmount { get; }

    public Money SupplierExcludedRcmTax { get; }

    public Money AppliedTdsReduction { get; }

    public Money AppliedTcsAddition { get; }
}

/// <summary>
/// Immutable input contract for the future 7-state integer-tick settlement classifier (<c>NUM-SPEC-7.5.2 §6</c>).
/// </summary>
public sealed record SettlementStatusInput
{
    public SettlementStatusInput(
        DocumentStatus DocumentStatus,
        Money NetPartyAmount,
        Money AllocatedAmount,
        Money SettlementDiscountAmount,
        Money WriteOffAmount,
        long ToleranceTicks = LedgerDeskConstants.DefaultSettlementToleranceTicks)
    {
        if (!Enum.IsDefined(DocumentStatus))
        {
            throw new ArgumentOutOfRangeException(nameof(DocumentStatus), DocumentStatus, "Invalid document status.");
        }

        if (NetPartyAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(NetPartyAmount), NetPartyAmount, "NetPartyAmount cannot be negative.");
        }

        if (AllocatedAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(AllocatedAmount), AllocatedAmount, "AllocatedAmount cannot be negative.");
        }

        if (SettlementDiscountAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(SettlementDiscountAmount), SettlementDiscountAmount, "SettlementDiscountAmount cannot be negative.");
        }

        if (WriteOffAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(WriteOffAmount), WriteOffAmount, "WriteOffAmount cannot be negative.");
        }

        if (ToleranceTicks is < LedgerDeskConstants.DefaultSettlementToleranceTicks or > LedgerDeskConstants.MaxSettlementToleranceTicks)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ToleranceTicks),
                ToleranceTicks,
                $"ToleranceTicks must be between {LedgerDeskConstants.DefaultSettlementToleranceTicks} and {LedgerDeskConstants.MaxSettlementToleranceTicks}.");
        }

        this.DocumentStatus = DocumentStatus;
        this.NetPartyAmount = NetPartyAmount;
        this.AllocatedAmount = AllocatedAmount;
        this.SettlementDiscountAmount = SettlementDiscountAmount;
        this.WriteOffAmount = WriteOffAmount;
        this.ToleranceTicks = ToleranceTicks;
    }

    public DocumentStatus DocumentStatus { get; }

    public Money NetPartyAmount { get; }

    public Money AllocatedAmount { get; }

    public Money SettlementDiscountAmount { get; }

    public Money WriteOffAmount { get; }

    public long ToleranceTicks { get; }
}

/// <summary>
/// Immutable result contract emitted by the future settlement status classifier (<c>NUM-SPEC-7.5.2 §6</c>).
/// </summary>
public sealed record SettlementStatusResult
{
    public SettlementStatusResult(
        PaymentSettlementStatus PersistedStatus,
        SettlementClassification Classification,
        Money TotalSettledAmount,
        Money RemainingBalance,
        long ResidualTicksWithinTolerance = 0L)
    {
        if (!Enum.IsDefined(PersistedStatus))
        {
            throw new ArgumentOutOfRangeException(nameof(PersistedStatus), PersistedStatus, "Invalid persisted settlement status.");
        }

        if (!Enum.IsDefined(Classification))
        {
            throw new ArgumentOutOfRangeException(nameof(Classification), Classification, "Invalid settlement classification.");
        }

        if (TotalSettledAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(TotalSettledAmount), TotalSettledAmount, "TotalSettledAmount cannot be negative.");
        }

        if (ResidualTicksWithinTolerance is < LedgerDeskConstants.DefaultSettlementToleranceTicks or > LedgerDeskConstants.MaxSettlementToleranceTicks)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ResidualTicksWithinTolerance),
                ResidualTicksWithinTolerance,
                $"ResidualTicksWithinTolerance must be between {LedgerDeskConstants.DefaultSettlementToleranceTicks} and {LedgerDeskConstants.MaxSettlementToleranceTicks}.");
        }

        this.PersistedStatus = PersistedStatus;
        this.Classification = Classification;
        this.TotalSettledAmount = TotalSettledAmount;
        this.RemainingBalance = RemainingBalance;
        this.ResidualTicksWithinTolerance = ResidualTicksWithinTolerance;
    }

    public PaymentSettlementStatus PersistedStatus { get; }

    public SettlementClassification Classification { get; }

    public Money TotalSettledAmount { get; }

    public Money RemainingBalance { get; }

    public long ResidualTicksWithinTolerance { get; }
}

