using LedgerDesk.Domain.Accounting;

namespace LedgerDesk.Application.Abstractions.Repositories;

/// <summary>
/// Immutable persistence record for a row in <c>financial_years</c>.
/// </summary>
public sealed record FinancialYearRecord
{
    public long FinancialYearId { get; init; }

    public required string Label { get; init; }

    public required DateOnly StartDate { get; init; }

    public required DateOnly EndDate { get; init; }

    public required FinancialYearStatus Status { get; init; }

    public DateOnly? LockDate { get; init; }

    public bool IsDefault { get; init; }

    public required DateTimeOffset CreatedAtUtc { get; init; }

    public required DateTimeOffset UpdatedAtUtc { get; init; }
}

/// <summary>
/// Factual seven-table activity summary for a single persisted <c>financial_years</c> row.
/// Contains zero business rules; consumed by <c>FinancialYearService</c> for date-shrink protection
/// (<c>DEC-P101B-06</c> Option A) and unposted-draft lock blocking (<c>DEC-P10-05</c> Option A).
/// </summary>
public sealed record FinancialYearActivitySummaryRecord
{
    public DateOnly? EarliestActivityDate { get; init; }

    public DateOnly? LatestActivityDate { get; init; }

    public int UnpostedVoucherCount { get; init; }

    public int UnpostedPaymentCount { get; init; }

    public int UnpostedBankTransferCount { get; init; }

    public int UnpostedStockAdjustmentCount { get; init; }

    public int DraftJournalEntryCount { get; init; }

    public int DraftWithholdingEventCount { get; init; }

    public int TotalUnpostedDocumentCount =>
        UnpostedVoucherCount
        + UnpostedPaymentCount
        + UnpostedBankTransferCount
        + UnpostedStockAdjustmentCount
        + DraftJournalEntryCount
        + DraftWithholdingEventCount;

    public bool HasAnyActivity => EarliestActivityDate.HasValue || LatestActivityDate.HasValue;
}

/// <summary>
/// Repository contract for <c>financial_years</c> in a company SQLite database.
/// </summary>
public interface IFinancialYearRepository : IRepository
{
    Task<long> CreateAsync(
        IUnitOfWork unitOfWork,
        FinancialYearRecord financialYear,
        CancellationToken cancellationToken = default);

    Task<bool> UpdateMetadataAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        string label,
        DateOnly startDate,
        DateOnly endDate,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default);

    Task<bool> SetStatusAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        FinancialYearStatus status,
        DateOnly? lockDate,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically switches the company's default financial year inside the caller's active transaction.
    /// Verifies that <paramref name="financialYearId"/> exists before clearing any existing default;
    /// returns <c>false</c> without modifying the current default if the target does not exist.
    /// </summary>
    Task<bool> SetDefaultAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default);

    Task<FinancialYearRecord?> GetByIdAsync(
        string companyId,
        long financialYearId,
        CancellationToken cancellationToken = default);

    Task<FinancialYearRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        CancellationToken cancellationToken = default);

    Task<FinancialYearRecord?> GetByLabelAsync(
        string companyId,
        string label,
        CancellationToken cancellationToken = default);

    Task<FinancialYearRecord?> GetByLabelAsync(
        IUnitOfWork unitOfWork,
        string label,
        CancellationToken cancellationToken = default);

    Task<FinancialYearRecord?> GetDefaultAsync(
        string companyId,
        CancellationToken cancellationToken = default);

    Task<FinancialYearRecord?> GetDefaultAsync(
        IUnitOfWork unitOfWork,
        CancellationToken cancellationToken = default);

    Task<FinancialYearRecord?> GetByDateAsync(
        string companyId,
        DateOnly targetDate,
        CancellationToken cancellationToken = default);

    Task<FinancialYearRecord?> GetByDateAsync(
        IUnitOfWork unitOfWork,
        DateOnly targetDate,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FinancialYearRecord>> ListAllAsync(
        string companyId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FinancialYearRecord>> ListAllAsync(
        IUnitOfWork unitOfWork,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns a factual seven-table activity summary for <paramref name="financialYearId"/>,
    /// or <c>null</c> if no matching row exists in <c>financial_years</c>.
    /// </summary>
    Task<FinancialYearActivitySummaryRecord?> GetActivitySummaryAsync(
        string companyId,
        long financialYearId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns a factual seven-table activity summary for <paramref name="financialYearId"/>
    /// within the caller's active transaction snapshot, or <c>null</c> if no matching row exists.
    /// </summary>
    Task<FinancialYearActivitySummaryRecord?> GetActivitySummaryAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        CancellationToken cancellationToken = default);
}

