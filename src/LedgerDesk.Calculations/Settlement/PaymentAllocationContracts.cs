using System.Collections.ObjectModel;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Calculations.Settlement;

/// <summary>
/// Normal-side-aware aggregate standing of a party's ledger account (<c>NUM-SPEC-7.5.2 §6.1</c>).
/// Keeps party-level balance classification strictly separate from voucher-level settlement statuses.
/// </summary>
public enum PartyBalanceStanding
{
    /// <summary>Customer (<see cref="AccountNormalSide.Debit"/>) with positive debit balance (ordinary AR; not State 6).</summary>
    OrdinaryReceivable = 0,

    /// <summary>Supplier (<see cref="AccountNormalSide.Credit"/>) with negative credit balance (ordinary AP; not State 6).</summary>
    OrdinaryPayable = 1,

    /// <summary>Zero net aggregate balance. Explicitly <c>Zero</c> and never implies individual vouchers are <c>Paid</c>.</summary>
    Zero = 2,

    /// <summary>Customer (<see cref="AccountNormalSide.Debit"/>) with negative credit balance (opposite-side advance; State 6).</summary>
    CustomerCreditAdvance = 3,

    /// <summary>Supplier (<see cref="AccountNormalSide.Credit"/>) with positive debit balance (opposite-side advance; State 6).</summary>
    SupplierDebitAdvance = 4
}

/// <summary>
/// Immutable input representing a single payment-to-voucher allocation line (<c>NUM-SPEC-7.5.2 §6</c>).
/// Explicitly separates actual cash/bank allocation from settlement discount and write-off.
/// </summary>
public sealed record VoucherAllocationLineInput
{
    public VoucherAllocationLineInput(
        string VoucherKey,
        Money RemainingVoucherBalance,
        Money AllocatedAmount,
        Money DiscountAmount = default,
        Money WriteOffAmount = default,
        bool IsReversed = false)
    {
        this.VoucherKey = Guard.NotNullOrWhiteSpace(VoucherKey).Trim();

        if (RemainingVoucherBalance.IsNegative)
        {
            throw new ArgumentOutOfRangeException(
                nameof(RemainingVoucherBalance),
                RemainingVoucherBalance,
                "RemainingVoucherBalance cannot be negative.");
        }

        if (AllocatedAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(
                nameof(AllocatedAmount),
                AllocatedAmount,
                "AllocatedAmount cannot be negative.");
        }

        if (DiscountAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(
                nameof(DiscountAmount),
                DiscountAmount,
                "DiscountAmount cannot be negative.");
        }

        if (WriteOffAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(
                nameof(WriteOffAmount),
                WriteOffAmount,
                "WriteOffAmount cannot be negative.");
        }

        this.RemainingVoucherBalance = RemainingVoucherBalance;
        this.AllocatedAmount = AllocatedAmount;
        this.DiscountAmount = DiscountAmount;
        this.WriteOffAmount = WriteOffAmount;
        this.IsReversed = IsReversed;
    }

    public string VoucherKey { get; }

    public Money RemainingVoucherBalance { get; }

    public Money AllocatedAmount { get; }

    public Money DiscountAmount { get; }

    public Money WriteOffAmount { get; }

    public bool IsReversed { get; }
}

/// <summary>
/// Immutable per-voucher allocation outcome for an active (non-reversed) allocation line.
/// </summary>
public sealed record VoucherAllocationLineResult
{
    public VoucherAllocationLineResult(
        string VoucherKey,
        Money AllocatedAmount,
        Money DiscountAmount,
        Money WriteOffAmount,
        Money TotalVoucherSettlementAmount,
        Money PostAllocationRemainingBalance,
        bool IsVoucherClosed)
    {
        this.VoucherKey = Guard.NotNullOrWhiteSpace(VoucherKey).Trim();

        if (AllocatedAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(AllocatedAmount), AllocatedAmount, "AllocatedAmount cannot be negative.");
        }

