using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Application.Abstractions.Services;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Domain.Numeric;
using Microsoft.Extensions.Logging;

namespace LedgerDesk.Application.Services;

/// <summary>
/// Core General Ledger posting, controlled mirror reversal, manual-journal draft lifecycle,
/// and read-only query service (<c>P10.2</c>, locked <c>DEC-P102-01</c> through <c>DEC-P102-09</c> Option A).
/// </summary>
/// <remarks>
/// <para>
/// Implements the 11-step atomic journal posting protocol (<c>ACCT-RULE-02</c>) using exact 10,000-scaled
/// integer <see cref="Money"/> and exact <see cref="decimal"/> accumulation (zero floating-point arithmetic),
/// single-lock Registry <c>Ready &amp;&amp; IsActive</c> verification (<c>DEC-P102-01</c>, <c>DEC-P102-09</c>),
/// payload-verified idempotency prior to document-series allocation (<c>DEC-P102-02</c>),
/// atomic <c>audit_logs</c> recording with truthful <c>SelfAttested</c> (<c>authenticationVerified = false</c>)
/// provenance (<c>DEC-P102-05</c>), and manual <c>try / catch / finally</c> <see cref="IUnitOfWork"/> lifetime
/// management honoring <c>CommitUncertain</c> (<c>DEC-P101A-06</c> Option B) and scalar-only logging.
/// </para>
/// </remarks>
public sealed partial class JournalPostingService : IJournalPostingService
{
    private const string EntityTypeCompany = "Company";
    private const string EntityTypeAccount = "Account";
    private const string EntityTypeParty = "Party";
    private const string EntityTypeDocumentSeries = "DocumentSeries";
    private const string EntityTypeJournalEntry = "JournalEntry";
    private const string AccountSubTypeAccountsReceivable = "AccountsReceivable";
    private const string AccountSubTypeAccountsPayable = "AccountsPayable";
    private const string SelfAttestedIdentitySource = "SelfAttested";
    private const string SanitizedCancellationMessage = "The journal posting operation was canceled.";
    private const string SanitizedLockUnavailableMessage = "Workspace lock is currently unavailable for the requested journal posting operation.";

    private const int MinLinesPerJournal = 2;
    private const int MaxLinesPerJournal = 10_000;
    private const int MaxIdempotencyKeyLength = 128;
    private const int MaxPostingKeyLength = 192;
    private const int MaxExplicitEntryNumberLength = 64;
    private const int MaxNarrationLength = 500;
    private const int MaxOperatorIdLength = 128;
    private const int MaxReasonLength = 500;

    private static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(30);

    private readonly IWorkspaceLock _workspaceLock;
    private readonly ICompanyRegistryRepository _companyRegistryRepository;
    private readonly IUnitOfWorkFactory _unitOfWorkFactory;
    private readonly IJournalEntryRepository _journalEntryRepository;
    private readonly IAccountRepository _accountRepository;
    private readonly IPartyRepository _partyRepository;
    private readonly IFinancialYearService _financialYearService;
    private readonly IDocumentSeriesService _documentSeriesService;
    private readonly IAuditLogRepository _auditLogRepository;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<JournalPostingService> _logger;

    private enum JournalTransactionOutcomeState
    {
        NotStarted = 0,
        Active = 1,
        Committed = 2,
        RolledBack = 3,
        Unknown = 4
    }

    private sealed class MutationExecutionState
    {
        public JournalTransactionOutcomeState TxState { get; set; } = JournalTransactionOutcomeState.NotStarted;

        public Exception? PrimaryPublicException { get; set; }

        public string PrimaryOutcome { get; set; } = "None";

        public bool CommitEntered { get; set; }

        public bool RollbackPermitted { get; set; }

        public bool RollbackAttempted { get; set; }

        public bool DisposalAttempted { get; set; }

        public bool LockReleaseAttempted { get; set; }
    }

    private sealed record NormalizedLineInput(
        long AccountId,
        long? PartyId,
        Money Debit,
        Money Credit,
        string Narration);

    private sealed record NormalizedLinesSummary(
        IReadOnlyList<NormalizedLineInput> Lines,
        Money TotalDebit,
        Money TotalCredit);

    private sealed record StandaloneWriteOutcome<TResult>(
        TResult Result,
        bool ShouldCommit,
        long JournalEntryId,
        long FinancialYearId,
        JournalEntrySourceType SourceType,
        JournalPostingAction PostingAction,
        int LineCount,
        long? AuditLogId);

    public JournalPostingService(
        IWorkspaceLock workspaceLock,
        ICompanyRegistryRepository companyRegistryRepository,
        IUnitOfWorkFactory unitOfWorkFactory,
        IJournalEntryRepository journalEntryRepository,
        IAccountRepository accountRepository,
        IPartyRepository partyRepository,
        IFinancialYearService financialYearService,
        IDocumentSeriesService documentSeriesService,
        IAuditLogRepository auditLogRepository,
        TimeProvider timeProvider,
        ILogger<JournalPostingService> logger)
    {
        _workspaceLock = Guard.NotNull(workspaceLock);
        _companyRegistryRepository = Guard.NotNull(companyRegistryRepository);
        _unitOfWorkFactory = Guard.NotNull(unitOfWorkFactory);
        _journalEntryRepository = Guard.NotNull(journalEntryRepository);
        _accountRepository = Guard.NotNull(accountRepository);
        _partyRepository = Guard.NotNull(partyRepository);
        _financialYearService = Guard.NotNull(financialYearService);
        _documentSeriesService = Guard.NotNull(documentSeriesService);
        _auditLogRepository = Guard.NotNull(auditLogRepository);
        _timeProvider = Guard.NotNull(timeProvider);
        _logger = Guard.NotNull(logger);
    }

    // ========================================================================
    // 1. Standalone Read-Only Query Operations (5 methods)
    // ========================================================================

