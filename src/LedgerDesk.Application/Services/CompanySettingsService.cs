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
/// Application service providing atomic, audited, fail-closed management of <c>company_settings</c>
/// (<c>PO-2</c>, <c>DEC-P101A-01</c>..`<c>DEC-P101A-06.2</c>`).
/// </summary>
/// <remarks>
/// Uses manually controlled <c>try / catch / finally</c> <see cref="IUnitOfWork"/> lifetime management
/// so rollback or disposal failures never replace primary sanitized exceptions. Emits scalar-only
/// structured logs via <c>[LoggerMessage]</c> and never passes raw <see cref="Exception"/> objects
/// or untrusted messages to ordinary <see cref="ILogger"/> sinks.
/// </remarks>
public sealed partial class CompanySettingsService : ICompanySettingsService
{
    private const string EntityTypeCompanySetting = "CompanySetting";
    private const string SanitizedCancellationMessage = "The company settings operation was canceled.";
    private const string SanitizedLockUnavailableMessage = "Workspace lock is currently unavailable for the requested company settings operation.";
    private const int MaxReasonLength = 500;
    private const int MaxOperatorIdLength = 128;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly IUnitOfWorkFactory _unitOfWorkFactory;
    private readonly ICompanySettingsRepository _settingsRepository;
    private readonly IAuditLogRepository _auditLogRepository;
    private readonly CompanySettingRedactionPolicy _redactionPolicy;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<CompanySettingsService> _logger;

    private enum SettingsTransactionOutcomeState
    {
        NotStarted = 0,
        Active = 1,
        Committed = 2,
        RolledBack = 3,
        Unknown = 4
    }

    private sealed class MutationExecutionState
    {
        public SettingsTransactionOutcomeState TxState { get; set; } = SettingsTransactionOutcomeState.NotStarted;

        public Exception? PrimaryPublicException { get; set; }

        public string PrimaryOutcome { get; set; } = "None";

        public bool CommitEntered { get; set; }

        public bool RollbackPermitted { get; set; }

        public bool RollbackAttempted { get; set; }

        public bool DisposalAttempted { get; set; }
    }

    public CompanySettingsService(
        IUnitOfWorkFactory unitOfWorkFactory,
        ICompanySettingsRepository settingsRepository,
        IAuditLogRepository auditLogRepository,
        CompanySettingRedactionPolicy redactionPolicy,
        TimeProvider timeProvider,
        ILogger<CompanySettingsService> logger)
    {
        _unitOfWorkFactory = Guard.NotNull(unitOfWorkFactory);
        _settingsRepository = Guard.NotNull(settingsRepository);
        _auditLogRepository = Guard.NotNull(auditLogRepository);
        _redactionPolicy = Guard.NotNull(redactionPolicy);
        _timeProvider = Guard.NotNull(timeProvider);
        _logger = Guard.NotNull(logger);
    }