        if (DiscountAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(DiscountAmount), DiscountAmount, "DiscountAmount cannot be negative.");
        }

        if (WriteOffAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(WriteOffAmount), WriteOffAmount, "WriteOffAmount cannot be negative.");
        }

        if (TotalVoucherSettlementAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(
                nameof(TotalVoucherSettlementAmount),
                TotalVoucherSettlementAmount,
                "TotalVoucherSettlementAmount cannot be negative.");
        }

        if (PostAllocationRemainingBalance.IsNegative)
        {
            throw new ArgumentOutOfRangeException(
                nameof(PostAllocationRemainingBalance),
                PostAllocationRemainingBalance,
                "PostAllocationRemainingBalance cannot be negative.");
        }

        this.AllocatedAmount = AllocatedAmount;
        this.DiscountAmount = DiscountAmount;
        this.WriteOffAmount = WriteOffAmount;
        this.TotalVoucherSettlementAmount = TotalVoucherSettlementAmount;
        this.PostAllocationRemainingBalance = PostAllocationRemainingBalance;
        this.IsVoucherClosed = IsVoucherClosed;
    }

    public string VoucherKey { get; }

    public Money AllocatedAmount { get; }

    public Money DiscountAmount { get; }

    public Money WriteOffAmount { get; }

    public Money TotalVoucherSettlementAmount { get; }

    public Money PostAllocationRemainingBalance { get; }

    public bool IsVoucherClosed { get; }
}

/// <summary>
/// Immutable payment-level allocation evaluation input (<c>NUM-SPEC-7.5.2 §6 &amp; §6.1</c>).
/// </summary>
public sealed record PaymentAllocationCalculationInput
{
    public PaymentAllocationCalculationInput(
        PaymentType PaymentType,
        DocumentStatus DocumentStatus,
        Money PaymentAmount,
        IReadOnlyList<VoucherAllocationLineInput> Allocations)
    {
        if (!Enum.IsDefined(PaymentType))
        {
            throw new ArgumentOutOfRangeException(nameof(PaymentType), PaymentType, "Invalid payment type.");
        }

        if (!Enum.IsDefined(DocumentStatus))
        {
            throw new ArgumentOutOfRangeException(nameof(DocumentStatus), DocumentStatus, "Invalid document status.");
        }

        if (PaymentAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(PaymentAmount), PaymentAmount, "PaymentAmount cannot be negative.");
        }

        Guard.NotNull(Allocations);

        List<VoucherAllocationLineInput> copy = new(Allocations.Count);
        foreach (VoucherAllocationLineInput line in Allocations)
        {
            copy.Add(Guard.NotNull(line));
        }

        this.PaymentType = PaymentType;
        this.DocumentStatus = DocumentStatus;
        this.PaymentAmount = PaymentAmount;
        this.Allocations = new ReadOnlyCollection<VoucherAllocationLineInput>(copy);
    }

    public PaymentType PaymentType { get; }

    public DocumentStatus DocumentStatus { get; }

    public Money PaymentAmount { get; }

    public IReadOnlyList<VoucherAllocationLineInput> Allocations { get; }

    public bool Equals(PaymentAllocationCalculationInput? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return other is not null
               && PaymentType == other.PaymentType
               && DocumentStatus == other.DocumentStatus
               && PaymentAmount == other.PaymentAmount
               && Allocations.SequenceEqual(other.Allocations);
    }

    public override int GetHashCode()
    {
        HashCode hash = new();
        hash.Add(PaymentType);
        hash.Add(DocumentStatus);
        hash.Add(PaymentAmount);
        foreach (VoucherAllocationLineInput line in Allocations)
        {
            hash.Add(line);
        }

        return hash.ToHashCode();
    }
}