    public async Task<JournalEntryRecord?> GetByIdAsync(
        string companyId,
        long journalEntryId,
        CancellationToken cancellationToken = default)
    {
        string validatedCompanyId = CompanyIdValidator.Validate(companyId);
        ValidateJournalEntryId(journalEntryId);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await _journalEntryRepository
                .GetByIdAsync(validatedCompanyId, journalEntryId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, 0L, cancellationToken);
            LogPrimaryFailureSafe(validatedCompanyId, journalEntryId, "GetById", primaryOutcome, JournalTransactionOutcomeState.NotStarted, sanitized, ex);
            throw sanitized;
        }
    }

    public async Task<JournalEntryAggregateRecord?> GetAggregateByIdAsync(
        string companyId,
        long journalEntryId,
        CancellationToken cancellationToken = default)
    {
        string validatedCompanyId = CompanyIdValidator.Validate(companyId);
        ValidateJournalEntryId(journalEntryId);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await _journalEntryRepository
                .GetAggregateByIdAsync(validatedCompanyId, journalEntryId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, 0L, cancellationToken);
            LogPrimaryFailureSafe(validatedCompanyId, journalEntryId, "GetAggregateById", primaryOutcome, JournalTransactionOutcomeState.NotStarted, sanitized, ex);
            throw sanitized;
        }
    }

    public async Task<JournalEntryRecord?> GetByPostingKeyAsync(
        string companyId,
        string postingKey,
        CancellationToken cancellationToken = default)
    {
        string validatedCompanyId = CompanyIdValidator.Validate(companyId);
        string normalizedKey = ValidatePostingKey(postingKey);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await _journalEntryRepository
                .GetByPostingKeyAsync(validatedCompanyId, normalizedKey, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, 0L, cancellationToken);
            LogPrimaryFailureSafe(validatedCompanyId, 0L, "GetByPostingKey", primaryOutcome, JournalTransactionOutcomeState.NotStarted, sanitized, ex);
            throw sanitized;
        }
    }

    public async Task<JournalEntryRecord?> GetBySourceActionAsync(
        string companyId,
        JournalEntrySourceType sourceType,
        long sourceId,
        JournalPostingAction postingAction,
        CancellationToken cancellationToken = default)
    {
        string validatedCompanyId = CompanyIdValidator.Validate(companyId);
        ValidateSourceActionQueryParameters(sourceType, sourceId, postingAction);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await _journalEntryRepository
                .GetBySourceActionAsync(validatedCompanyId, sourceType, sourceId, postingAction, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, 0L, cancellationToken);
            LogPrimaryFailureSafe(validatedCompanyId, 0L, "GetBySourceAction", primaryOutcome, JournalTransactionOutcomeState.NotStarted, sanitized, ex);
            throw sanitized;
        }
    }

    public async Task<IReadOnlyList<JournalEntryRecord>> ListByFinancialYearAsync(
        string companyId,
        long financialYearId,
        JournalEntrySourceType? sourceType = null,
        JournalStatus? status = null,
        CancellationToken cancellationToken = default)
    {
        string validatedCompanyId = CompanyIdValidator.Validate(companyId);
        ValidateFinancialYearId(financialYearId);
        ValidateOptionalListFilters(sourceType, status);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await _journalEntryRepository
                .ListByFinancialYearAsync(validatedCompanyId, financialYearId, sourceType, status, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, financialYearId, cancellationToken);
            LogPrimaryFailureSafe(validatedCompanyId, 0L, "ListByFinancialYear", primaryOutcome, JournalTransactionOutcomeState.NotStarted, sanitized, ex);
            throw sanitized;
        }
    }

    // ========================================================================
    // 2. Caller-Owned Transactional Read-Only Query Operations (5 methods)
    // ========================================================================

    public async Task<JournalEntryRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long journalEntryId,
        CancellationToken cancellationToken = default)
    {
        string validatedCompanyId = ValidateCallerOwnedCompanyUnitOfWork(unitOfWork);
        ValidateJournalEntryId(journalEntryId);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await _journalEntryRepository
                .GetByIdAsync(unitOfWork, journalEntryId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, 0L, cancellationToken);
            LogPrimaryFailureSafe(validatedCompanyId, journalEntryId, "GetByIdTx", primaryOutcome, JournalTransactionOutcomeState.Active, sanitized, ex);
            throw sanitized;
        }
    }

    public async Task<JournalEntryAggregateRecord?> GetAggregateByIdAsync(
        IUnitOfWork unitOfWork,
        long journalEntryId,
        CancellationToken cancellationToken = default)
    {
        string validatedCompanyId = ValidateCallerOwnedCompanyUnitOfWork(unitOfWork);
        ValidateJournalEntryId(journalEntryId);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await _journalEntryRepository
                .GetAggregateByIdAsync(unitOfWork, journalEntryId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, 0L, cancellationToken);
            LogPrimaryFailureSafe(validatedCompanyId, journalEntryId, "GetAggregateByIdTx", primaryOutcome, JournalTransactionOutcomeState.Active, sanitized, ex);
            throw sanitized;
        }
    }

    public async Task<JournalEntryRecord?> GetByPostingKeyAsync(
        IUnitOfWork unitOfWork,
        string postingKey,
        CancellationToken cancellationToken = default)
    {
        string validatedCompanyId = ValidateCallerOwnedCompanyUnitOfWork(unitOfWork);
        string normalizedKey = ValidatePostingKey(postingKey);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await _journalEntryRepository
                .GetByPostingKeyAsync(unitOfWork, normalizedKey, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, 0L, cancellationToken);
            LogPrimaryFailureSafe(validatedCompanyId, 0L, "GetByPostingKeyTx", primaryOutcome, JournalTransactionOutcomeState.Active, sanitized, ex);
            throw sanitized;
        }
    }

    public async Task<JournalEntryRecord?> GetBySourceActionAsync(
        IUnitOfWork unitOfWork,
        JournalEntrySourceType sourceType,
        long sourceId,
        JournalPostingAction postingAction,
        CancellationToken cancellationToken = default)
    {
        string validatedCompanyId = ValidateCallerOwnedCompanyUnitOfWork(unitOfWork);
        ValidateSourceActionQueryParameters(sourceType, sourceId, postingAction);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await _journalEntryRepository
                .GetBySourceActionAsync(unitOfWork, sourceType, sourceId, postingAction, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, 0L, cancellationToken);
            LogPrimaryFailureSafe(validatedCompanyId, 0L, "GetBySourceActionTx", primaryOutcome, JournalTransactionOutcomeState.Active, sanitized, ex);
            throw sanitized;
        }
    }

    public async Task<IReadOnlyList<JournalEntryRecord>> ListByFinancialYearAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        JournalEntrySourceType? sourceType = null,
        JournalStatus? status = null,
        CancellationToken cancellationToken = default)
    {
        string validatedCompanyId = ValidateCallerOwnedCompanyUnitOfWork(unitOfWork);
        ValidateFinancialYearId(financialYearId);
        ValidateOptionalListFilters(sourceType, status);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await _journalEntryRepository
                .ListByFinancialYearAsync(unitOfWork, financialYearId, sourceType, status, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, financialYearId, cancellationToken);
            LogPrimaryFailureSafe(validatedCompanyId, 0L, "ListByFinancialYearTx", primaryOutcome, JournalTransactionOutcomeState.Active, sanitized, ex);
            throw sanitized;
        }
    }

    // ========================================================================
    // 3. Standalone Posting & Controlled Reversal Operations (2 methods)
    // ========================================================================

    public Task<JournalPostingResult> PostManualJournalAsync(
        PostManualJournalRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            throw ApplicationValidationException.Create("JRN_REQUEST_REQUIRED", "Request");
        }

        string validatedCompanyId = CompanyIdValidator.Validate(request.CompanyId);
        string normalizedIdempotencyKey = ValidateIdempotencyKey(request.IdempotencyKey, "IdempotencyKey");
        ValidateFinancialYearId(request.FinancialYearId);
        ValidateOptionalDocumentSeriesId(request.DocumentSeriesId);
        string normalizedNarration = ValidateNarration(request.Narration, "Narration");
        NormalizedLinesSummary normalizedLines = ValidateAndNormalizeLines(request.Lines);
        string normalizedOperatorId = ValidateRequiredOperatorId(request.OperatorId);
        string normalizedReason = ValidateRequiredReason(request.Reason);

        string postingKey = BuildManualPostingKey(normalizedIdempotencyKey);

        return ExecuteStandaloneWriteAsync(
            validatedCompanyId,
            request.FinancialYearId,
            "PostManualJournal",
            async (uow, ct) =>
            {
                JournalPostingResult result = await ExecutePostCoreAsync(
                    uow,
                    request.FinancialYearId,
                    request.EntryDate,
                    JournalEntrySourceType.ManualJournal,
                    sourceId: null,
                    postingKey,
                    explicitEntryNumber: null,
                    request.DocumentSeriesId,
                    normalizedNarration,
                    normalizedLines,
                    normalizedOperatorId,
                    normalizedReason,
                    ct).ConfigureAwait(false);

                return new StandaloneWriteOutcome<JournalPostingResult>(
                    result,
                    ShouldCommit: result.Outcome == JournalPostingOutcome.Posted,
                    result.JournalEntry.Header.JournalEntryId,
                    result.JournalEntry.Header.FinancialYearId,
                    result.JournalEntry.Header.SourceType,
                    result.JournalEntry.Header.PostingAction,
                    result.JournalEntry.Lines.Count,
                    result.AuditLogId);
            },
            cancellationToken);
    }

    public Task<JournalReversalResult> ReverseJournalAsync(
        ReverseJournalRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            throw ApplicationValidationException.Create("JRN_REQUEST_REQUIRED", "Request");
        }

        string validatedCompanyId = CompanyIdValidator.Validate(request.CompanyId);
        ValidateJournalEntryId(request.OriginalJournalEntryId, "OriginalJournalEntryId");
        ValidateOptionalDocumentSeriesId(request.DocumentSeriesId);
        string? normalizedOptionalNarration = request.Narration is not null
            ? ValidateNarration(request.Narration, "Narration")
            : null;
        string normalizedOperatorId = ValidateRequiredOperatorId(request.OperatorId);
        string normalizedReason = ValidateRequiredReason(request.Reason);

        return ExecuteStandaloneWriteAsync(
            validatedCompanyId,
            financialYearIdHint: 0L,
            "ReverseJournal",
            async (uow, ct) =>
            {
                JournalReversalResult result = await ExecuteReverseCoreAsync(
                    uow,
                    request.OriginalJournalEntryId,
                    request.ReversalDate,
                    explicitReversalEntryNumber: null,
                    request.DocumentSeriesId,
                    normalizedOptionalNarration,
                    normalizedOperatorId,
                    normalizedReason,
                    ct).ConfigureAwait(false);

                return new StandaloneWriteOutcome<JournalReversalResult>(
                    result,
                    ShouldCommit: result.Outcome == JournalPostingOutcome.Reversed,
                    result.ReversalEntry.Header.JournalEntryId,
                    result.ReversalEntry.Header.FinancialYearId,
                    result.ReversalEntry.Header.SourceType,
                    result.ReversalEntry.Header.PostingAction,
                    result.ReversalEntry.Lines.Count,
                    result.AuditLogId);
            },
            cancellationToken);
    }

    // ========================================================================
    // 4. Caller-Owned Transactional Posting & Reversal Operations (2 methods — DEC-P102-09 Option A)
    // ========================================================================

    public async Task<JournalPostingResult> PostInTransactionAsync(
        IUnitOfWork unitOfWork,
        IWorkspaceLockHandle heldWorkspaceLock,
        PostJournalInTransactionRequest request,
        CancellationToken cancellationToken = default)
    {
        string validatedCompanyId = ValidateCallerOwnedCompanyUnitOfWork(unitOfWork);
        ValidateHeldWorkspaceLockHandle(heldWorkspaceLock);

        if (request is null)
        {
            throw ApplicationValidationException.Create("JRN_REQUEST_REQUIRED", "Request");
        }

        ValidateFinancialYearId(request.FinancialYearId);
        ValidatePostSourceTypeAndSourceId(request.SourceType, request.SourceId, request.ManualIdempotencyKey, out string postingKey);
        string? validatedExplicitEntryNumber = request.ExplicitEntryNumber is not null
            ? ValidateExplicitEntryNumber(request.ExplicitEntryNumber, "ExplicitEntryNumber")
            : null;
        ValidateOptionalDocumentSeriesId(request.DocumentSeriesId);
        string normalizedNarration = ValidateNarration(request.Narration, "Narration");
        NormalizedLinesSummary normalizedLines = ValidateAndNormalizeLines(request.Lines);
        string normalizedOperatorId = ValidateRequiredOperatorId(request.OperatorId);
        string normalizedReason = ValidateRequiredReason(request.Reason);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            // DEC-P102-09 Option A: directly enforce Registry Ready && IsActive using caller's held lock.
            await VerifyCompanyReadyAndActiveWithHeldLockAsync(validatedCompanyId, heldWorkspaceLock, cancellationToken)
                .ConfigureAwait(false);

            JournalPostingResult result = await ExecutePostCoreAsync(
                unitOfWork,
                request.FinancialYearId,
                request.EntryDate,
                request.SourceType,
                request.SourceId,
                postingKey,
                validatedExplicitEntryNumber,
                request.DocumentSeriesId,
                normalizedNarration,
                normalizedLines,
                normalizedOperatorId,
                normalizedReason,
                cancellationToken).ConfigureAwait(false);

            LogJournalOperationCompleted(
                _logger,
                validatedCompanyId,
                result.JournalEntry.Header.JournalEntryId,
                result.JournalEntry.Header.FinancialYearId,
                "PostInTransaction",
                result.JournalEntry.Header.SourceType,
                result.JournalEntry.Header.PostingAction,
                result.JournalEntry.Lines.Count,
                result.Outcome == JournalPostingOutcome.Posted ? "Posted" : "AlreadyPostedIdempotent",
                result.AuditLogId ?? 0L);

            return result;
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, request.FinancialYearId, cancellationToken);
            LogPrimaryFailureSafe(validatedCompanyId, 0L, "PostInTransaction", primaryOutcome, JournalTransactionOutcomeState.Active, sanitized, ex);
            throw sanitized;
        }
    }

    public async Task<JournalReversalResult> ReverseInTransactionAsync(
        IUnitOfWork unitOfWork,
        IWorkspaceLockHandle heldWorkspaceLock,
        ReverseJournalInTransactionRequest request,
        CancellationToken cancellationToken = default)
    {
        string validatedCompanyId = ValidateCallerOwnedCompanyUnitOfWork(unitOfWork);
        ValidateHeldWorkspaceLockHandle(heldWorkspaceLock);

        if (request is null)
        {
            throw ApplicationValidationException.Create("JRN_REQUEST_REQUIRED", "Request");
        }

        ValidateJournalEntryId(request.OriginalJournalEntryId, "OriginalJournalEntryId");
        string? validatedExplicitNumber = request.ExplicitReversalEntryNumber is not null
            ? ValidateExplicitEntryNumber(request.ExplicitReversalEntryNumber, "ExplicitReversalEntryNumber")
            : null;
        ValidateOptionalDocumentSeriesId(request.DocumentSeriesId);
        string? normalizedOptionalNarration = request.Narration is not null
            ? ValidateNarration(request.Narration, "Narration")
            : null;
        string normalizedOperatorId = ValidateRequiredOperatorId(request.OperatorId);
        string normalizedReason = ValidateRequiredReason(request.Reason);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            // DEC-P102-09 Option A: directly enforce Registry Ready && IsActive using caller's held lock.
            await VerifyCompanyReadyAndActiveWithHeldLockAsync(validatedCompanyId, heldWorkspaceLock, cancellationToken)
                .ConfigureAwait(false);

            JournalReversalResult result = await ExecuteReverseCoreAsync(
                unitOfWork,
                request.OriginalJournalEntryId,
                request.ReversalDate,
                validatedExplicitNumber,
                request.DocumentSeriesId,
                normalizedOptionalNarration,
                normalizedOperatorId,
                normalizedReason,
                cancellationToken).ConfigureAwait(false);

            LogJournalOperationCompleted(
                _logger,
                validatedCompanyId,
                result.ReversalEntry.Header.JournalEntryId,
                result.ReversalEntry.Header.FinancialYearId,
                "ReverseInTransaction",
                result.ReversalEntry.Header.SourceType,
                result.ReversalEntry.Header.PostingAction,
                result.ReversalEntry.Lines.Count,
                result.Outcome == JournalPostingOutcome.Reversed ? "Reversed" : "AlreadyReversedIdempotent",
                result.AuditLogId ?? 0L);

            return result;
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, 0L, cancellationToken);
            LogPrimaryFailureSafe(validatedCompanyId, request.OriginalJournalEntryId, "ReverseInTransaction", primaryOutcome, JournalTransactionOutcomeState.Active, sanitized, ex);
            throw sanitized;
        }
    }

    // ========================================================================
    // 5. Manual-Journal Draft Lifecycle Operations (4 methods — DEC-P102-03 Option A)
    // ========================================================================

    public Task<JournalDraftMutationResult> CreateDraftManualJournalAsync(
        CreateDraftManualJournalRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            throw ApplicationValidationException.Create("JRN_REQUEST_REQUIRED", "Request");
        }

        string validatedCompanyId = CompanyIdValidator.Validate(request.CompanyId);
        string normalizedIdempotencyKey = ValidateIdempotencyKey(request.IdempotencyKey, "IdempotencyKey");
        ValidateFinancialYearId(request.FinancialYearId);
        string normalizedNarration = ValidateNarration(request.Narration, "Narration");
        NormalizedLinesSummary normalizedLines = ValidateAndNormalizeLines(request.Lines);
        string normalizedOperatorId = ValidateRequiredOperatorId(request.OperatorId);
        string normalizedReason = ValidateRequiredReason(request.Reason);

        string postingKey = BuildManualPostingKey(normalizedIdempotencyKey);
        string draftEntryNumber = $"DRAFT-{normalizedIdempotencyKey}";

        return ExecuteStandaloneWriteAsync(
            validatedCompanyId,
            request.FinancialYearId,
            "CreateDraftManualJournal",
            async (uow, ct) =>
            {
                FinancialYearRecord fy = await EnsureFinancialYearOpenAndDateInRangeAsync(
                    uow,
                    request.FinancialYearId,
                    request.EntryDate,
                    ct).ConfigureAwait(false);

                JournalEntryRecord? existing = await _journalEntryRepository
                    .GetByPostingKeyAsync(uow, postingKey, ct)
                    .ConfigureAwait(false);

                if (existing is not null)
                {
                    if (existing.Status == JournalStatus.Reversed)
                    {
                        throw BusinessRuleViolationException.Create("JRN_ALREADY_REVERSED", "JRN_ALREADY_REVERSED");
                    }

                    if (existing.Status == JournalStatus.Posted)
                    {
                        throw BusinessRuleViolationException.Create("JRN_IDEMPOTENCY_CONFLICT", "JRN_IDEMPOTENCY_CONFLICT");
                    }

                    JournalEntryAggregateRecord existingAggregate = await _journalEntryRepository
                        .GetAggregateByIdAsync(uow, existing.JournalEntryId, ct)
                        .ConfigureAwait(false)
                        ?? throw BusinessRuleViolationException.Create("JRN_IDEMPOTENCY_CONFLICT", "JRN_IDEMPOTENCY_CONFLICT");

                    if (MatchesCanonicalPayload(
                        existingAggregate,
                        fy.FinancialYearId,
                        request.EntryDate,
                        JournalEntrySourceType.ManualJournal,
                        sourceId: null,
                        JournalPostingAction.Post,
                        reversedEntryId: null,
                        normalizedNarration,
                        explicitEntryNumber: null,
                        normalizedLines.Lines))
                    {
                        JournalDraftMutationResult idempotentResult = new(
                            existingAggregate,
                            Changed: false,
                            AuditLogId: null,
                            normalizedLines.TotalDebit,
                            normalizedLines.TotalCredit);

                        return new StandaloneWriteOutcome<JournalDraftMutationResult>(
                            idempotentResult,
                            ShouldCommit: false,
                            existingAggregate.Header.JournalEntryId,
                            existingAggregate.Header.FinancialYearId,
                            existingAggregate.Header.SourceType,
                            existingAggregate.Header.PostingAction,
                            existingAggregate.Lines.Count,
                            AuditLogId: null);
                    }

                    throw BusinessRuleViolationException.Create("JRN_IDEMPOTENCY_CONFLICT", "JRN_IDEMPOTENCY_CONFLICT");
                }

                await ValidateAccountsAndPartiesForNewPostingAsync(uow, normalizedLines.Lines, ct)
                    .ConfigureAwait(false);

                DateTimeOffset nowUtc = _timeProvider.GetUtcNow().ToUniversalTime();
                JournalEntryRecord draftHeader = new()
                {
                    EntryNumber = draftEntryNumber,
                    FinancialYearId = fy.FinancialYearId,
                    EntryDate = request.EntryDate,
                    SourceType = JournalEntrySourceType.ManualJournal,
                    SourceId = null,
                    PostingAction = JournalPostingAction.Post,
                    PostingKey = postingKey,
                    ReversedEntryId = null,
                    Status = JournalStatus.Draft,
                    Narration = normalizedNarration,
                    CreatedAtUtc = nowUtc,
                    PostedAtUtc = null
                };

                long journalEntryId = await _journalEntryRepository
                    .CreateDraftAsync(uow, draftHeader, ct)
                    .ConfigureAwait(false);

                IReadOnlyList<JournalLineRecord> lineRecords = BuildLineRecords(journalEntryId, normalizedLines.Lines);
                await _journalEntryRepository
                    .ReplaceDraftLinesAsync(uow, journalEntryId, lineRecords, ct)
                    .ConfigureAwait(false);

                JournalEntryAggregateRecord persisted = await _journalEntryRepository
                    .GetAggregateByIdAsync(uow, journalEntryId, ct)
                    .ConfigureAwait(false)
                    ?? throw ApplicationServiceException.FromCode("JRN_OPERATION_FAILED");

                long auditLogId = await _auditLogRepository
                    .AppendAsync(
                        uow,
                        new AuditLogRecord
                        {
                            EntityType = EntityTypeJournalEntry,
                            EntityId = journalEntryId.ToString(CultureInfo.InvariantCulture),
                            Operation = "CreateDraft",
                            OccurredAtUtc = nowUtc,
                            PreviousStateJson = null,
                            NewStateJson = SerializeJournalAuditState(persisted, normalizedLines.TotalDebit, normalizedLines.TotalCredit),
                            Reason = normalizedReason,
                            OperatorId = normalizedOperatorId
                        },
                        ct)
                    .ConfigureAwait(false);

                JournalDraftMutationResult createdResult = new(
                    persisted,
                    Changed: true,
                    auditLogId,
                    normalizedLines.TotalDebit,
                    normalizedLines.TotalCredit);

                return new StandaloneWriteOutcome<JournalDraftMutationResult>(
                    createdResult,
                    ShouldCommit: true,
                    journalEntryId,
                    fy.FinancialYearId,
                    persisted.Header.SourceType,
                    persisted.Header.PostingAction,
                    persisted.Lines.Count,
                    auditLogId);
            },
            cancellationToken);
    }

    public Task<JournalDraftMutationResult> UpdateDraftManualJournalAsync(
        UpdateDraftManualJournalRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            throw ApplicationValidationException.Create("JRN_REQUEST_REQUIRED", "Request");
        }

        string validatedCompanyId = CompanyIdValidator.Validate(request.CompanyId);
        ValidateJournalEntryId(request.JournalEntryId);
        ValidateFinancialYearId(request.FinancialYearId);
        string normalizedNarration = ValidateNarration(request.Narration, "Narration");
        NormalizedLinesSummary normalizedLines = ValidateAndNormalizeLines(request.Lines);
        string normalizedOperatorId = ValidateRequiredOperatorId(request.OperatorId);
        string normalizedReason = ValidateRequiredReason(request.Reason);

        return ExecuteStandaloneWriteAsync(
            validatedCompanyId,
            request.FinancialYearId,
            "UpdateDraftManualJournal",
            async (uow, ct) =>
            {
                JournalEntryAggregateRecord existing = await _journalEntryRepository
                    .GetAggregateByIdAsync(uow, request.JournalEntryId, ct)
                    .ConfigureAwait(false)
                    ?? throw EntityNotFoundException.Create(
                        EntityTypeJournalEntry,
                        request.JournalEntryId.ToString(CultureInfo.InvariantCulture));

                if (existing.Header.Status != JournalStatus.Draft)
                {
                    throw BusinessRuleViolationException.Create("JRN_IMMUTABLE", "JRN_IMMUTABLE");
                }

                if (existing.Header.SourceType != JournalEntrySourceType.ManualJournal)
                {
                    throw BusinessRuleViolationException.Create("JRN_DRAFT_MANUAL_ONLY", "JRN_DRAFT_MANUAL_ONLY");
                }

                // Both old and target financial years must be Open (mirrors SQLite draft update guard).
                _ = await _financialYearService
                    .EnsureOpenAsync(uow, existing.Header.FinancialYearId, ct)
                    .ConfigureAwait(false);

                FinancialYearRecord targetFy = await EnsureFinancialYearOpenAndDateInRangeAsync(
                    uow,
                    request.FinancialYearId,
                    request.EntryDate,
                    ct).ConfigureAwait(false);

                await ValidateAccountsAndPartiesForNewPostingAsync(uow, normalizedLines.Lines, ct)
                    .ConfigureAwait(false);

                if (MatchesCanonicalPayload(
                    existing,
                    targetFy.FinancialYearId,
                    request.EntryDate,
                    JournalEntrySourceType.ManualJournal,
                    sourceId: null,
                    JournalPostingAction.Post,
                    reversedEntryId: null,
                    normalizedNarration,
                    explicitEntryNumber: null,
                    normalizedLines.Lines))
                {
                    JournalDraftMutationResult noOpResult = new(
                        existing,
                        Changed: false,
                        AuditLogId: null,
                        normalizedLines.TotalDebit,
                        normalizedLines.TotalCredit);

                    return new StandaloneWriteOutcome<JournalDraftMutationResult>(
                        noOpResult,
                        ShouldCommit: false,
                        existing.Header.JournalEntryId,
                        existing.Header.FinancialYearId,
                        existing.Header.SourceType,
                        existing.Header.PostingAction,
                        existing.Lines.Count,
                        AuditLogId: null);
                }

                (Money previousDebit, Money previousCredit) = ComputePersistedTotalsSafe(existing.Lines);
                string previousStateJson = SerializeJournalAuditState(existing, previousDebit, previousCredit);

                JournalEntryRecord updatedHeader = existing.Header with
                {
                    FinancialYearId = targetFy.FinancialYearId,
                    EntryDate = request.EntryDate,
                    Narration = normalizedNarration
                };

                bool headerUpdated = await _journalEntryRepository
                    .UpdateDraftHeaderAsync(uow, updatedHeader, ct)
                    .ConfigureAwait(false);
                if (!headerUpdated)
                {
                    throw EntityNotFoundException.Create(
                        EntityTypeJournalEntry,
                        request.JournalEntryId.ToString(CultureInfo.InvariantCulture));
                }

                IReadOnlyList<JournalLineRecord> lineRecords = BuildLineRecords(request.JournalEntryId, normalizedLines.Lines);
                await _journalEntryRepository
                    .ReplaceDraftLinesAsync(uow, request.JournalEntryId, lineRecords, ct)
                    .ConfigureAwait(false);

                JournalEntryAggregateRecord persisted = await _journalEntryRepository
                    .GetAggregateByIdAsync(uow, request.JournalEntryId, ct)
                    .ConfigureAwait(false)
                    ?? throw ApplicationServiceException.FromCode("JRN_OPERATION_FAILED");

                DateTimeOffset nowUtc = _timeProvider.GetUtcNow().ToUniversalTime();
                long auditLogId = await _auditLogRepository
                    .AppendAsync(
                        uow,
                        new AuditLogRecord
                        {
                            EntityType = EntityTypeJournalEntry,
                            EntityId = request.JournalEntryId.ToString(CultureInfo.InvariantCulture),
                            Operation = "UpdateDraft",
                            OccurredAtUtc = nowUtc,
                            PreviousStateJson = previousStateJson,
                            NewStateJson = SerializeJournalAuditState(persisted, normalizedLines.TotalDebit, normalizedLines.TotalCredit),
                            Reason = normalizedReason,
                            OperatorId = normalizedOperatorId
                        },
                        ct)
                    .ConfigureAwait(false);

                JournalDraftMutationResult result = new(
                    persisted,
                    Changed: true,
                    auditLogId,
                    normalizedLines.TotalDebit,
                    normalizedLines.TotalCredit);

                return new StandaloneWriteOutcome<JournalDraftMutationResult>(
                    result,
                    ShouldCommit: true,
                    request.JournalEntryId,
                    targetFy.FinancialYearId,
                    persisted.Header.SourceType,
                    persisted.Header.PostingAction,
                    persisted.Lines.Count,
                    auditLogId);
            },
            cancellationToken);
    }

    public Task<JournalDraftDeleteResult> DeleteDraftManualJournalAsync(
        DeleteDraftManualJournalRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            throw ApplicationValidationException.Create("JRN_REQUEST_REQUIRED", "Request");
        }

        string validatedCompanyId = CompanyIdValidator.Validate(request.CompanyId);
        ValidateJournalEntryId(request.JournalEntryId);
        string normalizedOperatorId = ValidateRequiredOperatorId(request.OperatorId);
        string normalizedReason = ValidateRequiredReason(request.Reason);

        return ExecuteStandaloneWriteAsync(
            validatedCompanyId,
            financialYearIdHint: 0L,
            "DeleteDraftManualJournal",
            async (uow, ct) =>
            {
                JournalEntryAggregateRecord existing = await _journalEntryRepository
                    .GetAggregateByIdAsync(uow, request.JournalEntryId, ct)
                    .ConfigureAwait(false)
                    ?? throw EntityNotFoundException.Create(
                        EntityTypeJournalEntry,
                        request.JournalEntryId.ToString(CultureInfo.InvariantCulture));

                if (existing.Header.Status != JournalStatus.Draft)
                {
                    throw BusinessRuleViolationException.Create("JRN_IMMUTABLE", "JRN_IMMUTABLE");
                }

                if (existing.Header.SourceType != JournalEntrySourceType.ManualJournal)
                {
                    throw BusinessRuleViolationException.Create("JRN_DRAFT_MANUAL_ONLY", "JRN_DRAFT_MANUAL_ONLY");
                }

                _ = await _financialYearService
                    .EnsureOpenAsync(uow, existing.Header.FinancialYearId, ct)
                    .ConfigureAwait(false);

                (Money previousDebit, Money previousCredit) = ComputePersistedTotalsSafe(existing.Lines);
                string previousStateJson = SerializeJournalAuditState(existing, previousDebit, previousCredit);

                bool deleted = await _journalEntryRepository
                    .DeleteDraftAsync(uow, request.JournalEntryId, ct)
                    .ConfigureAwait(false);
                if (!deleted)
                {
                    throw EntityNotFoundException.Create(
                        EntityTypeJournalEntry,
                        request.JournalEntryId.ToString(CultureInfo.InvariantCulture));
                }

                DateTimeOffset nowUtc = _timeProvider.GetUtcNow().ToUniversalTime();
                long auditLogId = await _auditLogRepository
                    .AppendAsync(
                        uow,
                        new AuditLogRecord
                        {
                            EntityType = EntityTypeJournalEntry,
                            EntityId = request.JournalEntryId.ToString(CultureInfo.InvariantCulture),
                            Operation = "DeleteDraft",
                            OccurredAtUtc = nowUtc,
                            PreviousStateJson = previousStateJson,
                            NewStateJson = null,
                            Reason = normalizedReason,
                            OperatorId = normalizedOperatorId
                        },
                        ct)
                    .ConfigureAwait(false);

                JournalDraftDeleteResult result = new(request.JournalEntryId, Deleted: true, auditLogId);

                return new StandaloneWriteOutcome<JournalDraftDeleteResult>(
                    result,
                    ShouldCommit: true,
                    request.JournalEntryId,
                    existing.Header.FinancialYearId,
                    existing.Header.SourceType,
                    existing.Header.PostingAction,
                    existing.Lines.Count,
                    auditLogId);
            },
            cancellationToken);
    }

    public Task<JournalPostingResult> PostDraftJournalAsync(
        PostDraftJournalRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            throw ApplicationValidationException.Create("JRN_REQUEST_REQUIRED", "Request");
        }

        string validatedCompanyId = CompanyIdValidator.Validate(request.CompanyId);
        ValidateJournalEntryId(request.JournalEntryId);
        ValidateOptionalDocumentSeriesId(request.DocumentSeriesId);
        string normalizedOperatorId = ValidateRequiredOperatorId(request.OperatorId);
        string normalizedReason = ValidateRequiredReason(request.Reason);

        return ExecuteStandaloneWriteAsync(
            validatedCompanyId,
            financialYearIdHint: 0L,
            "PostDraftJournal",
            async (uow, ct) =>
            {
                JournalEntryAggregateRecord existing = await _journalEntryRepository
                    .GetAggregateByIdAsync(uow, request.JournalEntryId, ct)
                    .ConfigureAwait(false)
                    ?? throw EntityNotFoundException.Create(
                        EntityTypeJournalEntry,
                        request.JournalEntryId.ToString(CultureInfo.InvariantCulture));

                if (existing.Header.SourceType != JournalEntrySourceType.ManualJournal)
                {
                    throw BusinessRuleViolationException.Create("JRN_DRAFT_MANUAL_ONLY", "JRN_DRAFT_MANUAL_ONLY");
                }

                if (existing.Header.Status == JournalStatus.Reversed)
                {
                    throw BusinessRuleViolationException.Create("JRN_ALREADY_REVERSED", "JRN_ALREADY_REVERSED");
                }

                if (existing.Header.Status == JournalStatus.Posted)
                {
                    (Money postedDr, Money postedCr) = ComputePersistedTotalsStrict(existing.Lines);
                    JournalPostingResult idempotentResult = new(
                        existing,
                        JournalPostingOutcome.AlreadyPostedIdempotent,
                        AuditLogId: null,
                        postedDr,
                        postedCr);

                    return new StandaloneWriteOutcome<JournalPostingResult>(
                        idempotentResult,
                        ShouldCommit: false,
                        existing.Header.JournalEntryId,
                        existing.Header.FinancialYearId,
                        existing.Header.SourceType,
                        existing.Header.PostingAction,
                        existing.Lines.Count,
                        AuditLogId: null);
                }

                // Revalidate FY, date range, lines/balance, and active leaf accounts/parties at post time.
                FinancialYearRecord fy = await EnsureFinancialYearOpenAndDateInRangeAsync(
                    uow,
                    existing.Header.FinancialYearId,
                    existing.Header.EntryDate,
                    ct).ConfigureAwait(false);

                NormalizedLinesSummary validatedLines = ValidatePersistedDraftLines(existing.Lines);
                await ValidateAccountsAndPartiesForNewPostingAsync(uow, validatedLines.Lines, ct)
                    .ConfigureAwait(false);

                string allocatedEntryNumber = await AllocateEntryNumberAsync(
                    uow,
                    fy.FinancialYearId,
                    request.DocumentSeriesId,
                    ct).ConfigureAwait(false);

                JournalEntryRecord numberedHeader = existing.Header with
                {
                    EntryNumber = allocatedEntryNumber
                };

                bool updated = await _journalEntryRepository
                    .UpdateDraftHeaderAsync(uow, numberedHeader, ct)
                    .ConfigureAwait(false);
                if (!updated)
                {
                    throw EntityNotFoundException.Create(
                        EntityTypeJournalEntry,
                        request.JournalEntryId.ToString(CultureInfo.InvariantCulture));
                }

                DateTimeOffset nowUtc = _timeProvider.GetUtcNow().ToUniversalTime();
                bool posted = await _journalEntryRepository
                    .MarkPostedAsync(uow, request.JournalEntryId, nowUtc, ct)
                    .ConfigureAwait(false);
                if (!posted)
                {
                    throw ApplicationServiceException.FromCode("JRN_OPERATION_FAILED");
                }

                JournalEntryAggregateRecord persisted = await _journalEntryRepository
                    .GetAggregateByIdAsync(uow, request.JournalEntryId, ct)
                    .ConfigureAwait(false)
                    ?? throw ApplicationServiceException.FromCode("JRN_OPERATION_FAILED");

                string previousStateJson = SerializeJournalAuditState(existing, validatedLines.TotalDebit, validatedLines.TotalCredit);
                long auditLogId = await _auditLogRepository
                    .AppendAsync(
                        uow,
                        new AuditLogRecord
                        {
                            EntityType = EntityTypeJournalEntry,
                            EntityId = request.JournalEntryId.ToString(CultureInfo.InvariantCulture),
                            Operation = "Post",
                            OccurredAtUtc = nowUtc,
                            PreviousStateJson = previousStateJson,
                            NewStateJson = SerializeJournalAuditState(persisted, validatedLines.TotalDebit, validatedLines.TotalCredit),
                            Reason = normalizedReason,
                            OperatorId = normalizedOperatorId
                        },
                        ct)
                    .ConfigureAwait(false);

                JournalPostingResult result = new(
                    persisted,
                    JournalPostingOutcome.Posted,
                    auditLogId,
                    validatedLines.TotalDebit,
                    validatedLines.TotalCredit);

                return new StandaloneWriteOutcome<JournalPostingResult>(
                    result,
                    ShouldCommit: true,
                    persisted.Header.JournalEntryId,
                    persisted.Header.FinancialYearId,
                    persisted.Header.SourceType,
                    persisted.Header.PostingAction,
                    persisted.Lines.Count,
                    auditLogId);
            },
            cancellationToken);
    }

    // ========================================================================
    // Core Transactional Posting & Reversal Engines
    // ========================================================================

    private async Task<JournalPostingResult> ExecutePostCoreAsync(
        IUnitOfWork uow,
        long financialYearId,
        DateOnly entryDate,
        JournalEntrySourceType sourceType,
        long? sourceId,
        string postingKey,
        string? explicitEntryNumber,
        long? documentSeriesId,
        string normalizedNarration,
        NormalizedLinesSummary normalizedLines,
        string normalizedOperatorId,
        string normalizedReason,
        CancellationToken cancellationToken)
    {
        // Step 4: Validate Financial Year Open & date within range via IFinancialYearService.
        FinancialYearRecord fy = await EnsureFinancialYearOpenAndDateInRangeAsync(
            uow,
            financialYearId,
            entryDate,
            cancellationToken).ConfigureAwait(false);

        // Step 5: Enforce Idempotency & 4-Case Source-Identity Uniqueness BEFORE number allocation.
        JournalEntryRecord? byPostingKey = await _journalEntryRepository
            .GetByPostingKeyAsync(uow, postingKey, cancellationToken)
            .ConfigureAwait(false);

        JournalEntryRecord? bySourceAction = sourceId.HasValue
            ? await _journalEntryRepository
                .GetBySourceActionAsync(uow, sourceType, sourceId.Value, JournalPostingAction.Post, cancellationToken)
                .ConfigureAwait(false)
            : null;

        if (bySourceAction is not null)
        {
            if (bySourceAction.Status == JournalStatus.Reversed)
            {
                throw BusinessRuleViolationException.Create("JRN_ALREADY_REVERSED", "JRN_ALREADY_REVERSED");
            }

            if (!string.Equals(bySourceAction.PostingKey, postingKey, StringComparison.Ordinal))
            {
                throw BusinessRuleViolationException.Create("JRN_IDEMPOTENCY_CONFLICT", "JRN_IDEMPOTENCY_CONFLICT");
            }
        }

        JournalEntryRecord? existing = byPostingKey ?? bySourceAction;
        if (existing is not null)
        {
            if (existing.Status == JournalStatus.Reversed)
            {
                throw BusinessRuleViolationException.Create("JRN_ALREADY_REVERSED", "JRN_ALREADY_REVERSED");
            }

            if (existing.Status == JournalStatus.Draft)
            {
                throw BusinessRuleViolationException.Create(
                    "JRN_POSTING_KEY_CONFLICT_WITH_DRAFT",
                    "JRN_POSTING_KEY_CONFLICT_WITH_DRAFT");
            }

            JournalEntryAggregateRecord existingAggregate = await _journalEntryRepository
                .GetAggregateByIdAsync(uow, existing.JournalEntryId, cancellationToken)
                .ConfigureAwait(false)
                ?? throw BusinessRuleViolationException.Create("JRN_IDEMPOTENCY_CONFLICT", "JRN_IDEMPOTENCY_CONFLICT");

            if (MatchesCanonicalPayload(
                existingAggregate,
                fy.FinancialYearId,
                entryDate,
                sourceType,
                sourceId,
                JournalPostingAction.Post,
                reversedEntryId: null,
                normalizedNarration,
                explicitEntryNumber,
                normalizedLines.Lines))
            {
                return new JournalPostingResult(
                    existingAggregate,
                    JournalPostingOutcome.AlreadyPostedIdempotent,
                    AuditLogId: null,
                    normalizedLines.TotalDebit,
                    normalizedLines.TotalCredit);
            }

            throw BusinessRuleViolationException.Create("JRN_IDEMPOTENCY_CONFLICT", "JRN_IDEMPOTENCY_CONFLICT");
        }

        // Step 6: Validate Accounts & Parties (active, leaf, non-header, AR/AP PartyId).
        await ValidateAccountsAndPartiesForNewPostingAsync(uow, normalizedLines.Lines, cancellationToken)
            .ConfigureAwait(false);

        // Step 7: Allocate sequential entry_number strictly AFTER idempotency verification.
        string entryNumber = explicitEntryNumber is not null
            ? explicitEntryNumber
            : await AllocateEntryNumberAsync(uow, fy.FinancialYearId, documentSeriesId, cancellationToken)
                .ConfigureAwait(false);

        // Step 8: Insert Draft Header -> Insert Lines -> Transition to Posted.
        DateTimeOffset nowUtc = _timeProvider.GetUtcNow().ToUniversalTime();
        JournalEntryRecord header = new()
        {
            EntryNumber = entryNumber,
            FinancialYearId = fy.FinancialYearId,
            EntryDate = entryDate,
            SourceType = sourceType,
            SourceId = sourceId,
            PostingAction = JournalPostingAction.Post,
            PostingKey = postingKey,
            ReversedEntryId = null,
            Status = JournalStatus.Draft,
            Narration = normalizedNarration,
            CreatedAtUtc = nowUtc,
            PostedAtUtc = null
        };

        long journalEntryId = await _journalEntryRepository
            .CreateDraftAsync(uow, header, cancellationToken)
            .ConfigureAwait(false);

        IReadOnlyList<JournalLineRecord> lineRecords = BuildLineRecords(journalEntryId, normalizedLines.Lines);
        await _journalEntryRepository
            .ReplaceDraftLinesAsync(uow, journalEntryId, lineRecords, cancellationToken)
            .ConfigureAwait(false);

        bool posted = await _journalEntryRepository
            .MarkPostedAsync(uow, journalEntryId, nowUtc, cancellationToken)
            .ConfigureAwait(false);
        if (!posted)
        {
            throw ApplicationServiceException.FromCode("JRN_OPERATION_FAILED");
        }

        JournalEntryAggregateRecord persisted = await _journalEntryRepository
            .GetAggregateByIdAsync(uow, journalEntryId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw ApplicationServiceException.FromCode("JRN_OPERATION_FAILED");

        // Step 9: Append Atomic Audit Record inside the exact same BEGIN IMMEDIATE transaction.
        long auditLogId = await _auditLogRepository
            .AppendAsync(
                uow,
                new AuditLogRecord
                {
                    EntityType = EntityTypeJournalEntry,
                    EntityId = journalEntryId.ToString(CultureInfo.InvariantCulture),
                    Operation = "Post",
                    OccurredAtUtc = nowUtc,
                    PreviousStateJson = null,
                    NewStateJson = SerializeJournalAuditState(persisted, normalizedLines.TotalDebit, normalizedLines.TotalCredit),
                    Reason = normalizedReason,
                    OperatorId = normalizedOperatorId
                },
                cancellationToken)
            .ConfigureAwait(false);

        return new JournalPostingResult(
            persisted,
            JournalPostingOutcome.Posted,
            auditLogId,
            normalizedLines.TotalDebit,
            normalizedLines.TotalCredit);
    }

    private async Task<JournalReversalResult> ExecuteReverseCoreAsync(
        IUnitOfWork uow,
        long originalJournalEntryId,
        DateOnly? requestedReversalDate,
        string? explicitReversalEntryNumber,
        long? documentSeriesId,
        string? normalizedOptionalNarration,
        string normalizedOperatorId,
        string normalizedReason,
        CancellationToken cancellationToken)
    {
        JournalEntryAggregateRecord original = await _journalEntryRepository
            .GetAggregateByIdAsync(uow, originalJournalEntryId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw EntityNotFoundException.Create(
                EntityTypeJournalEntry,
                originalJournalEntryId.ToString(CultureInfo.InvariantCulture));

        if (original.Header.Status == JournalStatus.Draft)
        {
            throw BusinessRuleViolationException.Create("JRN_CANNOT_REVERSE_DRAFT", "JRN_CANNOT_REVERSE_DRAFT");
        }

        if (original.Header.PostingAction == JournalPostingAction.Reverse || original.Header.ReversedEntryId.HasValue)
        {
            throw BusinessRuleViolationException.Create("JRN_CANNOT_REVERSE_REVERSAL", "JRN_CANNOT_REVERSE_REVERSAL");
        }

        // DEC-P102-04 Option A: Deterministic reversal source identity & posting_key.
        JournalEntrySourceType revSourceType;
        long revSourceId;
        string revPostingKey;

        if (original.Header.SourceType == JournalEntrySourceType.ManualJournal)
        {
            revSourceType = JournalEntrySourceType.Reversal;
            revSourceId = original.Header.JournalEntryId;
            revPostingKey = $"Reversal:{original.Header.JournalEntryId.ToString(CultureInfo.InvariantCulture)}:Reverse";
        }
        else
        {
            if (!original.Header.SourceId.HasValue || original.Header.SourceId.Value <= 0L)
            {
                throw ApplicationServiceException.FromCode("JRN_OPERATION_FAILED");
            }

            revSourceType = original.Header.SourceType;
            revSourceId = original.Header.SourceId.Value;
            revPostingKey = $"{revSourceType}:{revSourceId.ToString(CultureInfo.InvariantCulture)}:Reverse";
        }

        DateOnly effectiveReversalDate = requestedReversalDate ?? original.Header.EntryDate;
        string effectiveReversalNarration = normalizedOptionalNarration
            ?? BuildDefaultReversalNarration(original.Header.EntryNumber);

        // Compute exact mirror lines & totals from original posted entry.
        NormalizedLinesSummary mirrorLines = BuildAndValidateMirrorLines(original.Lines);

        // Idempotency check BEFORE FY lock check / number allocation if already reversed.
        if (original.Header.Status == JournalStatus.Reversed)
        {
            JournalEntryRecord? existingRevByKey = await _journalEntryRepository
                .GetByPostingKeyAsync(uow, revPostingKey, cancellationToken)
                .ConfigureAwait(false);
            JournalEntryRecord? existingRevBySource = await _journalEntryRepository
                .GetBySourceActionAsync(uow, revSourceType, revSourceId, JournalPostingAction.Reverse, cancellationToken)
                .ConfigureAwait(false);

            JournalEntryRecord? existingRev = existingRevByKey ?? existingRevBySource;
            if (existingRev is not null
                && existingRev.Status == JournalStatus.Posted
                && existingRev.ReversedEntryId == original.Header.JournalEntryId)
            {
                bool dateMatches = existingRev.EntryDate == effectiveReversalDate;
                bool narrationMatches = normalizedOptionalNarration is null
                    || string.Equals(existingRev.Narration, effectiveReversalNarration, StringComparison.Ordinal);
                bool entryNumberMatches = explicitReversalEntryNumber is null
                    || string.Equals(existingRev.EntryNumber, explicitReversalEntryNumber, StringComparison.Ordinal);

                if (dateMatches && narrationMatches && entryNumberMatches)
                {
                    JournalEntryAggregateRecord existingRevAggregate = await _journalEntryRepository
                        .GetAggregateByIdAsync(uow, existingRev.JournalEntryId, cancellationToken)
                        .ConfigureAwait(false)
                        ?? throw BusinessRuleViolationException.Create("JRN_ALREADY_REVERSED", "JRN_ALREADY_REVERSED");

                    return new JournalReversalResult(
                        original,
                        existingRevAggregate,
                        JournalPostingOutcome.AlreadyReversedIdempotent,
                        AuditLogId: null,
                        mirrorLines.TotalDebit,
                        mirrorLines.TotalCredit);
                }

                throw BusinessRuleViolationException.Create("JRN_IDEMPOTENCY_CONFLICT", "JRN_IDEMPOTENCY_CONFLICT");
            }

            throw BusinessRuleViolationException.Create("JRN_ALREADY_REVERSED", "JRN_ALREADY_REVERSED");
        }

        // DEC-P102-06 Option A: Original FY MUST be Open; reversal date must be >= original.EntryDate and within FY.
        FinancialYearRecord fy = await _financialYearService
            .EnsureOpenAsync(uow, original.Header.FinancialYearId, cancellationToken)
            .ConfigureAwait(false);

        if (effectiveReversalDate < original.Header.EntryDate)
        {
            throw BusinessRuleViolationException.Create(
                "JRN_REVERSAL_DATE_BEFORE_ORIGINAL",
                "JRN_REVERSAL_DATE_BEFORE_ORIGINAL");
        }

        if (effectiveReversalDate < fy.StartDate || effectiveReversalDate > fy.EndDate)
        {
            throw BusinessRuleViolationException.Create("JRN_DATE_OUT_OF_FY_RANGE", "FY_DATE_RANGE");
        }

        // Defensive check for any conflicting existing reversal row.
        JournalEntryRecord? conflictingByKey = await _journalEntryRepository
            .GetByPostingKeyAsync(uow, revPostingKey, cancellationToken)
            .ConfigureAwait(false);
        JournalEntryRecord? conflictingBySource = await _journalEntryRepository
            .GetBySourceActionAsync(uow, revSourceType, revSourceId, JournalPostingAction.Reverse, cancellationToken)
            .ConfigureAwait(false);
        if (conflictingByKey is not null || conflictingBySource is not null)
        {
            throw BusinessRuleViolationException.Create("JRN_IDEMPOTENCY_CONFLICT", "JRN_IDEMPOTENCY_CONFLICT");
        }

        // DEC-P102-06 Option A: Verify original accounts & parties still exist and accounts are structurally
        // postable (!IsNonPostableHeader), WITHOUT failing solely because an account or party was later deactivated.
        await ValidateAccountsAndPartiesForReversalAsync(uow, mirrorLines.Lines, cancellationToken)
            .ConfigureAwait(false);

        string reversalEntryNumber = explicitReversalEntryNumber is not null
            ? explicitReversalEntryNumber
            : await AllocateEntryNumberAsync(uow, fy.FinancialYearId, documentSeriesId, cancellationToken)
                .ConfigureAwait(false);

        DateTimeOffset nowUtc = _timeProvider.GetUtcNow().ToUniversalTime();
        JournalEntryRecord reversalHeader = new()
        {
            EntryNumber = reversalEntryNumber,
            FinancialYearId = fy.FinancialYearId,
            EntryDate = effectiveReversalDate,
            SourceType = revSourceType,
            SourceId = revSourceId,
            PostingAction = JournalPostingAction.Reverse,
            PostingKey = revPostingKey,
            ReversedEntryId = original.Header.JournalEntryId,
            Status = JournalStatus.Draft,
            Narration = effectiveReversalNarration,
            CreatedAtUtc = nowUtc,
            PostedAtUtc = null
        };

        long reversalJournalEntryId = await _journalEntryRepository
            .CreateDraftAsync(uow, reversalHeader, cancellationToken)
            .ConfigureAwait(false);

        IReadOnlyList<JournalLineRecord> mirrorRecords = BuildLineRecords(reversalJournalEntryId, mirrorLines.Lines);
        await _journalEntryRepository
            .ReplaceDraftLinesAsync(uow, reversalJournalEntryId, mirrorRecords, cancellationToken)
            .ConfigureAwait(false);

        bool reversalPosted = await _journalEntryRepository
            .MarkPostedAsync(uow, reversalJournalEntryId, nowUtc, cancellationToken)
            .ConfigureAwait(false);
        if (!reversalPosted)
        {
            throw ApplicationServiceException.FromCode("JRN_OPERATION_FAILED");
        }

        bool originalReversed = await _journalEntryRepository
            .MarkReversedAsync(uow, original.Header.JournalEntryId, cancellationToken)
            .ConfigureAwait(false);
        if (!originalReversed)
        {
            throw ApplicationServiceException.FromCode("JRN_OPERATION_FAILED");
        }

        JournalEntryAggregateRecord updatedOriginal = await _journalEntryRepository
            .GetAggregateByIdAsync(uow, original.Header.JournalEntryId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw ApplicationServiceException.FromCode("JRN_OPERATION_FAILED");

        JournalEntryAggregateRecord persistedReversal = await _journalEntryRepository
            .GetAggregateByIdAsync(uow, reversalJournalEntryId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw ApplicationServiceException.FromCode("JRN_OPERATION_FAILED");

        string previousOriginalJson = SerializeJournalAuditState(original, mirrorLines.TotalDebit, mirrorLines.TotalCredit);
        string reversalAuditNewJson = SerializeReversalAuditState(
            updatedOriginal,
            persistedReversal,
            mirrorLines.TotalDebit,
            mirrorLines.TotalCredit);

        long auditLogId = await _auditLogRepository
            .AppendAsync(
                uow,
                new AuditLogRecord
                {
                    EntityType = EntityTypeJournalEntry,
                    EntityId = original.Header.JournalEntryId.ToString(CultureInfo.InvariantCulture),
                    Operation = "Reverse",
                    OccurredAtUtc = nowUtc,
                    PreviousStateJson = previousOriginalJson,
                    NewStateJson = reversalAuditNewJson,
                    Reason = normalizedReason,
                    OperatorId = normalizedOperatorId
                },
                cancellationToken)
            .ConfigureAwait(false);

        return new JournalReversalResult(
            updatedOriginal,
            persistedReversal,
            JournalPostingOutcome.Reversed,
            auditLogId,
            mirrorLines.TotalDebit,
            mirrorLines.TotalCredit);
    }

    // ========================================================================
    // Standalone Write Execution Wrapper (Single Workspace Lock + CommitUncertain)
    // ========================================================================

    private async Task<TResult> ExecuteStandaloneWriteAsync<TResult>(
        string validatedCompanyId,
        long financialYearIdHint,
        string operationName,
        Func<IUnitOfWork, CancellationToken, Task<StandaloneWriteOutcome<TResult>>> work,
        CancellationToken cancellationToken)
    {
        MutationExecutionState state = new();
        IWorkspaceLockHandle? heldLock = null;
        IUnitOfWork? uow = null;
        StandaloneWriteOutcome<TResult>? outcome = null;
        Exception? postCommitDisposeFailure = null;
        Exception? postCommitLockReleaseFailure = null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            // DEC-P102-01 Option A: Acquire workspace lock ONCE, verify Registry Ready && IsActive
            // under that exact held lock, then open Company IUnitOfWork under the same held lock.
            heldLock = await _workspaceLock
                .AcquireAsync(DefaultLockTimeout, cancellationToken)
                .ConfigureAwait(false);

            if (heldLock.WasAbandoned && !heldLock.IsAbandonedRecoveryCompleted)
            {
                throw new WorkspaceLockUnavailableException(SanitizedLockUnavailableMessage);
            }

            await VerifyCompanyReadyAndActiveWithHeldLockAsync(validatedCompanyId, heldLock, cancellationToken)
                .ConfigureAwait(false);

            uow = await _unitOfWorkFactory
                .CreateCompanyUnitOfWorkAsync(validatedCompanyId, heldLock, cancellationToken)
                .ConfigureAwait(false);

            await uow.BeginImmediateAsync(cancellationToken).ConfigureAwait(false);
            state.TxState = JournalTransactionOutcomeState.Active;
            state.RollbackPermitted = true;

            outcome = await work(uow, cancellationToken).ConfigureAwait(false);

            if (outcome.ShouldCommit)
            {
                state.CommitEntered = true;
                state.RollbackPermitted = false;
                try
                {
                    await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
                    state.TxState = JournalTransactionOutcomeState.Committed;
                }
                catch (Exception commitEx)
                {
                    // DEC-P101A-06 Option B: NEVER call RollbackAsync after CommitEntered when outcome is
                    // Committed or CommitUncertain, and NEVER treat provider disposal as proof of rollback.
                    state.TxState = uow.LastTransactionOutcome == UnitOfWorkTransactionOutcome.Committed
                        ? JournalTransactionOutcomeState.Committed
                        : JournalTransactionOutcomeState.Unknown;
                    state.PrimaryOutcome = "CommitUncertain";
                    LogCommitFailedSafe(validatedCompanyId, outcome.JournalEntryId, operationName, commitEx);
                    state.PrimaryPublicException = ApplicationServiceException.FromCode("JRN_TRANSACTION_OUTCOME_UNKNOWN");
                    throw state.PrimaryPublicException;
                }
            }
            else
            {
                // Clean idempotent no-op: explicitly roll back unused write transaction without committing.
                state.RollbackPermitted = false;
                state.RollbackAttempted = true;
                await uow.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                state.TxState = JournalTransactionOutcomeState.RolledBack;
            }
        }
        catch (Exception ex) when (state.PrimaryPublicException is null)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, financialYearIdHint, cancellationToken);
            state.PrimaryOutcome = primaryOutcome;
            state.PrimaryPublicException = sanitized;

            if (uow is not null && state.RollbackPermitted && !state.CommitEntered && !state.RollbackAttempted)
            {
                state.RollbackAttempted = true;
                try
                {
                    await uow.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                    state.TxState = JournalTransactionOutcomeState.RolledBack;
                }
                catch (Exception rollbackEx)
                {
                    state.TxState = JournalTransactionOutcomeState.Unknown;
                    LogRollbackFailedSafe(
                        validatedCompanyId,
                        outcome?.JournalEntryId ?? 0L,
                        operationName,
                        state.PrimaryOutcome,
                        state.TxState,
                        rollbackEx);
                }
            }

            LogPrimaryFailureSafe(
                validatedCompanyId,
                outcome?.JournalEntryId ?? 0L,
                operationName,
                state.PrimaryOutcome,
                state.TxState,
                sanitized,
                ex);

            throw sanitized;
        }
        finally
        {
            if (uow is not null && !state.DisposalAttempted)
            {
                state.DisposalAttempted = true;
                try
                {
                    await uow.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception disposeEx)
                {
                    LogDisposalFailedSafe(
                        validatedCompanyId,
                        outcome?.JournalEntryId ?? 0L,
                        operationName,
                        state.PrimaryOutcome,
                        state.TxState,
                        disposeEx);

                    if (state.PrimaryPublicException is null && state.TxState == JournalTransactionOutcomeState.Committed)
                    {
                        postCommitDisposeFailure = disposeEx;
                    }
                }
            }

            if (heldLock is not null && !state.LockReleaseAttempted)
            {
                state.LockReleaseAttempted = true;
                try
                {
                    await heldLock.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception lockDisposeEx)
                {
                    LogWorkspaceLockReleaseFailedSafe(
                        validatedCompanyId,
                        outcome?.JournalEntryId ?? 0L,
                        operationName,
                        state.PrimaryOutcome,
                        state.TxState,
                        lockDisposeEx);

                    if (state.PrimaryPublicException is null)
                    {
                        postCommitLockReleaseFailure = lockDisposeEx;
                    }
                }
            }
        }

        if (postCommitLockReleaseFailure is not null)
        {
            string code = state.TxState == JournalTransactionOutcomeState.Committed
                ? "JRN_COMMITTED_WORKSPACE_LOCK_RELEASE_FAILED"
                : "JRN_WORKSPACE_LOCK_RELEASE_FAILED";
            throw ApplicationServiceException.FromCode(code);
        }

        if (postCommitDisposeFailure is not null)
        {
            throw ApplicationServiceException.FromCode("JRN_COMMITTED_DISPOSAL_FAILED");
        }

        LogJournalOperationCompleted(
            _logger,
            validatedCompanyId,
            outcome.JournalEntryId,
            outcome.FinancialYearId,
            operationName,
            outcome.SourceType,
            outcome.PostingAction,
            outcome.LineCount,
            outcome.ShouldCommit ? "Committed" : "IdempotentNoOp",
            outcome.AuditLogId ?? 0L);

        return outcome.Result;
    }

    // ========================================================================
    // Domain & Persistence Validation Helpers
    // ========================================================================

    private async Task VerifyCompanyReadyAndActiveWithHeldLockAsync(
        string validatedCompanyId,
        IWorkspaceLockHandle heldWorkspaceLock,
        CancellationToken cancellationToken)
    {
        CompanyRegistryRecord? company = await _companyRegistryRepository
            .GetByIdAsync(validatedCompanyId, heldWorkspaceLock, cancellationToken)
            .ConfigureAwait(false);

        if (company is null)
        {
            throw EntityNotFoundException.Create(EntityTypeCompany, validatedCompanyId);
        }

        if (company.ProvisioningState != CompanyProvisioningState.Ready)
        {
            throw BusinessRuleViolationException.Create("JRN_COMPANY_NOT_READY", "JRN_COMPANY_NOT_READY");
        }

        if (!company.IsActive)
        {
            throw BusinessRuleViolationException.Create("JRN_COMPANY_INACTIVE", "JRN_COMPANY_INACTIVE");
        }
    }

    private async Task<FinancialYearRecord> EnsureFinancialYearOpenAndDateInRangeAsync(
        IUnitOfWork uow,
        long financialYearId,
        DateOnly entryDate,
        CancellationToken cancellationToken)
    {
        FinancialYearRecord fy = await _financialYearService
            .EnsureOpenAsync(uow, financialYearId, cancellationToken)
            .ConfigureAwait(false);

        if (entryDate < fy.StartDate || entryDate > fy.EndDate)
        {
            throw BusinessRuleViolationException.Create("JRN_DATE_OUT_OF_FY_RANGE", "FY_DATE_RANGE");
        }

        return fy;
    }

    private async Task ValidateAccountsAndPartiesForNewPostingAsync(
        IUnitOfWork uow,
        IReadOnlyList<NormalizedLineInput> lines,
        CancellationToken cancellationToken)
    {
        Dictionary<long, AccountRecord> validatedAccounts = [];
        HashSet<long> validatedParties = [];

        for (int i = 0; i < lines.Count; i++)
        {
            NormalizedLineInput line = lines[i];

            if (!validatedAccounts.TryGetValue(line.AccountId, out AccountRecord? account))
            {
                account = await _accountRepository
                    .GetByIdAsync(uow, line.AccountId, cancellationToken)
                    .ConfigureAwait(false)
                    ?? throw EntityNotFoundException.Create(
                        EntityTypeAccount,
                        line.AccountId.ToString(CultureInfo.InvariantCulture));

                if (!account.IsActive)
                {
                    throw BusinessRuleViolationException.Create("JRN_ACCOUNT_INACTIVE", "JRN_ACCOUNT_INACTIVE");
                }

                if (SystemChartOfAccountsManifest.IsNonPostableHeader(account))
                {
                    throw BusinessRuleViolationException.Create(
                        "JRN_ACCOUNT_HEADER_NOT_POSTABLE",
                        "JRN_ACCOUNT_HEADER_NOT_POSTABLE");
                }

                // DEC-P102-07 Option A: Block any account with child accounts (including inactive children).
                IReadOnlyList<AccountRecord> children = await _accountRepository
                    .ListChildrenAsync(uow, account.AccountId, includeInactive: true, cancellationToken)
                    .ConfigureAwait(false);
                if (children.Count > 0)
                {
                    throw BusinessRuleViolationException.Create(
                        "JRN_ACCOUNT_NON_LEAF_NOT_POSTABLE",
                        "JRN_ACCOUNT_NON_LEAF_NOT_POSTABLE");
                }

                validatedAccounts[line.AccountId] = account;
            }

            // DEC-P102-07 Option A: Require active PartyId on AccountsReceivable / AccountsPayable control accounts.
            if ((string.Equals(account.AccountSubType, AccountSubTypeAccountsReceivable, StringComparison.Ordinal)
                    || string.Equals(account.AccountSubType, AccountSubTypeAccountsPayable, StringComparison.Ordinal))
                && !line.PartyId.HasValue)
            {
                throw BusinessRuleViolationException.Create(
                    "JRN_PARTY_REQUIRED_FOR_CONTROL_ACCOUNT",
                    "JRN_PARTY_REQUIRED_FOR_CONTROL_ACCOUNT");
            }

            if (line.PartyId.HasValue && !validatedParties.Contains(line.PartyId.Value))
            {
                PartyRecord party = await _partyRepository
                    .GetByIdAsync(uow, line.PartyId.Value, cancellationToken)
                    .ConfigureAwait(false)
                    ?? throw EntityNotFoundException.Create(
                        EntityTypeParty,
                        line.PartyId.Value.ToString(CultureInfo.InvariantCulture));

                if (!party.IsActive)
                {
                    throw BusinessRuleViolationException.Create("JRN_PARTY_INACTIVE", "JRN_PARTY_INACTIVE");
                }

                validatedParties.Add(line.PartyId.Value);
            }
        }
    }

    private async Task ValidateAccountsAndPartiesForReversalAsync(
        IUnitOfWork uow,
        IReadOnlyList<NormalizedLineInput> mirrorLines,
        CancellationToken cancellationToken)
    {
        HashSet<long> checkedAccounts = [];
        HashSet<long> checkedParties = [];

        for (int i = 0; i < mirrorLines.Count; i++)
        {
            NormalizedLineInput line = mirrorLines[i];

            if (checkedAccounts.Add(line.AccountId))
            {
                AccountRecord account = await _accountRepository
                    .GetByIdAsync(uow, line.AccountId, cancellationToken)
                    .ConfigureAwait(false)
                    ?? throw EntityNotFoundException.Create(
                        EntityTypeAccount,
                        line.AccountId.ToString(CultureInfo.InvariantCulture));

                // DEC-P102-06 Option A: Still verify FK existence & structural postability,
                // but DO NOT reject solely because account.IsActive is false.
                if (SystemChartOfAccountsManifest.IsNonPostableHeader(account))
                {
                    throw BusinessRuleViolationException.Create(
                        "JRN_ACCOUNT_HEADER_NOT_POSTABLE",
                        "JRN_ACCOUNT_HEADER_NOT_POSTABLE");
                }
            }

            if (line.PartyId.HasValue && checkedParties.Add(line.PartyId.Value))
            {
                // DEC-P102-06 Option A: Verify party row still exists (valid FK),
                // WITHOUT rejecting solely because party.IsActive is false.
                _ = await _partyRepository
                    .GetByIdAsync(uow, line.PartyId.Value, cancellationToken)
                    .ConfigureAwait(false)
                    ?? throw EntityNotFoundException.Create(
                        EntityTypeParty,
                        line.PartyId.Value.ToString(CultureInfo.InvariantCulture));
            }
        }
    }

    private async Task<string> AllocateEntryNumberAsync(
        IUnitOfWork uow,
        long financialYearId,
        long? documentSeriesId,
        CancellationToken cancellationToken)
    {
        if (documentSeriesId.HasValue)
        {
            DocumentSeriesRecord series = await _documentSeriesService
                .GetByIdAsync(uow, documentSeriesId.Value, cancellationToken)
                .ConfigureAwait(false)
                ?? throw EntityNotFoundException.Create(
                    EntityTypeDocumentSeries,
                    documentSeriesId.Value.ToString(CultureInfo.InvariantCulture));

            if (series.FinancialYearId != financialYearId || series.DocumentType != DocumentSeriesType.ManualJournal)
            {
                throw BusinessRuleViolationException.Create("JRN_SERIES_SCOPE_MISMATCH", "JRN_SERIES_SCOPE_MISMATCH");
            }

            AllocatedDocumentNumberRecord allocatedById = await _documentSeriesService
                .AllocateNextNumberAsync(uow, documentSeriesId.Value, cancellationToken)
                .ConfigureAwait(false);
            return allocatedById.FormattedNumber;
        }

        AllocatedDocumentNumberRecord allocatedDefault = await _documentSeriesService
            .AllocateNextDefaultNumberAsync(uow, financialYearId, DocumentSeriesType.ManualJournal, cancellationToken)
            .ConfigureAwait(false);
        return allocatedDefault.FormattedNumber;
    }

    // ========================================================================
    // Pure Validation, Canonical Comparison & Audit Serialization Helpers
    // ========================================================================

    private static string ValidateCallerOwnedCompanyUnitOfWork(IUnitOfWork? unitOfWork)
    {
        if (unitOfWork is null
            || unitOfWork.DatabaseKind != DatabaseKind.Company
            || !CompanyIdValidator.IsValid(unitOfWork.CompanyId)
            || !unitOfWork.HasActiveTransaction
            || unitOfWork.IsCompleted)
        {
            throw ApplicationValidationException.Create("JRN_UOW_INVALID", "UnitOfWork");
        }

        return unitOfWork.CompanyId!;
    }

    private static void ValidateHeldWorkspaceLockHandle(IWorkspaceLockHandle? heldWorkspaceLock)
    {
        if (heldWorkspaceLock is null
            || !heldWorkspaceLock.IsHeld
            || (heldWorkspaceLock.WasAbandoned && !heldWorkspaceLock.IsAbandonedRecoveryCompleted))
        {
            throw ApplicationValidationException.Create("JRN_WORKSPACE_LOCK_REQUIRED", "HeldWorkspaceLock");
        }
    }

    private static void ValidateJournalEntryId(long journalEntryId, string fieldName = "JournalEntryId")
    {
        if (journalEntryId <= 0L)
        {
            throw ApplicationValidationException.Create("JRN_ID_INVALID", fieldName);
        }
    }

    private static void ValidateFinancialYearId(long financialYearId)
    {
        if (financialYearId <= 0L)
        {
            throw ApplicationValidationException.Create("FY_ID_INVALID", "FinancialYearId");
        }
    }

    private static void ValidateOptionalDocumentSeriesId(long? documentSeriesId)
    {
        if (documentSeriesId.HasValue && documentSeriesId.Value <= 0L)
        {
            throw ApplicationValidationException.Create("DOC_SERIES_ID_INVALID", "DocumentSeriesId");
        }
    }

    private static void ValidateOptionalListFilters(JournalEntrySourceType? sourceType, JournalStatus? status)
    {
        if (sourceType.HasValue && !Enum.IsDefined(sourceType.Value))
        {
            throw ApplicationValidationException.Create("JRN_SOURCE_TYPE_INVALID", "SourceType");
        }

        if (status.HasValue && !Enum.IsDefined(status.Value))
        {
            throw ApplicationValidationException.Create("JRN_STATUS_INVALID", "Status");
        }
    }

    private static void ValidateSourceActionQueryParameters(
        JournalEntrySourceType sourceType,
        long sourceId,
        JournalPostingAction postingAction)
    {
        if (!Enum.IsDefined(sourceType) || sourceType == JournalEntrySourceType.ManualJournal)
        {
            throw ApplicationValidationException.Create("JRN_SOURCE_TYPE_INVALID", "SourceType");
        }

        if (sourceId <= 0L)
        {
            throw ApplicationValidationException.Create("JRN_SOURCE_ID_INVALID", "SourceId");
        }

        if (!Enum.IsDefined(postingAction))
        {
            throw ApplicationValidationException.Create("JRN_POSTING_ACTION_INVALID", "PostingAction");
        }
    }

    private static void ValidatePostSourceTypeAndSourceId(
        JournalEntrySourceType sourceType,
        long? sourceId,
        string? manualIdempotencyKey,
        out string postingKey)
    {
        if (!Enum.IsDefined(sourceType) || sourceType == JournalEntrySourceType.Reversal)
        {
            throw ApplicationValidationException.Create("JRN_SOURCE_TYPE_INVALID", "SourceType");
        }

        if (sourceType == JournalEntrySourceType.ManualJournal)
        {
            if (sourceId.HasValue)
            {
                throw ApplicationValidationException.Create("JRN_SOURCE_ID_INVALID", "SourceId");
            }

            string normalizedKey = ValidateIdempotencyKey(manualIdempotencyKey, "ManualIdempotencyKey");
            postingKey = BuildManualPostingKey(normalizedKey);
            return;
        }

        if (!sourceId.HasValue || sourceId.Value <= 0L)
        {
            throw ApplicationValidationException.Create("JRN_SOURCE_ID_INVALID", "SourceId");
        }

        postingKey = $"{sourceType}:{sourceId.Value.ToString(CultureInfo.InvariantCulture)}:Post";
    }

    private static string BuildManualPostingKey(string normalizedIdempotencyKey) =>
        $"ManualJournal:{normalizedIdempotencyKey}:Post";

    private static string ValidateIdempotencyKey(string? value, string fieldName)
    {
        if (string.IsNullOrEmpty(value)
            || value.Length > MaxIdempotencyKeyLength
            || !IdempotencyKeyRegex().IsMatch(value))
        {
            throw ApplicationValidationException.Create("JRN_IDEMPOTENCY_KEY_INVALID", fieldName);
        }

        return value;
    }

    private static string ValidatePostingKey(string? postingKey)
    {
        if (string.IsNullOrWhiteSpace(postingKey))
        {
            throw ApplicationValidationException.Create("JRN_POSTING_KEY_INVALID", "PostingKey");
        }

        try
        {
            AuditPayloadSerializer.ValidateUtf16Surrogates(postingKey);
        }
        catch (ApplicationValidationException)
        {
            throw ApplicationValidationException.Create("JRN_POSTING_KEY_INVALID", "PostingKey");
        }

        string normalized = postingKey.Trim().Normalize(NormalizationForm.FormC);
        if (normalized.Length == 0 || normalized.Length > MaxPostingKeyLength)
        {
            throw ApplicationValidationException.Create("JRN_POSTING_KEY_INVALID", "PostingKey");
        }

        for (int i = 0; i < normalized.Length; i++)
        {
            if (char.IsControl(normalized[i]))
            {
                throw ApplicationValidationException.Create("JRN_POSTING_KEY_INVALID", "PostingKey");
            }
        }

        return normalized;
    }

    private static string ValidateExplicitEntryNumber(string value, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw ApplicationValidationException.Create("JRN_EXPLICIT_ENTRY_NUMBER_INVALID", fieldName);
        }

        try
        {
            AuditPayloadSerializer.ValidateUtf16Surrogates(value);
        }
        catch (ApplicationValidationException)
        {
            throw ApplicationValidationException.Create("JRN_EXPLICIT_ENTRY_NUMBER_INVALID", fieldName);
        }

        if (char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1]) || value.Length > MaxExplicitEntryNumberLength)
        {
            throw ApplicationValidationException.Create("JRN_EXPLICIT_ENTRY_NUMBER_INVALID", fieldName);
        }

        for (int i = 0; i < value.Length; i++)
        {
            if (char.IsControl(value[i]))
            {
                throw ApplicationValidationException.Create("JRN_EXPLICIT_ENTRY_NUMBER_INVALID", fieldName);
            }
        }

        return value;
    }

    private static string ValidateNarration(string? value, string fieldName)
    {
        if (value is null || value.Length == 0)
        {
            return string.Empty;
        }

        try
        {
            AuditPayloadSerializer.ValidateUtf16Surrogates(value);
        }
        catch (ApplicationValidationException)
        {
            throw ApplicationValidationException.Create("JRN_NARRATION_INVALID", fieldName);
        }

        string normalized = value.Trim().Normalize(NormalizationForm.FormC);
        if (normalized.Length > MaxNarrationLength)
        {
            throw ApplicationValidationException.Create("JRN_NARRATION_INVALID", fieldName);
        }

        for (int i = 0; i < normalized.Length; i++)
        {
            if (char.IsControl(normalized[i]))
            {
                throw ApplicationValidationException.Create("JRN_NARRATION_INVALID", fieldName);
            }
        }

        return normalized;
    }

    private static string ValidateRequiredOperatorId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw ApplicationValidationException.Create("JRN_OPERATOR_ID_REQUIRED", "OperatorId");
        }

        try
        {
            AuditPayloadSerializer.ValidateUtf16Surrogates(value);
        }
        catch (ApplicationValidationException)
        {
            throw ApplicationValidationException.Create("AUDIT_METADATA_INVALID", "OperatorId");
        }

        string normalized = value.Trim().Normalize(NormalizationForm.FormC);
        if (normalized.Length == 0 || normalized.Length > MaxOperatorIdLength)
        {
            throw ApplicationValidationException.Create("AUDIT_METADATA_INVALID", "OperatorId");
        }

        for (int i = 0; i < normalized.Length; i++)
        {
            if (char.IsControl(normalized[i]))
            {
                throw ApplicationValidationException.Create("AUDIT_METADATA_INVALID", "OperatorId");
            }
        }

        return normalized;
    }

    private static string ValidateRequiredReason(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw ApplicationValidationException.Create("JRN_REASON_REQUIRED", "Reason");
        }

        try
        {
            AuditPayloadSerializer.ValidateUtf16Surrogates(value);
        }
        catch (ApplicationValidationException)
        {
            throw ApplicationValidationException.Create("AUDIT_METADATA_INVALID", "Reason");
        }

        string normalized = value.Trim().Normalize(NormalizationForm.FormC);
        if (normalized.Length == 0 || normalized.Length > MaxReasonLength)
        {
            throw ApplicationValidationException.Create("AUDIT_METADATA_INVALID", "Reason");
        }

        for (int i = 0; i < normalized.Length; i++)
        {
            if (char.IsControl(normalized[i]))
            {
                throw ApplicationValidationException.Create("AUDIT_METADATA_INVALID", "Reason");
            }
        }

        return normalized;
    }

    private static NormalizedLinesSummary ValidateAndNormalizeLines(IReadOnlyList<JournalLineInput>? lines)
    {
        if (lines is null || lines.Count < MinLinesPerJournal)
        {
            throw ApplicationValidationException.Create("JRN_MIN_LINES_REQUIRED", "Lines");
        }

        if (lines.Count > MaxLinesPerJournal)
        {
            throw ApplicationValidationException.Create("JRN_MAX_LINES_EXCEEDED", "Lines");
        }

        List<NormalizedLineInput> normalized = new(lines.Count);
        decimal totalDebitTicks = 0m;
        decimal totalCreditTicks = 0m;

        for (int i = 0; i < lines.Count; i++)
        {
            JournalLineInput? line = lines[i];
            if (line is null)
            {
                throw ApplicationValidationException.Create("JRN_LINE_INVALID", "Lines");
            }

            if (line.AccountId <= 0L)
            {
                throw ApplicationValidationException.Create("JRN_ACCOUNT_ID_INVALID", "Lines.AccountId");
            }

            if (line.PartyId.HasValue && line.PartyId.Value <= 0L)
            {
                throw ApplicationValidationException.Create("JRN_PARTY_ID_INVALID", "Lines.PartyId");
            }

            bool validDebitOnly = line.Debit.IsPositive && line.Credit.IsZero;
            bool validCreditOnly = line.Credit.IsPositive && line.Debit.IsZero;
            if (!validDebitOnly && !validCreditOnly)
            {
                throw ApplicationValidationException.Create("JRN_LINE_AMOUNT_INVALID", "Lines");
            }

            string lineNarration = ValidateNarration(line.Narration, "Lines.Narration");

            totalDebitTicks += line.Debit.ScaledValue;
            totalCreditTicks += line.Credit.ScaledValue;

            if (totalDebitTicks > long.MaxValue || totalCreditTicks > long.MaxValue)
            {
                throw ApplicationValidationException.Create("JRN_AMOUNT_OVERFLOW", "Lines");
            }

            normalized.Add(new NormalizedLineInput(
                line.AccountId,
                line.PartyId,
                line.Debit,
                line.Credit,
                lineNarration));
        }

        if (totalDebitTicks <= 0m || totalDebitTicks != totalCreditTicks)
        {
            throw ApplicationValidationException.Create("JRN_UNBALANCED", "Lines");
        }

        return new NormalizedLinesSummary(
            normalized,
            Money.FromScaled((long)totalDebitTicks),
            Money.FromScaled((long)totalCreditTicks));
    }

    private static NormalizedLinesSummary ValidatePersistedDraftLines(IReadOnlyList<JournalLineRecord> persistedLines)
    {
        List<JournalLineInput> inputs = new(persistedLines.Count);
        for (int i = 0; i < persistedLines.Count; i++)
        {
            JournalLineRecord line = persistedLines[i];
            inputs.Add(new JournalLineInput(line.AccountId, line.Debit, line.Credit, line.PartyId, line.Narration));
        }

        return ValidateAndNormalizeLines(inputs);
    }

    private static NormalizedLinesSummary BuildAndValidateMirrorLines(IReadOnlyList<JournalLineRecord> originalLines)
    {
        if (originalLines.Count < MinLinesPerJournal)
        {
            throw BusinessRuleViolationException.Create("JRN_MIN_LINES_REQUIRED", "JRN_MIN_LINES");
        }

        List<NormalizedLineInput> mirror = new(originalLines.Count);
        decimal totalDebitTicks = 0m;
        decimal totalCreditTicks = 0m;

        for (int i = 0; i < originalLines.Count; i++)
        {
            JournalLineRecord line = originalLines[i];
            // Exact Dr/Cr swap preserving AccountId, PartyId, scaled Money ticks, and Narration.
            Money mirrorDebit = line.Credit;
            Money mirrorCredit = line.Debit;

            bool validDebitOnly = mirrorDebit.IsPositive && mirrorCredit.IsZero;
            bool validCreditOnly = mirrorCredit.IsPositive && mirrorDebit.IsZero;
            if (!validDebitOnly && !validCreditOnly)
            {
                throw BusinessRuleViolationException.Create("JRN_LINE_AMOUNT_INVALID", "JRN_LINE_AMOUNT_INVALID");
            }

            totalDebitTicks += mirrorDebit.ScaledValue;
            totalCreditTicks += mirrorCredit.ScaledValue;

            if (totalDebitTicks > long.MaxValue || totalCreditTicks > long.MaxValue)
            {
                throw BusinessRuleViolationException.Create("JRN_AMOUNT_OVERFLOW", "JRN_AMOUNT_OVERFLOW");
            }

            mirror.Add(new NormalizedLineInput(
                line.AccountId,
                line.PartyId,
                mirrorDebit,
                mirrorCredit,
                line.Narration));
        }

        if (totalDebitTicks <= 0m || totalDebitTicks != totalCreditTicks)
        {
            throw BusinessRuleViolationException.Create("JRN_UNBALANCED", "JRN_UNBALANCED");
        }

        return new NormalizedLinesSummary(
            mirror,
            Money.FromScaled((long)totalDebitTicks),
            Money.FromScaled((long)totalCreditTicks));
    }

    private static (Money TotalDebit, Money TotalCredit) ComputePersistedTotalsStrict(IReadOnlyList<JournalLineRecord> lines)
    {
        decimal totalDr = 0m;
        decimal totalCr = 0m;
        for (int i = 0; i < lines.Count; i++)
        {
            totalDr += lines[i].Debit.ScaledValue;
            totalCr += lines[i].Credit.ScaledValue;
            if (totalDr > long.MaxValue || totalCr > long.MaxValue)
            {
                throw BusinessRuleViolationException.Create("JRN_AMOUNT_OVERFLOW", "JRN_AMOUNT_OVERFLOW");
            }
        }

        return (Money.FromScaled((long)totalDr), Money.FromScaled((long)totalCr));
    }

    private static (Money TotalDebit, Money TotalCredit) ComputePersistedTotalsSafe(IReadOnlyList<JournalLineRecord> lines)
    {
        decimal totalDr = 0m;
        decimal totalCr = 0m;
        for (int i = 0; i < lines.Count; i++)
        {
            totalDr += lines[i].Debit.ScaledValue;
            totalCr += lines[i].Credit.ScaledValue;
        }

        long clampedDr = totalDr > long.MaxValue ? long.MaxValue : (long)totalDr;
        long clampedCr = totalCr > long.MaxValue ? long.MaxValue : (long)totalCr;
        return (Money.FromScaled(clampedDr), Money.FromScaled(clampedCr));
    }

    private static List<JournalLineRecord> BuildLineRecords(
        long journalEntryId,
        IReadOnlyList<NormalizedLineInput> lines)
    {
        List<JournalLineRecord> records = new(lines.Count);
        for (int i = 0; i < lines.Count; i++)
        {
            NormalizedLineInput line = lines[i];
            records.Add(new JournalLineRecord
            {
                JournalEntryId = journalEntryId,
                AccountId = line.AccountId,
                PartyId = line.PartyId,
                Debit = line.Debit,
                Credit = line.Credit,
                Narration = line.Narration
            });
        }

        return records;
    }

    private static bool MatchesCanonicalPayload(
        JournalEntryAggregateRecord existing,
        long financialYearId,
        DateOnly entryDate,
        JournalEntrySourceType sourceType,
        long? sourceId,
        JournalPostingAction postingAction,
        long? reversedEntryId,
        string normalizedNarration,
        string? explicitEntryNumber,
        IReadOnlyList<NormalizedLineInput> expectedLines)
    {
        JournalEntryRecord h = existing.Header;
        if (h.FinancialYearId != financialYearId
            || h.EntryDate != entryDate
            || h.SourceType != sourceType
            || h.SourceId != sourceId
            || h.PostingAction != postingAction
            || h.ReversedEntryId != reversedEntryId
            || !string.Equals(h.Narration, normalizedNarration, StringComparison.Ordinal))
        {
            return false;
        }

        if (explicitEntryNumber is not null
            && !string.Equals(h.EntryNumber, explicitEntryNumber, StringComparison.Ordinal))
        {
            return false;
        }

        if (existing.Lines.Count != expectedLines.Count)
        {
            return false;
        }

        for (int i = 0; i < expectedLines.Count; i++)
        {
            JournalLineRecord actual = existing.Lines[i];
            NormalizedLineInput expected = expectedLines[i];
            if (actual.AccountId != expected.AccountId
                || actual.PartyId != expected.PartyId
                || actual.Debit.ScaledValue != expected.Debit.ScaledValue
                || actual.Credit.ScaledValue != expected.Credit.ScaledValue
                || !string.Equals(actual.Narration, expected.Narration, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static string BuildDefaultReversalNarration(string originalEntryNumber)
    {
        string candidate = $"Reversal of {originalEntryNumber}";
        return candidate.Length <= MaxNarrationLength
            ? candidate
            : candidate[..MaxNarrationLength];
    }

    private static string SerializeJournalAuditState(
        JournalEntryAggregateRecord aggregate,
        Money totalDebit,
        Money totalCredit)
    {
        long[] distinctAccountIds = aggregate.Lines
            .Select(static l => l.AccountId)
            .Distinct()
            .OrderBy(static id => id)
            .ToArray();

        // Strictly scalar/structural metadata — ZERO party PII, ZERO arbitrary raw narrations.
        Dictionary<string, object?> payload = new(StringComparer.Ordinal)
        {
            ["accountIds"] = distinctAccountIds,
            ["actorIdentitySource"] = SelfAttestedIdentitySource,
            ["authenticationVerified"] = false,
            ["entryDate"] = aggregate.Header.EntryDate,
            ["entryNumber"] = aggregate.Header.EntryNumber,
            ["financialYearId"] = aggregate.Header.FinancialYearId,
            ["journalEntryId"] = aggregate.Header.JournalEntryId,
            ["lineCount"] = aggregate.Lines.Count,
            ["postingAction"] = aggregate.Header.PostingAction,
            ["postingKey"] = aggregate.Header.PostingKey,
            ["reversedEntryId"] = aggregate.Header.ReversedEntryId,
            ["sourceId"] = aggregate.Header.SourceId,
            ["sourceType"] = aggregate.Header.SourceType,
            ["status"] = aggregate.Header.Status,
            ["totalCreditScaled"] = totalCredit.ScaledValue,
            ["totalDebitScaled"] = totalDebit.ScaledValue
        };

        return AuditPayloadSerializer.Serialize(payload);
    }

    private static string SerializeReversalAuditState(
        JournalEntryAggregateRecord updatedOriginal,
        JournalEntryAggregateRecord persistedReversal,
        Money totalDebit,
        Money totalCredit)
    {
        long[] distinctAccountIds = persistedReversal.Lines
            .Select(static l => l.AccountId)
            .Distinct()
            .OrderBy(static id => id)
            .ToArray();

        Dictionary<string, object?> payload = new(StringComparer.Ordinal)
        {
            ["accountIds"] = distinctAccountIds,
            ["actorIdentitySource"] = SelfAttestedIdentitySource,
            ["authenticationVerified"] = false,
            ["financialYearId"] = updatedOriginal.Header.FinancialYearId,
            ["journalEntryId"] = updatedOriginal.Header.JournalEntryId,
            ["originalEntryNumber"] = updatedOriginal.Header.EntryNumber,
            ["originalStatus"] = updatedOriginal.Header.Status,
            ["reversalDate"] = persistedReversal.Header.EntryDate,
            ["reversalEntryNumber"] = persistedReversal.Header.EntryNumber,
            ["reversalJournalEntryId"] = persistedReversal.Header.JournalEntryId,
            ["reversalPostingKey"] = persistedReversal.Header.PostingKey,
            ["reversedEntryId"] = persistedReversal.Header.ReversedEntryId,
            ["sourceId"] = persistedReversal.Header.SourceId,
            ["sourceType"] = persistedReversal.Header.SourceType,
            ["totalCreditScaled"] = totalCredit.ScaledValue,
            ["totalDebitScaled"] = totalDebit.ScaledValue
        };

        return AuditPayloadSerializer.Serialize(payload);
    }

    // ========================================================================
    // Failure Classification & Strictly Scalar-Only Structured Logging
    // ========================================================================

    private static (string PrimaryOutcome, Exception SanitizedException) ClassifyAndSanitizePreCommitFailure(
        Exception ex,
        long financialYearIdHint,
        CancellationToken cancellationToken)
    {
        if (ex is ApplicationServiceException appEx)
        {
            return (appEx.ErrorCode, appEx);
        }

        if (ex is OperationCanceledException)
        {
            return (
                "Canceled",
                cancellationToken.IsCancellationRequested
                    ? new OperationCanceledException(SanitizedCancellationMessage, cancellationToken)
                    : new OperationCanceledException(SanitizedCancellationMessage));
        }

        if (ex is WorkspaceLockUnavailableException)
        {
            return ("WorkspaceLockUnavailable", new WorkspaceLockUnavailableException(SanitizedLockUnavailableMessage));
        }

        if (ex is PersistenceConstraintViolationException constraintEx)
        {
            string? trigger = constraintEx.TriggerCode;
            if (string.Equals(trigger, "FY_LOCKED", StringComparison.Ordinal))
            {
                return financialYearIdHint > 0L
                    ? ("FY_LOCKED", FinancialYearLockedException.Create(financialYearIdHint))
                    : ("FY_LOCKED", BusinessRuleViolationException.Create("FY_LOCKED", "FY_LOCKED"));
            }

            if (string.Equals(trigger, "FY_DATE_RANGE", StringComparison.Ordinal))
            {
                return ("FY_DATE_RANGE", BusinessRuleViolationException.Create("JRN_DATE_OUT_OF_FY_RANGE", "FY_DATE_RANGE"));
            }

            if (string.Equals(trigger, "JRN_MIN_LINES", StringComparison.Ordinal))
            {
                return ("JRN_MIN_LINES", BusinessRuleViolationException.Create("JRN_MIN_LINES_REQUIRED", "JRN_MIN_LINES"));
            }

            if (string.Equals(trigger, "JRN_UNBALANCED", StringComparison.Ordinal))
            {
                return ("JRN_UNBALANCED", BusinessRuleViolationException.Create("JRN_UNBALANCED", "JRN_UNBALANCED"));
            }

            if (string.Equals(trigger, "JRN_IMMUTABLE", StringComparison.Ordinal))
            {
                return ("JRN_IMMUTABLE", BusinessRuleViolationException.Create("JRN_IMMUTABLE", "JRN_IMMUTABLE"));
            }

            if (string.Equals(trigger, "JRN_INVALID_TRANSITION", StringComparison.Ordinal)
                || string.Equals(trigger, "JRN_INSERT_DRAFT_ONLY", StringComparison.Ordinal))
            {
                return (trigger!, BusinessRuleViolationException.Create("JRN_IMMUTABLE", trigger));
            }

            if (string.Equals(trigger, "AUDIT_IMMUTABLE", StringComparison.Ordinal))
            {
                return ("AUDIT_IMMUTABLE", BusinessRuleViolationException.Create("BUSINESS_RULE_VIOLATION", "AUDIT_IMMUTABLE"));
            }

            if (constraintEx.ViolationKind == ConstraintViolationKind.Unique)
            {
                return ("UniqueConstraint", BusinessRuleViolationException.Create("JRN_DUPLICATE_POSTING", "JRN_UNIQUE_CONSTRAINT"));
            }

            if (constraintEx.ViolationKind == ConstraintViolationKind.ForeignKey)
            {
                return ("ForeignKeyConstraint", BusinessRuleViolationException.Create("BUSINESS_RULE_VIOLATION", "JRN_FOREIGN_KEY_VIOLATION"));
            }

            return ("ConstraintViolation", BusinessRuleViolationException.Create("BUSINESS_RULE_VIOLATION", "JRN_CONSTRAINT_VIOLATION"));
        }

        if (ex is PersistenceCorruptionException or PersistenceReadOnlyException)
        {
            return ("StorageIoFailed", ApplicationServiceException.FromCode("JRN_STORAGE_IO_FAILED"));
        }

        return ("OperationFailed", ApplicationServiceException.FromCode("JRN_OPERATION_FAILED"));
    }

    private static int CountFlattenedFailures(Exception ex) =>
        ex is AggregateException agg ? Math.Max(1, agg.Flatten().InnerExceptions.Count) : 1;

    private void LogPrimaryFailureSafe(
        string companyId,
        long journalEntryId,
        string operation,
        string primaryOutcome,
        JournalTransactionOutcomeState txState,
        Exception sanitizedPublicEx,
        Exception rawEx)
    {
        string errorCode = sanitizedPublicEx is ApplicationServiceException appEx ? appEx.ErrorCode : "NONE";
        PersistenceException? pe = sanitizedPublicEx as PersistenceException ?? rawEx as PersistenceException;
        string dbKind = pe?.DatabaseKind?.ToString() ?? "Company";
        int sqliteCode = pe?.SqliteErrorCode ?? 0;
        string triggerCode = (pe as PersistenceConstraintViolationException)?.TriggerCode ?? "NONE";

        LogJournalOperationFailed(
            _logger,
            companyId,
            journalEntryId,
            operation,
            primaryOutcome,
            txState.ToString(),
            errorCode,
            rawEx.GetType().Name,
            dbKind,
            sqliteCode,
            triggerCode,
            rawEx.HResult);
    }

    private void LogCommitFailedSafe(string companyId, long journalEntryId, string operation, Exception ex)
    {
        PersistenceException? pe = ex as PersistenceException;
        LogJournalCommitFailed(
            _logger,
            companyId,
            journalEntryId,
            operation,
            ex.GetType().Name,
            pe?.DatabaseKind?.ToString() ?? "Company",
            pe?.SqliteErrorCode ?? 0,
            ex.HResult);
    }

    private void LogRollbackFailedSafe(
        string companyId,
        long journalEntryId,
        string operation,
        string primaryOutcome,
        JournalTransactionOutcomeState txState,
        Exception rollbackEx)
    {
        LogJournalRollbackFailed(
            _logger,
            companyId,
            journalEntryId,
            operation,
            primaryOutcome,
            txState.ToString(),
            rollbackEx.GetType().Name,
            rollbackEx.HResult,
            CountFlattenedFailures(rollbackEx));
    }

    private void LogDisposalFailedSafe(
        string companyId,
        long journalEntryId,
        string operation,
        string primaryOutcome,
        JournalTransactionOutcomeState txState,
        Exception disposeEx)
    {
        LogJournalDisposalFailed(
            _logger,
            companyId,
            journalEntryId,
            operation,
            primaryOutcome,
            txState.ToString(),
            disposeEx.GetType().Name,
            disposeEx.HResult,
            CountFlattenedFailures(disposeEx));
    }

    private void LogWorkspaceLockReleaseFailedSafe(
        string companyId,
        long journalEntryId,
        string operation,
        string primaryOutcome,
        JournalTransactionOutcomeState txState,
        Exception disposeEx)
    {
        LogJournalWorkspaceLockReleaseFailed(
            _logger,
            companyId,
            journalEntryId,
            operation,
            primaryOutcome,
            txState.ToString(),
            disposeEx.GetType().Name,
            disposeEx.HResult,
            lockAvailabilityDegraded: true);
    }

    [GeneratedRegex("^[A-Za-z0-9._:-]{1,128}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdempotencyKeyRegex();

    // Strictly scalar-only [LoggerMessage] templates: NEVER accept an Exception object parameter
    // and NEVER log raw Narration, Reason, OperatorId, Party PII, SQL text, or filesystem paths.

    [LoggerMessage(
        EventId = 3501,
        Level = LogLevel.Information,
        Message = "Journal operation completed. CompanyId={CompanyId}, JournalEntryId={JournalEntryId}, FinancialYearId={FinancialYearId}, Operation={Operation}, SourceType={SourceType}, PostingAction={PostingAction}, LineCount={LineCount}, Outcome={Outcome}, AuditLogId={AuditLogId}")]
    private static partial void LogJournalOperationCompleted(
        ILogger logger,
        string companyId,
        long journalEntryId,
        long financialYearId,
        string operation,
        JournalEntrySourceType sourceType,
        JournalPostingAction postingAction,
        int lineCount,
        string outcome,
        long auditLogId);

    [LoggerMessage(
        EventId = 3502,
        Level = LogLevel.Warning,
        Message = "Journal operation failed. CompanyId={CompanyId}, JournalEntryId={JournalEntryId}, Operation={Operation}, PrimaryOutcome={PrimaryOutcome}, TransactionOutcome={TransactionOutcome}, ErrorCode={ErrorCode}, ExceptionType={ExceptionType}, DatabaseKind={DatabaseKind}, SqliteErrorCode={SqliteErrorCode}, TriggerCode={TriggerCode}, HResult={HResult}")]
    private static partial void LogJournalOperationFailed(
        ILogger logger,
        string companyId,
        long journalEntryId,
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
        EventId = 3503,
        Level = LogLevel.Error,
        Message = "Journal commit failed with uncertain outcome. CompanyId={CompanyId}, JournalEntryId={JournalEntryId}, Operation={Operation}, Phase=Commit, TransactionOutcome=Unknown, ExceptionType={ExceptionType}, DatabaseKind={DatabaseKind}, SqliteErrorCode={SqliteErrorCode}, HResult={HResult}")]
    private static partial void LogJournalCommitFailed(
        ILogger logger,
        string companyId,
        long journalEntryId,
        string operation,
        string exceptionType,
        string databaseKind,
        int sqliteErrorCode,
        int hResult);

    [LoggerMessage(
        EventId = 3504,
        Level = LogLevel.Error,
        Message = "Journal rollback cleanup failed. CompanyId={CompanyId}, JournalEntryId={JournalEntryId}, Operation={Operation}, Phase=Rollback, PrimaryOutcome={PrimaryOutcome}, TransactionOutcome={TransactionOutcome}, CleanupExceptionType={CleanupExceptionType}, CleanupHResult={CleanupHResult}, CleanupFailureCount={CleanupFailureCount}")]
    private static partial void LogJournalRollbackFailed(
        ILogger logger,
        string companyId,
        long journalEntryId,
        string operation,
        string primaryOutcome,
        string transactionOutcome,
        string cleanupExceptionType,
        int cleanupHResult,
        int cleanupFailureCount);

    [LoggerMessage(
        EventId = 3505,
        Level = LogLevel.Error,
        Message = "Journal disposal cleanup failed. CompanyId={CompanyId}, JournalEntryId={JournalEntryId}, Operation={Operation}, Phase=Dispose, PrimaryOutcome={PrimaryOutcome}, TransactionOutcome={TransactionOutcome}, CleanupExceptionType={CleanupExceptionType}, CleanupHResult={CleanupHResult}, CleanupFailureCount={CleanupFailureCount}")]
    private static partial void LogJournalDisposalFailed(
        ILogger logger,
        string companyId,
        long journalEntryId,
        string operation,
        string primaryOutcome,
        string transactionOutcome,
        string cleanupExceptionType,
        int cleanupHResult,
        int cleanupFailureCount);

    [LoggerMessage(
        EventId = 3506,
        Level = LogLevel.Critical,
        Message = "Journal workspace-lock release failed. CompanyId={CompanyId}, JournalEntryId={JournalEntryId}, Operation={Operation}, Phase=WorkspaceLockRelease, PrimaryOutcome={PrimaryOutcome}, TransactionOutcome={TransactionOutcome}, CleanupExceptionType={CleanupExceptionType}, CleanupHResult={CleanupHResult}, LockAvailabilityDegraded={LockAvailabilityDegraded}")]
    private static partial void LogJournalWorkspaceLockReleaseFailed(
        ILogger logger,
        string companyId,
        long journalEntryId,
        string operation,
        string primaryOutcome,
        string transactionOutcome,
        string cleanupExceptionType,
        int cleanupHResult,
        bool lockAvailabilityDegraded);
}

