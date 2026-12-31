using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Domain.Accounting;

namespace LedgerDesk.Application.Abstractions.Services;

/// <summary>
/// Request to atomically create an active document series in an open financial year
/// with append-only audit logging (<c>DEC-P10-06</c> Option A, <c>DEC-P10-08</c> Option A,
/// <c>DEC-P101C-02</c> Option A).
/// </summary>
public sealed record CreateDocumentSeriesRequest(
    string CompanyId,
    long FinancialYearId,
    DocumentSeriesType DocumentType,
    string Prefix,
    long InitialNextNumber = 1L,
    int PaddingLength = 4,
    DocumentSeriesResetPolicy ResetPolicy = DocumentSeriesResetPolicy.PerFinancialYear,
    bool SetAsDefault = false,
    string? Reason = null,
    string? OperatorId = null);

/// <summary>
/// Request to atomically update an active document series's prefix, padding length, and reset policy
/// in an open financial year, subject to fail-closed historical usage, <c>UQ-P93B3-03</c> Option 2,
/// and five-table target collision checks.
/// </summary>
public sealed record UpdateDocumentSeriesMetadataRequest(
    string CompanyId,
    long SeriesId,
    string Prefix,
    int PaddingLength,
    DocumentSeriesResetPolicy ResetPolicy,
    string? Reason = null,
    string? OperatorId = null);

/// <summary>
/// Request to atomically and monotonically advance <c>next_number</c> on an active document series
/// in an open financial year (<c>DEC-P101C-03</c> Option A).
/// </summary>
public sealed record AdvanceDocumentSeriesNextNumberRequest(
    string CompanyId,
    long SeriesId,
    long NewNextNumber,
    string? Reason = null,
    string? OperatorId = null);

/// <summary>
/// Request to atomically switch the active default document series for a
/// <c>(financial_year_id, document_type)</c> scope in an open financial year.
/// </summary>
public sealed record SetDefaultDocumentSeriesRequest(
    string CompanyId,
    long SeriesId,
    string? Reason = null,
    string? OperatorId = null);

/// <summary>
/// Request to atomically and permanently retire an active document series (<c>is_active = 0, is_default = 0</c>)
/// in an open financial year while preserving <c>next_number</c> and <c>allocated_count</c>
/// (<c>DEC-P101C-04</c> Option A — strictly one-way retirement; no reactivation).
/// </summary>
public sealed record RetireDocumentSeriesRequest(
    string CompanyId,
    long SeriesId,
    string? Reason = null,
    string? OperatorId = null);

/// <summary>
/// Request to atomically delete a demonstrably unused document series in an open financial year.
/// Fails closed when <c>allocated_count &gt; 0</c>, matching/indeterminate historical issued documents exist,
/// or <c>UQ-P93B3-03</c> Option 2 requires retirement instead.
/// </summary>
public sealed record DeleteDocumentSeriesRequest(
    string CompanyId,
    long SeriesId,
    string? Reason = null,
    string? OperatorId = null);

/// <summary>
/// Result of an atomic document-series lifecycle mutation.
/// For idempotent no-ops, <see cref="Changed"/> is <c>false</c> and <see cref="AuditLogId"/> is <c>null</c>.
/// </summary>
public sealed record DocumentSeriesMutationResult(
    DocumentSeriesRecord Series,
    bool Changed,
    long? AuditLogId);

/// <summary>
/// Result of an atomic audited unused document-series deletion.
/// </summary>
public sealed record DocumentSeriesDeleteResult(
    bool Deleted,
    long? AuditLogId);

/// <summary>
/// Application-layer service owning validation, prefix technical hygiene (<c>DEC-P101C-02</c> Option A),
/// locked-financial-year governance (<c>DEC-P10-06</c> Option A), atomic six-operation admin auditing
/// (<c>DEC-P10-08</c> Option A), one-way retirement (<c>DEC-P101C-04</c> Option A), and caller-owned
/// transactional document-number allocation (<c>DEC-P101C-01</c> Option A).
/// </summary>
public interface IDocumentSeriesService
{
    Task<DocumentSeriesRecord?> GetByIdAsync(
        string companyId,
        long seriesId,
        CancellationToken cancellationToken = default);

    Task<DocumentSeriesRecord?> GetDefaultAsync(
        string companyId,
        long financialYearId,
        DocumentSeriesType documentType,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DocumentSeriesRecord>> ListByFinancialYearAsync(
        string companyId,
        long financialYearId,
        DocumentSeriesType? documentType = null,
        bool includeRetired = false,
        CancellationToken cancellationToken = default);

    Task<long> GetNextContinuousSequenceAsync(
        string companyId,
        DocumentSeriesType documentType,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns a factual usage, reservation, and current-configuration collision snapshot for an
    /// existing document series (<c>DEC-P101C-05</c> Option A). Throws <see cref="EntityNotFoundException"/>
    /// when <paramref name="seriesId"/> does not exist.
    /// </summary>
    Task<DocumentSeriesUsageSummaryRecord> GetUsageSummaryAsync(
        string companyId,
        long seriesId,
        CancellationToken cancellationToken = default);

    Task<DocumentSeriesRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long seriesId,
        CancellationToken cancellationToken = default);

    Task<DocumentSeriesRecord?> GetDefaultAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        DocumentSeriesType documentType,
        CancellationToken cancellationToken = default);

    Task<long> GetNextContinuousSequenceAsync(
        IUnitOfWork unitOfWork,
        DocumentSeriesType documentType,
        CancellationToken cancellationToken = default);

    Task<DocumentSeriesMutationResult> CreateAsync(
        CreateDocumentSeriesRequest request,
        CancellationToken cancellationToken = default);

    Task<DocumentSeriesMutationResult> UpdateMetadataAsync(
        UpdateDocumentSeriesMetadataRequest request,
        CancellationToken cancellationToken = default);

    Task<DocumentSeriesMutationResult> AdvanceNextNumberAsync(
        AdvanceDocumentSeriesNextNumberRequest request,
        CancellationToken cancellationToken = default);

    Task<DocumentSeriesMutationResult> SetDefaultAsync(
        SetDefaultDocumentSeriesRequest request,
        CancellationToken cancellationToken = default);

    Task<DocumentSeriesMutationResult> RetireAsync(
        RetireDocumentSeriesRequest request,
        CancellationToken cancellationToken = default);

    Task<DocumentSeriesDeleteResult> DeleteIfUnusedAsync(
        DeleteDocumentSeriesRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically allocates the next monotonic formatted document number from <paramref name="seriesId"/>
    /// inside the caller's active <c>BEGIN IMMEDIATE</c> <see cref="IUnitOfWork"/> (<c>DEC-P101C-01</c> Option A).
    /// Never begins, commits, rolls back, or disposes <paramref name="unitOfWork"/>.
    /// </summary>
    Task<AllocatedDocumentNumberRecord> AllocateNextNumberAsync(
        IUnitOfWork unitOfWork,
        long seriesId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Resolves the active default document series for <c>(financialYearId, documentType)</c> and
    /// atomically allocates the next monotonic formatted document number inside the caller's active
    /// <c>BEGIN IMMEDIATE</c> <see cref="IUnitOfWork"/> (<c>DEC-P101C-01</c> Option A).
    /// Never begins, commits, rolls back, or disposes <paramref name="unitOfWork"/>.
    /// </summary>
    Task<AllocatedDocumentNumberRecord> AllocateNextDefaultNumberAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        DocumentSeriesType documentType,
        CancellationToken cancellationToken = default);
}