/// <summary>
/// Immutable payment-level allocation outcome distinguishing actual cash allocated from discounts,
/// write-offs, and unallocated cash advance (<c>NUM-SPEC-7.5.2 §6 &amp; §6.1</c>).
/// </summary>
public sealed record PaymentAllocationCalculationResult
{
    public PaymentAllocationCalculationResult(
        PaymentType PaymentType,
        SettlementClassification Classification,
        Money PaymentAmount,
        Money TotalCashAllocated,
        Money TotalDiscountAmount,
        Money TotalWriteOffAmount,
        Money TotalVoucherSettlementAmount,
        Money UnallocatedAdvanceAmount,
        IReadOnlyList<VoucherAllocationLineResult> ActiveAllocations,
        int ReversedAllocationCount)
    {
        if (!Enum.IsDefined(PaymentType))
        {
            throw new ArgumentOutOfRangeException(nameof(PaymentType), PaymentType, "Invalid payment type.");
        }

        if (!Enum.IsDefined(Classification))
        {
            throw new ArgumentOutOfRangeException(nameof(Classification), Classification, "Invalid settlement classification.");
        }

        if (PaymentAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(PaymentAmount), PaymentAmount, "PaymentAmount cannot be negative.");
        }

        if (TotalCashAllocated.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(TotalCashAllocated), TotalCashAllocated, "TotalCashAllocated cannot be negative.");
        }

        if (TotalDiscountAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(TotalDiscountAmount), TotalDiscountAmount, "TotalDiscountAmount cannot be negative.");
        }

        if (TotalWriteOffAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(TotalWriteOffAmount), TotalWriteOffAmount, "TotalWriteOffAmount cannot be negative.");
        }

        if (TotalVoucherSettlementAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(
                nameof(TotalVoucherSettlementAmount),
                TotalVoucherSettlementAmount,
                "TotalVoucherSettlementAmount cannot be negative.");
        }

        if (UnallocatedAdvanceAmount.IsNegative)
        {
            throw new ArgumentOutOfRangeException(
                nameof(UnallocatedAdvanceAmount),
                UnallocatedAdvanceAmount,
                "UnallocatedAdvanceAmount cannot be negative.");
        }

        Guard.NotNull(ActiveAllocations);

        if (ReversedAllocationCount < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ReversedAllocationCount),
                ReversedAllocationCount,
                "ReversedAllocationCount cannot be negative.");
        }

        List<VoucherAllocationLineResult> copy = new(ActiveAllocations.Count);
        foreach (VoucherAllocationLineResult line in ActiveAllocations)
        {
            copy.Add(Guard.NotNull(line));
        }

        this.PaymentType = PaymentType;
        this.Classification = Classification;
        this.PaymentAmount = PaymentAmount;
        this.TotalCashAllocated = TotalCashAllocated;
        this.TotalDiscountAmount = TotalDiscountAmount;
        this.TotalWriteOffAmount = TotalWriteOffAmount;
        this.TotalVoucherSettlementAmount = TotalVoucherSettlementAmount;
        this.UnallocatedAdvanceAmount = UnallocatedAdvanceAmount;
        this.ActiveAllocations = new ReadOnlyCollection<VoucherAllocationLineResult>(copy);
        this.ReversedAllocationCount = ReversedAllocationCount;
    }

    public PaymentType PaymentType { get; }

    public SettlementClassification Classification { get; }

    public Money PaymentAmount { get; }

    public Money TotalCashAllocated { get; }

    public Money TotalDiscountAmount { get; }

    public Money TotalWriteOffAmount { get; }

    public Money TotalVoucherSettlementAmount { get; }

    public Money UnallocatedAdvanceAmount { get; }

    public IReadOnlyList<VoucherAllocationLineResult> ActiveAllocations { get; }

    public int ReversedAllocationCount { get; }

    public bool Equals(PaymentAllocationCalculationResult? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return other is not null
               && PaymentType == other.PaymentType
               && Classification == other.Classification
               && PaymentAmount == other.PaymentAmount
               && TotalCashAllocated == other.TotalCashAllocated
               && TotalDiscountAmount == other.TotalDiscountAmount
               && TotalWriteOffAmount == other.TotalWriteOffAmount
               && TotalVoucherSettlementAmount == other.TotalVoucherSettlementAmount
               && UnallocatedAdvanceAmount == other.UnallocatedAdvanceAmount
               && ReversedAllocationCount == other.ReversedAllocationCount
               && ActiveAllocations.SequenceEqual(other.ActiveAllocations);
    }

    public override int GetHashCode()
    {
        HashCode hash = new();
        hash.Add(PaymentType);
        hash.Add(Classification);
        hash.Add(PaymentAmount);
        hash.Add(TotalCashAllocated);
        hash.Add(TotalDiscountAmount);
        hash.Add(TotalWriteOffAmount);
        hash.Add(TotalVoucherSettlementAmount);
        hash.Add(UnallocatedAdvanceAmount);
        hash.Add(ReversedAllocationCount);
        foreach (VoucherAllocationLineResult line in ActiveAllocations)
        {
            hash.Add(line);
        }

        return hash.ToHashCode();
    }
}

