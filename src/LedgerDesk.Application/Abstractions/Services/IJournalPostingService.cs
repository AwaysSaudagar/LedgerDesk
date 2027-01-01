using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Application.Abstractions.Services;

/// <summary>
/// Immutable double-entry line input for <see cref="IJournalPostingService"/>.
/// Each line MUST carry strictly positive <see cref="Debit"/> with zero <see cref="Credit"/>,
/// or strictly positive <see cref="Credit"/> with zero <see cref="Debit"/>.
/// </summary>
public sealed record JournalLineInput(
    long AccountId,
    Money Debit,
    Money Credit,
    long? PartyId = null,
    string Narration = "");

/// <summary>
/// Standalone request to atomically post a manual journal entry (<c>DEC-P102-01</c>..`07` Option A).
/// </summary>
public sealed record PostManualJournalRequest
{
    public required string CompanyId { get; init; }

    public required string IdempotencyKey { get; init; }

    public required long FinancialYearId { get; init; }

    public required DateOnly EntryDate { get; init; }

    public long? DocumentSeriesId { get; init; }

    public string Narration { get; init; } = string.Empty;

    public required IReadOnlyList<JournalLineInput> Lines { get; init; }

    public required string OperatorId { get; init; }

    public required string Reason { get; init; }
}

/// <summary>
/// Caller-owned transactional request to post a General Ledger journal entry inside an existing
/// <c>BEGIN IMMEDIATE</c> company <see cref="IUnitOfWork"/> (<c>DEC-P102-05</c>, <c>DEC-P102-08</c>, <c>DEC-P102-09</c> Option A).
/// </summary>
public sealed record PostJournalInTransactionRequest
{
    public required long FinancialYearId { get; init; }

    public required DateOnly EntryDate { get; init; }

    public required JournalEntrySourceType SourceType { get; init; }

    public long? SourceId { get; init; }

    public string? ExplicitEntryNumber { get; init; }

    public long? DocumentSeriesId { get; init; }

    public string? ManualIdempotencyKey { get; init; }

    public string Narration { get; init; } = string.Empty;

    public required IReadOnlyList<JournalLineInput> Lines { get; init; }

    public required string OperatorId { get; init; }

    public required string Reason { get; init; }
}

/// <summary>
/// Standalone request to atomically reverse a <c>Posted</c> journal entry via an exact mirror entry
/// (<c>DEC-P102-04</c>, <c>DEC-P102-05</c>, <c>DEC-P102-06</c> Option A).
/// </summary>
public sealed record ReverseJournalRequest
{
    public required string CompanyId { get; init; }

    public required long OriginalJournalEntryId { get; init; }

    public DateOnly? ReversalDate { get; init; }

    public long? DocumentSeriesId { get; init; }

    public string? Narration { get; init; }

    public required string OperatorId { get; init; }

    public required string Reason { get; init; }
}

/// <summary>
/// Caller-owned transactional request to atomically reverse a <c>Posted</c> journal entry inside
/// an existing <c>BEGIN IMMEDIATE</c> company <see cref="IUnitOfWork"/> (<c>DEC-P102-09</c> Option A).
/// </summary>
public sealed record ReverseJournalInTransactionRequest
{
    public required long OriginalJournalEntryId { get; init; }

    public DateOnly? ReversalDate { get; init; }

    public string? ExplicitReversalEntryNumber { get; init; }

    public long? DocumentSeriesId { get; init; }

    public string? Narration { get; init; }

    public required string OperatorId { get; init; }

    public required string Reason { get; init; }
}

/// <summary>
/// Deterministic posting and reversal outcomes (<c>DEC-P102-02</c> Option A).
/// </summary>
public enum JournalPostingOutcome
{
    Posted = 0,
    AlreadyPostedIdempotent = 1,
    Reversed = 2,
    AlreadyReversedIdempotent = 3
}

