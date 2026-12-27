using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Application.Abstractions.Repositories;

/// <summary>
/// Immutable 37-column persistence record for a statutory TDS/TCS event row in <c>withholding_events</c>
/// (<c>DEC-P93C-01</c>, <c>DEC-P93C-05</c>, <c>DEC-P93C-06</c>, <c>TAX-01</c>–<c>TAX-04</c>).
/// </summary>
public sealed record WithholdingEventRecord
{
    public long WithholdingEventId { get; init; }

    public long FinancialYearId { get; init; }

    public long PartyId { get; init; }

    public required WithholdingTaxKind TaxKind { get; init; }

    public required WithholdingEventKind EventKind { get; init; }

    public required WithholdingSourceEventKind SourceEventKind { get; init; }

    public long? VoucherId { get; init; }

    public long? PaymentId { get; init; }

    public long? PaymentAllocationId { get; init; }

    public required string RecognitionIdempotencyKey { get; init; }

    public long? ReversedEventId { get; init; }

    public long? JournalEntryId { get; init; }

    public DateOnly? DocumentDate { get; init; }

    public required DateOnly PostingDate { get; init; }

    public DateOnly? StatutoryCreditOrDebitDate { get; init; }

    public DateOnly? PaymentOrReceiptDate { get; init; }

    public required DateOnly WithholdingRecognitionDate { get; init; }

    public required DateOnly DepositDueDate { get; init; }

    public long WithholdingRuleId { get; init; }

    public required string RuleCodeSnapshot { get; init; }

    public required StatutoryRegime StatutoryRegimeSnapshot { get; init; }

    public required string SectionCodeSnapshot { get; init; }

    public string? TableItemRefSnapshot { get; init; }

    public required WithholdingTriggerEventType TriggerEventTypeSnapshot { get; init; }

    public required PanCondition PanConditionSnapshot { get; init; }

    public required WithholdingCalculationBase CalculationBaseSnapshot { get; init; }

    public required WithholdingRoundingMethod RoundingMethodSnapshot { get; init; }

    public PercentageRate RatePercentageSnapshot { get; init; } = PercentageRate.Zero;

    public int RuleVersionSnapshot { get; init; } = 1;

    public Money GrossEventAmount { get; init; } = Money.Zero;

    public Money TaxableBase { get; init; } = Money.Zero;

    public Money AlreadyWithheldBase { get; init; } = Money.Zero;

    public Money NetWithholdingBase { get; init; } = Money.Zero;

    public Money WithholdingTax { get; init; } = Money.Zero;

    public WithholdingEventStatus Status { get; init; } = WithholdingEventStatus.Draft;

    public required DateTimeOffset CreatedAtUtc { get; init; }

    public DateTimeOffset? PostedAtUtc { get; init; }
}

/// <summary>
/// Repository contract owning <c>withholding_events</c> in a company SQLite database
/// (<c>DEC-P93C-01</c>, <c>DEC-P93C-05</c>, <c>DEC-P93C-06</c>, <c>DEC-P93C2-PO-01</c>,
/// <c>DEC-P93C2-PO-04</c>, <c>TAX-01</c>–<c>TAX-04</c>).
/// Intentionally exposes zero broad Draft update API.
/// </summary>
/// <remarks>
/// Persistence-only boundary: <see cref="AttachJournalEntryToDraftAsync"/>, <see cref="MarkPostedAsync"/>,
/// and <see cref="MarkReversedAsync"/> modify ONLY <c>withholding_events</c> and never create General Ledger
/// journals, stock movements, or audit logs.
/// </remarks>
public interface IWithholdingEventRepository : IRepository
{
    Task<long> CreateDraftAsync(
        IUnitOfWork unitOfWork,
        WithholdingEventRecord withholdingEvent,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Narrowly attaches an existing local <paramref name="journalEntryId"/> to a <c>Draft</c>
    /// withholding event inside the caller's active Company transaction (<c>DEC-P93C2-PO-04</c>).
    /// Resolves <paramref name="journalEntryId"/> strictly within the current company's SQLite database,
    /// enforcing local existence, financial-year match, ownership match when the journal source is
    /// <see cref="JournalEntrySourceType.WithholdingEvent"/>, and <c>TAX-03</c> immutability on
    /// <c>Posted</c>/<c>Reversed</c> events.
    /// </summary>
    /// <remarks>
    /// Numeric-ID limitation: because <paramref name="journalEntryId"/> is a bare <see cref="long"/>,
    /// a foreign company's ID that coincidentally equals a valid local journal ID in the current company
    /// database is indistinguishable from that local ID without a separate company-identity contract.
    /// </remarks>
    Task<bool> AttachJournalEntryToDraftAsync(
        IUnitOfWork unitOfWork,
        long withholdingEventId,
        long journalEntryId,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteDraftAsync(
        IUnitOfWork unitOfWork,
        long withholdingEventId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes the narrow persistence status transition to <c>Posted</c> ONLY (zero GL or linkage side effects).
    /// Throws <see cref="InvalidOperationException"/> if already <c>Posted</c> (<c>DEC-P93C2-PO-01</c>).
    /// </summary>
    Task<bool> MarkPostedAsync(
        IUnitOfWork unitOfWork,
        long withholdingEventId,
        DateTimeOffset postedAtUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes the narrow persistence status transition <c>Posted -&gt; Reversed</c> ONLY,
    /// freezing all 36 non-status historical columns (<c>TAX-03</c>).
    /// </summary>
    Task<bool> MarkReversedAsync(
        IUnitOfWork unitOfWork,
        long withholdingEventId,
        CancellationToken cancellationToken = default);

    Task<WithholdingEventRecord?> GetByIdAsync(
        string companyId,
        long withholdingEventId,
        CancellationToken cancellationToken = default);

    Task<WithholdingEventRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long withholdingEventId,
        CancellationToken cancellationToken = default);

    Task<WithholdingEventRecord?> GetActiveByIdempotencyKeyAsync(
        string companyId,
        string recognitionIdempotencyKey,
        CancellationToken cancellationToken = default);

    Task<WithholdingEventRecord?> GetActiveByIdempotencyKeyAsync(
        IUnitOfWork unitOfWork,
        string recognitionIdempotencyKey,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WithholdingEventRecord>> ListByPartyAndFinancialYearAsync(
        string companyId,
        long partyId,
        long financialYearId,
        WithholdingTaxKind? taxKind = null,
        bool includeReversed = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WithholdingEventRecord>> ListByPartyAndFinancialYearAsync(
        IUnitOfWork unitOfWork,
        long partyId,
        long financialYearId,
        WithholdingTaxKind? taxKind = null,
        bool includeReversed = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WithholdingEventRecord>> ListByVoucherAsync(
        string companyId,
        long voucherId,
        bool includeReversed = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WithholdingEventRecord>> ListByVoucherAsync(
        IUnitOfWork unitOfWork,
        long voucherId,
        bool includeReversed = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WithholdingEventRecord>> ListByPaymentAsync(
        string companyId,
        long paymentId,
        bool includeReversed = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WithholdingEventRecord>> ListByPaymentAsync(
        IUnitOfWork unitOfWork,
        long paymentId,
        bool includeReversed = false,
        CancellationToken cancellationToken = default);
}