    public async Task<CompanySettingRecord?> GetByKeyAsync(
        string companyId,
        string settingKey,
        CancellationToken cancellationToken = default)
    {
        string validatedCompanyId = ValidateCompanyId(companyId);
        string canonicalKey = CompanySettingRedactionPolicy.ValidateAndCanonicalizeKey(settingKey);
        string keyRef = _redactionPolicy.GetSafeKeyIdentifier(canonicalKey, _redactionPolicy.IsStaticallyRedacted(canonicalKey));

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await _settingsRepository
                .GetByKeyAsync(validatedCompanyId, canonicalKey, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, cancellationToken);
            LogPrimaryFailureSafe(validatedCompanyId, keyRef, "Get", primaryOutcome, SettingsTransactionOutcomeState.NotStarted, sanitized, ex);
            throw sanitized;
        }
    }

    public async Task<IReadOnlyList<CompanySettingRecord>> ListAllAsync(
        string companyId,
        CancellationToken cancellationToken = default)
    {
        string validatedCompanyId = ValidateCompanyId(companyId);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await _settingsRepository
                .ListAllAsync(validatedCompanyId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (string primaryOutcome, Exception sanitized) = ClassifyAndSanitizePreCommitFailure(ex, cancellationToken);
            LogPrimaryFailureSafe(validatedCompanyId, "<all>", "List", primaryOutcome, SettingsTransactionOutcomeState.NotStarted, sanitized, ex);
            throw sanitized;
        }
    }

    public async Task<CompanySettingMutationResult> UpsertAsync(
        UpsertCompanySettingRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            throw ApplicationValidationException.Create("SETTING_VALUE_INVALID", "Request");
        }

        string validatedCompanyId = ValidateCompanyId(request.CompanyId);
        string canonicalKey = CompanySettingRedactionPolicy.ValidateAndCanonicalizeKey(request.SettingKey);
        ValidateSettingValue(request.SettingValue, request.ValueType);
        string? normalizedReason = ValidateOptionalAuditMetadata(request.Reason, MaxReasonLength, "Reason");
        string? normalizedOperatorId = ValidateOptionalAuditMetadata(request.OperatorId, MaxOperatorIdLength, "OperatorId");

        string keyRef = _redactionPolicy.GetSafeKeyIdentifier(
            canonicalKey,
            request.IsSensitive || _redactionPolicy.IsStaticallyRedacted(canonicalKey));

        IUnitOfWork? uow = null;
        MutationExecutionState state = new();
        CompanySettingMutationResult? result = null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            uow = await _unitOfWorkFactory
                .CreateCompanyUnitOfWorkAsync(validatedCompanyId, cancellationToken)
                .ConfigureAwait(false);

            await uow.BeginImmediateAsync(cancellationToken).ConfigureAwait(false);
            state.TxState = SettingsTransactionOutcomeState.Active;

            CompanySettingRecord? existing = await _settingsRepository
                .GetByKeyAsync(uow, canonicalKey, cancellationToken)
                .ConfigureAwait(false);

            bool wasCreated = existing is null;
            bool staticRedacted = _redactionPolicy.IsStaticallyRedacted(canonicalKey);
            bool priorWasSensitive = false;

            if (existing is not null && !request.IsSensitive && !staticRedacted)
            {
                priorWasSensitive = await ResolvePriorStickySensitivityAsync(
                        uow,
                        canonicalKey,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            bool forceNewRedacted = request.IsSensitive || staticRedacted || priorWasSensitive;
            bool forcePrevRedacted = request.IsSensitive || staticRedacted || priorWasSensitive;

            RedactedSettingAuditSnapshot? previousSnapshot = existing is not null
                ? _redactionPolicy.BuildAuditSnapshot(existing.SettingKey, existing.SettingValue, existing.ValueType, forcePrevRedacted)
                : null;

            RedactedSettingAuditSnapshot newSnapshot = _redactionPolicy.BuildAuditSnapshot(
                canonicalKey,
                request.SettingValue,
                request.ValueType,
                forceNewRedacted);

            bool wasRedacted = (previousSnapshot?.IsRedacted ?? false) || newSnapshot.IsRedacted;
            string auditEntityId = _redactionPolicy.GetSafeKeyIdentifier(canonicalKey, wasRedacted);
            keyRef = auditEntityId;

            DateTimeOffset nowUtc = _timeProvider.GetUtcNow().ToUniversalTime();
            CompanySettingRecord newRecord = new()
            {
                SettingKey = canonicalKey,
                SettingValue = request.SettingValue,
                ValueType = request.ValueType,
                UpdatedAtUtc = nowUtc
            };

            await _settingsRepository.UpsertAsync(uow, newRecord, cancellationToken).ConfigureAwait(false);

            AuditLogRecord auditEntry = new()
            {
                EntityType = EntityTypeCompanySetting,
                EntityId = auditEntityId,
                Operation = wasCreated ? "Create" : "Update",
                OccurredAtUtc = nowUtc,
                PreviousStateJson = previousSnapshot?.AuditStateJson,
                NewStateJson = newSnapshot.AuditStateJson,
                Reason = normalizedReason,
                OperatorId = normalizedOperatorId
            };

            long auditLogId = await _auditLogRepository.AppendAsync(uow, auditEntry, cancellationToken).ConfigureAwait(false);

            // Explicit pre-COMMIT cancellation check BEFORE entering CommitAsync (Rev 4 / Rev 8).
            cancellationToken.ThrowIfCancellationRequested();

            state.CommitEntered = true;
            await uow.CommitAsync(cancellationToken).ConfigureAwait(false);
            state.TxState = SettingsTransactionOutcomeState.Committed;

            result = new CompanySettingMutationResult(newRecord, wasCreated, auditLogId, wasRedacted);
            LogSettingsMutationSucceeded(
                _logger,
                validatedCompanyId,
                keyRef,
                request.ValueType,
                wasCreated ? "Create" : "Update",
                wasRedacted,
                auditLogId);
        }
        catch (Exception ex)
        {
            HandleMutationCatch(
                ex,
                uow,
                validatedCompanyId,
                keyRef,
                "Set",
                state,
                cancellationToken);
        }
        finally
        {
            await ExecuteMutationCleanupFinallyAsync(
                    uow,
                    validatedCompanyId,
                    keyRef,
                    "Set",
                    state)
                .ConfigureAwait(false);
        }

        if (state.PrimaryPublicException is not null)
        {
            throw state.PrimaryPublicException;
        }

        return result!;
    }

    public async Task<CompanySettingDeleteResult> DeleteAsync(
        DeleteCompanySettingRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            throw ApplicationValidationException.Create("SETTING_VALUE_INVALID", "Request");
        }

        string validatedCompanyId = ValidateCompanyId(request.CompanyId);
        string canonicalKey = CompanySettingRedactionPolicy.ValidateAndCanonicalizeKey(request.SettingKey);
        string? normalizedReason = ValidateOptionalAuditMetadata(request.Reason, MaxReasonLength, "Reason");
        string? normalizedOperatorId = ValidateOptionalAuditMetadata(request.OperatorId, MaxOperatorIdLength, "OperatorId");

        string keyRef = _redactionPolicy.GetSafeKeyIdentifier(
            canonicalKey,
            request.IsSensitive || _redactionPolicy.IsStaticallyRedacted(canonicalKey));

        IUnitOfWork? uow = null;
        MutationExecutionState state = new();
        CompanySettingDeleteResult? result = null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            uow = await _unitOfWorkFactory
                .CreateCompanyUnitOfWorkAsync(validatedCompanyId, cancellationToken)
                .ConfigureAwait(false);

            await uow.BeginImmediateAsync(cancellationToken).ConfigureAwait(false);
            state.TxState = SettingsTransactionOutcomeState.Active;

            CompanySettingRecord? existing = await _settingsRepository
                .GetByKeyAsync(uow, canonicalKey, cancellationToken)
                .ConfigureAwait(false);

            if (existing is null)
            {
                // Missing-key delete is a clean no-op with zero audit rows.
                state.RollbackAttempted = true;
                await uow.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                state.TxState = SettingsTransactionOutcomeState.RolledBack;
                result = new CompanySettingDeleteResult(Deleted: false, AuditLogId: null, WasRedacted: false);
            }
            else
            {
                bool staticRedacted = _redactionPolicy.IsStaticallyRedacted(canonicalKey);
                bool priorWasSensitive = false;
                if (!request.IsSensitive && !staticRedacted)
                {
                    priorWasSensitive = await ResolvePriorStickySensitivityAsync(
                            uow,
                            canonicalKey,
                            cancellationToken)
                        .ConfigureAwait(false);
                }

                bool forcePrevRedacted = request.IsSensitive || staticRedacted || priorWasSensitive;
                RedactedSettingAuditSnapshot previousSnapshot = _redactionPolicy.BuildAuditSnapshot(
                    existing.SettingKey,
                    existing.SettingValue,
                    existing.ValueType,
                    forcePrevRedacted);

                bool wasRedacted = previousSnapshot.IsRedacted;
                string auditEntityId = _redactionPolicy.GetSafeKeyIdentifier(canonicalKey, wasRedacted);
                keyRef = auditEntityId;

                bool deleted = await _settingsRepository
                    .DeleteAsync(uow, canonicalKey, cancellationToken)
                    .ConfigureAwait(false);

                if (!deleted)
                {
                    state.RollbackAttempted = true;
                    await uow.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                    state.TxState = SettingsTransactionOutcomeState.RolledBack;
                    result = new CompanySettingDeleteResult(Deleted: false, AuditLogId: null, WasRedacted: false);
                }
                else
                {
                    DateTimeOffset nowUtc = _timeProvider.GetUtcNow().ToUniversalTime();
                    AuditLogRecord auditEntry = new()
                    {
                        EntityType = EntityTypeCompanySetting,
                        EntityId = auditEntityId,
                        Operation = "Delete",
                        OccurredAtUtc = nowUtc,
                        PreviousStateJson = previousSnapshot.AuditStateJson,
                        NewStateJson = null,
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
                    state.TxState = SettingsTransactionOutcomeState.Committed;

                    result = new CompanySettingDeleteResult(Deleted: true, AuditLogId: auditLogId, WasRedacted: wasRedacted);
                    LogSettingsMutationSucceeded(
                        _logger,
                        validatedCompanyId,
                        keyRef,
                        existing.ValueType,
                        "Delete",
                        wasRedacted,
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
                keyRef,
                "Delete",
                state,
                cancellationToken);
        }
        finally
        {
            await ExecuteMutationCleanupFinallyAsync(
                    uow,
                    validatedCompanyId,
                    keyRef,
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

    private void HandleMutationCatch(
        Exception ex,
        IUnitOfWork? uow,
        string companyId,
        string keyRef,
        string operation,
        MutationExecutionState state,
        CancellationToken cancellationToken)
    {
        if (!state.CommitEntered)
        {
            state.RollbackPermitted = state.TxState == SettingsTransactionOutcomeState.Active;
            (state.PrimaryOutcome, state.PrimaryPublicException) = ClassifyAndSanitizePreCommitFailure(ex, cancellationToken);
            LogPrimaryFailureSafe(companyId, keyRef, operation, state.PrimaryOutcome, state.TxState, state.PrimaryPublicException, ex);
            return;
        }

        // CommitAsync was entered and threw (DEC-P101A-06 Option B: inspect LastTransactionOutcome).
        UnitOfWorkTransactionOutcome uowOutcome = uow?.LastTransactionOutcome ?? UnitOfWorkTransactionOutcome.CommitUncertain;

        if (uowOutcome == UnitOfWorkTransactionOutcome.PreCommitCanceled && ex is OperationCanceledException oce)
        {
            state.RollbackPermitted = true;
            state.PrimaryOutcome = "Canceled";
            state.PrimaryPublicException = CreateSanitizedCancellation(oce, cancellationToken);
            LogPrimaryFailureSafe(companyId, keyRef, operation, state.PrimaryOutcome, state.TxState, state.PrimaryPublicException, ex);
            return;
        }

        if (uowOutcome == UnitOfWorkTransactionOutcome.Committed)
        {
            state.RollbackPermitted = false;
            state.TxState = SettingsTransactionOutcomeState.Committed;
            state.PrimaryOutcome = "CommittedPostCommitFailure";
            bool isLockFailure = ContainsExceptionType<WorkspaceLockUnavailableException>(ex);
            state.PrimaryPublicException = isLockFailure
                ? ApplicationServiceException.FromCode("SETTINGS_COMMITTED_WORKSPACE_LOCK_RELEASE_FAILED")
                : ApplicationServiceException.FromCode("SETTINGS_COMMITTED_DISPOSAL_FAILED");
            LogDisposalFailedSafe(companyId, keyRef, operation, state.PrimaryOutcome, state.TxState, ex);
            return;
        }

        // CommitUncertain / CommitAttempted / unprovable outcome: fail closed as Unknown, 0 explicit rollbacks, 0 retries.
        state.RollbackPermitted = false;
        state.TxState = SettingsTransactionOutcomeState.Unknown;
        state.PrimaryOutcome = "CommitUncertain";
        LogCommitFailedSafe(companyId, keyRef, operation, ex);
        state.PrimaryPublicException = ApplicationServiceException.FromCode("SETTINGS_TRANSACTION_OUTCOME_UNKNOWN");
    }

    private async Task ExecuteMutationCleanupFinallyAsync(
        IUnitOfWork? uow,
        string companyId,
        string keyRef,
        string operation,
        MutationExecutionState state)
    {
        // Step 6: Explicit rollback strictly at most once, ONLY for proven pre-COMMIT failure with active tx.
        if (uow is not null && state.RollbackPermitted && !state.RollbackAttempted && uow.HasActiveTransaction)
        {
            state.RollbackAttempted = true;
            try
            {
                await uow.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                state.TxState = SettingsTransactionOutcomeState.RolledBack;
            }
            catch (Exception rollbackEx)
            {
                // Preserve RolledBack if provider rollback succeeded and only tx disposal failed (Option B).
                state.TxState = uow.LastTransactionOutcome == UnitOfWorkTransactionOutcome.RolledBack
                    ? SettingsTransactionOutcomeState.RolledBack
                    : SettingsTransactionOutcomeState.Unknown;

                LogRollbackFailedSafe(companyId, keyRef, operation, state.PrimaryOutcome, state.TxState, rollbackEx);
                // Never replace state.PrimaryPublicException!
            }
        }

        // Steps 7 & 8: Asynchronous disposal & workspace-lock release — strictly ONCE, sequential AFTER rollback.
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

                // Preserve terminal states: Committed stays Committed; RolledBack stays RolledBack!
                if (state.TxState == SettingsTransactionOutcomeState.Active)
                {
                    state.TxState = SettingsTransactionOutcomeState.Unknown;
                }

                if (isLockReleaseFailure)
                {
                    LogWorkspaceLockReleaseFailedSafe(companyId, keyRef, operation, state.PrimaryOutcome, state.TxState, disposeEx);
                }
                else
                {
                    LogDisposalFailedSafe(companyId, keyRef, operation, state.PrimaryOutcome, state.TxState, disposeEx);
                }

                // Never replace an existing PrimaryPublicException; never silently swallow post-commit failure;
                // never classify a post-commit disposal OperationCanceledException as ordinary cancellation!
                if (state.PrimaryPublicException is null)
                {
                    if (state.TxState == SettingsTransactionOutcomeState.Committed)
                    {
                        state.PrimaryPublicException = isLockReleaseFailure
                            ? ApplicationServiceException.FromCode("SETTINGS_COMMITTED_WORKSPACE_LOCK_RELEASE_FAILED")
                            : ApplicationServiceException.FromCode("SETTINGS_COMMITTED_DISPOSAL_FAILED");
                    }
                    else
                    {
                        state.PrimaryPublicException = isLockReleaseFailure
                            ? ApplicationServiceException.FromCode("SETTINGS_WORKSPACE_LOCK_RELEASE_FAILED")
                            : ApplicationServiceException.FromCode("SETTINGS_OPERATION_FAILED");
                    }
                }
            }
        }
    }

    private async Task<bool> ResolvePriorStickySensitivityAsync(
        IUnitOfWork uow,
        string canonicalKey,
        CancellationToken cancellationToken)
    {
        string hashedKey = CompanySettingRedactionPolicy.FormatPseudonymizedKey(canonicalKey);

        IReadOnlyList<AuditLogRecord> canonicalHistory = await _auditLogRepository
            .GetByEntityAsync(uow, EntityTypeCompanySetting, canonicalKey, cancellationToken)
            .ConfigureAwait(false);

        IReadOnlyList<AuditLogRecord> hashedHistory = await _auditLogRepository
            .GetByEntityAsync(uow, EntityTypeCompanySetting, hashedKey, cancellationToken)
            .ConfigureAwait(false);

        List<AuditLogRecord> combined = [.. canonicalHistory, .. hashedHistory];
        if (combined.Count == 0)
        {
            // Existing row in company_settings has zero prior audit history -> fail closed to redacted.
            return true;
        }

        combined.Sort(static (a, b) =>
        {
            int cmp = a.OccurredAtUtc.CompareTo(b.OccurredAtUtc);
            return cmp != 0 ? cmp : a.AuditLogId.CompareTo(b.AuditLogId);
        });

        // Find the latest contiguous lifecycle starting from the most recent Create (or start of history).
        int startIndex = 0;
        for (int i = combined.Count - 1; i >= 0; i--)
        {
            if (string.Equals(combined[i].Operation, "Delete", StringComparison.Ordinal))
            {
                startIndex = i + 1;
                break;
            }
        }

        if (startIndex >= combined.Count)
        {
            // Latest audit entry is Delete, yet a live row exists -> state inconsistent -> fail closed!
            return true;
        }

        for (int i = startIndex; i < combined.Count; i++)
        {
            AuditLogRecord entry = combined[i];
            if (SnapshotIndicatesRedactedOrUnreadable(entry.NewStateJson, requirePresent: true)
                || (entry.PreviousStateJson is not null
                    && SnapshotIndicatesRedactedOrUnreadable(entry.PreviousStateJson, requirePresent: false)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool SnapshotIndicatesRedactedOrUnreadable(string? json, bool requirePresent)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return requirePresent;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return true;
            }

            if (!doc.RootElement.TryGetProperty("isRedacted", out JsonElement isRedactedProp)
                || isRedactedProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return true;
            }

            return isRedactedProp.GetBoolean();
        }
        catch (JsonException)
        {
            // Malformed or unreadable prior audit JSON -> fail closed to redacted.
            return true;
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

            // Mixed AggregateException (e.g., OperationCanceledException + PersistenceException + cleanup failure):
            // NEVER blindly classify as ordinary cancellation!
            PersistenceException? persistence = flattened.OfType<PersistenceException>().FirstOrDefault();
            if (persistence is not null)
            {
                return ("PersistenceError", SanitizePersistenceException(persistence));
            }

            return ("UnexpectedError", ApplicationServiceException.FromCode("SETTINGS_OPERATION_FAILED"));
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

        if (ex is JsonException or EncoderFallbackException or FormatException or OverflowException)
        {
            return ("ApplicationError", ApplicationValidationException.Create("SETTING_VALUE_INVALID_JSON", "SettingValue"));
        }

        if (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return ("StorageIoError", ApplicationServiceException.FromCode("SETTINGS_STORAGE_IO_FAILED"));
        }

        return ("UnexpectedError", ApplicationServiceException.FromCode("SETTINGS_OPERATION_FAILED"));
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
            : "SETTINGS_OPERATION_FAILED";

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
        string safeOp = SanitizeSafeToken(ex.OperationName) ?? "CompanySettings";
        return ex switch
        {
            PersistenceBusyException => new PersistenceBusyException(
                "SQLite database is temporarily busy or locked during the company settings operation.",
                ex.DatabaseKind,
                safeOp,
                ex.SqliteErrorCode,
                ex.SqliteExtendedErrorCode),

            PersistenceReadOnlyException => new PersistenceReadOnlyException(
                "Write operation rejected by read-only SQLite connection or storage during the company settings operation.",
                ex.DatabaseKind,
                safeOp,
                ex.SqliteErrorCode,
                ex.SqliteExtendedErrorCode),

            PersistenceCorruptionException => new PersistenceCorruptionException(
                "SQLite storage corruption or I/O failure detected during the company settings operation.",
                ex.DatabaseKind,
                safeOp,
                ex.SqliteErrorCode,
                ex.SqliteExtendedErrorCode),

            PersistenceConstraintViolationException cve => new PersistenceConstraintViolationException(
                cve.ViolationKind,
                SanitizeCanonicalTriggerCode(cve.TriggerCode),
                "A database constraint rejected the company settings operation.",
                cve.DatabaseKind,
                safeOp,
                cve.SqliteErrorCode,
                cve.SqliteExtendedErrorCode),

            DatabaseNotReadyException dnre => new DatabaseNotReadyException(
                dnre.DatabaseKind ?? DatabaseKind.Company,
                dnre.CurrentSchemaVersion,
                dnre.ExpectedSchemaVersion,
                "The target company database is not ready for the requested settings operation.",
                safeOp),

            _ => new PersistenceException(
                "A database persistence error occurred during the company settings operation.",
                ex.DatabaseKind,
                safeOp,
                ex.SqliteErrorCode,
                ex.SqliteExtendedErrorCode,
                ex.IsTransient)
        };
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

    private static string ValidateCompanyId(string? companyId)
    {
        if (companyId is null || !CanonicalUuidV4Regex().IsMatch(companyId))
        {
            throw ApplicationValidationException.Create("COMPANY_ID_INVALID", "CompanyId");
        }

        return companyId;
    }

    private static void ValidateSettingValue(string? settingValue, CompanySettingValueType valueType)
    {
        if (!Enum.IsDefined(valueType))
        {
            throw ApplicationValidationException.Create("SETTING_VALUE_TYPE_INVALID", "ValueType");
        }

        if (settingValue is null)
        {
            throw ApplicationValidationException.Create("SETTING_VALUE_INVALID", "SettingValue");
        }

        if (settingValue.Contains('\0', StringComparison.Ordinal))
        {
            throw ApplicationValidationException.Create("SETTING_VALUE_INVALID", "SettingValue");
        }

        try
        {
            AuditPayloadSerializer.ValidateUtf16Surrogates(settingValue);
        }
        catch (ApplicationValidationException)
        {
            throw ApplicationValidationException.Create("SETTING_VALUE_INVALID_UNICODE", "SettingValue");
        }

        int byteCount = StrictUtf8.GetByteCount(settingValue);
        if (byteCount > CompanySettingRedactionPolicy.MaxSettingValueBytes)
        {
            throw ApplicationValidationException.Create("SETTING_VALUE_TOO_LARGE", "SettingValue");
        }

        switch (valueType)
        {
            case CompanySettingValueType.String:
                break;

            case CompanySettingValueType.Integer:
                if (!StrictIntegerRegex().IsMatch(settingValue)
                    || !long.TryParse(settingValue, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
                {
                    throw ApplicationValidationException.Create("SETTING_VALUE_INVALID_INTEGER", "SettingValue");
                }

                break;

            case CompanySettingValueType.Boolean:
                if (!string.Equals(settingValue, "true", StringComparison.Ordinal)
                    && !string.Equals(settingValue, "false", StringComparison.Ordinal))
                {
                    throw ApplicationValidationException.Create("SETTING_VALUE_INVALID_BOOLEAN", "SettingValue");
                }

                break;

            case CompanySettingValueType.Json:
                try
                {
                    _ = AuditPayloadSerializer.CanonicalizeJson(settingValue);
                }
                catch (ApplicationValidationException ave)
                {
                    throw ApplicationValidationException.Create(ave.ErrorCode, "SettingValue");
                }

                break;

            default:
                throw ApplicationValidationException.Create("SETTING_VALUE_TYPE_INVALID", "ValueType");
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

    private void LogPrimaryFailureSafe(
        string companyId,
        string keyRef,
        string operation,
        string primaryOutcome,
        SettingsTransactionOutcomeState txState,
        Exception sanitizedPublicEx,
        Exception rawEx)
    {
        string errorCode = sanitizedPublicEx is ApplicationServiceException appEx ? appEx.ErrorCode : "NONE";
        PersistenceException? pe = sanitizedPublicEx as PersistenceException ?? rawEx as PersistenceException;
        string dbKind = pe?.DatabaseKind?.ToString() ?? "Company";
        int? sqliteCode = pe?.SqliteErrorCode;
        string triggerCode = (pe as PersistenceConstraintViolationException)?.TriggerCode ?? "NONE";

        LogSettingsOperationFailed(
            _logger,
            companyId,
            keyRef,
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

    private void LogCommitFailedSafe(string companyId, string keyRef, string operation, Exception ex)
    {
        PersistenceException? pe = ex as PersistenceException;
        LogSettingsCommitFailed(
            _logger,
            companyId,
            keyRef,
            operation,
            ex.GetType().Name,
            pe?.DatabaseKind?.ToString() ?? "Company",
            pe?.SqliteErrorCode ?? 0,
            ex.HResult);
    }

    private void LogRollbackFailedSafe(
        string companyId,
        string keyRef,
        string operation,
        string primaryOutcome,
        SettingsTransactionOutcomeState txState,
        Exception rollbackEx)
    {
        LogSettingsRollbackFailed(
            _logger,
            companyId,
            keyRef,
            operation,
            primaryOutcome,
            txState.ToString(),
            rollbackEx.GetType().Name,
            rollbackEx.HResult,
            CountFlattenedFailures(rollbackEx));
    }

    private void LogDisposalFailedSafe(
        string companyId,
        string keyRef,
        string operation,
        string primaryOutcome,
        SettingsTransactionOutcomeState txState,
        Exception disposeEx)
    {
        LogSettingsDisposalFailed(
            _logger,
            companyId,
            keyRef,
            operation,
            primaryOutcome,
            txState.ToString(),
            disposeEx.GetType().Name,
            disposeEx.HResult,
            CountFlattenedFailures(disposeEx));
    }

    private void LogWorkspaceLockReleaseFailedSafe(
        string companyId,
        string keyRef,
        string operation,
        string primaryOutcome,
        SettingsTransactionOutcomeState txState,
        Exception disposeEx)
    {
        LogSettingsWorkspaceLockReleaseFailed(
            _logger,
            companyId,
            keyRef,
            operation,
            primaryOutcome,
            txState.ToString(),
            disposeEx.GetType().Name,
            disposeEx.HResult,
            lockAvailabilityDegraded: true);
    }

    [GeneratedRegex("^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$", RegexOptions.CultureInvariant)]
    private static partial Regex CanonicalUuidV4Regex();

    [GeneratedRegex("^-?(0|[1-9][0-9]*)$", RegexOptions.CultureInvariant)]
    private static partial Regex StrictIntegerRegex();

    [GeneratedRegex("^[A-Z0-9_]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex CanonicalTriggerCodeRegex();

    [GeneratedRegex("^[A-Za-z0-9_.]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeOperationNameRegex();

    // Strictly scalar-only [LoggerMessage] templates: NEVER accept an Exception object parameter!

    [LoggerMessage(
        EventId = 3101,
        Level = LogLevel.Information,
        Message = "Company setting mutation committed. CompanyId={CompanyId}, SettingKeyRef={SettingKeyRef}, ValueType={ValueType}, Operation={Operation}, WasRedacted={WasRedacted}, AuditLogId={AuditLogId}")]
    private static partial void LogSettingsMutationSucceeded(
        ILogger logger,
        string companyId,
        string settingKeyRef,
        CompanySettingValueType valueType,
        string operation,
        bool wasRedacted,
        long auditLogId);

    [LoggerMessage(
        EventId = 3102,
        Level = LogLevel.Warning,
        Message = "Company setting operation failed. CompanyId={CompanyId}, SettingKeyRef={SettingKeyRef}, Operation={Operation}, PrimaryOutcome={PrimaryOutcome}, TransactionOutcome={TransactionOutcome}, ErrorCode={ErrorCode}, ExceptionType={ExceptionType}, DatabaseKind={DatabaseKind}, SqliteErrorCode={SqliteErrorCode}, TriggerCode={TriggerCode}, HResult={HResult}")]
    private static partial void LogSettingsOperationFailed(
        ILogger logger,
        string companyId,
        string settingKeyRef,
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
        EventId = 3103,
        Level = LogLevel.Error,
        Message = "Company setting commit failed with uncertain outcome. CompanyId={CompanyId}, SettingKeyRef={SettingKeyRef}, Operation={Operation}, Phase=Commit, TransactionOutcome=Unknown, ExceptionType={ExceptionType}, DatabaseKind={DatabaseKind}, SqliteErrorCode={SqliteErrorCode}, HResult={HResult}")]
    private static partial void LogSettingsCommitFailed(
        ILogger logger,
        string companyId,
        string settingKeyRef,
        string operation,
        string exceptionType,
        string databaseKind,
        int sqliteErrorCode,
        int hResult);

    [LoggerMessage(
        EventId = 3104,
        Level = LogLevel.Error,
        Message = "Company setting rollback cleanup failed. CompanyId={CompanyId}, SettingKeyRef={SettingKeyRef}, Operation={Operation}, Phase=Rollback, PrimaryOutcome={PrimaryOutcome}, TransactionOutcome={TransactionOutcome}, CleanupExceptionType={CleanupExceptionType}, CleanupHResult={CleanupHResult}, CleanupFailureCount={CleanupFailureCount}")]
    private static partial void LogSettingsRollbackFailed(
        ILogger logger,
        string companyId,
        string settingKeyRef,
        string operation,
        string primaryOutcome,
        string transactionOutcome,
        string cleanupExceptionType,
        int cleanupHResult,
        int cleanupFailureCount);

    [LoggerMessage(
        EventId = 3105,
        Level = LogLevel.Error,
        Message = "Company setting disposal cleanup failed. CompanyId={CompanyId}, SettingKeyRef={SettingKeyRef}, Operation={Operation}, Phase=Dispose, PrimaryOutcome={PrimaryOutcome}, TransactionOutcome={TransactionOutcome}, CleanupExceptionType={CleanupExceptionType}, CleanupHResult={CleanupHResult}, CleanupFailureCount={CleanupFailureCount}")]
    private static partial void LogSettingsDisposalFailed(
        ILogger logger,
        string companyId,
        string settingKeyRef,
        string operation,
        string primaryOutcome,
        string transactionOutcome,
        string cleanupExceptionType,
        int cleanupHResult,
        int cleanupFailureCount);

    [LoggerMessage(
        EventId = 3106,
        Level = LogLevel.Critical,
        Message = "Company setting workspace-lock release failed. CompanyId={CompanyId}, SettingKeyRef={SettingKeyRef}, Operation={Operation}, Phase=WorkspaceLockRelease, PrimaryOutcome={PrimaryOutcome}, TransactionOutcome={TransactionOutcome}, CleanupExceptionType={CleanupExceptionType}, CleanupHResult={CleanupHResult}, LockAvailabilityDegraded={LockAvailabilityDegraded}")]
    private static partial void LogSettingsWorkspaceLockReleaseFailed(
        ILogger logger,
        string companyId,
        string settingKeyRef,
        string operation,
        string primaryOutcome,
        string transactionOutcome,
        string cleanupExceptionType,
        int cleanupHResult,
        bool lockAvailabilityDegraded);
}

