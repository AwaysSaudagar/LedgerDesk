using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Application.Abstractions.Repositories;

/// <summary>
/// Immutable 19-column persistence record for a payment/receipt or zero-cash settlement adjustment
/// row in <c>payments</c> (<c>DEC-P9-05</c> Option A, <c>DEC-P93C-01</c>, <c>DEC-P93C-05</c>).
/// </summary>
public sealed record PaymentRecord
{
    public long PaymentId { get; init; }

    public long FinancialYearId { get; init; }

    public required PaymentType PaymentType { get; init; }

    public required string PaymentNumber { get; init; }

    public required DateOnly PaymentDate { get; init; }

    public long PartyId { get; init; }

    /// <summary>
    /// Cash/bank account identifier. Non-null for positive-cash modes (<c>Cash</c>, <c>BankTransfer</c>,
    /// <c>UPI</c>, <c>Card</c>); <c>null</c> for zero-cash <see cref="PaymentMode.SettlementAdjustment"/>
    /// (<c>DEC-P9-05</c> Option A).
    /// </summary>
    public long? AccountId { get; init; }

    public required PaymentMode PaymentMode { get; init; }

    public string? ReferenceNumber { get; init; }

    public Money Amount { get; init; } = Money.Zero;

    public Money Discount { get; init; } = Money.Zero;

    public Money WriteOff { get; init; } = Money.Zero;

    public Money WithholdingTax { get; init; } = Money.Zero;

    public Money CachedUnallocated { get; init; } = Money.Zero;

    public DocumentStatus Status { get; init; } = DocumentStatus.Draft;

    public DateTimeOffset? PostedAtUtc { get; init; }

    public string Notes { get; init; } = string.Empty;

    public required DateTimeOffset CreatedAtUtc { get; init; }

    public required DateTimeOffset UpdatedAtUtc { get; init; }
}

/// <summary>
/// Immutable 10-column persistence record for an append-only row in <c>payment_allocations</c>.
/// Rows cannot be deleted; reversals occur strictly via one-way <c>is_reversed: 0 -&gt; 1</c>.
/// </summary>
public sealed record PaymentAllocationRecord
{
    public long AllocationId { get; init; }

    public long PaymentId { get; init; }

    public long VoucherId { get; init; }

    public Money AllocatedAmount { get; init; } = Money.Zero;

    public Money DiscountAmount { get; init; } = Money.Zero;

    public Money WriteOffAmount { get; init; } = Money.Zero;

    public required DateOnly AllocationDate { get; init; }

    public bool IsReversed { get; init; }

    public DateTimeOffset? ReversedAtUtc { get; init; }

    public required DateTimeOffset CreatedAtUtc { get; init; }
}

/// <summary>
/// Aggregate view combining a <see cref="PaymentRecord"/> with its ordered <see cref="PaymentAllocationRecord"/> rows.
/// </summary>
public sealed record PaymentAggregateRecord(
    PaymentRecord Payment,
    IReadOnlyList<PaymentAllocationRecord> Allocations);

