using LedgerDesk.Domain.Accounting;

namespace LedgerDesk.Application.Abstractions.Repositories;

/// <summary>
/// Immutable persistence record for a row in <c>document_series</c> (cumulative schema v2, <c>DEC-P93B3-06</c>).
/// </summary>
public sealed record DocumentSeriesRecord
{
    public long SeriesId { get; init; }

    public long FinancialYearId { get; init; }

    public required DocumentSeriesType DocumentType { get; init; }

    public string Prefix { get; init; } = string.Empty;

    /// <summary>
    /// Next candidate sequence number for this series (<c>&gt;= 1</c>).
    /// Represents the next candidate to allocate, NOT the last allocated sequence.
    /// </summary>
    public long NextNumber { get; init; } = 1L;

    public int PaddingLength { get; init; } = 4;

    public DocumentSeriesResetPolicy ResetPolicy { get; init; } = DocumentSeriesResetPolicy.PerFinancialYear;

    public bool IsDefault { get; init; } = true;

    public bool IsActive { get; init; } = true;

    /// <summary>
    /// Tracks successful post-migration allocations performed by this series.
    /// For pre-0002 upgraded rows with <c>next_number &gt; 1</c>, initialized to the conservative
    /// historical usage marker <c>next_number - 1</c> to prevent unsafe physical deletion.
    /// </summary>
    public long AllocatedCount { get; init; }

    public required DateTimeOffset CreatedAtUtc { get; init; }

    public required DateTimeOffset UpdatedAtUtc { get; init; }
}

/// <summary>
/// Immutable result returned by <see cref="IDocumentSeriesRepository.AllocateNextNumberAsync"/>.
/// </summary>
public sealed record AllocatedDocumentNumberRecord(
    long SeriesId,
    long SequenceNumber,
    string FormattedNumber);

/// <summary>
/// Factual usage, reservation, and current-configuration effective-candidate collision snapshot
/// for a single persisted <c>document_series</c> row (<c>DEC-P101C-05</c> Option A).
/// </summary>
/// <remarks>
/// Contains factual evidence only; does not evaluate financial-year lock status and makes no
/// claim that any target reset-policy or metadata transition is collision-free.
/// <c>DocumentSeriesService</c> evaluates physical deletion and reset-policy changes independently.
/// </remarks>
public sealed record DocumentSeriesUsageSummaryRecord
{
    public required long SeriesId { get; init; }

    public required long AllocatedCount { get; init; }

    public required bool HasHistoricalOrIndeterminateUsage { get; init; }

    public required bool HasNeverReservationAboveSiblings { get; init; }

    public required long EffectiveNextCandidate { get; init; }

    public required string EffectiveNextFormattedNumber { get; init; }

    public required bool HasEffectiveCandidateCollision { get; init; }

    /// <summary>
    /// Factual summary indicating strictly whether the row satisfies the three unused-series
    /// physical-deletion preconditions (<c>AllocatedCount == 0</c>, zero matching/indeterminate
    /// historical issued documents, and not blocked by <c>UQ-P93B3-03</c> Option 2 reservation
    /// preservation). Does NOT check financial-year lock status and does NOT imply that changing
    /// <c>reset_policy</c> is safe.
    /// </summary>
    public bool MeetsUnusedPhysicalDeletionGuards =>
        AllocatedCount == 0L
        && !HasHistoricalOrIndeterminateUsage
        && !HasNeverReservationAboveSiblings;
}