/// <summary>
/// Immutable input for evaluating a party's signed aggregate balance against its normal account side
/// (<c>NUM-SPEC-7.5.2 §6.1</c>). Signed convention: Debit &gt; 0, Credit &lt; 0, Zero = 0.
/// </summary>
public sealed record PartyBalanceEvaluationInput
{
    public PartyBalanceEvaluationInput(
        AccountNormalSide NormalSide,
        Money SignedNetBalance)
    {
        if (!Enum.IsDefined(NormalSide))
        {
            throw new ArgumentOutOfRangeException(nameof(NormalSide), NormalSide, "Invalid account normal side.");
        }

        this.NormalSide = NormalSide;
        this.SignedNetBalance = SignedNetBalance;
    }

    public AccountNormalSide NormalSide { get; }

    public Money SignedNetBalance { get; }
}

/// <summary>
/// Immutable party-level balance evaluation result (<c>NUM-SPEC-7.5.2 §6.1</c>).
/// <see cref="SettlementState"/> is populated with <see cref="SettlementClassification.CreditBalance"/>
/// only when the balance lies on the opposite side of <see cref="NormalSide"/>; otherwise it is <c>null</c>.
/// </summary>
public sealed record PartyBalanceEvaluationResult
{
    public PartyBalanceEvaluationResult(
        AccountNormalSide NormalSide,
        Money SignedNetBalance,
        Money AbsoluteBalance,
        AccountNormalSide? BalanceSide,
        PartyBalanceStanding Standing,
        bool IsOppositeSideAdvance,
        SettlementClassification? SettlementState)
    {
        if (!Enum.IsDefined(NormalSide))
        {
            throw new ArgumentOutOfRangeException(nameof(NormalSide), NormalSide, "Invalid account normal side.");
        }

        if (AbsoluteBalance.IsNegative)
        {
            throw new ArgumentOutOfRangeException(nameof(AbsoluteBalance), AbsoluteBalance, "AbsoluteBalance cannot be negative.");
        }

        if (BalanceSide.HasValue && !Enum.IsDefined(BalanceSide.Value))
        {
            throw new ArgumentOutOfRangeException(nameof(BalanceSide), BalanceSide, "Invalid balance side.");
        }

        if (!Enum.IsDefined(Standing))
        {
            throw new ArgumentOutOfRangeException(nameof(Standing), Standing, "Invalid party balance standing.");
        }

        if (SettlementState.HasValue && !Enum.IsDefined(SettlementState.Value))
        {
            throw new ArgumentOutOfRangeException(nameof(SettlementState), SettlementState, "Invalid settlement classification.");
        }

        this.NormalSide = NormalSide;
        this.SignedNetBalance = SignedNetBalance;
        this.AbsoluteBalance = AbsoluteBalance;
        this.BalanceSide = BalanceSide;
        this.Standing = Standing;
        this.IsOppositeSideAdvance = IsOppositeSideAdvance;
        this.SettlementState = SettlementState;
    }

    public AccountNormalSide NormalSide { get; }

    public Money SignedNetBalance { get; }

    public Money AbsoluteBalance { get; }

    public AccountNormalSide? BalanceSide { get; }

    public PartyBalanceStanding Standing { get; }

    public bool IsOppositeSideAdvance { get; }

    public SettlementClassification? SettlementState { get; }
}