/// <summary>
/// Aggregate repository contract owning <c>payments</c> and append-only <c>payment_allocations</c>
/// in a company SQLite database (<c>DEC-P9-05</c>, <c>DEC-P93C-01</c>, <c>DEC-P93C-05</c>,
/// <c>DEC-P93C1-PO-01..02</c>). Intentionally exposes zero deletion API for <c>payment_allocations</c>.
/// </summary>
/// <remarks>
/// Persistence-only boundary: <see cref="MarkPostedAsync"/> and <see cref="MarkReversedOrCancelledAsync"/>
/// execute narrow operational row-status updates ONLY and NEVER generate General Ledger journals,
/// voucher settlement cache updates, withholding events, or audit logs.
/// </remarks>
public interface IPaymentRepository : IRepository
{
    Task<long> CreateDraftAsync(
        IUnitOfWork unitOfWork,
        PaymentRecord payment,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates a <c>Draft</c> or <c>Validated</c> payment inside the caller's active transaction,
    /// preserving <c>created_at</c> and <c>posted_at</c>.
    /// </summary>
    Task<bool> UpdateDraftAsync(
        IUnitOfWork unitOfWork,
        PaymentRecord payment,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteDraftAsync(
        IUnitOfWork unitOfWork,
        long paymentId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes the narrow persistence status transition to <c>Posted</c> ONLY (zero GL, WHT, or voucher-cache side effects).
    /// Throws <see cref="InvalidOperationException"/> if the payment is already <c>Posted</c> (<c>DEC-P93C1-PO-01</c>).
    /// </summary>
    Task<bool> MarkPostedAsync(
        IUnitOfWork unitOfWork,
        long paymentId,
        DateTimeOffset postedAtUtc,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates <c>cached_unallocated_money_scaled</c> and <c>updated_at</c>. Rejects <c>Draft</c> and
    /// <c>Validated</c> payments with <see cref="InvalidOperationException"/>, permits <c>Posted</c> payments
    /// subject to SQLite constraints (including <c>DEC-P9-05</c> zero-cash checks), and allows <c>Reversed</c>
    /// and <c>Cancelled</c> payments to be rejected by SQLite <c>DOC_IMMUTABLE</c> triggers (<c>DEC-P93C1-PO-02</c>).
    /// </summary>
    Task<bool> UpdateCachedUnallocatedAsync(
        IUnitOfWork unitOfWork,
        long paymentId,
        Money cachedUnallocated,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes the narrow persistence status transition to <c>Reversed</c> or <c>Cancelled</c> ONLY
    /// (zero GL or WHT side effects), preserving <c>posted_at</c> and null-safe <c>account_id</c>.
    /// </summary>
    Task<bool> MarkReversedOrCancelledAsync(
        IUnitOfWork unitOfWork,
        long paymentId,
        DocumentStatus targetStatus,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Appends a non-reversed allocation row to <c>payment_allocations</c>.
    /// </summary>
    Task<long> AddAllocationAsync(
        IUnitOfWork unitOfWork,
        PaymentAllocationRecord allocation,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Performs the one-way <c>is_reversed: 0 -&gt; 1</c> reversal update on an allocation row.
    /// </summary>
    Task<bool> ReverseAllocationAsync(
        IUnitOfWork unitOfWork,
        long allocationId,
        DateTimeOffset reversedAtUtc,
        CancellationToken cancellationToken = default);

    Task<PaymentRecord?> GetByIdAsync(
        string companyId,
        long paymentId,
        CancellationToken cancellationToken = default);

    Task<PaymentRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long paymentId,
        CancellationToken cancellationToken = default);

    Task<PaymentAggregateRecord?> GetAggregateByIdAsync(
        string companyId,
        long paymentId,
        CancellationToken cancellationToken = default);

    Task<PaymentAggregateRecord?> GetAggregateByIdAsync(
        IUnitOfWork unitOfWork,
        long paymentId,
        CancellationToken cancellationToken = default);

    Task<PaymentRecord?> GetByNumberAsync(
        string companyId,
        long financialYearId,
        PaymentType paymentType,
        string paymentNumber,
        CancellationToken cancellationToken = default);

    Task<PaymentRecord?> GetByNumberAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        PaymentType paymentType,
        string paymentNumber,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PaymentRecord>> ListByPartyAsync(
        string companyId,
        long partyId,
        PaymentType? paymentType = null,
        DocumentStatus? status = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PaymentRecord>> ListByPartyAsync(
        IUnitOfWork unitOfWork,
        long partyId,
        PaymentType? paymentType = null,
        DocumentStatus? status = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PaymentAllocationRecord>> ListAllocationsByPaymentAsync(
        string companyId,
        long paymentId,
        bool includeReversed = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PaymentAllocationRecord>> ListAllocationsByPaymentAsync(
        IUnitOfWork unitOfWork,
        long paymentId,
        bool includeReversed = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PaymentAllocationRecord>> ListAllocationsByVoucherAsync(
        string companyId,
        long voucherId,
        bool includeReversed = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PaymentAllocationRecord>> ListAllocationsByVoucherAsync(
        IUnitOfWork unitOfWork,
        long voucherId,
        bool includeReversed = false,
        CancellationToken cancellationToken = default);
}