/// <summary>
/// Immutable result of posting a journal entry (new commit or payload-verified idempotent match).
/// </summary>
public sealed record JournalPostingResult(
    JournalEntryAggregateRecord JournalEntry,
    JournalPostingOutcome Outcome,
    long? AuditLogId,
    Money TotalDebit,
    Money TotalCredit);

/// <summary>
/// Immutable result of reversing a posted journal entry (new mirror reversal or idempotent match).
/// </summary>
public sealed record JournalReversalResult(
    JournalEntryAggregateRecord OriginalEntry,
    JournalEntryAggregateRecord ReversalEntry,
    JournalPostingOutcome Outcome,
    long? AuditLogId,
    Money TotalDebit,
    Money TotalCredit);

/// <summary>
/// Standalone request to create a <c>ManualJournal</c> draft without consuming a permanent
/// document-series sequence number (<c>DEC-P102-03</c> Option A).
/// </summary>
public sealed record CreateDraftManualJournalRequest
{
    public required string CompanyId { get; init; }

    public required string IdempotencyKey { get; init; }

    public required long FinancialYearId { get; init; }

    public required DateOnly EntryDate { get; init; }

    public string Narration { get; init; } = string.Empty;

    public required IReadOnlyList<JournalLineInput> Lines { get; init; }

    public required string OperatorId { get; init; }

    public required string Reason { get; init; }
}

/// <summary>
/// Standalone request to update an existing <c>ManualJournal</c> draft (<c>DEC-P102-03</c> Option A).
/// </summary>
public sealed record UpdateDraftManualJournalRequest
{
    public required string CompanyId { get; init; }

    public required long JournalEntryId { get; init; }

    public required long FinancialYearId { get; init; }

    public required DateOnly EntryDate { get; init; }

    public string Narration { get; init; } = string.Empty;

    public required IReadOnlyList<JournalLineInput> Lines { get; init; }

    public required string OperatorId { get; init; }

    public required string Reason { get; init; }
}

/// <summary>
/// Standalone request to delete an existing <c>ManualJournal</c> draft (<c>DEC-P102-03</c> Option A).
/// </summary>
public sealed record DeleteDraftManualJournalRequest
{
    public required string CompanyId { get; init; }

    public required long JournalEntryId { get; init; }

    public required string OperatorId { get; init; }

    public required string Reason { get; init; }
}

/// <summary>
/// Standalone request to revalidate, allocate a permanent sequential <c>JV-</c> number,
/// and atomically post an existing <c>ManualJournal</c> draft (<c>DEC-P102-03</c> Option A).
/// </summary>
public sealed record PostDraftJournalRequest
{
    public required string CompanyId { get; init; }

    public required long JournalEntryId { get; init; }

    public long? DocumentSeriesId { get; init; }

    public required string OperatorId { get; init; }

    public required string Reason { get; init; }
}

/// <summary>
/// Immutable result of creating or updating a manual-journal draft (<c>DEC-P102-03</c> Option A).
/// For idempotent no-ops, <see cref="Changed"/> is <c>false</c> and <see cref="AuditLogId"/> is <c>null</c>.
/// </summary>
public sealed record JournalDraftMutationResult(
    JournalEntryAggregateRecord JournalEntry,
    bool Changed,
    long? AuditLogId,
    Money TotalDebit,
    Money TotalCredit);

/// <summary>
/// Immutable result of deleting a manual-journal draft (<c>DEC-P102-03</c> Option A).
/// </summary>
public sealed record JournalDraftDeleteResult(
    long JournalEntryId,
    bool Deleted,
    long? AuditLogId);

/// <summary>
/// Core General Ledger posting, reversal, manual-journal draft lifecycle, and read-only query
/// service (<c>P10.2</c>, locked <c>DEC-P102-01</c> through <c>DEC-P102-09</c> Option A).
/// Sole authorized Application consumer of <see cref="IJournalEntryRepository"/> (<c>ARCH-TEST-10</c>).
/// </summary>
public interface IJournalPostingService
{
    // ------------------------------------------------------------------------
    // 1. Standalone Read-Only Query Operations (5 methods)
    // ------------------------------------------------------------------------

