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
/// Application service owning validation, strict technical prefix hygiene (<c>DEC-P101C-02</c> Option A),
/// locked-financial-year enforcement via <see cref="IFinancialYearService"/> (<c>DEC-P10-06</c> Option A),
/// atomic auditing across all six admin lifecycle mutations (<c>DEC-P10-08</c> Option A),
/// one-way retirement (<c>DEC-P101C-04</c> Option A), Never-series floor advancement (<c>DEC-P101C-03</c> Option A),
/// and caller-owned transactional document-number allocation (<c>DEC-P101C-01</c> Option A).
/// </summary>
/// <remarks>
/// Uses manually controlled <c>try / catch / finally</c> <see cref="IUnitOfWork"/> lifetime management
/// matching <see cref="CompanySettingsService"/> and <see cref="FinancialYearService"/> so rollback or
/// disposal failures never replace primary sanitized exceptions, uncertain commits never trigger automatic
/// retries or explicit rollbacks, and structured logs remain strictly scalar-only with zero raw
/// <see cref="Exception"/> objects or untrusted strings.
/// </remarks>
public sealed partial class DocumentSeriesService : IDocumentSeriesService
{
    private const string EntityTypeDocumentSeries = "DocumentSeries";
    private const string SanitizedCancellationMessage = "The document series operation was canceled.";
    private const string SanitizedLockUnavailableMessage = "Workspace lock is currently unavailable for the requested document series operation.";
    private const int MinPaddingLength = 0;
    private const int MaxPaddingLength = 12;
    private const int MaxPrefixLength = 32;
    private const int MaxReasonLength = 500;
    private const int MaxOperatorIdLength = 128;

    private readonly IUnitOfWorkFactory _unitOfWorkFactory;
    private readonly IDocumentSeriesRepository _documentSeriesRepository;
    private readonly IFinancialYearService _financialYearService;
    private readonly IAuditLogRepository _auditLogRepository;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<DocumentSeriesService> _logger;

    private enum SeriesTransactionOutcomeState
    {
        NotStarted = 0,
        Active = 1,
        Committed = 2,
        RolledBack = 3,
        Unknown = 4
    }

    private sealed class MutationExecutionState
    {
        public SeriesTransactionOutcomeState TxState { get; set; } = SeriesTransactionOutcomeState.NotStarted;

        public Exception? PrimaryPublicException { get; set; }

        public string PrimaryOutcome { get; set; } = "None";

        public bool CommitEntered { get; set; }

        public bool RollbackPermitted { get; set; }

        public bool RollbackAttempted { get; set; }

        public bool DisposalAttempted { get; set; }
    }

    public DocumentSeriesService(
        IUnitOfWorkFactory unitOfWorkFactory,
        IDocumentSeriesRepository documentSeriesRepository,
        IFinancialYearService financialYearService,
        IAuditLogRepository auditLogRepository,
        TimeProvider timeProvider,
        ILogger<DocumentSeriesService> logger)
    {
        _unitOfWorkFactory = Guard.NotNull(unitOfWorkFactory);
        _documentSeriesRepository = Guard.NotNull(documentSeriesRepository);
        _financialYearService = Guard.NotNull(financialYearService);
        _auditLogRepository = Guard.NotNull(auditLogRepository);
        _timeProvider = Guard.NotNull(timeProvider);
        _logger = Guard.NotNull(logger);
    }

