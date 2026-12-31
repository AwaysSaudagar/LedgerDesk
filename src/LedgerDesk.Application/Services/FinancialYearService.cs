using System.Globalization;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Application.Abstractions.Services;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using Microsoft.Extensions.Logging;

namespace LedgerDesk.Application.Services;

/// <summary>
/// Default production fail-closed privilege policy for financial-year reopening
/// (<c>DEC-P101B-01</c> Option A, reinforcing <c>DEC-P10-07.4</c> Option A).
/// Unconditionally denies reopening in unauthenticated v1 so privileged reopen never
/// executes without a separately designed and approved authentication/authorization subsystem.
/// </summary>
public sealed class FailClosedFinancialYearPrivilegePolicy : IFinancialYearPrivilegePolicy
{
    public Task<FinancialYearPrivilegeDecision> AuthorizeReopenAsync(
        string companyId,
        long financialYearId,
        string operatorId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(
            FinancialYearPrivilegeDecision.Denied(
                "FY_REOPEN_AUTHORIZATION_UNAVAILABLE",
                "FY_REOPEN_UNAUTHORIZED"));
    }
}

/// <summary>
/// Application service owning validation, overlap and seven-table date-shrink invariants,
/// unposted-draft lock blocking (<c>DEC-P10-05</c> Option A), UTC operational lock dates
/// (<c>DEC-P101B-03</c> Option A), fail-closed privileged reopen gating (<c>DEC-P101B-01</c> Option A),
/// and atomic audited persistence of <c>financial_years</c> (<c>DEC-P101B-04</c> Option A).
/// </summary>
/// <remarks>
/// Uses manually controlled <c>try / catch / finally</c> <see cref="IUnitOfWork"/> lifetime management
/// matching <see cref="CompanySettingsService"/> so rollback or disposal failures never replace primary
/// sanitized exceptions, uncertain commits never trigger automatic retries or explicit rollbacks, and
/// structured logs remain strictly scalar-only with zero raw <see cref="Exception"/> objects or
/// untrusted strings.
/// </remarks>
public sealed partial class FinancialYearService : IFinancialYearService
{
    private const string EntityTypeFinancialYear = "FinancialYear";
    private const string SanitizedCancellationMessage = "The financial year operation was canceled.";
    private const string SanitizedLockUnavailableMessage = "Workspace lock is currently unavailable for the requested financial year operation.";
    private const int MaxLabelLength = 64;
    private const int MaxReasonLength = 500;
    private const int MaxOperatorIdLength = 128;
    private const int MaxIdentitySourceLength = 64;

    private readonly IUnitOfWorkFactory _unitOfWorkFactory;
    private readonly IFinancialYearRepository _financialYearRepository;
    private readonly IAuditLogRepository _auditLogRepository;
    private readonly IFinancialYearPrivilegePolicy _privilegePolicy;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<FinancialYearService> _logger;

    private enum FyTransactionOutcomeState
    {
        NotStarted = 0,
        Active = 1,
        Committed = 2,
        RolledBack = 3,
        Unknown = 4
    }

    private sealed class MutationExecutionState
    {
        public FyTransactionOutcomeState TxState { get; set; } = FyTransactionOutcomeState.NotStarted;

        public Exception? PrimaryPublicException { get; set; }

        public string PrimaryOutcome { get; set; } = "None";

        public bool CommitEntered { get; set; }

        public bool RollbackPermitted { get; set; }

        public bool RollbackAttempted { get; set; }

        public bool DisposalAttempted { get; set; }
    }

    public FinancialYearService(
        IUnitOfWorkFactory unitOfWorkFactory,
        IFinancialYearRepository financialYearRepository,
        IAuditLogRepository auditLogRepository,
        IFinancialYearPrivilegePolicy privilegePolicy,
        TimeProvider timeProvider,
        ILogger<FinancialYearService> logger)
    {
        _unitOfWorkFactory = Guard.NotNull(unitOfWorkFactory);
        _financialYearRepository = Guard.NotNull(financialYearRepository);
        _auditLogRepository = Guard.NotNull(auditLogRepository);
        _privilegePolicy = Guard.NotNull(privilegePolicy);
        _timeProvider = Guard.NotNull(timeProvider);
        _logger = Guard.NotNull(logger);
    }

