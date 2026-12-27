using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Application.Abstractions.Repositories;

/// <summary>
/// Immutable 13-column persistence record for a General Ledger header in <c>journal_entries</c>
/// (<c>DEC-P93C-01</c>, <c>DEC-P93C-03</c>, <c>DEC-P93C-05</c>).
/// </summary>
public sealed record JournalEntryRecord
{
    public long JournalEntryId { get; init; }

    public required string EntryNumber { get; init; }

    public long FinancialYearId { get; init; }

    public required DateOnly EntryDate { get; init; }

    public required JournalEntrySourceType SourceType { get; init; }

    public long? SourceId { get; init; }

    public JournalPostingAction PostingAction { get; init; } = JournalPostingAction.Post;

    public required string PostingKey { get; init; }

    public long? ReversedEntryId { get; init; }

    public JournalStatus Status { get; init; } = JournalStatus.Draft;

    public string Narration { get; init; } = string.Empty;

    public required DateTimeOffset CreatedAtUtc { get; init; }

    public DateTimeOffset? PostedAtUtc { get; init; }
}

/// <summary>
/// Immutable 7-column persistence record for a double-entry line in <c>journal_lines</c>.
/// </summary>
public sealed record JournalLineRecord
{
    public long JournalLineId { get; init; }

    public long JournalEntryId { get; init; }

    public long AccountId { get; init; }

    public long? PartyId { get; init; }

    public Money Debit { get; init; } = Money.Zero;

    public Money Credit { get; init; } = Money.Zero;

    public string Narration { get; init; } = string.Empty;
}

/// <summary>
/// Aggregate view combining a <see cref="JournalEntryRecord"/> with its ordered <see cref="JournalLineRecord"/> rows.
/// </summary>
public sealed record JournalEntryAggregateRecord(
    JournalEntryRecord Header,
    IReadOnlyList<JournalLineRecord> Lines);

/// <summary>
/// Aggregate repository contract owning <c>journal_entries</c> and <c>journal_lines</c>
/// in a company SQLite database (<c>DEC-P93C-01</c>, <c>DEC-P93C-03</c>, <c>DEC-P93C-05</c>,
/// <c>DEC-P93C2-PO-01</c>, <c>DEC-P93C2-PO-02</c>, <c>DEC-P93C2-TD-01</c>).
/// </summary>
/// <remarks>
/// Persistence-only boundary: <see cref="MarkPostedAsync"/> and <see cref="MarkReversedAsync"/>
/// execute narrow <c>journal_entries</c> status transitions ONLY and never modify source vouchers,
/// payments, stock movements, withholding events, or audit logs.
/// </remarks>
public interface IJournalEntryRepository : IRepository
{
    Task<long> CreateDraftAsync(
        IUnitOfWork unitOfWork,
        JournalEntryRecord header,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates a <c>Draft</c> journal entry header inside the caller's active transaction,
    /// preserving <c>created_at</c> and <c>posted_at</c>.
    /// </summary>
    Task<bool> UpdateDraftHeaderAsync(
        IUnitOfWork unitOfWork,
        JournalEntryRecord header,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically replaces all <c>journal_lines</c> for <paramref name="journalEntryId"/> inside a
    /// local SQLite savepoint (<c>SAVEPOINT sp_journal_replace_lines</c>). Rejects empty replacement
    /// lists on <c>Posted</c> or <c>Reversed</c> entries with <see cref="InvalidOperationException"/>
    /// (<c>DEC-P93C2-PO-02</c>).
    /// </summary>
    Task<bool> ReplaceDraftLinesAsync(
        IUnitOfWork unitOfWork,
        long journalEntryId,
        IReadOnlyList<JournalLineRecord> lines,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a <c>Draft</c> journal entry, removing its <c>journal_lines</c> before its
    /// <c>journal_entries</c> header inside a local savepoint because the schema omits <c>ON DELETE CASCADE</c>.
    /// </summary>
    Task<bool> DeleteDraftAsync(
        IUnitOfWork unitOfWork,
        long journalEntryId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes the narrow persistence status transition to <c>Posted</c> ONLY.
    /// Throws <see cref="InvalidOperationException"/> if already <c>Posted</c> (<c>DEC-P93C2-PO-01</c>),
    /// checks <c>Int64</c> sum overflow in C# <c>decimal</c> (<c>DEC-P93C2-TD-01</c>), and delegates
    /// minimum-line count (<c>JRN_MIN_LINES</c>) and debit/credit balance (<c>JRN_UNBALANCED</c>)
    /// enforcement to SQLite's authoritative triggers.
    /// </summary>
    Task<bool> MarkPostedAsync(
        IUnitOfWork unitOfWork,
        long journalEntryId,
        DateTimeOffset postedAtUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes the narrow persistence status transition <c>Posted -&gt; Reversed</c> ONLY,
    /// preserving <c>posted_at</c> and all other immutable header columns.
    /// </summary>
    Task<bool> MarkReversedAsync(
        IUnitOfWork unitOfWork,
        long journalEntryId,
        CancellationToken cancellationToken = default);

    Task<JournalEntryRecord?> GetByIdAsync(
        string companyId,
        long journalEntryId,
        CancellationToken cancellationToken = default);

    Task<JournalEntryRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long journalEntryId,
        CancellationToken cancellationToken = default);

    Task<JournalEntryAggregateRecord?> GetAggregateByIdAsync(
        string companyId,
        long journalEntryId,
        CancellationToken cancellationToken = default);

    Task<JournalEntryAggregateRecord?> GetAggregateByIdAsync(
        IUnitOfWork unitOfWork,
        long journalEntryId,
        CancellationToken cancellationToken = default);

    Task<JournalEntryRecord?> GetByPostingKeyAsync(
        string companyId,
        string postingKey,
        CancellationToken cancellationToken = default);

    Task<JournalEntryRecord?> GetByPostingKeyAsync(
        IUnitOfWork unitOfWork,
        string postingKey,
        CancellationToken cancellationToken = default);

    Task<JournalEntryRecord?> GetBySourceActionAsync(
        string companyId,
        JournalEntrySourceType sourceType,
        long sourceId,
        JournalPostingAction postingAction,
        CancellationToken cancellationToken = default);

    Task<JournalEntryRecord?> GetBySourceActionAsync(
        IUnitOfWork unitOfWork,
        JournalEntrySourceType sourceType,
        long sourceId,
        JournalPostingAction postingAction,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<JournalEntryRecord>> ListByFinancialYearAsync(
        string companyId,
        long financialYearId,
        JournalEntrySourceType? sourceType = null,
        JournalStatus? status = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<JournalEntryRecord>> ListByFinancialYearAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        JournalEntrySourceType? sourceType = null,
        JournalStatus? status = null,
        CancellationToken cancellationToken = default);
}