    Task<JournalEntryRecord?> GetByIdAsync(
        string companyId,
        long journalEntryId,
        CancellationToken cancellationToken = default);

    Task<JournalEntryAggregateRecord?> GetAggregateByIdAsync(
        string companyId,
        long journalEntryId,
        CancellationToken cancellationToken = default);

    Task<JournalEntryRecord?> GetByPostingKeyAsync(
        string companyId,
        string postingKey,
        CancellationToken cancellationToken = default);

    Task<JournalEntryRecord?> GetBySourceActionAsync(
        string companyId,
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

    // ------------------------------------------------------------------------
    // 2. Caller-Owned Transactional Read-Only Query Operations (5 methods)
    // ------------------------------------------------------------------------

    Task<JournalEntryRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long journalEntryId,
        CancellationToken cancellationToken = default);

    Task<JournalEntryAggregateRecord?> GetAggregateByIdAsync(
        IUnitOfWork unitOfWork,
        long journalEntryId,
        CancellationToken cancellationToken = default);

    Task<JournalEntryRecord?> GetByPostingKeyAsync(
        IUnitOfWork unitOfWork,
        string postingKey,
        CancellationToken cancellationToken = default);

    Task<JournalEntryRecord?> GetBySourceActionAsync(
        IUnitOfWork unitOfWork,
        JournalEntrySourceType sourceType,
        long sourceId,
        JournalPostingAction postingAction,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<JournalEntryRecord>> ListByFinancialYearAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        JournalEntrySourceType? sourceType = null,
        JournalStatus? status = null,
        CancellationToken cancellationToken = default);

    // ------------------------------------------------------------------------
    // 3. Standalone Posting & Controlled Reversal Operations (2 methods)
    // ------------------------------------------------------------------------

    Task<JournalPostingResult> PostManualJournalAsync(
        PostManualJournalRequest request,
        CancellationToken cancellationToken = default);

    Task<JournalReversalResult> ReverseJournalAsync(
        ReverseJournalRequest request,
        CancellationToken cancellationToken = default);

    // ------------------------------------------------------------------------
    // 4. Caller-Owned Transactional Posting & Reversal Operations (2 methods — DEC-P102-09 Option A)
    // ------------------------------------------------------------------------

    Task<JournalPostingResult> PostInTransactionAsync(
        IUnitOfWork unitOfWork,
        IWorkspaceLockHandle heldWorkspaceLock,
        PostJournalInTransactionRequest request,
        CancellationToken cancellationToken = default);

    Task<JournalReversalResult> ReverseInTransactionAsync(
        IUnitOfWork unitOfWork,
        IWorkspaceLockHandle heldWorkspaceLock,
        ReverseJournalInTransactionRequest request,
        CancellationToken cancellationToken = default);

    // ------------------------------------------------------------------------
    // 5. Manual-Journal Draft Lifecycle Operations (4 methods — DEC-P102-03 Option A)
    // ------------------------------------------------------------------------

    Task<JournalDraftMutationResult> CreateDraftManualJournalAsync(
        CreateDraftManualJournalRequest request,
        CancellationToken cancellationToken = default);

    Task<JournalDraftMutationResult> UpdateDraftManualJournalAsync(
        UpdateDraftManualJournalRequest request,
        CancellationToken cancellationToken = default);

    Task<JournalDraftDeleteResult> DeleteDraftManualJournalAsync(
        DeleteDraftManualJournalRequest request,
        CancellationToken cancellationToken = default);

    Task<JournalPostingResult> PostDraftJournalAsync(
        PostDraftJournalRequest request,
        CancellationToken cancellationToken = default);
}