    public async Task<FinancialYearRecord?> GetByIdAsync(
        string companyId,
        long financialYearId,
        CancellationToken cancellationToken = default)
    {
        string validatedCompanyId = ValidateCompanyId(companyId);
        ValidateFinancialYearId(financialYearId);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await _financialYearRepository
                .GetByIdAsync(validatedCompanyId, financialYearId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, cancellationToken);
            LogPrimaryFailureSafe(validatedCompanyId, financialYearId, "GetById", primaryOutcome, FyTransactionOutcomeState.NotStarted, sanitized, ex);
            throw sanitized;
        }
    }

    public async Task<FinancialYearRecord?> GetByLabelAsync(
        string companyId,
        string label,
        CancellationToken cancellationToken = default)
    {
        string validatedCompanyId = ValidateCompanyId(companyId);
        string normalizedLabel = ValidateAndNormalizeLabel(label);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await _financialYearRepository
                .GetByLabelAsync(validatedCompanyId, normalizedLabel, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, cancellationToken);
            LogPrimaryFailureSafe(validatedCompanyId, 0L, "GetByLabel", primaryOutcome, FyTransactionOutcomeState.NotStarted, sanitized, ex);
            throw sanitized;
        }
    }

    public async Task<FinancialYearRecord?> GetDefaultAsync(
        string companyId,
        CancellationToken cancellationToken = default)
    {
        string validatedCompanyId = ValidateCompanyId(companyId);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await _financialYearRepository
                .GetDefaultAsync(validatedCompanyId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, cancellationToken);
            LogPrimaryFailureSafe(validatedCompanyId, 0L, "GetDefault", primaryOutcome, FyTransactionOutcomeState.NotStarted, sanitized, ex);
            throw sanitized;
        }
    }

    public async Task<FinancialYearRecord?> GetByDateAsync(
        string companyId,
        DateOnly targetDate,
        CancellationToken cancellationToken = default)
    {
        string validatedCompanyId = ValidateCompanyId(companyId);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await _financialYearRepository
                .GetByDateAsync(validatedCompanyId, targetDate, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, cancellationToken);
            LogPrimaryFailureSafe(validatedCompanyId, 0L, "GetByDate", primaryOutcome, FyTransactionOutcomeState.NotStarted, sanitized, ex);
            throw sanitized;
        }
    }

    public async Task<IReadOnlyList<FinancialYearRecord>> ListAllAsync(
        string companyId,
        CancellationToken cancellationToken = default)
    {
        string validatedCompanyId = ValidateCompanyId(companyId);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await _financialYearRepository
                .ListAllAsync(validatedCompanyId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, cancellationToken);
            LogPrimaryFailureSafe(validatedCompanyId, 0L, "ListAll", primaryOutcome, FyTransactionOutcomeState.NotStarted, sanitized, ex);
            throw sanitized;
        }
    }

    public async Task<FinancialYearActivitySummaryRecord> GetActivitySummaryAsync(
        string companyId,
        long financialYearId,
        CancellationToken cancellationToken = default)
    {
        string validatedCompanyId = ValidateCompanyId(companyId);
        ValidateFinancialYearId(financialYearId);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            FinancialYearActivitySummaryRecord? summary = await _financialYearRepository
                .GetActivitySummaryAsync(validatedCompanyId, financialYearId, cancellationToken)
                .ConfigureAwait(false);

            if (summary is null)
            {
                throw EntityNotFoundException.Create(
                    EntityTypeFinancialYear,
                    financialYearId.ToString(CultureInfo.InvariantCulture));
            }

            return summary;
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, cancellationToken);
            LogPrimaryFailureSafe(validatedCompanyId, financialYearId, "GetActivitySummary", primaryOutcome, FyTransactionOutcomeState.NotStarted, sanitized, ex);
            throw sanitized;
        }
    }

    public async Task<FinancialYearRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(unitOfWork);
        ValidateFinancialYearId(financialYearId);
        string safeCompanyId = ResolveSafeCompanyIdForLog(unitOfWork.CompanyId);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await _financialYearRepository
                .GetByIdAsync(unitOfWork, financialYearId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, cancellationToken);
            LogPrimaryFailureSafe(safeCompanyId, financialYearId, "GetByIdTx", primaryOutcome, FyTransactionOutcomeState.Active, sanitized, ex);
            throw sanitized;
        }
    }

    public async Task<FinancialYearRecord?> GetByDateAsync(
        IUnitOfWork unitOfWork,
        DateOnly targetDate,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(unitOfWork);
        string safeCompanyId = ResolveSafeCompanyIdForLog(unitOfWork.CompanyId);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await _financialYearRepository
                .GetByDateAsync(unitOfWork, targetDate, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, cancellationToken);
            LogPrimaryFailureSafe(safeCompanyId, 0L, "GetByDateTx", primaryOutcome, FyTransactionOutcomeState.Active, sanitized, ex);
            throw sanitized;
        }
    }

    public async Task<FinancialYearRecord> EnsureOpenAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(unitOfWork);
        ValidateFinancialYearId(financialYearId);
        string safeCompanyId = ResolveSafeCompanyIdForLog(unitOfWork.CompanyId);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            FinancialYearRecord? record = await _financialYearRepository
                .GetByIdAsync(unitOfWork, financialYearId, cancellationToken)
                .ConfigureAwait(false);

            if (record is null)
            {
                throw EntityNotFoundException.Create(
                    EntityTypeFinancialYear,
                    financialYearId.ToString(CultureInfo.InvariantCulture));
            }

            if (record.Status == FinancialYearStatus.Locked)
            {
                throw FinancialYearLockedException.Create(financialYearId);
            }

            return record;
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, cancellationToken);
            LogPrimaryFailureSafe(safeCompanyId, financialYearId, "EnsureOpen", primaryOutcome, FyTransactionOutcomeState.Active, sanitized, ex);
            throw sanitized;
        }
    }

    public async Task<FinancialYearMutationResult> CreateAsync(
        CreateFinancialYearRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            throw ApplicationValidationException.Create("FY_REQUEST_REQUIRED", "Request");
        }

        string validatedCompanyId = ValidateCompanyId(request.CompanyId);
        string normalizedLabel = ValidateAndNormalizeLabel(request.Label);
        ValidateDateRange(request.StartDate, request.EndDate);
        string? normalizedReason = ValidateOptionalAuditMetadata(request.Reason, MaxReasonLength, "Reason");
        string? normalizedOperatorId = ValidateOptionalAuditMetadata(request.OperatorId, MaxOperatorIdLength, "OperatorId");

        IUnitOfWork? uow = null;
        MutationExecutionState state = new();
        FinancialYearMutationResult? result = null;
        long targetFinancialYearId = 0L;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            uow = await _unitOfWorkFactory
                .CreateCompanyUnitOfWorkAsync(validatedCompanyId, cancellationToken)
                .ConfigureAwait(false);

            await uow.BeginImmediateAsync(cancellationToken).ConfigureAwait(false);
            state.TxState = FyTransactionOutcomeState.Active;

            IReadOnlyList<FinancialYearRecord> existingYears = await _financialYearRepository
                .ListAllAsync(uow, cancellationToken)
                .ConfigureAwait(false);

            long? previousDefaultId = null;
            foreach (FinancialYearRecord fy in existingYears)
            {
                if (fy.IsDefault)
                {
                    previousDefaultId = fy.FinancialYearId;
                }

                if (string.Equals(fy.Label, normalizedLabel, StringComparison.Ordinal))
                {
                    throw BusinessRuleViolationException.Create("FY_LABEL_DUPLICATE", "FY_LABEL_DUPLICATE");
                }

                if (RangesOverlapInclusive(request.StartDate, request.EndDate, fy.StartDate, fy.EndDate))
                {
                    throw BusinessRuleViolationException.Create("FY_OVERLAP", "FY_OVERLAP");
                }
            }

            DateTimeOffset nowUtc = _timeProvider.GetUtcNow().ToUniversalTime();
            FinancialYearRecord toInsert = new()
            {
                Label = normalizedLabel,
                StartDate = request.StartDate,
                EndDate = request.EndDate,
                Status = FinancialYearStatus.Open,
                LockDate = null,
                IsDefault = false,
                CreatedAtUtc = nowUtc,
                UpdatedAtUtc = nowUtc
            };

            long newId = await _financialYearRepository
                .CreateAsync(uow, toInsert, cancellationToken)
                .ConfigureAwait(false);
            targetFinancialYearId = newId;

            if (request.SetAsDefault)
            {
                bool setDefaultOk = await _financialYearRepository
                    .SetDefaultAsync(uow, newId, nowUtc, cancellationToken)
                    .ConfigureAwait(false);

                if (!setDefaultOk)
                {
                    throw EntityNotFoundException.Create(
                        EntityTypeFinancialYear,
                        newId.ToString(CultureInfo.InvariantCulture));
                }
            }

            FinancialYearRecord createdRecord = toInsert with
            {
                FinancialYearId = newId,
                IsDefault = request.SetAsDefault
            };

            string newStateJson = request.SetAsDefault
                ? SerializeSetDefaultAuditState(createdRecord, previousDefaultId)
                : SerializeFinancialYearState(createdRecord);

            AuditLogRecord auditEntry = new()
            {
                EntityType = EntityTypeFinancialYear,
                EntityId = newId.ToString(CultureInfo.InvariantCulture),
                Operation = "Create",
                OccurredAtUtc = nowUtc,
                PreviousStateJson = null,
                NewStateJson = newStateJson,
                Reason = normalizedReason,
                OperatorId = normalizedOperatorId
            };

            long auditLogId = await _auditLogRepository
                .AppendAsync(uow, auditEntry, cancellationToken)
                .ConfigureAwait(false);

            // Explicit pre-COMMIT cancellation check BEFORE entering CommitAsync.
            cancellationToken.ThrowIfCancellationRequested();

            state.CommitEntered = true;
            await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
            state.TxState = FyTransactionOutcomeState.Committed;

            result = new FinancialYearMutationResult(createdRecord, Changed: true, AuditLogId: auditLogId);
            LogFinancialYearMutationSucceeded(
                _logger,
                validatedCompanyId,
                newId,
                "Create",
                createdRecord.Status,
                createdRecord.IsDefault,
                auditLogId);
        }
        catch (Exception ex)
        {
            HandleMutationCatch(
                ex,
                uow,
                validatedCompanyId,
                targetFinancialYearId,
                "Create",
                state,
                cancellationToken);
        }
        finally
        {
            await ExecuteMutationCleanupFinallyAsync(
                    uow,
                    validatedCompanyId,
                    targetFinancialYearId,
                    "Create",
                    state)
                .ConfigureAwait(false);
        }

        if (state.PrimaryPublicException is not null)
        {
            throw state.PrimaryPublicException;
        }

        return result!;
    }

    public async Task<FinancialYearMutationResult> UpdateMetadataAsync(
        UpdateFinancialYearMetadataRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            throw ApplicationValidationException.Create("FY_REQUEST_REQUIRED", "Request");
        }

        string validatedCompanyId = ValidateCompanyId(request.CompanyId);
        ValidateFinancialYearId(request.FinancialYearId);
        string normalizedLabel = ValidateAndNormalizeLabel(request.Label);
        ValidateDateRange(request.StartDate, request.EndDate);
        string? normalizedReason = ValidateOptionalAuditMetadata(request.Reason, MaxReasonLength, "Reason");
        string? normalizedOperatorId = ValidateOptionalAuditMetadata(request.OperatorId, MaxOperatorIdLength, "OperatorId");

        IUnitOfWork? uow = null;
        MutationExecutionState state = new();
        FinancialYearMutationResult? result = null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            uow = await _unitOfWorkFactory
                .CreateCompanyUnitOfWorkAsync(validatedCompanyId, cancellationToken)
                .ConfigureAwait(false);

            await uow.BeginImmediateAsync(cancellationToken).ConfigureAwait(false);
            state.TxState = FyTransactionOutcomeState.Active;

            FinancialYearRecord? existing = await _financialYearRepository
                .GetByIdAsync(uow, request.FinancialYearId, cancellationToken)
                .ConfigureAwait(false);

            if (existing is null)
            {
                throw EntityNotFoundException.Create(
                    EntityTypeFinancialYear,
                    request.FinancialYearId.ToString(CultureInfo.InvariantCulture));
            }

            if (existing.Status == FinancialYearStatus.Locked)
            {
                throw FinancialYearLockedException.Create(existing.FinancialYearId);
            }

            IReadOnlyList<FinancialYearRecord> allYears = await _financialYearRepository
                .ListAllAsync(uow, cancellationToken)
                .ConfigureAwait(false);

            foreach (FinancialYearRecord other in allYears)
            {
                if (other.FinancialYearId == existing.FinancialYearId)
                {
                    continue;
                }

                if (string.Equals(other.Label, normalizedLabel, StringComparison.Ordinal))
                {
                    throw BusinessRuleViolationException.Create("FY_LABEL_DUPLICATE", "FY_LABEL_DUPLICATE");
                }

                if (RangesOverlapInclusive(request.StartDate, request.EndDate, other.StartDate, other.EndDate))
                {
                    throw BusinessRuleViolationException.Create("FY_OVERLAP", "FY_OVERLAP");
                }
            }

            FinancialYearActivitySummaryRecord? activity = await _financialYearRepository
                .GetActivitySummaryAsync(uow, existing.FinancialYearId, cancellationToken)
                .ConfigureAwait(false);

            if (activity is null)
            {
                throw EntityNotFoundException.Create(
                    EntityTypeFinancialYear,
                    existing.FinancialYearId.ToString(CultureInfo.InvariantCulture));
            }

            if ((activity.EarliestActivityDate.HasValue && request.StartDate > activity.EarliestActivityDate.Value)
                || (activity.LatestActivityDate.HasValue && request.EndDate < activity.LatestActivityDate.Value))
            {
                throw BusinessRuleViolationException.Create(
                    "FY_DATE_RANGE_SHRINK_FORBIDDEN",
                    "FY_DATE_RANGE_SHRINK_FORBIDDEN");
            }

            DateTimeOffset nowUtc = _timeProvider.GetUtcNow().ToUniversalTime();
            bool updated = await _financialYearRepository
                .UpdateMetadataAsync(
                    uow,
                    existing.FinancialYearId,
                    normalizedLabel,
                    request.StartDate,
                    request.EndDate,
                    nowUtc,
                    cancellationToken)
                .ConfigureAwait(false);

            if (!updated)
            {
                throw EntityNotFoundException.Create(
                    EntityTypeFinancialYear,
                    existing.FinancialYearId.ToString(CultureInfo.InvariantCulture));
            }

            FinancialYearRecord updatedRecord = existing with
            {
                Label = normalizedLabel,
                StartDate = request.StartDate,
                EndDate = request.EndDate,
                UpdatedAtUtc = nowUtc
            };

            AuditLogRecord auditEntry = new()
            {
                EntityType = EntityTypeFinancialYear,
                EntityId = existing.FinancialYearId.ToString(CultureInfo.InvariantCulture),
                Operation = "Update",
                OccurredAtUtc = nowUtc,
                PreviousStateJson = SerializeFinancialYearState(existing),
                NewStateJson = SerializeFinancialYearState(updatedRecord),
                Reason = normalizedReason,
                OperatorId = normalizedOperatorId
            };

            long auditLogId = await _auditLogRepository
                .AppendAsync(uow, auditEntry, cancellationToken)
                .ConfigureAwait(false);

            // Explicit pre-COMMIT cancellation check BEFORE entering CommitAsync.
            cancellationToken.ThrowIfCancellationRequested();

            state.CommitEntered = true;
            await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
            state.TxState = FyTransactionOutcomeState.Committed;

            result = new FinancialYearMutationResult(updatedRecord, Changed: true, AuditLogId: auditLogId);
            LogFinancialYearMutationSucceeded(
                _logger,
                validatedCompanyId,
                existing.FinancialYearId,
                "Update",
                updatedRecord.Status,
                updatedRecord.IsDefault,
                auditLogId);
        }
        catch (Exception ex)
        {
            HandleMutationCatch(
                ex,
                uow,
                validatedCompanyId,
                request.FinancialYearId,
                "Update",
                state,
                cancellationToken);
        }
        finally
        {
            await ExecuteMutationCleanupFinallyAsync(
                    uow,
                    validatedCompanyId,
                    request.FinancialYearId,
                    "Update",
                    state)
                .ConfigureAwait(false);
        }

        if (state.PrimaryPublicException is not null)
        {
            throw state.PrimaryPublicException;
        }

        return result!;
    }

    public async Task<FinancialYearMutationResult> SetDefaultAsync(
        SetDefaultFinancialYearRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            throw ApplicationValidationException.Create("FY_REQUEST_REQUIRED", "Request");
        }

        string validatedCompanyId = ValidateCompanyId(request.CompanyId);
        ValidateFinancialYearId(request.FinancialYearId);
        string? normalizedReason = ValidateOptionalAuditMetadata(request.Reason, MaxReasonLength, "Reason");
        string? normalizedOperatorId = ValidateOptionalAuditMetadata(request.OperatorId, MaxOperatorIdLength, "OperatorId");

        IUnitOfWork? uow = null;
        MutationExecutionState state = new();
        FinancialYearMutationResult? result = null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            uow = await _unitOfWorkFactory
                .CreateCompanyUnitOfWorkAsync(validatedCompanyId, cancellationToken)
                .ConfigureAwait(false);

            await uow.BeginImmediateAsync(cancellationToken).ConfigureAwait(false);
            state.TxState = FyTransactionOutcomeState.Active;

            FinancialYearRecord? target = await _financialYearRepository
                .GetByIdAsync(uow, request.FinancialYearId, cancellationToken)
                .ConfigureAwait(false);

            if (target is null)
            {
                throw EntityNotFoundException.Create(
                    EntityTypeFinancialYear,
                    request.FinancialYearId.ToString(CultureInfo.InvariantCulture));
            }

            // DEC-P101B-05 Option A: A locked financial year cannot be selected as default.
            if (target.Status == FinancialYearStatus.Locked)
            {
                throw FinancialYearLockedException.Create(target.FinancialYearId);
            }

            if (target.IsDefault)
            {
                // Idempotent no-op: zero mutations and zero duplicate audit rows.
                state.RollbackAttempted = true;
                await uow.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                state.TxState = FyTransactionOutcomeState.RolledBack;
                result = new FinancialYearMutationResult(target, Changed: false, AuditLogId: null);
            }
            else
            {
                FinancialYearRecord? previousDefault = await _financialYearRepository
                    .GetDefaultAsync(uow, cancellationToken)
                    .ConfigureAwait(false);

                DateTimeOffset nowUtc = _timeProvider.GetUtcNow().ToUniversalTime();
                bool updated = await _financialYearRepository
                    .SetDefaultAsync(uow, target.FinancialYearId, nowUtc, cancellationToken)
                    .ConfigureAwait(false);

                if (!updated)
                {
                    throw EntityNotFoundException.Create(
                        EntityTypeFinancialYear,
                        target.FinancialYearId.ToString(CultureInfo.InvariantCulture));
                }

                FinancialYearRecord updatedRecord = target with
                {
                    IsDefault = true,
                    UpdatedAtUtc = nowUtc
                };

                AuditLogRecord auditEntry = new()
                {
                    EntityType = EntityTypeFinancialYear,
                    EntityId = target.FinancialYearId.ToString(CultureInfo.InvariantCulture),
                    Operation = "SetDefault",
                    OccurredAtUtc = nowUtc,
                    PreviousStateJson = SerializeSetDefaultAuditState(target, previousDefault?.FinancialYearId),
                    NewStateJson = SerializeSetDefaultAuditState(updatedRecord, previousDefault?.FinancialYearId),
                    Reason = normalizedReason,
                    OperatorId = normalizedOperatorId
                };

                long auditLogId = await _auditLogRepository
                    .AppendAsync(uow, auditEntry, cancellationToken)
                    .ConfigureAwait(false);

                // Explicit pre-COMMIT cancellation check BEFORE entering CommitAsync.
                cancellationToken.ThrowIfCancellationRequested();

                state.CommitEntered = true;
                await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
                state.TxState = FyTransactionOutcomeState.Committed;

                result = new FinancialYearMutationResult(updatedRecord, Changed: true, AuditLogId: auditLogId);
                LogFinancialYearMutationSucceeded(
                    _logger,
                    validatedCompanyId,
                    target.FinancialYearId,
                    "SetDefault",
                    updatedRecord.Status,
                    updatedRecord.IsDefault,
                    auditLogId);
            }
        }
        catch (Exception ex)
        {
            HandleMutationCatch(
                ex,
                uow,
                validatedCompanyId,
                request.FinancialYearId,
                "SetDefault",
                state,
                cancellationToken);
        }
        finally
        {
            await ExecuteMutationCleanupFinallyAsync(
                    uow,
                    validatedCompanyId,
                    request.FinancialYearId,
                    "SetDefault",
                    state)
                .ConfigureAwait(false);
        }

        if (state.PrimaryPublicException is not null)
        {
            throw state.PrimaryPublicException;
        }

        return result!;
    }

    public async Task<FinancialYearMutationResult> LockAsync(
        LockFinancialYearRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            throw ApplicationValidationException.Create("FY_REQUEST_REQUIRED", "Request");
        }

        string validatedCompanyId = ValidateCompanyId(request.CompanyId);
        ValidateFinancialYearId(request.FinancialYearId);
        string normalizedReason = ValidateMandatoryAuditMetadata(request.Reason, MaxReasonLength, "Reason", "FY_REASON_REQUIRED");
        string normalizedOperatorId = ValidateMandatoryAuditMetadata(request.OperatorId, MaxOperatorIdLength, "OperatorId", "FY_OPERATOR_ID_REQUIRED");

        IUnitOfWork? uow = null;
        MutationExecutionState state = new();
        FinancialYearMutationResult? result = null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            uow = await _unitOfWorkFactory
                .CreateCompanyUnitOfWorkAsync(validatedCompanyId, cancellationToken)
                .ConfigureAwait(false);

            await uow.BeginImmediateAsync(cancellationToken).ConfigureAwait(false);
            state.TxState = FyTransactionOutcomeState.Active;

            FinancialYearRecord? existing = await _financialYearRepository
                .GetByIdAsync(uow, request.FinancialYearId, cancellationToken)
                .ConfigureAwait(false);

            if (existing is null)
            {
                throw EntityNotFoundException.Create(
                    EntityTypeFinancialYear,
                    request.FinancialYearId.ToString(CultureInfo.InvariantCulture));
            }

            if (existing.Status == FinancialYearStatus.Locked)
            {
                throw BusinessRuleViolationException.Create("FY_ALREADY_LOCKED", "FY_ALREADY_LOCKED");
            }

            FinancialYearActivitySummaryRecord? activity = await _financialYearRepository
                .GetActivitySummaryAsync(uow, existing.FinancialYearId, cancellationToken)
                .ConfigureAwait(false);

            if (activity is null)
            {
                throw EntityNotFoundException.Create(
                    EntityTypeFinancialYear,
                    existing.FinancialYearId.ToString(CultureInfo.InvariantCulture));
            }

            // DEC-P10-05 Option A: Fail closed when any unposted Draft or Validated document exists.
            if (activity.TotalUnpostedDocumentCount > 0)
            {
                throw BusinessRuleViolationException.Create(
                    "FY_LOCK_UNPOSTED_DRAFTS_EXIST",
                    "FY_LOCK_UNPOSTED_DRAFTS_EXIST");
            }

            // DEC-P101B-03 Option A: Operational lock_date derived strictly from injected UTC TimeProvider.
            DateTimeOffset nowUtc = _timeProvider.GetUtcNow().ToUniversalTime();
            DateOnly utcToday = DateOnly.FromDateTime(nowUtc.UtcDateTime);
            DateOnly lockDate = utcToday;
            if (lockDate > utcToday)
            {
                throw BusinessRuleViolationException.Create("FY_LOCK_DATE_IN_FUTURE", "FY_LOCK_DATE_IN_FUTURE");
            }

            // DEC-P101B-05 Option A: Locking preserves is_default untouched.
            bool updated = await _financialYearRepository
                .SetStatusAsync(
                    uow,
                    existing.FinancialYearId,
                    FinancialYearStatus.Locked,
                    lockDate,
                    nowUtc,
                    cancellationToken)
                .ConfigureAwait(false);

            if (!updated)
            {
                throw EntityNotFoundException.Create(
                    EntityTypeFinancialYear,
                    existing.FinancialYearId.ToString(CultureInfo.InvariantCulture));
            }

            FinancialYearRecord lockedRecord = existing with
            {
                Status = FinancialYearStatus.Locked,
                LockDate = lockDate,
                UpdatedAtUtc = nowUtc
            };

            // DEC-P101B-02 Option A: Explicitly record unverified self-attested identity metadata.
            AuditLogRecord auditEntry = new()
            {
                EntityType = EntityTypeFinancialYear,
                EntityId = existing.FinancialYearId.ToString(CultureInfo.InvariantCulture),
                Operation = "Lock",
                OccurredAtUtc = nowUtc,
                PreviousStateJson = SerializeFinancialYearState(existing),
                NewStateJson = SerializeLockAuditState(
                    lockedRecord,
                    activity,
                    authenticationVerified: false,
                    identitySource: "SelfAttested"),
                Reason = normalizedReason,
                OperatorId = normalizedOperatorId
            };

            long auditLogId = await _auditLogRepository
                .AppendAsync(uow, auditEntry, cancellationToken)
                .ConfigureAwait(false);

            // Explicit pre-COMMIT cancellation check BEFORE entering CommitAsync.
            cancellationToken.ThrowIfCancellationRequested();

            state.CommitEntered = true;
            await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
            state.TxState = FyTransactionOutcomeState.Committed;

            result = new FinancialYearMutationResult(lockedRecord, Changed: true, AuditLogId: auditLogId);
            LogFinancialYearMutationSucceeded(
                _logger,
                validatedCompanyId,
                existing.FinancialYearId,
                "Lock",
                lockedRecord.Status,
                lockedRecord.IsDefault,
                auditLogId);
        }
        catch (Exception ex)
        {
            HandleMutationCatch(
                ex,
                uow,
                validatedCompanyId,
                request.FinancialYearId,
                "Lock",
                state,
                cancellationToken);
        }
        finally
        {
            await ExecuteMutationCleanupFinallyAsync(
                    uow,
                    validatedCompanyId,
                    request.FinancialYearId,
                    "Lock",
                    state)
                .ConfigureAwait(false);
        }

        if (state.PrimaryPublicException is not null)
        {
            throw state.PrimaryPublicException;
        }

        return result!;
    }

    public async Task<FinancialYearMutationResult> ReopenAsync(
        ReopenFinancialYearRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            throw ApplicationValidationException.Create("FY_REQUEST_REQUIRED", "Request");
        }

        string validatedCompanyId = ValidateCompanyId(request.CompanyId);
        ValidateFinancialYearId(request.FinancialYearId);
        string normalizedReason = ValidateMandatoryAuditMetadata(request.Reason, MaxReasonLength, "Reason", "FY_REASON_REQUIRED");
        string normalizedOperatorId = ValidateMandatoryAuditMetadata(request.OperatorId, MaxOperatorIdLength, "OperatorId", "FY_OPERATOR_ID_REQUIRED");

        // DEC-P101B-01 Option A: Enforce fail-closed privilege authorization BEFORE opening any UoW
        // or performing any database or audit write. Never fall back to self-attested authorization.
        FinancialYearPrivilegeDecision? decision;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            decision = await _privilegePolicy
                .AuthorizeReopenAsync(
                    validatedCompanyId,
                    request.FinancialYearId,
                    normalizedOperatorId,
                    normalizedReason,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, cancellationToken);
            LogPrimaryFailureSafe(
                validatedCompanyId,
                request.FinancialYearId,
                "Reopen",
                primaryOutcome,
                FyTransactionOutcomeState.NotStarted,
                sanitized,
                ex);
            throw sanitized;
        }

        string? normalizedIdentitySource = ValidatePolicyIdentitySource(decision?.IdentitySource);
        if (decision is null
            || !decision.IsAuthorized
            || !decision.AuthenticationVerified
            || normalizedIdentitySource is null
            || string.Equals(normalizedIdentitySource, "SelfAttested", StringComparison.OrdinalIgnoreCase))
        {
            string safeErrorCode = decision?.DenialErrorCode is string dc && ApplicationServiceException.IsKnownErrorCode(dc)
                ? dc
                : "FY_REOPEN_AUTHORIZATION_UNAVAILABLE";
            string safeRuleCode = SanitizeSafeRuleCode(decision?.DenialRuleCode) ?? "FY_REOPEN_UNAUTHORIZED";
            BusinessRuleViolationException deniedEx = BusinessRuleViolationException.Create(safeErrorCode, safeRuleCode);

            LogPrimaryFailureSafe(
                validatedCompanyId,
                request.FinancialYearId,
                "Reopen",
                "AuthorizationDenied",
                FyTransactionOutcomeState.NotStarted,
                deniedEx,
                deniedEx);
            throw deniedEx;
        }

        IUnitOfWork? uow = null;
        MutationExecutionState state = new();
        FinancialYearMutationResult? result = null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            uow = await _unitOfWorkFactory
                .CreateCompanyUnitOfWorkAsync(validatedCompanyId, cancellationToken)
                .ConfigureAwait(false);

            await uow.BeginImmediateAsync(cancellationToken).ConfigureAwait(false);
            state.TxState = FyTransactionOutcomeState.Active;

            FinancialYearRecord? existing = await _financialYearRepository
                .GetByIdAsync(uow, request.FinancialYearId, cancellationToken)
                .ConfigureAwait(false);

            if (existing is null)
            {
                throw EntityNotFoundException.Create(
                    EntityTypeFinancialYear,
                    request.FinancialYearId.ToString(CultureInfo.InvariantCulture));
            }

            if (existing.Status != FinancialYearStatus.Locked)
            {
                throw BusinessRuleViolationException.Create("FY_ALREADY_OPEN", "FY_ALREADY_OPEN");
            }

            DateTimeOffset nowUtc = _timeProvider.GetUtcNow().ToUniversalTime();
            bool updated = await _financialYearRepository
                .SetStatusAsync(
                    uow,
                    existing.FinancialYearId,
                    FinancialYearStatus.Open,
                    lockDate: null,
                    nowUtc,
                    cancellationToken)
                .ConfigureAwait(false);

            if (!updated)
            {
                throw EntityNotFoundException.Create(
                    EntityTypeFinancialYear,
                    existing.FinancialYearId.ToString(CultureInfo.InvariantCulture));
            }

            FinancialYearRecord reopenedRecord = existing with
            {
                Status = FinancialYearStatus.Open,
                LockDate = null,
                UpdatedAtUtc = nowUtc
            };

            AuditLogRecord auditEntry = new()
            {
                EntityType = EntityTypeFinancialYear,
                EntityId = existing.FinancialYearId.ToString(CultureInfo.InvariantCulture),
                Operation = "Reopen",
                OccurredAtUtc = nowUtc,
                PreviousStateJson = SerializeFinancialYearState(existing),
                NewStateJson = SerializeReopenAuditState(
                    reopenedRecord,
                    authenticationVerified: decision.AuthenticationVerified,
                    identitySource: normalizedIdentitySource),
                Reason = normalizedReason,
                OperatorId = normalizedOperatorId
            };

            long auditLogId = await _auditLogRepository
                .AppendAsync(uow, auditEntry, cancellationToken)
                .ConfigureAwait(false);

            // Explicit pre-COMMIT cancellation check BEFORE entering CommitAsync.
            cancellationToken.ThrowIfCancellationRequested();

            state.CommitEntered = true;
            await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
            state.TxState = FyTransactionOutcomeState.Committed;

            result = new FinancialYearMutationResult(reopenedRecord, Changed: true, AuditLogId: auditLogId);
            LogFinancialYearMutationSucceeded(
                _logger,
                validatedCompanyId,
                existing.FinancialYearId,
                "Reopen",
                reopenedRecord.Status,
                reopenedRecord.IsDefault,
                auditLogId);
        }
        catch (Exception ex)
        {
            HandleMutationCatch(
                ex,
                uow,
                validatedCompanyId,
                request.FinancialYearId,
                "Reopen",
                state,
                cancellationToken);
        }
        finally
        {
            await ExecuteMutationCleanupFinallyAsync(
                    uow,
                    validatedCompanyId,
                    request.FinancialYearId,
                    "Reopen",
                    state)
                .ConfigureAwait(false);
        }

        if (state.PrimaryPublicException is not null)
        {
            throw state.PrimaryPublicException;
        }

        return result!;
    }

    private void HandleMutationCatch(
        Exception ex,
        IUnitOfWork? uow,
        string companyId,
        long financialYearId,
        string operation,
        MutationExecutionState state,
        CancellationToken cancellationToken)
    {
        if (!state.CommitEntered)
        {
            state.RollbackPermitted = state.TxState == FyTransactionOutcomeState.Active;
            (state.PrimaryOutcome, state.PrimaryPublicException) = ClassifyAndSanitizePreCommitFailure(ex, cancellationToken);
            LogPrimaryFailureSafe(companyId, financialYearId, operation, state.PrimaryOutcome, state.TxState, state.PrimaryPublicException, ex);
            return;
        }

        // CommitAsync was entered and threw (DEC-P101A-06 Option B: inspect LastTransactionOutcome).
        UnitOfWorkTransactionOutcome uowOutcome = uow?.LastTransactionOutcome ?? UnitOfWorkTransactionOutcome.CommitUncertain;

        if (uowOutcome == UnitOfWorkTransactionOutcome.PreCommitCanceled && ex is OperationCanceledException oce)
        {
            state.RollbackPermitted = true;
            state.PrimaryOutcome = "Canceled";
            state.PrimaryPublicException = CreateSanitizedCancellation(oce, cancellationToken);
            LogPrimaryFailureSafe(companyId, financialYearId, operation, state.PrimaryOutcome, state.TxState, state.PrimaryPublicException, ex);
            return;
        }

        if (uowOutcome == UnitOfWorkTransactionOutcome.Committed)
        {
            state.RollbackPermitted = false;
            state.TxState = FyTransactionOutcomeState.Committed;
            state.PrimaryOutcome = "CommittedPostCommitFailure";
            bool isLockFailure = ContainsExceptionType<WorkspaceLockUnavailableException>(ex);
            state.PrimaryPublicException = isLockFailure
                ? ApplicationServiceException.FromCode("FY_COMMITTED_WORKSPACE_LOCK_RELEASE_FAILED")
                : ApplicationServiceException.FromCode("FY_COMMITTED_DISPOSAL_FAILED");
            LogDisposalFailedSafe(companyId, financialYearId, operation, state.PrimaryOutcome, state.TxState, ex);
            return;
        }

        // CommitUncertain / CommitAttempted / unprovable outcome: fail closed as Unknown, 0 explicit rollbacks, 0 retries.
        state.RollbackPermitted = false;
        state.TxState = FyTransactionOutcomeState.Unknown;
        state.PrimaryOutcome = "CommitUncertain";
        LogCommitFailedSafe(companyId, financialYearId, operation, ex);
        state.PrimaryPublicException = ApplicationServiceException.FromCode("FY_TRANSACTION_OUTCOME_UNKNOWN");
    }

    private async Task ExecuteMutationCleanupFinallyAsync(
        IUnitOfWork? uow,
        string companyId,
        long financialYearId,
        string operation,
        MutationExecutionState state)
    {
        // Explicit rollback strictly at most once, ONLY for proven pre-COMMIT failure with active tx.
        if (uow is not null && state.RollbackPermitted && !state.RollbackAttempted && uow.HasActiveTransaction)
        {
            state.RollbackAttempted = true;
            try
            {
                await uow.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                state.TxState = FyTransactionOutcomeState.RolledBack;
            }
            catch (Exception rollbackEx)
            {
                // Preserve RolledBack if provider rollback succeeded and only tx disposal failed (Option B).
                state.TxState = uow.LastTransactionOutcome == UnitOfWorkTransactionOutcome.RolledBack
                    ? FyTransactionOutcomeState.RolledBack
                    : FyTransactionOutcomeState.Unknown;

                LogRollbackFailedSafe(companyId, financialYearId, operation, state.PrimaryOutcome, state.TxState, rollbackEx);
                // Never replace state.PrimaryPublicException.
            }
        }

        // Asynchronous disposal & workspace-lock release — strictly ONCE, sequentially AFTER rollback.
        if (uow is not null && !state.DisposalAttempted)
        {
            state.DisposalAttempted = true;
            try
            {
                await uow.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception disposeEx)
            {
                bool isLockReleaseFailure = ContainsExceptionType<WorkspaceLockUnavailableException>(disposeEx);

                // Preserve terminal states: Committed stays Committed; RolledBack stays RolledBack.
                if (state.TxState == FyTransactionOutcomeState.Active)
                {
                    state.TxState = FyTransactionOutcomeState.Unknown;
                }

                if (isLockReleaseFailure)
                {
                    LogWorkspaceLockReleaseFailedSafe(companyId, financialYearId, operation, state.PrimaryOutcome, state.TxState, disposeEx);
                }
                else
                {
                    LogDisposalFailedSafe(companyId, financialYearId, operation, state.PrimaryOutcome, state.TxState, disposeEx);
                }

                // Never replace an existing PrimaryPublicException; never silently swallow post-commit failure;
                // never classify a post-commit disposal OperationCanceledException as ordinary cancellation.
                if (state.PrimaryPublicException is null)
                {
                    if (state.TxState == FyTransactionOutcomeState.Committed)
                    {
                        state.PrimaryPublicException = isLockReleaseFailure
                            ? ApplicationServiceException.FromCode("FY_COMMITTED_WORKSPACE_LOCK_RELEASE_FAILED")
                            : ApplicationServiceException.FromCode("FY_COMMITTED_DISPOSAL_FAILED");
                    }
                    else
                    {
                        state.PrimaryPublicException = isLockReleaseFailure
                            ? ApplicationServiceException.FromCode("FY_WORKSPACE_LOCK_RELEASE_FAILED")
                            : ApplicationServiceException.FromCode("FY_OPERATION_FAILED");
                    }
                }
            }
        }
    }

    private static (string Outcome, Exception Sanitized) ClassifyAndSanitizePreCommitFailure(
        Exception ex,
        CancellationToken callerToken)
    {
        if (ex is OperationCanceledException oce)
        {
            return ("Canceled", CreateSanitizedCancellation(oce, callerToken));
        }

        if (ex is AggregateException agg)
        {
            System.Collections.ObjectModel.ReadOnlyCollection<Exception> flattened = agg.Flatten().InnerExceptions;
            if (flattened.Count > 0 && flattened.All(static inner => inner is OperationCanceledException))
            {
                return ("Canceled", CreateSanitizedCancellation((OperationCanceledException)flattened[0], callerToken));
            }

            PersistenceException? persistence = flattened.OfType<PersistenceException>().FirstOrDefault();
            if (persistence is not null)
            {
                return ClassifyPersistenceException(persistence);
            }

            return ("UnexpectedError", ApplicationServiceException.FromCode("FY_OPERATION_FAILED"));
        }

        if (ex is ApplicationValidationException or BusinessRuleViolationException or EntityNotFoundException or FinancialYearLockedException)
        {
            ApplicationServiceException appEx = (ApplicationServiceException)ex;
            if (appEx.InnerException is null && appEx.Data.Count == 0)
            {
                return ("ApplicationError", appEx);
            }

            return ("ApplicationError", SanitizeApplicationException(appEx));
        }

        if (ex is ApplicationServiceException baseAppEx)
        {
            return ("ApplicationError", SanitizeApplicationException(baseAppEx));
        }

        if (ex is PersistenceException persistenceEx)
        {
            return ClassifyPersistenceException(persistenceEx);
        }

        if (ex is WorkspaceLockUnavailableException)
        {
            return ("PersistenceError", new WorkspaceLockUnavailableException(SanitizedLockUnavailableMessage));
        }

        if (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return ("StorageIoError", ApplicationServiceException.FromCode("FY_STORAGE_IO_FAILED"));
        }

        if (ex is JsonException or EncoderFallbackException)
        {
            return ("ApplicationError", ApplicationServiceException.FromCode("AUDIT_JSON_MALFORMED"));
        }

        return ("UnexpectedError", ApplicationServiceException.FromCode("FY_OPERATION_FAILED"));
    }

    private static (string Outcome, Exception Sanitized) ClassifyPersistenceException(PersistenceException ex)
    {
        if (ex is PersistenceConstraintViolationException cve
            && cve.ViolationKind == ConstraintViolationKind.TriggerAbort
            && string.Equals(cve.TriggerCode, "FY_OVERLAP", StringComparison.Ordinal))
        {
            return ("ApplicationError", BusinessRuleViolationException.Create("FY_OVERLAP", "FY_OVERLAP"));
        }

        return ("PersistenceError", SanitizePersistenceException(ex));
    }

    private static OperationCanceledException CreateSanitizedCancellation(
        OperationCanceledException original,
        CancellationToken callerToken)
    {
        CancellationToken effectiveToken = callerToken.IsCancellationRequested
            ? callerToken
            : original.CancellationToken;

        return new OperationCanceledException(SanitizedCancellationMessage, effectiveToken);
    }

    private static ApplicationServiceException SanitizeApplicationException(ApplicationServiceException ex)
    {
        string safeCode = ApplicationServiceException.IsKnownErrorCode(ex.ErrorCode)
            ? ex.ErrorCode
            : "FY_OPERATION_FAILED";

        return ex switch
        {
            ApplicationValidationException ave => ApplicationValidationException.Create(safeCode, ave.FieldName),
            BusinessRuleViolationException bre => BusinessRuleViolationException.Create(safeCode, bre.RuleCode),
            EntityNotFoundException enfe => EntityNotFoundException.Create(enfe.EntityType, enfe.EntityKey),
            FinancialYearLockedException fyle => FinancialYearLockedException.Create(fyle.FinancialYearId),
            _ => ApplicationServiceException.FromCode(safeCode)
        };
    }

    private static PersistenceException SanitizePersistenceException(PersistenceException ex)
    {
        string safeOp = SanitizeSafeToken(ex.OperationName) ?? "FinancialYear";
        return ex switch
        {
            PersistenceBusyException => new PersistenceBusyException(
                "SQLite database is temporarily busy or locked during the financial year operation.",
                ex.DatabaseKind,
                safeOp,
                ex.SqliteErrorCode,
                ex.SqliteExtendedErrorCode),

            PersistenceReadOnlyException => new PersistenceReadOnlyException(
                "Write operation rejected by read-only SQLite connection or storage during the financial year operation.",
                ex.DatabaseKind,
                safeOp,
                ex.SqliteErrorCode,
                ex.SqliteExtendedErrorCode),

            PersistenceCorruptionException => new PersistenceCorruptionException(
                "SQLite storage corruption or I/O failure detected during the financial year operation.",
                ex.DatabaseKind,
                safeOp,
                ex.SqliteErrorCode,
                ex.SqliteExtendedErrorCode),

            PersistenceConstraintViolationException cve => new PersistenceConstraintViolationException(
                cve.ViolationKind,
                SanitizeCanonicalTriggerCode(cve.TriggerCode),
                "A database constraint rejected the financial year operation.",
                cve.DatabaseKind,
                safeOp,
                cve.SqliteErrorCode,
                cve.SqliteExtendedErrorCode),

            DatabaseNotReadyException dnre => new DatabaseNotReadyException(
                dnre.DatabaseKind ?? DatabaseKind.Company,
                dnre.CurrentSchemaVersion,
                dnre.ExpectedSchemaVersion,
                "The target company database is not ready for the requested financial year operation.",
                safeOp),

            _ => new PersistenceException(
                "A database persistence error occurred during the financial year operation.",
                ex.DatabaseKind,
                safeOp,
                ex.SqliteErrorCode,
                ex.SqliteExtendedErrorCode,
                ex.IsTransient)
        };
    }

    private static string SerializeFinancialYearState(FinancialYearRecord record) =>
        AuditPayloadSerializer.Serialize(BuildFinancialYearStateDictionary(record));

    private static string SerializeSetDefaultAuditState(FinancialYearRecord record, long? previousDefaultFinancialYearId)
    {
        Dictionary<string, object?> payload = BuildFinancialYearStateDictionary(record);
        payload["previousDefaultFinancialYearId"] = previousDefaultFinancialYearId;
        return AuditPayloadSerializer.Serialize(payload);
    }

    private static string SerializeLockAuditState(
        FinancialYearRecord lockedRecord,
        FinancialYearActivitySummaryRecord activity,
        bool authenticationVerified,
        string identitySource)
    {
        Dictionary<string, object?> payload = new(StringComparer.Ordinal)
        {
            ["activitySummary"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["draftJournalEntryCount"] = activity.DraftJournalEntryCount,
                ["draftWithholdingEventCount"] = activity.DraftWithholdingEventCount,
                ["earliestActivityDate"] = activity.EarliestActivityDate,
                ["hasAnyActivity"] = activity.HasAnyActivity,
                ["latestActivityDate"] = activity.LatestActivityDate,
                ["totalUnpostedDocumentCount"] = activity.TotalUnpostedDocumentCount,
                ["unpostedBankTransferCount"] = activity.UnpostedBankTransferCount,
                ["unpostedPaymentCount"] = activity.UnpostedPaymentCount,
                ["unpostedStockAdjustmentCount"] = activity.UnpostedStockAdjustmentCount,
                ["unpostedVoucherCount"] = activity.UnpostedVoucherCount
            },
            ["authenticationVerified"] = authenticationVerified,
            ["financialYear"] = BuildFinancialYearStateDictionary(lockedRecord),
            ["identitySource"] = identitySource
        };

        return AuditPayloadSerializer.Serialize(payload);
    }

    private static string SerializeReopenAuditState(
        FinancialYearRecord reopenedRecord,
        bool authenticationVerified,
        string identitySource)
    {
        Dictionary<string, object?> payload = new(StringComparer.Ordinal)
        {
            ["authenticationVerified"] = authenticationVerified,
            ["financialYear"] = BuildFinancialYearStateDictionary(reopenedRecord),
            ["identitySource"] = identitySource
        };

        return AuditPayloadSerializer.Serialize(payload);
    }

    private static Dictionary<string, object?> BuildFinancialYearStateDictionary(FinancialYearRecord record) =>
        new(StringComparer.Ordinal)
        {
            ["createdAtUtc"] = record.CreatedAtUtc,
            ["endDate"] = record.EndDate,
            ["financialYearId"] = record.FinancialYearId,
            ["isDefault"] = record.IsDefault,
            ["label"] = record.Label,
            ["lockDate"] = record.LockDate,
            ["startDate"] = record.StartDate,
            ["status"] = record.Status,
            ["updatedAtUtc"] = record.UpdatedAtUtc
        };

    private static bool RangesOverlapInclusive(
        DateOnly startA,
        DateOnly endA,
        DateOnly startB,
        DateOnly endB) =>
        startA <= endB && endA >= startB;

    private static string ValidateCompanyId(string? companyId)
    {
        if (companyId is null || !CanonicalUuidV4Regex().IsMatch(companyId))
        {
            throw ApplicationValidationException.Create("COMPANY_ID_INVALID", "CompanyId");
        }

        return companyId;
    }

    private static string ResolveSafeCompanyIdForLog(string? companyId) =>
        companyId is not null && CanonicalUuidV4Regex().IsMatch(companyId)
            ? companyId
            : "unknown";

    private static void ValidateFinancialYearId(long financialYearId)
    {
        if (financialYearId <= 0)
        {
            throw ApplicationValidationException.Create("FY_ID_INVALID", "FinancialYearId");
        }
    }

    private static string ValidateAndNormalizeLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
        {
            throw ApplicationValidationException.Create("FY_LABEL_REQUIRED", "Label");
        }

        try
        {
            AuditPayloadSerializer.ValidateUtf16Surrogates(label);
        }
        catch (ApplicationValidationException)
        {
            throw ApplicationValidationException.Create("FY_LABEL_INVALID", "Label");
        }

        string normalized = label.Trim().Normalize(NormalizationForm.FormC);
        if (normalized.Length == 0)
        {
            throw ApplicationValidationException.Create("FY_LABEL_REQUIRED", "Label");
        }

        if (normalized.Length > MaxLabelLength)
        {
            throw ApplicationValidationException.Create("FY_LABEL_TOO_LONG", "Label");
        }

        for (int i = 0; i < normalized.Length; i++)
        {
            if (char.IsControl(normalized[i]))
            {
                throw ApplicationValidationException.Create("FY_LABEL_INVALID", "Label");
            }
        }

        return normalized;
    }

    private static void ValidateDateRange(DateOnly startDate, DateOnly endDate)
    {
        if (startDate >= endDate)
        {
            throw ApplicationValidationException.Create("FY_DATE_RANGE_INVALID", "StartDate");
        }
    }

    private static string? ValidateOptionalAuditMetadata(string? value, int maxLength, string fieldName)
    {
        if (value is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            throw ApplicationValidationException.Create("AUDIT_METADATA_INVALID", fieldName);
        }

        return ValidateNormalizedAuditText(value, maxLength, fieldName);
    }

    private static string ValidateMandatoryAuditMetadata(
        string? value,
        int maxLength,
        string fieldName,
        string requiredErrorCode)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw ApplicationValidationException.Create(requiredErrorCode, fieldName);
        }

        return ValidateNormalizedAuditText(value, maxLength, fieldName);
    }

    private static string ValidateNormalizedAuditText(string value, int maxLength, string fieldName)
    {
        try
        {
            AuditPayloadSerializer.ValidateUtf16Surrogates(value);
        }
        catch (ApplicationValidationException)
        {
            throw ApplicationValidationException.Create("AUDIT_METADATA_INVALID", fieldName);
        }

        string normalized = value.Trim().Normalize(NormalizationForm.FormC);
        if (normalized.Length == 0 || normalized.Length > maxLength)
        {
            throw ApplicationValidationException.Create("AUDIT_METADATA_INVALID", fieldName);
        }

        for (int i = 0; i < normalized.Length; i++)
        {
            if (char.IsControl(normalized[i]))
            {
                throw ApplicationValidationException.Create("AUDIT_METADATA_INVALID", fieldName);
            }
        }

        return normalized;
    }

    private static string? ValidatePolicyIdentitySource(string? identitySource)
    {
        if (string.IsNullOrWhiteSpace(identitySource))
        {
            return null;
        }

        string trimmed = identitySource.Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxIdentitySourceLength)
        {
            return null;
        }

        return SafeOperationNameRegex().IsMatch(trimmed) ? trimmed : null;
    }

    private static string? SanitizeCanonicalTriggerCode(string? triggerCode) =>
        triggerCode is not null && CanonicalTriggerCodeRegex().IsMatch(triggerCode)
            ? triggerCode
            : null;

    private static string? SanitizeSafeRuleCode(string? ruleCode) =>
        ruleCode is not null && CanonicalTriggerCodeRegex().IsMatch(ruleCode)
            ? ruleCode
            : null;

    private static string? SanitizeSafeToken(string? value) =>
        value is not null && SafeOperationNameRegex().IsMatch(value)
            ? value
            : null;

    private static bool ContainsExceptionType<TException>(Exception ex) where TException : Exception
    {
        if (ex is TException)
        {
            return true;
        }

        if (ex is AggregateException agg)
        {
            foreach (Exception inner in agg.Flatten().InnerExceptions)
            {
                if (inner is TException)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static int CountFlattenedFailures(Exception ex) =>
        ex is AggregateException agg ? Math.Max(1, agg.Flatten().InnerExceptions.Count) : 1;

    private void LogPrimaryFailureSafe(
        string companyId,
        long financialYearId,
        string operation,
        string primaryOutcome,
        FyTransactionOutcomeState txState,
        Exception sanitizedPublicEx,
        Exception rawEx)
    {
        string errorCode = sanitizedPublicEx is ApplicationServiceException appEx ? appEx.ErrorCode : "NONE";
        PersistenceException? pe = sanitizedPublicEx as PersistenceException ?? rawEx as PersistenceException;
        string dbKind = pe?.DatabaseKind?.ToString() ?? "Company";
        int? sqliteCode = pe?.SqliteErrorCode;
        string triggerCode = (pe as PersistenceConstraintViolationException)?.TriggerCode ?? "NONE";

        LogFinancialYearOperationFailed(
            _logger,
            companyId,
            financialYearId,
            operation,
            primaryOutcome,
            txState.ToString(),
            errorCode,
            rawEx.GetType().Name,
            dbKind,
            sqliteCode ?? 0,
            triggerCode,
            rawEx.HResult);
    }

    private void LogCommitFailedSafe(string companyId, long financialYearId, string operation, Exception ex)
    {
        PersistenceException? pe = ex as PersistenceException;
        LogFinancialYearCommitFailed(
            _logger,
            companyId,
            financialYearId,
            operation,
            ex.GetType().Name,
            pe?.DatabaseKind?.ToString() ?? "Company",
            pe?.SqliteErrorCode ?? 0,
            ex.HResult);
    }

    private void LogRollbackFailedSafe(
        string companyId,
        long financialYearId,
        string operation,
        string primaryOutcome,
        FyTransactionOutcomeState txState,
        Exception rollbackEx)
    {
        LogFinancialYearRollbackFailed(
            _logger,
            companyId,
            financialYearId,
            operation,
            primaryOutcome,
            txState.ToString(),
            rollbackEx.GetType().Name,
            rollbackEx.HResult,
            CountFlattenedFailures(rollbackEx));
    }

    private void LogDisposalFailedSafe(
        string companyId,
        long financialYearId,
        string operation,
        string primaryOutcome,
        FyTransactionOutcomeState txState,
        Exception disposeEx)
    {
        LogFinancialYearDisposalFailed(
            _logger,
            companyId,
            financialYearId,
            operation,
            primaryOutcome,
            txState.ToString(),
            disposeEx.GetType().Name,
            disposeEx.HResult,
            CountFlattenedFailures(disposeEx));
    }

    private void LogWorkspaceLockReleaseFailedSafe(
        string companyId,
        long financialYearId,
        string operation,
        string primaryOutcome,
        FyTransactionOutcomeState txState,
        Exception disposeEx)
    {
        LogFinancialYearWorkspaceLockReleaseFailed(
            _logger,
            companyId,
            financialYearId,
            operation,
            primaryOutcome,
            txState.ToString(),
            disposeEx.GetType().Name,
            disposeEx.HResult,
            lockAvailabilityDegraded: true);
    }

    [GeneratedRegex("^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$", RegexOptions.CultureInvariant)]
    private static partial Regex CanonicalUuidV4Regex();

    [GeneratedRegex("^[A-Z0-9_]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex CanonicalTriggerCodeRegex();

    [GeneratedRegex("^[A-Za-z0-9_.]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeOperationNameRegex();

    // Strictly scalar-only [LoggerMessage] templates: NEVER accept an Exception object parameter
    // and NEVER log raw Reason, OperatorId, Label, SQL text, or filesystem paths.

    [LoggerMessage(
        EventId = 3201,
        Level = LogLevel.Information,
        Message = "Financial year mutation committed. CompanyId={CompanyId}, FinancialYearId={FinancialYearId}, Operation={Operation}, Status={Status}, IsDefault={IsDefault}, AuditLogId={AuditLogId}")]
    private static partial void LogFinancialYearMutationSucceeded(
        ILogger logger,
        string companyId,
        long financialYearId,
        string operation,
        FinancialYearStatus status,
        bool isDefault,
        long auditLogId);

    [LoggerMessage(
        EventId = 3202,
        Level = LogLevel.Warning,
        Message = "Financial year operation failed. CompanyId={CompanyId}, FinancialYearId={FinancialYearId}, Operation={Operation}, PrimaryOutcome={PrimaryOutcome}, TransactionOutcome={TransactionOutcome}, ErrorCode={ErrorCode}, ExceptionType={ExceptionType}, DatabaseKind={DatabaseKind}, SqliteErrorCode={SqliteErrorCode}, TriggerCode={TriggerCode}, HResult={HResult}")]
    private static partial void LogFinancialYearOperationFailed(
        ILogger logger,
        string companyId,
        long financialYearId,
        string operation,
        string primaryOutcome,
        string transactionOutcome,
        string errorCode,
        string exceptionType,
        string databaseKind,
        int sqliteErrorCode,
        string triggerCode,
        int hResult);

    [LoggerMessage(
        EventId = 3203,
        Level = LogLevel.Error,
        Message = "Financial year commit failed with uncertain outcome. CompanyId={CompanyId}, FinancialYearId={FinancialYearId}, Operation={Operation}, Phase=Commit, TransactionOutcome=Unknown, ExceptionType={ExceptionType}, DatabaseKind={DatabaseKind}, SqliteErrorCode={SqliteErrorCode}, HResult={HResult}")]
    private static partial void LogFinancialYearCommitFailed(
        ILogger logger,
        string companyId,
        long financialYearId,
        string operation,
        string exceptionType,
        string databaseKind,
        int sqliteErrorCode,
        int hResult);

    [LoggerMessage(
        EventId = 3204,
        Level = LogLevel.Error,
        Message = "Financial year rollback cleanup failed. CompanyId={CompanyId}, FinancialYearId={FinancialYearId}, Operation={Operation}, Phase=Rollback, PrimaryOutcome={PrimaryOutcome}, TransactionOutcome={TransactionOutcome}, CleanupExceptionType={CleanupExceptionType}, CleanupHResult={CleanupHResult}, CleanupFailureCount={CleanupFailureCount}")]
    private static partial void LogFinancialYearRollbackFailed(
        ILogger logger,
        string companyId,
        long financialYearId,
        string operation,
        string primaryOutcome,
        string transactionOutcome,
        string cleanupExceptionType,
        int cleanupHResult,
        int cleanupFailureCount);

    [LoggerMessage(
        EventId = 3205,
        Level = LogLevel.Error,
        Message = "Financial year disposal cleanup failed. CompanyId={CompanyId}, FinancialYearId={FinancialYearId}, Operation={Operation}, Phase=Dispose, PrimaryOutcome={PrimaryOutcome}, TransactionOutcome={TransactionOutcome}, CleanupExceptionType={CleanupExceptionType}, CleanupHResult={CleanupHResult}, CleanupFailureCount={CleanupFailureCount}")]
    private static partial void LogFinancialYearDisposalFailed(
        ILogger logger,
        string companyId,
        long financialYearId,
        string operation,
        string primaryOutcome,
        string transactionOutcome,
        string cleanupExceptionType,
        int cleanupHResult,
        int cleanupFailureCount);

    [LoggerMessage(
        EventId = 3206,
        Level = LogLevel.Critical,
        Message = "Financial year workspace-lock release failed. CompanyId={CompanyId}, FinancialYearId={FinancialYearId}, Operation={Operation}, Phase=WorkspaceLockRelease, PrimaryOutcome={PrimaryOutcome}, TransactionOutcome={TransactionOutcome}, CleanupExceptionType={CleanupExceptionType}, CleanupHResult={CleanupHResult}, LockAvailabilityDegraded={LockAvailabilityDegraded}")]
    private static partial void LogFinancialYearWorkspaceLockReleaseFailed(
        ILogger logger,
        string companyId,
        long financialYearId,
        string operation,
        string primaryOutcome,
        string transactionOutcome,
        string cleanupExceptionType,
        int cleanupHResult,
        bool lockAvailabilityDegraded);
}
