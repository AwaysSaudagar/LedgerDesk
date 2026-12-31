using LedgerDesk.Application.Abstractions.Repositories;

namespace LedgerDesk.Application.Abstractions.Services;

/// <summary>
/// Request to atomically create an open financial year with append-only audit logging
/// (<c>DEC-P101B-04</c> Option A).
/// </summary>
public sealed record CreateFinancialYearRequest(
    string CompanyId,
    string Label,
    DateOnly StartDate,
    DateOnly EndDate,
    bool SetAsDefault = false,
    string? Reason = null,
    string? OperatorId = null);

/// <summary>
/// Request to atomically update an open financial year's metadata (label and date range)
/// subject to overlap prevention and seven-table date-shrink protection
/// (<c>DEC-P101B-04</c> Option A, <c>DEC-P101B-06</c> Option A).
/// </summary>
public sealed record UpdateFinancialYearMetadataRequest(
    string CompanyId,
    long FinancialYearId,
    string Label,
    DateOnly StartDate,
    DateOnly EndDate,
    string? Reason = null,
    string? OperatorId = null);

/// <summary>
/// Request to atomically switch the company's default financial year to an open financial year
/// (<c>DEC-P101B-04</c> Option A, <c>DEC-P101B-05</c> Option A).
/// </summary>
public sealed record SetDefaultFinancialYearRequest(
    string CompanyId,
    long FinancialYearId,
    string? Reason = null,
    string? OperatorId = null);

/// <summary>
/// Request to atomically lock an open financial year once zero unposted drafts exist
/// (<c>DEC-P10-05</c> Option A, <c>DEC-P101B-02</c> Option A, <c>DEC-P101B-03</c> Option A).
/// The operational <c>lock_date</c> is never caller-supplied; it is always derived from
/// the injected UTC <see cref="TimeProvider"/>.
/// </summary>
public sealed record LockFinancialYearRequest(
    string CompanyId,
    long FinancialYearId,
    string Reason,
    string OperatorId);

/// <summary>
/// Request to perform a privileged reopen of a locked financial year (<c>DEC-P101B-01</c> Option A).
/// In unauthenticated production v1, this fails closed with zero database or audit mutations.
/// </summary>
public sealed record ReopenFinancialYearRequest(
    string CompanyId,
    long FinancialYearId,
    string Reason,
    string OperatorId);

/// <summary>
/// Result of an atomic financial-year lifecycle mutation.
/// For idempotent no-ops (e.g., <see cref="IFinancialYearService.SetDefaultAsync"/> on an
/// already-default open year), <see cref="Changed"/> is <c>false</c> and <see cref="AuditLogId"/> is <c>null</c>.
/// </summary>
public sealed record FinancialYearMutationResult(
    FinancialYearRecord FinancialYear,
    bool Changed,
    long? AuditLogId);

/// <summary>
/// Authorization evaluation outcome for privileged financial-year operations
/// (<c>DEC-P101B-01</c> Option A).
/// </summary>
public sealed record FinancialYearPrivilegeDecision
{
    public required bool IsAuthorized { get; init; }

    public required bool AuthenticationVerified { get; init; }

    public required string IdentitySource { get; init; }

    public string? DenialErrorCode { get; init; }

    public string? DenialRuleCode { get; init; }

    public static FinancialYearPrivilegeDecision Denied(
        string errorCode = "FY_REOPEN_AUTHORIZATION_UNAVAILABLE",
        string ruleCode = "FY_REOPEN_UNAUTHORIZED") =>
        new()
        {
            IsAuthorized = false,
            AuthenticationVerified = false,
            IdentitySource = "None",
            DenialErrorCode = errorCode,
            DenialRuleCode = ruleCode
        };

    public static FinancialYearPrivilegeDecision Authorized(
        bool authenticationVerified,
        string identitySource) =>
        new()
        {
            IsAuthorized = true,
            AuthenticationVerified = authenticationVerified,
            IdentitySource = identitySource
        };
}

/// <summary>
/// Privilege authorization gate for privileged financial-year operations (<c>DEC-P101B-01</c> Option A).
/// Production Desktop DI binds <c>FailClosedFinancialYearPrivilegePolicy</c> exclusively.
/// </summary>
public interface IFinancialYearPrivilegePolicy
{
    Task<FinancialYearPrivilegeDecision> AuthorizeReopenAsync(
        string companyId,
        long financialYearId,
        string operatorId,
        string reason,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Application-layer service owning validation, overlap and date-shrink invariants,
/// unposted-draft lock blocking, fail-closed privileged reopen gating, and atomic audited
/// lifecycle governance for <c>financial_years</c> (<c>P10.1b</c>).
/// Exposes no delete operation; historical financial years are preserved immutably.
/// </summary>
public interface IFinancialYearService
{
    Task<FinancialYearRecord?> GetByIdAsync(
        string companyId,
        long financialYearId,
        CancellationToken cancellationToken = default);

    Task<FinancialYearRecord?> GetByLabelAsync(
        string companyId,
        string label,
        CancellationToken cancellationToken = default);

    Task<FinancialYearRecord?> GetDefaultAsync(
        string companyId,
        CancellationToken cancellationToken = default);

    Task<FinancialYearRecord?> GetByDateAsync(
        string companyId,
        DateOnly targetDate,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FinancialYearRecord>> ListAllAsync(
        string companyId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the factual seven-table activity summary for an existing financial year.
    /// Throws <see cref="ApplicationValidationException"/> (<c>FY_ID_INVALID</c>) when
    /// <paramref name="financialYearId"/> is non-positive, and <see cref="EntityNotFoundException"/>
    /// when no matching financial year exists.
    /// </summary>
    Task<FinancialYearActivitySummaryRecord> GetActivitySummaryAsync(
        string companyId,
        long financialYearId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Transactional read-only lookup helper for downstream Application services (<c>P10.1c</c>+)
    /// so they do not inject <see cref="IFinancialYearRepository"/> directly (<c>DEC-P101B-07</c> Option A).
    /// </summary>
    Task<FinancialYearRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Transactional date-based read-only lookup helper for downstream Application services.
    /// </summary>
    Task<FinancialYearRecord?> GetByDateAsync(
        IUnitOfWork unitOfWork,
        DateOnly targetDate,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Transactional read-only guard for downstream Application services verifying that
    /// <paramref name="financialYearId"/> exists and is currently <see cref="Domain.Accounting.FinancialYearStatus.Open"/>.
    /// Throws <see cref="EntityNotFoundException"/> if missing or <see cref="FinancialYearLockedException"/> if locked.
    /// </summary>
    Task<FinancialYearRecord> EnsureOpenAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        CancellationToken cancellationToken = default);

    Task<FinancialYearMutationResult> CreateAsync(
        CreateFinancialYearRequest request,
        CancellationToken cancellationToken = default);

    Task<FinancialYearMutationResult> UpdateMetadataAsync(
        UpdateFinancialYearMetadataRequest request,
        CancellationToken cancellationToken = default);

    Task<FinancialYearMutationResult> SetDefaultAsync(
        SetDefaultFinancialYearRequest request,
        CancellationToken cancellationToken = default);

    Task<FinancialYearMutationResult> LockAsync(
        LockFinancialYearRequest request,
        CancellationToken cancellationToken = default);

    Task<FinancialYearMutationResult> ReopenAsync(
        ReopenFinancialYearRequest request,
        CancellationToken cancellationToken = default);
}