    public async Task<DocumentSeriesRecord?> GetByIdAsync(
        string companyId,
        long seriesId,
        CancellationToken cancellationToken = default)
    {
        string validatedCompanyId = ValidateCompanyId(companyId);
        ValidateSeriesId(seriesId);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await _documentSeriesRepository
                .GetByIdAsync(validatedCompanyId, seriesId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, cancellationToken);
            LogPrimaryFailureSafe(validatedCompanyId, seriesId, "GetById", primaryOutcome, SeriesTransactionOutcomeState.NotStarted, sanitized, ex);
            throw sanitized;
        }
    }

    public async Task<DocumentSeriesRecord?> GetDefaultAsync(
        string companyId,
        long financialYearId,
        DocumentSeriesType documentType,
        CancellationToken cancellationToken = default)
    {
        string validatedCompanyId = ValidateCompanyId(companyId);
        ValidateFinancialYearId(financialYearId);
        ValidateDocumentSeriesType(documentType);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await _documentSeriesRepository
                .GetDefaultAsync(validatedCompanyId, financialYearId, documentType, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, cancellationToken);
            LogPrimaryFailureSafe(validatedCompanyId, 0L, "GetDefault", primaryOutcome, SeriesTransactionOutcomeState.NotStarted, sanitized, ex);
            throw sanitized;
        }
    }

    public async Task<IReadOnlyList<DocumentSeriesRecord>> ListByFinancialYearAsync(
        string companyId,
        long financialYearId,
        DocumentSeriesType? documentType = null,
        bool includeRetired = false,
        CancellationToken cancellationToken = default)
    {
        string validatedCompanyId = ValidateCompanyId(companyId);
        ValidateFinancialYearId(financialYearId);
        if (documentType.HasValue)
        {
            ValidateDocumentSeriesType(documentType.Value);
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await _documentSeriesRepository
                .ListByFinancialYearAsync(validatedCompanyId, financialYearId, documentType, includeRetired, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, cancellationToken);
            LogPrimaryFailureSafe(validatedCompanyId, 0L, "ListByFinancialYear", primaryOutcome, SeriesTransactionOutcomeState.NotStarted, sanitized, ex);
            throw sanitized;
        }
    }

    public async Task<long> GetNextContinuousSequenceAsync(
        string companyId,
        DocumentSeriesType documentType,
        CancellationToken cancellationToken = default)
    {
        string validatedCompanyId = ValidateCompanyId(companyId);
        ValidateDocumentSeriesType(documentType);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await _documentSeriesRepository
                .GetNextContinuousSequenceAsync(validatedCompanyId, documentType, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, cancellationToken);
            LogPrimaryFailureSafe(validatedCompanyId, 0L, "GetNextContinuousSequence", primaryOutcome, SeriesTransactionOutcomeState.NotStarted, sanitized, ex);
            throw sanitized;
        }
    }

    public async Task<DocumentSeriesUsageSummaryRecord> GetUsageSummaryAsync(
        string companyId,
        long seriesId,
        CancellationToken cancellationToken = default)
    {
        string validatedCompanyId = ValidateCompanyId(companyId);
        ValidateSeriesId(seriesId);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            DocumentSeriesUsageSummaryRecord? summary = await _documentSeriesRepository
                .GetUsageSummaryAsync(validatedCompanyId, seriesId, cancellationToken)
                .ConfigureAwait(false);

            if (summary is null)
            {
                throw EntityNotFoundException.Create(
                    EntityTypeDocumentSeries,
                    seriesId.ToString(CultureInfo.InvariantCulture));
            }

            return summary;
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, cancellationToken);
            LogPrimaryFailureSafe(validatedCompanyId, seriesId, "GetUsageSummary", primaryOutcome, SeriesTransactionOutcomeState.NotStarted, sanitized, ex);
            throw sanitized;
        }
    }

    public async Task<DocumentSeriesRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long seriesId,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(unitOfWork);
        ValidateSeriesId(seriesId);
        string safeCompanyId = ResolveSafeCompanyIdForLog(unitOfWork.CompanyId);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await _documentSeriesRepository
                .GetByIdAsync(unitOfWork, seriesId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, cancellationToken);
            LogPrimaryFailureSafe(safeCompanyId, seriesId, "GetByIdTx", primaryOutcome, SeriesTransactionOutcomeState.Active, sanitized, ex);
            throw sanitized;
        }
    }

    public async Task<DocumentSeriesRecord?> GetDefaultAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        DocumentSeriesType documentType,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(unitOfWork);
        ValidateFinancialYearId(financialYearId);
        ValidateDocumentSeriesType(documentType);
        string safeCompanyId = ResolveSafeCompanyIdForLog(unitOfWork.CompanyId);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await _documentSeriesRepository
                .GetDefaultAsync(unitOfWork, financialYearId, documentType, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, cancellationToken);
            LogPrimaryFailureSafe(safeCompanyId, 0L, "GetDefaultTx", primaryOutcome, SeriesTransactionOutcomeState.Active, sanitized, ex);
            throw sanitized;
        }
    }

    public async Task<long> GetNextContinuousSequenceAsync(
        IUnitOfWork unitOfWork,
        DocumentSeriesType documentType,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(unitOfWork);
        ValidateDocumentSeriesType(documentType);
        string safeCompanyId = ResolveSafeCompanyIdForLog(unitOfWork.CompanyId);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await _documentSeriesRepository
                .GetNextContinuousSequenceAsync(unitOfWork, documentType, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, cancellationToken);
            LogPrimaryFailureSafe(safeCompanyId, 0L, "GetNextContinuousSequenceTx", primaryOutcome, SeriesTransactionOutcomeState.Active, sanitized, ex);
            throw sanitized;
        }
    }

    public async Task<DocumentSeriesMutationResult> CreateAsync(
        CreateDocumentSeriesRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            throw ApplicationValidationException.Create("DOC_SERIES_REQUEST_REQUIRED", "Request");
        }

        string validatedCompanyId = ValidateCompanyId(request.CompanyId);
        ValidateFinancialYearId(request.FinancialYearId);
        ValidateDocumentSeriesType(request.DocumentType);
        string validatedPrefix = ValidatePrefix(request.Prefix);
        ValidateNextNumber(request.InitialNextNumber, "InitialNextNumber");
        ValidatePaddingLength(request.PaddingLength);
        ValidateResetPolicy(request.ResetPolicy);
        string? normalizedReason = ValidateOptionalAuditMetadata(request.Reason, MaxReasonLength, "Reason");
        string? normalizedOperatorId = ValidateOptionalAuditMetadata(request.OperatorId, MaxOperatorIdLength, "OperatorId");

        IUnitOfWork? uow = null;
        MutationExecutionState state = new();
        DocumentSeriesMutationResult? result = null;
        long targetSeriesId = 0L;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            uow = await _unitOfWorkFactory
                .CreateCompanyUnitOfWorkAsync(validatedCompanyId, cancellationToken)
                .ConfigureAwait(false);

            await uow.BeginImmediateAsync(cancellationToken).ConfigureAwait(false);
            state.TxState = SeriesTransactionOutcomeState.Active;

            // DEC-P10-06 Option A: Verify owning Financial Year exists and is Open via IFinancialYearService.
            await _financialYearService
                .EnsureOpenAsync(uow, request.FinancialYearId, cancellationToken)
                .ConfigureAwait(false);

            // Enforce UNIQUE(financial_year_id, document_type, prefix) across active AND retired rows.
            IReadOnlyList<DocumentSeriesRecord> existingInScope = await _documentSeriesRepository
                .ListByFinancialYearAsync(
                    uow,
                    request.FinancialYearId,
                    request.DocumentType,
                    includeRetired: true,
                    cancellationToken)
                .ConfigureAwait(false);

            long? previousDefaultSeriesId = null;
            foreach (DocumentSeriesRecord existing in existingInScope)
            {
                if (existing.IsActive && existing.IsDefault)
                {
                    previousDefaultSeriesId = existing.SeriesId;
                }

                if (string.Equals(existing.Prefix, validatedPrefix, StringComparison.Ordinal))
                {
                    throw BusinessRuleViolationException.Create("DOC_SERIES_DUPLICATE_PREFIX", "DOC_SERIES_DUPLICATE_PREFIX");
                }
            }

            DateTimeOffset nowUtc = _timeProvider.GetUtcNow().ToUniversalTime();
            DocumentSeriesRecord toInsert = new()
            {
                FinancialYearId = request.FinancialYearId,
                DocumentType = request.DocumentType,
                Prefix = validatedPrefix,
                NextNumber = request.InitialNextNumber,
                PaddingLength = request.PaddingLength,
                ResetPolicy = request.ResetPolicy,
                IsDefault = false,
                IsActive = true,
                AllocatedCount = 0L,
                CreatedAtUtc = nowUtc,
                UpdatedAtUtc = nowUtc
            };

            long newId = await _documentSeriesRepository
                .CreateAsync(uow, toInsert, cancellationToken)
                .ConfigureAwait(false);
            targetSeriesId = newId;

            if (request.SetAsDefault)
            {
                bool setDefaultOk = await _documentSeriesRepository
                    .SetDefaultAsync(uow, newId, nowUtc, cancellationToken)
                    .ConfigureAwait(false);

                if (!setDefaultOk)
                {
                    throw EntityNotFoundException.Create(
                        EntityTypeDocumentSeries,
                        newId.ToString(CultureInfo.InvariantCulture));
                }
            }

            DocumentSeriesRecord createdRecord = toInsert with
            {
                SeriesId = newId,
                IsDefault = request.SetAsDefault
            };

            string newStateJson = request.SetAsDefault
                ? SerializeSetDefaultAuditState(createdRecord, previousDefaultSeriesId)
                : SerializeSeriesState(createdRecord);

            AuditLogRecord auditEntry = new()
            {
                EntityType = EntityTypeDocumentSeries,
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

            cancellationToken.ThrowIfCancellationRequested();

            state.CommitEntered = true;
            await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
            state.TxState = SeriesTransactionOutcomeState.Committed;

            result = new DocumentSeriesMutationResult(createdRecord, Changed: true, AuditLogId: auditLogId);
            LogDocumentSeriesMutationSucceeded(
                _logger,
                validatedCompanyId,
                newId,
                createdRecord.FinancialYearId,
                createdRecord.DocumentType,
                "Create",
                createdRecord.ResetPolicy,
                createdRecord.IsDefault,
                createdRecord.IsActive,
                auditLogId);
        }
        catch (Exception ex)
        {
            HandleMutationCatch(
                ex,
                uow,
                validatedCompanyId,
                targetSeriesId,
                "Create",
                state,
                cancellationToken);
        }
        finally
        {
            await ExecuteMutationCleanupFinallyAsync(
                    uow,
                    validatedCompanyId,
                    targetSeriesId,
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

    public async Task<DocumentSeriesMutationResult> UpdateMetadataAsync(
        UpdateDocumentSeriesMetadataRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            throw ApplicationValidationException.Create("DOC_SERIES_REQUEST_REQUIRED", "Request");
        }

        string validatedCompanyId = ValidateCompanyId(request.CompanyId);
        ValidateSeriesId(request.SeriesId);
        string validatedPrefix = ValidatePrefix(request.Prefix);
        ValidatePaddingLength(request.PaddingLength);
        ValidateResetPolicy(request.ResetPolicy);
        string? normalizedReason = ValidateOptionalAuditMetadata(request.Reason, MaxReasonLength, "Reason");
        string? normalizedOperatorId = ValidateOptionalAuditMetadata(request.OperatorId, MaxOperatorIdLength, "OperatorId");

        IUnitOfWork? uow = null;
        MutationExecutionState state = new();
        DocumentSeriesMutationResult? result = null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            uow = await _unitOfWorkFactory
                .CreateCompanyUnitOfWorkAsync(validatedCompanyId, cancellationToken)
                .ConfigureAwait(false);

            await uow.BeginImmediateAsync(cancellationToken).ConfigureAwait(false);
            state.TxState = SeriesTransactionOutcomeState.Active;

            DocumentSeriesRecord? current = await _documentSeriesRepository
                .GetByIdAsync(uow, request.SeriesId, cancellationToken)
                .ConfigureAwait(false);

            if (current is null)
            {
                throw EntityNotFoundException.Create(
                    EntityTypeDocumentSeries,
                    request.SeriesId.ToString(CultureInfo.InvariantCulture));
            }

            // DEC-P10-06 Option A: Reject mutations in a locked financial year.
            await _financialYearService
                .EnsureOpenAsync(uow, current.FinancialYearId, cancellationToken)
                .ConfigureAwait(false);

            if (!current.IsActive)
            {
                throw BusinessRuleViolationException.Create("DOC_SERIES_RETIRED", "DOC_SERIES_RETIRED");
            }

            if (string.Equals(current.Prefix, validatedPrefix, StringComparison.Ordinal)
                && current.PaddingLength == request.PaddingLength
                && current.ResetPolicy == request.ResetPolicy)
            {
                // Idempotent no-op: zero mutations and zero duplicate audit rows.
                state.RollbackAttempted = true;
                await uow.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                state.TxState = SeriesTransactionOutcomeState.RolledBack;
                result = new DocumentSeriesMutationResult(current, Changed: false, AuditLogId: null);
            }
            else
            {
                // Duplicate prefix check across active AND retired sibling series in the same (FY, docType).
                if (!string.Equals(current.Prefix, validatedPrefix, StringComparison.Ordinal))
                {
                    IReadOnlyList<DocumentSeriesRecord> siblings = await _documentSeriesRepository
                        .ListByFinancialYearAsync(
                            uow,
                            current.FinancialYearId,
                            current.DocumentType,
                            includeRetired: true,
                            cancellationToken)
                        .ConfigureAwait(false);

                    foreach (DocumentSeriesRecord sibling in siblings)
                    {
                        if (sibling.SeriesId != current.SeriesId
                            && string.Equals(sibling.Prefix, validatedPrefix, StringComparison.Ordinal))
                        {
                            throw BusinessRuleViolationException.Create("DOC_SERIES_DUPLICATE_PREFIX", "DOC_SERIES_DUPLICATE_PREFIX");
                        }
                    }
                }

                // Independent policy-change evaluation (Revision 1 Correction 1):
                // 1) If resetPolicy changes, verify unused/historical/Option-2 preconditions via GetUsageSummaryAsync.
                if (request.ResetPolicy != current.ResetPolicy)
                {
                    DocumentSeriesUsageSummaryRecord? usage = await _documentSeriesRepository
                        .GetUsageSummaryAsync(uow, current.SeriesId, cancellationToken)
                        .ConfigureAwait(false);

                    if (usage is null)
                    {
                        throw EntityNotFoundException.Create(
                            EntityTypeDocumentSeries,
                            current.SeriesId.ToString(CultureInfo.InvariantCulture));
                    }

                    ThrowIfSeriesCannotDeleteOrChangePolicy(usage);
                }

                // 2) Independently compute the resulting target effective candidate and verify 5-table
                // collision in the target reset-policy scope via required HasIssuedDocumentCollisionAsync.
                long targetEffectiveCandidate;
                if (request.ResetPolicy == DocumentSeriesResetPolicy.Never)
                {
                    long groupCandidate = await _documentSeriesRepository
                        .GetNextContinuousSequenceAsync(uow, current.DocumentType, cancellationToken)
                        .ConfigureAwait(false);
                    targetEffectiveCandidate = Math.Max(current.NextNumber, groupCandidate);
                }
                else
                {
                    targetEffectiveCandidate = current.NextNumber;
                }

                string targetFormatted = FormatDocumentNumber(
                    validatedPrefix,
                    targetEffectiveCandidate,
                    request.PaddingLength);

                bool hasCollision = await _documentSeriesRepository
                    .HasIssuedDocumentCollisionAsync(
                        uow,
                        current.DocumentType,
                        current.FinancialYearId,
                        request.ResetPolicy,
                        targetFormatted,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (hasCollision)
                {
                    throw BusinessRuleViolationException.Create("DOC_SERIES_COLLISION", "DOC_SERIES_COLLISION");
                }

                DateTimeOffset nowUtc = _timeProvider.GetUtcNow().ToUniversalTime();
                bool updated = await _documentSeriesRepository
                    .UpdateMetadataAsync(
                        uow,
                        current.SeriesId,
                        validatedPrefix,
                        request.PaddingLength,
                        request.ResetPolicy,
                        nowUtc,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (!updated)
                {
                    throw EntityNotFoundException.Create(
                        EntityTypeDocumentSeries,
                        current.SeriesId.ToString(CultureInfo.InvariantCulture));
                }

                DocumentSeriesRecord updatedRecord = current with
                {
                    Prefix = validatedPrefix,
                    PaddingLength = request.PaddingLength,
                    ResetPolicy = request.ResetPolicy,
                    UpdatedAtUtc = nowUtc
                };

                AuditLogRecord auditEntry = new()
                {
                    EntityType = EntityTypeDocumentSeries,
                    EntityId = current.SeriesId.ToString(CultureInfo.InvariantCulture),
                    Operation = "Update",
                    OccurredAtUtc = nowUtc,
                    PreviousStateJson = SerializeSeriesState(current),
                    NewStateJson = SerializeSeriesState(updatedRecord),
                    Reason = normalizedReason,
                    OperatorId = normalizedOperatorId
                };

                long auditLogId = await _auditLogRepository
                    .AppendAsync(uow, auditEntry, cancellationToken)
                    .ConfigureAwait(false);

                cancellationToken.ThrowIfCancellationRequested();

                state.CommitEntered = true;
                await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
                state.TxState = SeriesTransactionOutcomeState.Committed;

                result = new DocumentSeriesMutationResult(updatedRecord, Changed: true, AuditLogId: auditLogId);
                LogDocumentSeriesMutationSucceeded(
                    _logger,
                    validatedCompanyId,
                    current.SeriesId,
                    updatedRecord.FinancialYearId,
                    updatedRecord.DocumentType,
                    "Update",
                    updatedRecord.ResetPolicy,
                    updatedRecord.IsDefault,
                    updatedRecord.IsActive,
                    auditLogId);
            }
        }
        catch (Exception ex)
        {
            HandleMutationCatch(
                ex,
                uow,
                validatedCompanyId,
                request.SeriesId,
                "Update",
                state,
                cancellationToken);
        }
        finally
        {
            await ExecuteMutationCleanupFinallyAsync(
                    uow,
                    validatedCompanyId,
                    request.SeriesId,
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

    public async Task<DocumentSeriesMutationResult> AdvanceNextNumberAsync(
        AdvanceDocumentSeriesNextNumberRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            throw ApplicationValidationException.Create("DOC_SERIES_REQUEST_REQUIRED", "Request");
        }

        string validatedCompanyId = ValidateCompanyId(request.CompanyId);
        ValidateSeriesId(request.SeriesId);
        ValidateNextNumber(request.NewNextNumber, "NewNextNumber");
        string? normalizedReason = ValidateOptionalAuditMetadata(request.Reason, MaxReasonLength, "Reason");
        string? normalizedOperatorId = ValidateOptionalAuditMetadata(request.OperatorId, MaxOperatorIdLength, "OperatorId");

        IUnitOfWork? uow = null;
        MutationExecutionState state = new();
        DocumentSeriesMutationResult? result = null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            uow = await _unitOfWorkFactory
                .CreateCompanyUnitOfWorkAsync(validatedCompanyId, cancellationToken)
                .ConfigureAwait(false);

            await uow.BeginImmediateAsync(cancellationToken).ConfigureAwait(false);
            state.TxState = SeriesTransactionOutcomeState.Active;

            DocumentSeriesRecord? current = await _documentSeriesRepository
                .GetByIdAsync(uow, request.SeriesId, cancellationToken)
                .ConfigureAwait(false);

            if (current is null)
            {
                throw EntityNotFoundException.Create(
                    EntityTypeDocumentSeries,
                    request.SeriesId.ToString(CultureInfo.InvariantCulture));
            }

            await _financialYearService
                .EnsureOpenAsync(uow, current.FinancialYearId, cancellationToken)
                .ConfigureAwait(false);

            if (!current.IsActive)
            {
                throw BusinessRuleViolationException.Create("DOC_SERIES_RETIRED", "DOC_SERIES_RETIRED");
            }

            if (request.NewNextNumber < current.NextNumber)
            {
                throw BusinessRuleViolationException.Create(
                    "DOC_SERIES_NEXT_NUMBER_DECREASE_FORBIDDEN",
                    "DOC_SERIES_NEXT_NUMBER_DECREASE_FORBIDDEN");
            }

            // DEC-P101C-03 Option A: Enforce Never group continuous floor before updating or accepting no-op.
            if (current.ResetPolicy == DocumentSeriesResetPolicy.Never)
            {
                long groupFloor = await _documentSeriesRepository
                    .GetNextContinuousSequenceAsync(uow, current.DocumentType, cancellationToken)
                    .ConfigureAwait(false);

                if (request.NewNextNumber < groupFloor)
                {
                    throw BusinessRuleViolationException.Create(
                        "DOC_SERIES_NEVER_BELOW_CONTINUOUS_FLOOR",
                        "DOC_SERIES_NEVER_BELOW_CONTINUOUS_FLOOR");
                }
            }

            if (request.NewNextNumber == current.NextNumber)
            {
                // DEC-P101C-03 Option A: Idempotent equal no-op (already meets floor), zero duplicate audit rows.
                state.RollbackAttempted = true;
                await uow.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                state.TxState = SeriesTransactionOutcomeState.RolledBack;
                result = new DocumentSeriesMutationResult(current, Changed: false, AuditLogId: null);
            }
            else
            {
                // DEC-P101C-03 Option A: Pre-update 5-table formatted-number collision check.
                string targetFormatted = FormatDocumentNumber(
                    current.Prefix,
                    request.NewNextNumber,
                    current.PaddingLength);

                bool hasCollision = await _documentSeriesRepository
                    .HasIssuedDocumentCollisionAsync(
                        uow,
                        current.DocumentType,
                        current.FinancialYearId,
                        current.ResetPolicy,
                        targetFormatted,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (hasCollision)
                {
                    throw BusinessRuleViolationException.Create("DOC_SERIES_COLLISION", "DOC_SERIES_COLLISION");
                }

                DateTimeOffset nowUtc = _timeProvider.GetUtcNow().ToUniversalTime();
                bool updated = await _documentSeriesRepository
                    .AdvanceNextNumberAsync(uow, current.SeriesId, request.NewNextNumber, nowUtc, cancellationToken)
                    .ConfigureAwait(false);

                if (!updated)
                {
                    throw EntityNotFoundException.Create(
                        EntityTypeDocumentSeries,
                        current.SeriesId.ToString(CultureInfo.InvariantCulture));
                }

                DocumentSeriesRecord updatedRecord = current with
                {
                    NextNumber = request.NewNextNumber,
                    UpdatedAtUtc = nowUtc
                };

                AuditLogRecord auditEntry = new()
                {
                    EntityType = EntityTypeDocumentSeries,
                    EntityId = current.SeriesId.ToString(CultureInfo.InvariantCulture),
                    Operation = "AdvanceNextNumber",
                    OccurredAtUtc = nowUtc,
                    PreviousStateJson = SerializeSeriesState(current),
                    NewStateJson = SerializeSeriesState(updatedRecord),
                    Reason = normalizedReason,
                    OperatorId = normalizedOperatorId
                };

                long auditLogId = await _auditLogRepository
                    .AppendAsync(uow, auditEntry, cancellationToken)
                    .ConfigureAwait(false);

                cancellationToken.ThrowIfCancellationRequested();

                state.CommitEntered = true;
                await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
                state.TxState = SeriesTransactionOutcomeState.Committed;

                result = new DocumentSeriesMutationResult(updatedRecord, Changed: true, AuditLogId: auditLogId);
                LogDocumentSeriesMutationSucceeded(
                    _logger,
                    validatedCompanyId,
                    current.SeriesId,
                    updatedRecord.FinancialYearId,
                    updatedRecord.DocumentType,
                    "AdvanceNextNumber",
                    updatedRecord.ResetPolicy,
                    updatedRecord.IsDefault,
                    updatedRecord.IsActive,
                    auditLogId);
            }
        }
        catch (Exception ex)
        {
            HandleMutationCatch(
                ex,
                uow,
                validatedCompanyId,
                request.SeriesId,
                "AdvanceNextNumber",
                state,
                cancellationToken);
        }
        finally
        {
            await ExecuteMutationCleanupFinallyAsync(
                    uow,
                    validatedCompanyId,
                    request.SeriesId,
                    "AdvanceNextNumber",
                    state)
                .ConfigureAwait(false);
        }

        if (state.PrimaryPublicException is not null)
        {
            throw state.PrimaryPublicException;
        }

        return result!;
    }

    public async Task<DocumentSeriesMutationResult> SetDefaultAsync(
        SetDefaultDocumentSeriesRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            throw ApplicationValidationException.Create("DOC_SERIES_REQUEST_REQUIRED", "Request");
        }

        string validatedCompanyId = ValidateCompanyId(request.CompanyId);
        ValidateSeriesId(request.SeriesId);
        string? normalizedReason = ValidateOptionalAuditMetadata(request.Reason, MaxReasonLength, "Reason");
        string? normalizedOperatorId = ValidateOptionalAuditMetadata(request.OperatorId, MaxOperatorIdLength, "OperatorId");

        IUnitOfWork? uow = null;
        MutationExecutionState state = new();
        DocumentSeriesMutationResult? result = null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            uow = await _unitOfWorkFactory
                .CreateCompanyUnitOfWorkAsync(validatedCompanyId, cancellationToken)
                .ConfigureAwait(false);

            await uow.BeginImmediateAsync(cancellationToken).ConfigureAwait(false);
            state.TxState = SeriesTransactionOutcomeState.Active;

            DocumentSeriesRecord? target = await _documentSeriesRepository
                .GetByIdAsync(uow, request.SeriesId, cancellationToken)
                .ConfigureAwait(false);

            if (target is null)
            {
                throw EntityNotFoundException.Create(
                    EntityTypeDocumentSeries,
                    request.SeriesId.ToString(CultureInfo.InvariantCulture));
            }

            await _financialYearService
                .EnsureOpenAsync(uow, target.FinancialYearId, cancellationToken)
                .ConfigureAwait(false);

            if (!target.IsActive)
            {
                throw BusinessRuleViolationException.Create("DOC_SERIES_RETIRED", "DOC_SERIES_RETIRED");
            }

            if (target.IsDefault)
            {
                // Idempotent no-op: zero mutations and zero duplicate audit rows.
                state.RollbackAttempted = true;
                await uow.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                state.TxState = SeriesTransactionOutcomeState.RolledBack;
                result = new DocumentSeriesMutationResult(target, Changed: false, AuditLogId: null);
            }
            else
            {
                DocumentSeriesRecord? previousDefault = await _documentSeriesRepository
                    .GetDefaultAsync(uow, target.FinancialYearId, target.DocumentType, cancellationToken)
                    .ConfigureAwait(false);

                DateTimeOffset nowUtc = _timeProvider.GetUtcNow().ToUniversalTime();
                bool updated = await _documentSeriesRepository
                    .SetDefaultAsync(uow, target.SeriesId, nowUtc, cancellationToken)
                    .ConfigureAwait(false);

                if (!updated)
                {
                    throw EntityNotFoundException.Create(
                        EntityTypeDocumentSeries,
                        target.SeriesId.ToString(CultureInfo.InvariantCulture));
                }

                DocumentSeriesRecord updatedRecord = target with
                {
                    IsDefault = true,
                    UpdatedAtUtc = nowUtc
                };

                AuditLogRecord auditEntry = new()
                {
                    EntityType = EntityTypeDocumentSeries,
                    EntityId = target.SeriesId.ToString(CultureInfo.InvariantCulture),
                    Operation = "SetDefault",
                    OccurredAtUtc = nowUtc,
                    PreviousStateJson = SerializeSetDefaultAuditState(target, previousDefault?.SeriesId),
                    NewStateJson = SerializeSetDefaultAuditState(updatedRecord, previousDefault?.SeriesId),
                    Reason = normalizedReason,
                    OperatorId = normalizedOperatorId
                };

                long auditLogId = await _auditLogRepository
                    .AppendAsync(uow, auditEntry, cancellationToken)
                    .ConfigureAwait(false);

                cancellationToken.ThrowIfCancellationRequested();

                state.CommitEntered = true;
                await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
                state.TxState = SeriesTransactionOutcomeState.Committed;

                result = new DocumentSeriesMutationResult(updatedRecord, Changed: true, AuditLogId: auditLogId);
                LogDocumentSeriesMutationSucceeded(
                    _logger,
                    validatedCompanyId,
                    target.SeriesId,
                    updatedRecord.FinancialYearId,
                    updatedRecord.DocumentType,
                    "SetDefault",
                    updatedRecord.ResetPolicy,
                    updatedRecord.IsDefault,
                    updatedRecord.IsActive,
                    auditLogId);
            }
        }
        catch (Exception ex)
        {
            HandleMutationCatch(
                ex,
                uow,
                validatedCompanyId,
                request.SeriesId,
                "SetDefault",
                state,
                cancellationToken);
        }
        finally
        {
            await ExecuteMutationCleanupFinallyAsync(
                    uow,
                    validatedCompanyId,
                    request.SeriesId,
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

    public async Task<DocumentSeriesMutationResult> RetireAsync(
        RetireDocumentSeriesRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            throw ApplicationValidationException.Create("DOC_SERIES_REQUEST_REQUIRED", "Request");
        }

        string validatedCompanyId = ValidateCompanyId(request.CompanyId);
        ValidateSeriesId(request.SeriesId);
        string? normalizedReason = ValidateOptionalAuditMetadata(request.Reason, MaxReasonLength, "Reason");
        string? normalizedOperatorId = ValidateOptionalAuditMetadata(request.OperatorId, MaxOperatorIdLength, "OperatorId");

        IUnitOfWork? uow = null;
        MutationExecutionState state = new();
        DocumentSeriesMutationResult? result = null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            uow = await _unitOfWorkFactory
                .CreateCompanyUnitOfWorkAsync(validatedCompanyId, cancellationToken)
                .ConfigureAwait(false);

            await uow.BeginImmediateAsync(cancellationToken).ConfigureAwait(false);
            state.TxState = SeriesTransactionOutcomeState.Active;

            DocumentSeriesRecord? target = await _documentSeriesRepository
                .GetByIdAsync(uow, request.SeriesId, cancellationToken)
                .ConfigureAwait(false);

            if (target is null)
            {
                throw EntityNotFoundException.Create(
                    EntityTypeDocumentSeries,
                    request.SeriesId.ToString(CultureInfo.InvariantCulture));
            }

            await _financialYearService
                .EnsureOpenAsync(uow, target.FinancialYearId, cancellationToken)
                .ConfigureAwait(false);

            if (!target.IsActive)
            {
                // Already retired (in an Open FY): idempotent no-op, zero duplicate audit rows.
                state.RollbackAttempted = true;
                await uow.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                state.TxState = SeriesTransactionOutcomeState.RolledBack;
                result = new DocumentSeriesMutationResult(target, Changed: false, AuditLogId: null);
            }
            else
            {
                DateTimeOffset nowUtc = _timeProvider.GetUtcNow().ToUniversalTime();
                bool retired = await _documentSeriesRepository
                    .RetireAsync(uow, target.SeriesId, nowUtc, cancellationToken)
                    .ConfigureAwait(false);

                if (!retired)
                {
                    state.RollbackAttempted = true;
                    await uow.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                    state.TxState = SeriesTransactionOutcomeState.RolledBack;
                    result = new DocumentSeriesMutationResult(target, Changed: false, AuditLogId: null);
                }
                else
                {
                    DocumentSeriesRecord retiredRecord = target with
                    {
                        IsActive = false,
                        IsDefault = false,
                        UpdatedAtUtc = nowUtc
                    };

                    AuditLogRecord auditEntry = new()
                    {
                        EntityType = EntityTypeDocumentSeries,
                        EntityId = target.SeriesId.ToString(CultureInfo.InvariantCulture),
                        Operation = "Retire",
                        OccurredAtUtc = nowUtc,
                        PreviousStateJson = SerializeSeriesState(target),
                        NewStateJson = SerializeSeriesState(retiredRecord),
                        Reason = normalizedReason,
                        OperatorId = normalizedOperatorId
                    };

                    long auditLogId = await _auditLogRepository
                        .AppendAsync(uow, auditEntry, cancellationToken)
                        .ConfigureAwait(false);

                    cancellationToken.ThrowIfCancellationRequested();

                    state.CommitEntered = true;
                    await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
                    state.TxState = SeriesTransactionOutcomeState.Committed;

                    result = new DocumentSeriesMutationResult(retiredRecord, Changed: true, AuditLogId: auditLogId);
                    LogDocumentSeriesMutationSucceeded(
                        _logger,
                        validatedCompanyId,
                        target.SeriesId,
                        retiredRecord.FinancialYearId,
                        retiredRecord.DocumentType,
                        "Retire",
                        retiredRecord.ResetPolicy,
                        retiredRecord.IsDefault,
                        retiredRecord.IsActive,
                        auditLogId);
                }
            }
        }
        catch (Exception ex)
        {
            HandleMutationCatch(
                ex,
                uow,
                validatedCompanyId,
                request.SeriesId,
                "Retire",
                state,
                cancellationToken);
        }
        finally
        {
            await ExecuteMutationCleanupFinallyAsync(
                    uow,
                    validatedCompanyId,
                    request.SeriesId,
                    "Retire",
                    state)
                .ConfigureAwait(false);
        }

        if (state.PrimaryPublicException is not null)
        {
            throw state.PrimaryPublicException;
        }

        return result!;
    }

    public async Task<DocumentSeriesDeleteResult> DeleteIfUnusedAsync(
        DeleteDocumentSeriesRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            throw ApplicationValidationException.Create("DOC_SERIES_REQUEST_REQUIRED", "Request");
        }

        string validatedCompanyId = ValidateCompanyId(request.CompanyId);
        ValidateSeriesId(request.SeriesId);
        string? normalizedReason = ValidateOptionalAuditMetadata(request.Reason, MaxReasonLength, "Reason");
        string? normalizedOperatorId = ValidateOptionalAuditMetadata(request.OperatorId, MaxOperatorIdLength, "OperatorId");

        IUnitOfWork? uow = null;
        MutationExecutionState state = new();
        DocumentSeriesDeleteResult? result = null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            uow = await _unitOfWorkFactory
                .CreateCompanyUnitOfWorkAsync(validatedCompanyId, cancellationToken)
                .ConfigureAwait(false);

            await uow.BeginImmediateAsync(cancellationToken).ConfigureAwait(false);
            state.TxState = SeriesTransactionOutcomeState.Active;

            DocumentSeriesRecord? target = await _documentSeriesRepository
                .GetByIdAsync(uow, request.SeriesId, cancellationToken)
                .ConfigureAwait(false);

            if (target is null)
            {
                throw EntityNotFoundException.Create(
                    EntityTypeDocumentSeries,
                    request.SeriesId.ToString(CultureInfo.InvariantCulture));
            }

            await _financialYearService
                .EnsureOpenAsync(uow, target.FinancialYearId, cancellationToken)
                .ConfigureAwait(false);

            // Independent physical-deletion evaluation using factual repository evidence (DEC-P101C-05 Option A).
            DocumentSeriesUsageSummaryRecord? usage = await _documentSeriesRepository
                .GetUsageSummaryAsync(uow, target.SeriesId, cancellationToken)
                .ConfigureAwait(false);

            if (usage is null)
            {
                throw EntityNotFoundException.Create(
                    EntityTypeDocumentSeries,
                    target.SeriesId.ToString(CultureInfo.InvariantCulture));
            }

            ThrowIfSeriesCannotDeleteOrChangePolicy(usage);

            bool deleted = await _documentSeriesRepository
                .DeleteIfUnusedAsync(uow, target.SeriesId, cancellationToken)
                .ConfigureAwait(false);

            if (!deleted)
            {
                throw EntityNotFoundException.Create(
                    EntityTypeDocumentSeries,
                    target.SeriesId.ToString(CultureInfo.InvariantCulture));
            }

            DateTimeOffset nowUtc = _timeProvider.GetUtcNow().ToUniversalTime();
            AuditLogRecord auditEntry = new()
            {
                EntityType = EntityTypeDocumentSeries,
                EntityId = target.SeriesId.ToString(CultureInfo.InvariantCulture),
                Operation = "Delete",
                OccurredAtUtc = nowUtc,
                PreviousStateJson = SerializeSeriesState(target),
                NewStateJson = null,
                Reason = normalizedReason,
                OperatorId = normalizedOperatorId
            };

            long auditLogId = await _auditLogRepository
                .AppendAsync(uow, auditEntry, cancellationToken)
                .ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();

            state.CommitEntered = true;
            await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
            state.TxState = SeriesTransactionOutcomeState.Committed;

            result = new DocumentSeriesDeleteResult(Deleted: true, AuditLogId: auditLogId);
            LogDocumentSeriesMutationSucceeded(
                _logger,
                validatedCompanyId,
                target.SeriesId,
                target.FinancialYearId,
                target.DocumentType,
                "Delete",
                target.ResetPolicy,
                isDefault: false,
                isActive: false,
                auditLogId);
        }
        catch (Exception ex)
        {
            HandleMutationCatch(
                ex,
                uow,
                validatedCompanyId,
                request.SeriesId,
                "Delete",
                state,
                cancellationToken);
        }
        finally
        {
            await ExecuteMutationCleanupFinallyAsync(
                    uow,
                    validatedCompanyId,
                    request.SeriesId,
                    "Delete",
                    state)
                .ConfigureAwait(false);
        }

        if (state.PrimaryPublicException is not null)
        {
            throw state.PrimaryPublicException;
        }

        return result!;
    }

    public async Task<AllocatedDocumentNumberRecord> AllocateNextNumberAsync(
        IUnitOfWork unitOfWork,
        long seriesId,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(unitOfWork);
        ValidateSeriesId(seriesId);
        string safeCompanyId = ResolveSafeCompanyIdForLog(unitOfWork.CompanyId);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            // DEC-P101C-01 Option A: Strictly caller-owned IUnitOfWork; never begin, commit, rollback, or dispose.
            DocumentSeriesRecord? selected = await _documentSeriesRepository
                .GetByIdAsync(unitOfWork, seriesId, cancellationToken)
                .ConfigureAwait(false);

            if (selected is null)
            {
                throw EntityNotFoundException.Create(
                    EntityTypeDocumentSeries,
                    seriesId.ToString(CultureInfo.InvariantCulture));
            }

            await _financialYearService
                .EnsureOpenAsync(unitOfWork, selected.FinancialYearId, cancellationToken)
                .ConfigureAwait(false);

            return await AllocateLoadedSeriesAsync(unitOfWork, selected, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, cancellationToken);
            LogPrimaryFailureSafe(safeCompanyId, seriesId, "AllocateNextNumber", primaryOutcome, SeriesTransactionOutcomeState.Active, sanitized, ex);
            throw sanitized;
        }
    }

    public async Task<AllocatedDocumentNumberRecord> AllocateNextDefaultNumberAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        DocumentSeriesType documentType,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(unitOfWork);
        ValidateFinancialYearId(financialYearId);
        ValidateDocumentSeriesType(documentType);
        string safeCompanyId = ResolveSafeCompanyIdForLog(unitOfWork.CompanyId);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            // DEC-P101C-01 Option A & DEC-P10-06 Option A: Strictly caller-owned IUnitOfWork + Open FY verification.
            await _financialYearService
                .EnsureOpenAsync(unitOfWork, financialYearId, cancellationToken)
                .ConfigureAwait(false);

            DocumentSeriesRecord? defaultSeries = await _documentSeriesRepository
                .GetDefaultAsync(unitOfWork, financialYearId, documentType, cancellationToken)
                .ConfigureAwait(false);

            if (defaultSeries is null)
            {
                throw BusinessRuleViolationException.Create(
                    "DOC_SERIES_DEFAULT_NOT_FOUND",
                    "DOC_SERIES_DEFAULT_NOT_FOUND");
            }

            return await AllocateLoadedSeriesAsync(unitOfWork, defaultSeries, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, cancellationToken);
            LogPrimaryFailureSafe(safeCompanyId, 0L, "AllocateNextDefaultNumber", primaryOutcome, SeriesTransactionOutcomeState.Active, sanitized, ex);
            throw sanitized;
        }
    }

    private async Task<AllocatedDocumentNumberRecord> AllocateLoadedSeriesAsync(
        IUnitOfWork unitOfWork,
        DocumentSeriesRecord selected,
        CancellationToken cancellationToken)
    {
        if (!selected.IsActive)
        {
            throw BusinessRuleViolationException.Create("DOC_SERIES_RETIRED", "DOC_SERIES_RETIRED");
        }

        long effectiveCandidate;
        if (selected.ResetPolicy == DocumentSeriesResetPolicy.Never)
        {
            long groupCandidate = await _documentSeriesRepository
                .GetNextContinuousSequenceAsync(unitOfWork, selected.DocumentType, cancellationToken)
                .ConfigureAwait(false);
            effectiveCandidate = Math.Max(selected.NextNumber, groupCandidate);
        }
        else
        {
            effectiveCandidate = selected.NextNumber;
        }

        if (effectiveCandidate == long.MaxValue || selected.AllocatedCount == long.MaxValue)
        {
            throw BusinessRuleViolationException.Create("DOC_SERIES_OVERFLOW", "DOC_SERIES_OVERFLOW");
        }

        string candidateFormatted = FormatDocumentNumber(
            selected.Prefix,
            effectiveCandidate,
            selected.PaddingLength);

        bool hasCollision = await _documentSeriesRepository
            .HasIssuedDocumentCollisionAsync(
                unitOfWork,
                selected.DocumentType,
                selected.FinancialYearId,
                selected.ResetPolicy,
                candidateFormatted,
                cancellationToken)
            .ConfigureAwait(false);

        if (hasCollision)
        {
            throw BusinessRuleViolationException.Create("DOC_SERIES_COLLISION", "DOC_SERIES_COLLISION");
        }

        DateTimeOffset nowUtc = _timeProvider.GetUtcNow().ToUniversalTime();
        AllocatedDocumentNumberRecord? allocated = await _documentSeriesRepository
            .AllocateNextNumberAsync(unitOfWork, selected.SeriesId, nowUtc, cancellationToken)
            .ConfigureAwait(false);

        if (allocated is null)
        {
            throw EntityNotFoundException.Create(
                EntityTypeDocumentSeries,
                selected.SeriesId.ToString(CultureInfo.InvariantCulture));
        }

        return allocated;
    }

    private static void ThrowIfSeriesCannotDeleteOrChangePolicy(DocumentSeriesUsageSummaryRecord usage)
    {
        if (usage.AllocatedCount > 0L)
        {
            throw BusinessRuleViolationException.Create(
                "DOC_SERIES_IN_USE_RETIRE_REQUIRED",
                "DOC_SERIES_IN_USE_RETIRE_REQUIRED");
        }

        if (usage.HasHistoricalOrIndeterminateUsage)
        {
            throw BusinessRuleViolationException.Create(
                "DOC_SERIES_HISTORICAL_USAGE_RETIRE_REQUIRED",
                "DOC_SERIES_HISTORICAL_USAGE_RETIRE_REQUIRED");
        }

        if (usage.HasNeverReservationAboveSiblings)
        {
            throw BusinessRuleViolationException.Create(
                "DOC_SERIES_NEVER_RESERVATION_RETIRE_REQUIRED",
                "DOC_SERIES_NEVER_RESERVATION_RETIRE_REQUIRED");
        }
    }

    private void HandleMutationCatch(
        Exception ex,
        IUnitOfWork? uow,
        string companyId,
        long seriesId,
        string operation,
        MutationExecutionState state,
        CancellationToken cancellationToken)
    {
        if (!state.CommitEntered)
        {
            state.RollbackPermitted = state.TxState == SeriesTransactionOutcomeState.Active;
            (state.PrimaryOutcome, state.PrimaryPublicException) = ClassifyAndSanitizePreCommitFailure(ex, cancellationToken);
            LogPrimaryFailureSafe(companyId, seriesId, operation, state.PrimaryOutcome, state.TxState, state.PrimaryPublicException, ex);
            return;
        }

        // CommitAsync was entered and threw (DEC-P101A-06 Option B: inspect LastTransactionOutcome).
        UnitOfWorkTransactionOutcome uowOutcome = uow?.LastTransactionOutcome ?? UnitOfWorkTransactionOutcome.CommitUncertain;

        if (uowOutcome == UnitOfWorkTransactionOutcome.PreCommitCanceled && ex is OperationCanceledException oce)
        {
            state.RollbackPermitted = true;
            state.PrimaryOutcome = "Canceled";
            state.PrimaryPublicException = CreateSanitizedCancellation(oce, cancellationToken);
            LogPrimaryFailureSafe(companyId, seriesId, operation, state.PrimaryOutcome, state.TxState, state.PrimaryPublicException, ex);
            return;
        }

        if (uowOutcome == UnitOfWorkTransactionOutcome.Committed)
        {
            state.RollbackPermitted = false;
            state.TxState = SeriesTransactionOutcomeState.Committed;
            state.PrimaryOutcome = "CommittedPostCommitFailure";
            bool isLockFailure = ContainsExceptionType<WorkspaceLockUnavailableException>(ex);
            state.PrimaryPublicException = isLockFailure
                ? ApplicationServiceException.FromCode("DOC_SERIES_COMMITTED_WORKSPACE_LOCK_RELEASE_FAILED")
                : ApplicationServiceException.FromCode("DOC_SERIES_COMMITTED_DISPOSAL_FAILED");
            LogDisposalFailedSafe(companyId, seriesId, operation, state.PrimaryOutcome, state.TxState, ex);
            return;
        }

        // CommitUncertain / CommitAttempted / unprovable outcome: fail closed as Unknown, 0 explicit rollbacks, 0 retries.
        state.RollbackPermitted = false;
        state.TxState = SeriesTransactionOutcomeState.Unknown;
        state.PrimaryOutcome = "CommitUncertain";
        LogCommitFailedSafe(companyId, seriesId, operation, ex);
        state.PrimaryPublicException = ApplicationServiceException.FromCode("DOC_SERIES_TRANSACTION_OUTCOME_UNKNOWN");
    }

    private async Task ExecuteMutationCleanupFinallyAsync(
        IUnitOfWork? uow,
        string companyId,
        long seriesId,
        string operation,
        MutationExecutionState state)
    {
        if (uow is not null && state.RollbackPermitted && !state.RollbackAttempted && uow.HasActiveTransaction)
        {
            state.RollbackAttempted = true;
            try
            {
                await uow.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                state.TxState = SeriesTransactionOutcomeState.RolledBack;
            }
            catch (Exception rollbackEx)
            {
                state.TxState = uow.LastTransactionOutcome == UnitOfWorkTransactionOutcome.RolledBack
                    ? SeriesTransactionOutcomeState.RolledBack
                    : SeriesTransactionOutcomeState.Unknown;

                LogRollbackFailedSafe(companyId, seriesId, operation, state.PrimaryOutcome, state.TxState, rollbackEx);
            }
        }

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

                if (state.TxState == SeriesTransactionOutcomeState.Active)
                {
                    state.TxState = SeriesTransactionOutcomeState.Unknown;
                }

                if (isLockReleaseFailure)
                {
                    LogWorkspaceLockReleaseFailedSafe(companyId, seriesId, operation, state.PrimaryOutcome, state.TxState, disposeEx);
                }
                else
                {
                    LogDisposalFailedSafe(companyId, seriesId, operation, state.PrimaryOutcome, state.TxState, disposeEx);
                }

                if (state.PrimaryPublicException is null)
                {
                    if (state.TxState == SeriesTransactionOutcomeState.Committed)
                    {
                        state.PrimaryPublicException = isLockReleaseFailure
                            ? ApplicationServiceException.FromCode("DOC_SERIES_COMMITTED_WORKSPACE_LOCK_RELEASE_FAILED")
                            : ApplicationServiceException.FromCode("DOC_SERIES_COMMITTED_DISPOSAL_FAILED");
                    }
                    else
                    {
                        state.PrimaryPublicException = isLockReleaseFailure
                            ? ApplicationServiceException.FromCode("DOC_SERIES_WORKSPACE_LOCK_RELEASE_FAILED")
                            : ApplicationServiceException.FromCode("DOC_SERIES_OPERATION_FAILED");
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
                return ("PersistenceError", SanitizePersistenceException(persistence));
            }

            return ("UnexpectedError", ApplicationServiceException.FromCode("DOC_SERIES_OPERATION_FAILED"));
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
            return ("PersistenceError", SanitizePersistenceException(persistenceEx));
        }

        if (ex is WorkspaceLockUnavailableException)
        {
            return ("PersistenceError", new WorkspaceLockUnavailableException(SanitizedLockUnavailableMessage));
        }

        if (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return ("StorageIoError", ApplicationServiceException.FromCode("DOC_SERIES_STORAGE_IO_FAILED"));
        }

        if (ex is JsonException or EncoderFallbackException)
        {
            return ("ApplicationError", ApplicationServiceException.FromCode("AUDIT_JSON_MALFORMED"));
        }

        return ("UnexpectedError", ApplicationServiceException.FromCode("DOC_SERIES_OPERATION_FAILED"));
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
            : "DOC_SERIES_OPERATION_FAILED";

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
        string safeOp = SanitizeSafeToken(ex.OperationName) ?? "DocumentSeries";
        return ex switch
        {
            PersistenceBusyException => new PersistenceBusyException(
                "SQLite database is temporarily busy or locked during the document series operation.",
                ex.DatabaseKind,
                safeOp,
                ex.SqliteErrorCode,
                ex.SqliteExtendedErrorCode),

            PersistenceReadOnlyException => new PersistenceReadOnlyException(
                "Write operation rejected by read-only SQLite connection or storage during the document series operation.",
                ex.DatabaseKind,
                safeOp,
                ex.SqliteErrorCode,
                ex.SqliteExtendedErrorCode),

            PersistenceCorruptionException => new PersistenceCorruptionException(
                "SQLite storage corruption or I/O failure detected during the document series operation.",
                ex.DatabaseKind,
                safeOp,
                ex.SqliteErrorCode,
                ex.SqliteExtendedErrorCode),

            PersistenceConstraintViolationException cve => new PersistenceConstraintViolationException(
                cve.ViolationKind,
                SanitizeCanonicalTriggerCode(cve.TriggerCode),
                "A database constraint rejected the document series operation.",
                cve.DatabaseKind,
                safeOp,
                cve.SqliteErrorCode,
                cve.SqliteExtendedErrorCode),

            DatabaseNotReadyException dnre => new DatabaseNotReadyException(
                dnre.DatabaseKind ?? DatabaseKind.Company,
                dnre.CurrentSchemaVersion,
                dnre.ExpectedSchemaVersion,
                "The target company database is not ready for the requested document series operation.",
                safeOp),

            _ => new PersistenceException(
                "A database persistence error occurred during the document series operation.",
                ex.DatabaseKind,
                safeOp,
                ex.SqliteErrorCode,
                ex.SqliteExtendedErrorCode,
                ex.IsTransient)
        };
    }

    private static string SerializeSeriesState(DocumentSeriesRecord record) =>
        AuditPayloadSerializer.Serialize(BuildSeriesStateDictionary(record));

    private static string SerializeSetDefaultAuditState(DocumentSeriesRecord record, long? previousDefaultSeriesId)
    {
        Dictionary<string, object?> payload = BuildSeriesStateDictionary(record);
        payload["previousDefaultSeriesId"] = previousDefaultSeriesId;
        return AuditPayloadSerializer.Serialize(payload);
    }

    private static Dictionary<string, object?> BuildSeriesStateDictionary(DocumentSeriesRecord record) =>
        new(StringComparer.Ordinal)
        {
            ["allocatedCount"] = record.AllocatedCount,
            ["createdAtUtc"] = record.CreatedAtUtc,
            ["documentType"] = record.DocumentType,
            ["financialYearId"] = record.FinancialYearId,
            ["isActive"] = record.IsActive,
            ["isDefault"] = record.IsDefault,
            ["nextNumber"] = record.NextNumber,
            ["paddingLength"] = record.PaddingLength,
            ["prefix"] = record.Prefix,
            ["resetPolicy"] = record.ResetPolicy,
            ["seriesId"] = record.SeriesId,
            ["updatedAtUtc"] = record.UpdatedAtUtc
        };

    private static string FormatDocumentNumber(string prefix, long sequenceNumber, int paddingLength)
    {
        string formattedSequence = paddingLength == 0
            ? sequenceNumber.ToString(CultureInfo.InvariantCulture)
            : sequenceNumber.ToString("D" + paddingLength.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

        return string.Concat(prefix, formattedSequence);
    }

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

    private static void ValidateSeriesId(long seriesId)
    {
        if (seriesId <= 0L)
        {
            throw ApplicationValidationException.Create("DOC_SERIES_ID_INVALID", "SeriesId");
        }
    }

    private static void ValidateFinancialYearId(long financialYearId)
    {
        if (financialYearId <= 0L)
        {
            throw ApplicationValidationException.Create("FY_ID_INVALID", "FinancialYearId");
        }
    }

    private static void ValidateDocumentSeriesType(DocumentSeriesType documentType)
    {
        if (!Enum.IsDefined(documentType))
        {
            throw ApplicationValidationException.Create("DOC_SERIES_TYPE_INVALID", "DocumentType");
        }
    }

    private static void ValidateResetPolicy(DocumentSeriesResetPolicy resetPolicy)
    {
        if (!Enum.IsDefined(resetPolicy))
        {
            throw ApplicationValidationException.Create("DOC_SERIES_RESET_POLICY_INVALID", "ResetPolicy");
        }
    }

    private static void ValidatePaddingLength(int paddingLength)
    {
        if (paddingLength < MinPaddingLength || paddingLength > MaxPaddingLength)
        {
            throw ApplicationValidationException.Create("DOC_SERIES_PADDING_INVALID", "PaddingLength");
        }
    }

    private static void ValidateNextNumber(long nextNumber, string fieldName)
    {
        if (nextNumber < 1L)
        {
            throw ApplicationValidationException.Create("DOC_SERIES_NEXT_NUMBER_INVALID", fieldName);
        }
    }

    /// <summary>
    /// Enforces <c>DEC-P101C-02</c> Option A technical prefix hygiene: permits empty prefix (<c>""</c>),
    /// preserves exact ordinal case without silent trimming, rejects <c>null</c>, control characters,
    /// unpaired UTF-16 surrogates, leading/trailing whitespace, and lengths exceeding 32 characters.
    /// Does NOT claim GST Rule 46 statutory compliance (<c>TAX-GATE-01</c> remains OPEN).
    /// </summary>
    private static string ValidatePrefix(string? prefix)
    {
        if (prefix is null)
        {
            throw ApplicationValidationException.Create("DOC_SERIES_PREFIX_INVALID", "Prefix");
        }

        if (prefix.Length == 0)
        {
            return prefix;
        }

        try
        {
            AuditPayloadSerializer.ValidateUtf16Surrogates(prefix);
        }
        catch (ApplicationValidationException)
        {
            throw ApplicationValidationException.Create("DOC_SERIES_PREFIX_INVALID", "Prefix");
        }

        if (char.IsWhiteSpace(prefix[0]) || char.IsWhiteSpace(prefix[^1]))
        {
            throw ApplicationValidationException.Create("DOC_SERIES_PREFIX_INVALID", "Prefix");
        }

        for (int i = 0; i < prefix.Length; i++)
        {
            if (char.IsControl(prefix[i]))
            {
                throw ApplicationValidationException.Create("DOC_SERIES_PREFIX_INVALID", "Prefix");
            }
        }

        if (prefix.Length > MaxPrefixLength)
        {
            throw ApplicationValidationException.Create("DOC_SERIES_PREFIX_TOO_LONG", "Prefix");
        }

        return prefix;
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

    private static string? SanitizeCanonicalTriggerCode(string? triggerCode) =>
        triggerCode is not null && CanonicalTriggerCodeRegex().IsMatch(triggerCode)
            ? triggerCode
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
        long seriesId,
        string operation,
        string primaryOutcome,
        SeriesTransactionOutcomeState txState,
        Exception sanitizedPublicEx,
        Exception rawEx)
    {
        string errorCode = sanitizedPublicEx is ApplicationServiceException appEx ? appEx.ErrorCode : "NONE";
        PersistenceException? pe = sanitizedPublicEx as PersistenceException ?? rawEx as PersistenceException;
        string dbKind = pe?.DatabaseKind?.ToString() ?? "Company";
        int? sqliteCode = pe?.SqliteErrorCode;
        string triggerCode = (pe as PersistenceConstraintViolationException)?.TriggerCode ?? "NONE";

        LogDocumentSeriesOperationFailed(
            _logger,
            companyId,
            seriesId,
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

    private void LogCommitFailedSafe(string companyId, long seriesId, string operation, Exception ex)
    {
        PersistenceException? pe = ex as PersistenceException;
        LogDocumentSeriesCommitFailed(
            _logger,
            companyId,
            seriesId,
            operation,
            ex.GetType().Name,
            pe?.DatabaseKind?.ToString() ?? "Company",
            pe?.SqliteErrorCode ?? 0,
            ex.HResult);
    }

    private void LogRollbackFailedSafe(
        string companyId,
        long seriesId,
        string operation,
        string primaryOutcome,
        SeriesTransactionOutcomeState txState,
        Exception rollbackEx)
    {
        LogDocumentSeriesRollbackFailed(
            _logger,
            companyId,
            seriesId,
            operation,
            primaryOutcome,
            txState.ToString(),
            rollbackEx.GetType().Name,
            rollbackEx.HResult,
            CountFlattenedFailures(rollbackEx));
    }

    private void LogDisposalFailedSafe(
        string companyId,
        long seriesId,
        string operation,
        string primaryOutcome,
        SeriesTransactionOutcomeState txState,
        Exception disposeEx)
    {
        LogDocumentSeriesDisposalFailed(
            _logger,
            companyId,
            seriesId,
            operation,
            primaryOutcome,
            txState.ToString(),
            disposeEx.GetType().Name,
            disposeEx.HResult,
            CountFlattenedFailures(disposeEx));
    }

    private void LogWorkspaceLockReleaseFailedSafe(
        string companyId,
        long seriesId,
        string operation,
        string primaryOutcome,
        SeriesTransactionOutcomeState txState,
        Exception disposeEx)
    {
        LogDocumentSeriesWorkspaceLockReleaseFailed(
            _logger,
            companyId,
            seriesId,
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
    // and NEVER log raw Prefix, Reason, OperatorId, formatted numbers, SQL text, or filesystem paths.

    [LoggerMessage(
        EventId = 3301,
        Level = LogLevel.Information,
        Message = "Document series mutation committed. CompanyId={CompanyId}, SeriesId={SeriesId}, FinancialYearId={FinancialYearId}, DocumentType={DocumentType}, Operation={Operation}, ResetPolicy={ResetPolicy}, IsDefault={IsDefault}, IsActive={IsActive}, AuditLogId={AuditLogId}")]
    private static partial void LogDocumentSeriesMutationSucceeded(
        ILogger logger,
        string companyId,
        long seriesId,
        long financialYearId,
        DocumentSeriesType documentType,
        string operation,
        DocumentSeriesResetPolicy resetPolicy,
        bool isDefault,
        bool isActive,
        long auditLogId);

    [LoggerMessage(
        EventId = 3302,
        Level = LogLevel.Warning,
        Message = "Document series operation failed. CompanyId={CompanyId}, SeriesId={SeriesId}, Operation={Operation}, PrimaryOutcome={PrimaryOutcome}, TransactionOutcome={TransactionOutcome}, ErrorCode={ErrorCode}, ExceptionType={ExceptionType}, DatabaseKind={DatabaseKind}, SqliteErrorCode={SqliteErrorCode}, TriggerCode={TriggerCode}, HResult={HResult}")]
    private static partial void LogDocumentSeriesOperationFailed(
        ILogger logger,
        string companyId,
        long seriesId,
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
        EventId = 3303,
        Level = LogLevel.Error,
        Message = "Document series commit failed with uncertain outcome. CompanyId={CompanyId}, SeriesId={SeriesId}, Operation={Operation}, Phase=Commit, TransactionOutcome=Unknown, ExceptionType={ExceptionType}, DatabaseKind={DatabaseKind}, SqliteErrorCode={SqliteErrorCode}, HResult={HResult}")]
    private static partial void LogDocumentSeriesCommitFailed(
        ILogger logger,
        string companyId,
        long seriesId,
        string operation,
        string exceptionType,
        string databaseKind,
        int sqliteErrorCode,
        int hResult);

    [LoggerMessage(
        EventId = 3304,
        Level = LogLevel.Error,
        Message = "Document series rollback cleanup failed. CompanyId={CompanyId}, SeriesId={SeriesId}, Operation={Operation}, Phase=Rollback, PrimaryOutcome={PrimaryOutcome}, TransactionOutcome={TransactionOutcome}, CleanupExceptionType={CleanupExceptionType}, CleanupHResult={CleanupHResult}, CleanupFailureCount={CleanupFailureCount}")]
    private static partial void LogDocumentSeriesRollbackFailed(
        ILogger logger,
        string companyId,
        long seriesId,
        string operation,
        string primaryOutcome,
        string transactionOutcome,
        string cleanupExceptionType,
        int cleanupHResult,
        int cleanupFailureCount);

    [LoggerMessage(
        EventId = 3305,
        Level = LogLevel.Error,
        Message = "Document series disposal cleanup failed. CompanyId={CompanyId}, SeriesId={SeriesId}, Operation={Operation}, Phase=Dispose, PrimaryOutcome={PrimaryOutcome}, TransactionOutcome={TransactionOutcome}, CleanupExceptionType={CleanupExceptionType}, CleanupHResult={CleanupHResult}, CleanupFailureCount={CleanupFailureCount}")]
    private static partial void LogDocumentSeriesDisposalFailed(
        ILogger logger,
        string companyId,
        long seriesId,
        string operation,
        string primaryOutcome,
        string transactionOutcome,
        string cleanupExceptionType,
        int cleanupHResult,
        int cleanupFailureCount);

    [LoggerMessage(
        EventId = 3306,
        Level = LogLevel.Critical,
        Message = "Document series workspace-lock release failed. CompanyId={CompanyId}, SeriesId={SeriesId}, Operation={Operation}, Phase=WorkspaceLockRelease, PrimaryOutcome={PrimaryOutcome}, TransactionOutcome={TransactionOutcome}, CleanupExceptionType={CleanupExceptionType}, CleanupHResult={CleanupHResult}, LockAvailabilityDegraded={LockAvailabilityDegraded}")]
    private static partial void LogDocumentSeriesWorkspaceLockReleaseFailed(
        ILogger logger,
        string companyId,
        long seriesId,
        string operation,
        string primaryOutcome,
        string transactionOutcome,
        string cleanupExceptionType,
        int cleanupHResult,
        bool lockAvailabilityDegraded);
}