/// <summary>
/// Repository contract for <c>document_series</c> in a company SQLite database
/// (<c>PO-1</c>, <c>DEC-P93B3-05</c>, <c>DEC-P93B3-06</c>, <c>UQ-P93B3-03</c> Option 2).
/// </summary>
public interface IDocumentSeriesRepository : IRepository
{
    Task<long> CreateAsync(
        IUnitOfWork unitOfWork,
        DocumentSeriesRecord series,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates prefix, padding length, and reset policy for an active series inside the caller's active
    /// transaction without modifying <c>next_number</c> or <c>allocated_count</c>.
    /// Enforces formatted-number uniqueness, fail-closed usage guards on reset-policy transitions, and
    /// <c>UQ-P93B3-03</c> Option 2 reservation preservation for manually advanced unused <c>Never</c> series.
    /// </summary>
    Task<bool> UpdateMetadataAsync(
        IUnitOfWork unitOfWork,
        long seriesId,
        string prefix,
        int paddingLength,
        DocumentSeriesResetPolicy resetPolicy,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Monotonically advances <c>next_number</c> forward for an active series inside the caller's active transaction.
    /// Rejects decreasing values and retired series.
    /// </summary>
    Task<bool> AdvanceNextNumberAsync(
        IUnitOfWork unitOfWork,
        long seriesId,
        long newNextNumber,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically switches the default series for a <c>(financial_year_id, document_type)</c> scope inside
    /// the caller's active transaction. Verifies target exists and is active before clearing any sibling default.
    /// </summary>
    Task<bool> SetDefaultAsync(
        IUnitOfWork unitOfWork,
        long seriesId,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically synchronizes (for <c>Never</c> series) and allocates the next formatted document number
    /// inside the caller's active <c>BEGIN IMMEDIATE</c> transaction, enforcing <c>long.MaxValue</c> overflow
    /// guards, pre-update collision checks, exact one-row optimistic updates, and single-increment
    /// <c>allocated_count</c> tracking.
    /// </summary>
    Task<AllocatedDocumentNumberRecord?> AllocateNextNumberAsync(
        IUnitOfWork unitOfWork,
        long seriesId,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Logically retires an active series (<c>is_active = 0, is_default = 0</c>) while preserving
    /// <c>next_number</c> and <c>allocated_count</c> so historical references and <c>Never</c> sequence
    /// boundaries remain intact.
    /// </summary>
    Task<bool> RetireAsync(
        IUnitOfWork unitOfWork,
        long seriesId,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Physically deletes a series strictly when demonstrably unused (<c>allocated_count == 0</c>,
    /// zero matching/indeterminate issued documents) and permitted by <c>UQ-P93B3-03</c> Option 2.
    /// Fails closed otherwise, requiring <see cref="RetireAsync"/>.
    /// </summary>
    Task<bool> DeleteIfUnusedAsync(
        IUnitOfWork unitOfWork,
        long seriesId,
        CancellationToken cancellationToken = default);

    Task<DocumentSeriesRecord?> GetByIdAsync(
        string companyId,
        long seriesId,
        CancellationToken cancellationToken = default);

    Task<DocumentSeriesRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long seriesId,
        CancellationToken cancellationToken = default);

    Task<DocumentSeriesRecord?> GetDefaultAsync(
        string companyId,
        long financialYearId,
        DocumentSeriesType documentType,
        CancellationToken cancellationToken = default);

    Task<DocumentSeriesRecord?> GetDefaultAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        DocumentSeriesType documentType,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DocumentSeriesRecord>> ListByFinancialYearAsync(
        string companyId,
        long financialYearId,
        DocumentSeriesType? documentType = null,
        bool includeRetired = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DocumentSeriesRecord>> ListByFinancialYearAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        DocumentSeriesType? documentType = null,
        bool includeRetired = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the next globally continuous candidate sequence (<c>COALESCE(MAX(next_number), 1)</c>)
    /// across all active and retired <c>Never</c> series of <paramref name="documentType"/> across all
    /// financial years and prefixes, isolated from <c>PerFinancialYear</c> series.
    /// </summary>
    Task<long> GetNextContinuousSequenceAsync(
        string companyId,
        DocumentSeriesType documentType,
        CancellationToken cancellationToken = default);

    Task<long> GetNextContinuousSequenceAsync(
        IUnitOfWork unitOfWork,
        DocumentSeriesType documentType,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns a factual usage, reservation, and current-configuration collision snapshot for
    /// <paramref name="seriesId"/> using a standalone locked read-only session, or <c>null</c>
    /// if no matching row exists (<c>DEC-P101C-05</c> Option A).
    /// </summary>
    Task<DocumentSeriesUsageSummaryRecord?> GetUsageSummaryAsync(
        string companyId,
        long seriesId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns a factual usage, reservation, and current-configuration collision snapshot for
    /// <paramref name="seriesId"/> inside the caller's active <see cref="IUnitOfWork"/> snapshot,
    /// or <c>null</c> if no matching row exists (<c>DEC-P101C-05</c> Option A).
    /// </summary>
    Task<DocumentSeriesUsageSummaryRecord?> GetUsageSummaryAsync(
        IUnitOfWork unitOfWork,
        long seriesId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks whether <paramref name="formattedNumber"/> collides with an existing issued document
    /// across the authoritative five-table matrix within the caller's active <see cref="IUnitOfWork"/>
    /// (<c>PerFinancialYear</c> scoped to <paramref name="financialYearId"/>; <c>Never</c> scoped across
    /// all financial years; <c>ManualJournal</c> spanning all <c>journal_entries</c> rows regardless of
    /// <c>source_type</c>; <c>DEC-P101C-05</c> Option A).
    /// </summary>
    Task<bool> HasIssuedDocumentCollisionAsync(
        IUnitOfWork unitOfWork,
        DocumentSeriesType documentType,
        long financialYearId,
        DocumentSeriesResetPolicy resetPolicy,
        string formattedNumber,
        CancellationToken cancellationToken = default);
}

