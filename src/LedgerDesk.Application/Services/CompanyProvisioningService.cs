using System.Globalization;
using System.Security.Cryptography;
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
/// Internal fault-injection stages exposed strictly to <c>LedgerDesk.Integration.Tests</c>
/// for deterministic crash, uncertain-commit, and concurrent-change verification without
/// weakening production behavior.
/// </summary>
internal enum ProvisioningFaultStage
{
    BeforeRegistryTx1 = 0,
    AfterRegistryTx1BeforeMigrate = 1,
    AfterMigrateBeforeCompanyTx2 = 2,
    DuringCompanyTx2AfterProfile = 3,
    DuringCompanyTx2AfterCoa = 4,
    AfterCompanyTx2BeforeRegistryTx3 = 5,
    AfterRegistryTx3BeforeReadBack = 6,
    AfterP3TxABeforeRegistryTxB = 7,
    AfterP3RegistryTxBBeforeReadBack = 8
}

internal delegate void ProvisioningFaultHook(ProvisioningFaultStage stage, string companyId);

/// <summary>
/// Application service owning controlled company provisioning, fresh-workspace Registry bootstrap
/// (<c>DEC-P95-02</c> compatible), caller-driven crash recovery (<c>F4a</c>/<c>F4b</c>/<c>F4c</c>,
/// <c>P0</c>–<c>P3</c>, <c>F8</c>, <c>F10</c>), P3 Phase 1/2 operator recovery
/// (<c>DEC-P10-07.2</c> Option 3, <c>DEC-P10-07.4</c>–<c>07.9</c> Option A), and
/// <see cref="CompanyProvisioningState.Ready"/> lookup/listing/<c>TouchCompanyLastOpenedAsync</c>
/// (<c>DEC-P101D-01</c> through <c>DEC-P101D-07</c>).
/// </summary>
public sealed partial class CompanyProvisioningService : ICompanyProvisioningService
{
    private const string EntityTypeCompanyProvisioning = "CompanyProvisioning";
    private const string OperationProvisionSeeded = "ProvisionSeeded";
    private const string OperationProvisionRepairAuthorized = "ProvisionRepairAuthorized";
    private const int ManifestFormatVersion = 1;
    private const int ExpectedCompanySchemaVersion = 2;
    private const int ExpectedRegistrySchemaVersion = 2;
    private const int MaxCompanyNameLength = 200;
    private const int MaxProfileTextLength = 256;
    private const int MaxFyLabelLength = 64;
    private const int MaxSeriesPrefixLength = 32;
    private const int MaxOperatorIdLength = 128;
    private const int MaxReasonLength = 500;
    private const string SanitizedCancellationMessage = "The company provisioning operation was canceled.";
    private const string SanitizedLockUnavailableMessage = "Workspace lock is currently unavailable for the requested company provisioning operation.";

    private static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(30);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly IWorkspaceLock _workspaceLock;
    private readonly IWorkspaceRecoveryService _recoveryService;
    private readonly ISchemaMigrationRunner _migrationRunner;
    private readonly IUnitOfWorkFactory _unitOfWorkFactory;
    private readonly ICompanyRegistryRepository _companyRegistryRepository;
    private readonly ICompanyProvisioningRegistryStore _provisioningStore;
    private readonly ICompanyProfileRepository _companyProfileRepository;
    private readonly IAccountRepository _accountRepository;
    private readonly IFinancialYearRepository _financialYearRepository;
    private readonly IDocumentSeriesRepository _documentSeriesRepository;
    private readonly IAuditLogRepository _auditLogRepository;
    private readonly IOperatorRecoveryAuthorizationPolicy _recoveryAuthorizationPolicy;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<CompanyProvisioningService> _logger;
    private readonly TimeSpan _lockTimeout;
    private readonly ProvisioningFaultHook? _faultHook;

    private sealed record NormalizedProvisioningRequest
    {
        public required string CompanyId { get; init; }
        public required string CompanyName { get; init; }
        public string? TradeName { get; init; }
        public required PartyEntityType EntityType { get; init; }
        public required PriorFyTurnoverBand PriorFyTurnoverBand { get; init; }
        public required string AddressLine1 { get; init; }
        public required string AddressLine2 { get; init; }
        public required string City { get; init; }
        public required string PostalCode { get; init; }
        public required string StateName { get; init; }
        public required string StateCode { get; init; }
        public required string CountryCode { get; init; }
        public required GstRegistrationType GstRegistrationType { get; init; }
        public required AatoTier AatoTier { get; init; }
        public string? Gstin { get; init; }
        public string? Pan { get; init; }
        public string? Tan { get; init; }
        public required string DefaultCurrencyCode { get; init; }
        public required int CurrencyDisplayScale { get; init; }
        public required int FyStartMonth { get; init; }
        public required string InvoiceDisplayJson { get; init; }
        public required string InitialFinancialYearLabel { get; init; }
        public required DateOnly InitialFinancialYearStartDate { get; init; }
        public required DateOnly InitialFinancialYearEndDate { get; init; }
        public required string OperatorId { get; init; }
        public required string Reason { get; init; }
    }

    private sealed record VerifiedOriginalSeedState(
        CompanyProfileRecord Profile,
        FinancialYearRecord InitialFinancialYear,
        AuditLogRecord SeedAuditLog,
        string CanonicalManifestJson,
        string OriginalSeedReviewFingerprint);

    private sealed record ParsedShapeBRepairAudit(
        AuditLogRecord AuditLog,
        string CompanyId,
        int CompanySchemaVersion,
        string SystemCoaManifestVersion,
        string DefaultDocumentSeriesManifestVersion,
        string RecoveryClassification,
        bool OriginalCallerInputAvailable,
        bool S1VerificationPassed,
        AuditActorIdentitySource ActorIdentitySource,
        bool AuthenticationVerified,
        string AuthorizationMechanism);

    private enum ExistingCompanyClassification
    {
        P0MissingDatabase = 0,
        P1PendingSchemaMigration = 1,
        P2EmptySeededZero = 2,
        P3VerifiedSeededMatch = 3
    }

    internal CompanyProvisioningService(
        IWorkspaceLock workspaceLock,
        IWorkspaceRecoveryService recoveryService,
        ISchemaMigrationRunner migrationRunner,
        IUnitOfWorkFactory unitOfWorkFactory,
        ICompanyRegistryRepository companyRegistryRepository,
        ICompanyProvisioningRegistryStore provisioningStore,
        ICompanyProfileRepository companyProfileRepository,
        IAccountRepository accountRepository,
        IFinancialYearRepository financialYearRepository,
        IDocumentSeriesRepository documentSeriesRepository,
        IAuditLogRepository auditLogRepository,
        IOperatorRecoveryAuthorizationPolicy recoveryAuthorizationPolicy,
        TimeProvider timeProvider,
        ILogger<CompanyProvisioningService> logger,
        TimeSpan? lockTimeout = null,
        ProvisioningFaultHook? faultHook = null)
    {
        _workspaceLock = Guard.NotNull(workspaceLock);
        _recoveryService = Guard.NotNull(recoveryService);
        _migrationRunner = Guard.NotNull(migrationRunner);
        _unitOfWorkFactory = Guard.NotNull(unitOfWorkFactory);
        _companyRegistryRepository = Guard.NotNull(companyRegistryRepository);
        _provisioningStore = Guard.NotNull(provisioningStore);
        _companyProfileRepository = Guard.NotNull(companyProfileRepository);
        _accountRepository = Guard.NotNull(accountRepository);
        _financialYearRepository = Guard.NotNull(financialYearRepository);
        _documentSeriesRepository = Guard.NotNull(documentSeriesRepository);
        _auditLogRepository = Guard.NotNull(auditLogRepository);
        _recoveryAuthorizationPolicy = Guard.NotNull(recoveryAuthorizationPolicy);
        _timeProvider = Guard.NotNull(timeProvider);
        _logger = Guard.NotNull(logger);
        _lockTimeout = lockTimeout ?? DefaultLockTimeout;
        _faultHook = faultHook;
    }

    public async Task<ProvisionCompanyResult> ProvisionCompanyAsync(
        ProvisionCompanyRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            throw ApplicationValidationException.Create("PROVISIONING_REQUEST_REQUIRED", "Request");
        }

        // Step 1 (Pre-Lock, Fail-Fast): Validate mandatory caller-supplied CompanyId, all profile fields
        // (Rev 4 strict 5-step ASCII pipeline), P10.1b FY invariants, P10.1c document-series hygiene,
        // and audit metadata BEFORE acquiring IWorkspaceLock or performing any durable side effect.
        NormalizedProvisioningRequest normalized = ValidateAndNormalizeProvisionRequest(request);
        ValidateCompiledDefaultDocumentSeriesManifest();

        cancellationToken.ThrowIfCancellationRequested();

        IWorkspaceLockHandle? heldLock = null;
        Exception? primaryException = null;
        bool activationCommitted = false;

        try
        {
            heldLock = await AcquireWorkspaceLockSanitizedAsync(cancellationToken).ConfigureAwait(false);

            // Step 2: Fresh-workspace Registry bootstrap (DEC-P95-02 compatible) + mandatory P9.4 recovery.
            await EnsureRegistryReadyAndRecoveredAsync(heldLock, isP3Context: false, cancellationToken)
                .ConfigureAwait(false);

            // Step 3: Check zero active/deferred conflicting P9.4 operations for this CompanyId.
            bool hasActiveOp = await _provisioningStore
                .HasActiveWorkspaceOperationForCompanyReadOnlyAsync(normalized.CompanyId, heldLock, cancellationToken)
                .ConfigureAwait(false);
            if (hasActiveOp)
            {
                throw BusinessRuleViolationException.Create(
                    "PROVISIONING_BLOCKED_BY_ACTIVE_OPERATION",
                    "PROVISIONING_ACTIVE_OPERATION_CONFLICT");
            }

            // Step 4: Inspect existing Registry entry and company DB state strictly read-only.
            CompanyRegistryRecord? existingRegistry = await _provisioningStore
                .GetCompanyReadOnlyAsync(normalized.CompanyId, heldLock, cancellationToken)
                .ConfigureAwait(false);

            string expectedRelativePath = _provisioningStore.GetExpectedRelativeDatabasePath(normalized.CompanyId);
            bool companyDbExists = _provisioningStore.CompanyDatabaseExists(normalized.CompanyId);

            bool resumed = false;
            bool skipTx1 = false;
            bool skipMigrate = false;
            bool skipTx2 = false;
            long existingInitialFyId = 0L;

            if (existingRegistry is null)
            {
                if (companyDbExists)
                {
                    throw BusinessRuleViolationException.Create(
                        "PROVISIONING_ORPHAN_COMPANY_DATABASE",
                        "PROVISIONING_ORPHAN_DATABASE");
                }
            }
            else if (existingRegistry.ProvisioningState == CompanyProvisioningState.Ready)
            {
                // Ready companies (whether is_active == true or intentionally deactivated is_active == false)
                // are NEVER overwritten or treated as incomplete provisioning.
                throw BusinessRuleViolationException.Create(
                    "PROVISIONING_COMPANY_ALREADY_EXISTS",
                    "PROVISIONING_DUPLICATE_READY_COMPANY");
            }
            else
            {
                // Existing Provisioning row: verify invariants and classify P0 / P1 / P2 / P3 / S2.
                if (existingRegistry.IsActive
                    || existingRegistry.LastOpenedAtUtc is not null
                    || !string.Equals(existingRegistry.DatabasePath, expectedRelativePath, StringComparison.Ordinal)
                    || !string.Equals(existingRegistry.CompanyName, normalized.CompanyName, StringComparison.Ordinal))
                {
                    throw BusinessRuleViolationException.Create(
                        "PROVISIONING_CONFLICTING_INCOMPLETE_STATE",
                        "PROVISIONING_INCOMPLETE_MISMATCH");
                }

                resumed = true;
                skipTx1 = true;

                (ExistingCompanyClassification classification, long matchedFyId) =
                    await ClassifyExistingProvisioningCompanyAsync(normalized, heldLock, cancellationToken)
                        .ConfigureAwait(false);

                switch (classification)
                {
                    case ExistingCompanyClassification.P0MissingDatabase:
                    case ExistingCompanyClassification.P1PendingSchemaMigration:
                        break;
                    case ExistingCompanyClassification.P2EmptySeededZero:
                        skipMigrate = true;
                        break;
                    case ExistingCompanyClassification.P3VerifiedSeededMatch:
                        skipMigrate = true;
                        skipTx2 = true;
                        existingInitialFyId = matchedFyId;
                        break;
                }
            }

            // Step 5: Registry Tx #1 (CreateProvisioningAsync) — skipped when resuming P0-P3.
            if (!skipTx1)
            {
                _faultHook?.Invoke(ProvisioningFaultStage.BeforeRegistryTx1, normalized.CompanyId);

                DateTimeOffset reservedUtc = _timeProvider.GetUtcNow();
                await ExecuteAtomicWriteTransactionAsync(
                        createUnitOfWorkAsync: ct => _unitOfWorkFactory.CreateRegistryUnitOfWorkAsync(heldLock, ct),
                        workAsync: (regUow, ct) => _provisioningStore.CreateProvisioningAsync(
                            regUow,
                            normalized.CompanyId,
                            normalized.CompanyName,
                            expectedRelativePath,
                            reservedUtc,
                            ct),
                        operationName: "Provisioning.RegistryTx1",
                        companyId: normalized.CompanyId,
                        cancellationToken)
                    .ConfigureAwait(false);

                _faultHook?.Invoke(ProvisioningFaultStage.AfterRegistryTx1BeforeMigrate, normalized.CompanyId);
            }

            // Step 6: Company directory creation & schema migration (v1 + v2) — skipped when resuming P2-P3.
            if (!skipMigrate)
            {
                await _migrationRunner
                    .MigrateCompanyAsync(normalized.CompanyId, heldLock, cancellationToken)
                    .ConfigureAwait(false);

                _faultHook?.Invoke(ProvisioningFaultStage.AfterMigrateBeforeCompanyTx2, normalized.CompanyId);

                // Re-verify S0 empty state before seeding.
                CompanyProvisioningInspectionSnapshot postMigrateSnapshot = await _provisioningStore
                    .InspectCompanyDatabaseReadOnlyAsync(normalized.CompanyId, heldLock, cancellationToken)
                    .ConfigureAwait(false);

                if (!postMigrateSnapshot.IntegrityCheckPassed
                    || !postMigrateSnapshot.ForeignKeyCheckPassed
                    || !IsStrictlyEmptyS0(postMigrateSnapshot))
                {
                    throw BusinessRuleViolationException.Create(
                        "PROVISIONING_UNVERIFIED_COMPANY_STATE",
                        "PROVISIONING_POST_MIGRATE_NOT_S0");
                }
            }

            // Step 7: Atomic Company Seeding Tx #2 (all 5 seed groups anchored to one seedUtc).
            long initialFyId = existingInitialFyId;
            if (!skipTx2)
            {
                DateTimeOffset seedUtc = _timeProvider.GetUtcNow();
                initialFyId = await ExecuteAtomicWriteTransactionAsync(
                        createUnitOfWorkAsync: ct => _unitOfWorkFactory.CreateCompanyUnitOfWorkAsync(normalized.CompanyId, heldLock, ct),
                        workAsync: (compUow, ct) => SeedCompanyAtomicallyAsync(compUow, normalized, seedUtc, ct),
                        operationName: "Provisioning.CompanySeedTx2",
                        companyId: normalized.CompanyId,
                        cancellationToken)
                    .ConfigureAwait(false);

                _faultHook?.Invoke(ProvisioningFaultStage.AfterCompanyTx2BeforeRegistryTx3, normalized.CompanyId);
            }

            // Step 8: Exhaustive held-lock read-only S1 verification BEFORE Registry activation Tx #3.
            CompanyProvisioningInspectionSnapshot preActivateSnapshot = await _provisioningStore
                .InspectCompanyDatabaseReadOnlyAsync(normalized.CompanyId, heldLock, cancellationToken)
                .ConfigureAwait(false);

            VerifiedOriginalSeedState verifiedS1 = VerifyS1AgainstNormalizedRequest(normalized, preActivateSnapshot);
            initialFyId = verifiedS1.InitialFinancialYear.FinancialYearId;

            // Step 9: Guarded Registry Activation Tx #3 (Provisioning -> Ready, is_active = 1).
            DateTimeOffset activatedUtc = _timeProvider.GetUtcNow();
            bool activated = await ExecuteAtomicWriteTransactionAsync(
                    createUnitOfWorkAsync: ct => _unitOfWorkFactory.CreateRegistryUnitOfWorkAsync(heldLock, ct),
                    workAsync: (regUow, ct) => _provisioningStore.MarkProvisioningReadyAsync(
                        regUow,
                        normalized.CompanyId,
                        activatedUtc,
                        ct),
                    operationName: "Provisioning.RegistryActivateTx3",
                    companyId: normalized.CompanyId,
                    cancellationToken)
                .ConfigureAwait(false);

            if (!activated)
            {
                throw BusinessRuleViolationException.Create(
                    "PROVISIONING_ACTIVATION_FAILED",
                    "PROVISIONING_GUARDED_ACTIVATE_ZERO_ROWS");
            }

            activationCommitted = true;
            _faultHook?.Invoke(ProvisioningFaultStage.AfterRegistryTx3BeforeReadBack, normalized.CompanyId);

            // Step 10: Post-commit read-back verification before lock release.
            CompanyRegistryRecord? verifiedReady = await _provisioningStore
                .GetCompanyReadOnlyAsync(normalized.CompanyId, heldLock, cancellationToken)
                .ConfigureAwait(false);

            if (verifiedReady is null
                || verifiedReady.ProvisioningState != CompanyProvisioningState.Ready
                || !verifiedReady.IsActive)
            {
                throw ApplicationServiceException.FromCode("PROVISIONING_ACTIVATION_FAILED");
            }

            LogProvisioningCompleted(_logger, normalized.CompanyId, resumed);

            return new ProvisionCompanyResult(
                verifiedReady,
                initialFyId,
                SystemChartOfAccountsManifest.Accounts.Count,
                SystemChartOfAccountsManifest.DefaultDocumentSeries.Count,
                resumed);
        }
        catch (Exception ex)
        {
            Exception sanitized = SanitizePublicException(ex, cancellationToken);
            primaryException = sanitized;
            LogProvisioningFailure(_logger, normalized.CompanyId, "ProvisionCompany", sanitized.GetType().Name, GetSafeErrorCode(sanitized));
            throw sanitized;
        }
        finally
        {
            if (heldLock is not null)
            {
                await DisposeLockSafelyAsync(heldLock, normalized.CompanyId, activationCommitted, primaryException)
                    .ConfigureAwait(false);
            }
        }
    }

    public async Task<CompanyRegistryRecord?> GetCompanyByIdAsync(
        string companyId,
        CancellationToken cancellationToken = default)
    {
        string validatedId = CompanyIdValidator.Validate(companyId);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await _companyRegistryRepository
                .GetByIdAsync(validatedId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Exception sanitized = SanitizePublicException(ex, cancellationToken);
            LogProvisioningFailure(_logger, validatedId, "GetCompanyById", sanitized.GetType().Name, GetSafeErrorCode(sanitized));
            throw sanitized;
        }
    }

    public async Task<IReadOnlyList<CompanyRegistryRecord>> ListCompaniesAsync(
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await _companyRegistryRepository
                .ListReadyCompaniesAsync(includeInactive, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Exception sanitized = SanitizePublicException(ex, cancellationToken);
            LogProvisioningFailure(_logger, "workspace", "ListCompanies", sanitized.GetType().Name, GetSafeErrorCode(sanitized));
            throw sanitized;
        }
    }

    public async Task<bool> TouchCompanyLastOpenedAsync(
        string companyId,
        CancellationToken cancellationToken = default)
    {
        string validatedId = CompanyIdValidator.Validate(companyId);
        cancellationToken.ThrowIfCancellationRequested();

        if (!_provisioningStore.RegistryDatabaseExists())
        {
            return false;
        }

        IWorkspaceLockHandle? heldLock = null;
        Exception? primaryException = null;
        bool updatedCommitted = false;

        try
        {
            heldLock = await AcquireWorkspaceLockSanitizedAsync(cancellationToken).ConfigureAwait(false);

            // Fail closed if registry exists on disk as uninitialized 0-table file.
            SchemaMigrationStatus regStatus = await _migrationRunner
                .InspectRegistrySchemaAsync(cancellationToken)
                .ConfigureAwait(false);
            if (regStatus.CurrentVersion == 0)
            {
                throw BusinessRuleViolationException.Create(
                    "PROVISIONING_REGISTRY_UNINITIALIZED",
                    "REGISTRY_EXISTS_UNINITIALIZED");
            }

            if (regStatus.CurrentVersion < ExpectedRegistrySchemaVersion)
            {
                return false;
            }

            DateTimeOffset openedAtUtc = _timeProvider.GetUtcNow();
            bool updated = await ExecuteAtomicWriteTransactionAsync(
                    createUnitOfWorkAsync: ct => _unitOfWorkFactory.CreateRegistryUnitOfWorkAsync(heldLock, ct),
                    workAsync: (regUow, ct) => _companyRegistryRepository.TouchLastOpenedAsync(
                        regUow,
                        validatedId,
                        openedAtUtc,
                        ct),
                    operationName: "Provisioning.TouchCompanyLastOpened",
                    companyId: validatedId,
                    cancellationToken)
                .ConfigureAwait(false);

            updatedCommitted = updated;
            return updated;
        }
        catch (Exception ex)
        {
            Exception sanitized = SanitizePublicException(ex, cancellationToken);
            primaryException = sanitized;
            LogProvisioningFailure(_logger, validatedId, "TouchCompanyLastOpened", sanitized.GetType().Name, GetSafeErrorCode(sanitized));
            throw sanitized;
        }
        finally
        {
            if (heldLock is not null)
            {
                await DisposeLockSafelyAsync(heldLock, validatedId, updatedCommitted, primaryException)
                    .ConfigureAwait(false);
            }
        }
    }

    public async Task<P3RecoveryReviewSummary> InspectP3RecoveryCandidateAsync(
        string companyId,
        CancellationToken cancellationToken = default)
    {
        string validatedId = CompanyIdValidator.Validate(companyId);
        cancellationToken.ThrowIfCancellationRequested();

        IWorkspaceLockHandle? heldLock = null;
        Exception? primaryException = null;

        try
        {
            // Phase 1 lock #1 lifetime: acquired here and released strictly before returning to UI.
            heldLock = await AcquireWorkspaceLockSanitizedAsync(cancellationToken).ConfigureAwait(false);

            await EnsureExistingRegistryRecoveredForP3Async(heldLock, validatedId, cancellationToken)
                .ConfigureAwait(false);

            CompanyRegistryRecord? registryRow = await _provisioningStore
                .GetCompanyReadOnlyAsync(validatedId, heldLock, cancellationToken)
                .ConfigureAwait(false);

            if (registryRow is null)
            {
                throw BusinessRuleViolationException.Create("P3_REGISTRY_ROW_MISSING", "P3_REGISTRY_ROW_MISSING");
            }

            string expectedRelPath = _provisioningStore.GetExpectedRelativeDatabasePath(validatedId);
            if (!_provisioningStore.IsCanonicalCompanyDatabasePathValid(validatedId, registryRow.DatabasePath)
                || await _provisioningStore
                    .HasConflictingCompanyPathOrIdentityReadOnlyAsync(validatedId, expectedRelPath, heldLock, cancellationToken)
                    .ConfigureAwait(false))
            {
                throw BusinessRuleViolationException.Create("P3_DATABASE_PATH_MISMATCH", "P3_DATABASE_PATH_MISMATCH");
            }

            bool isProvisioningBranch = registryRow.ProvisioningState == CompanyProvisioningState.Provisioning
                && !registryRow.IsActive
                && registryRow.LastOpenedAtUtc is null;
            bool isAlreadyReadyBranch = registryRow.ProvisioningState == CompanyProvisioningState.Ready
                && registryRow.IsActive;

            if (registryRow.ProvisioningState == CompanyProvisioningState.Ready && !registryRow.IsActive)
            {
                throw BusinessRuleViolationException.Create(
                    "P3_REGISTRY_INTENTIONALLY_DEACTIVATED_OR_INCONSISTENT",
                    "P3_INTENTIONALLY_DEACTIVATED");
            }

            if (!isProvisioningBranch && !isAlreadyReadyBranch)
            {
                throw BusinessRuleViolationException.Create(
                    "P3_REGISTRY_INCONSISTENT_STATE",
                    "P3_ILLEGAL_REGISTRY_STATE");
            }

            (CompanyProvisioningInspectionSnapshot snapshot, int schemaVersion) =
                await InspectP3CompanySchemaAndReadOnlySnapshotAsync(validatedId, heldLock, cancellationToken)
                    .ConfigureAwait(false);

            VerifiedOriginalSeedState verifiedSeed = ReconstructAndVerifyOriginalSeedManifestForP3(
                validatedId,
                registryRow,
                snapshot,
                isAlreadyReadyBranch);

            bool hasExistingRepair = ValidateP3AuditShape(
                validatedId,
                snapshot,
                verifiedSeed,
                isAlreadyReadyBranch,
                out _);

            return new P3RecoveryReviewSummary
            {
                CompanyId = validatedId,
                CompanyName = verifiedSeed.Profile.CompanyName,
                RegistryProvisioningState = registryRow.ProvisioningState,
                RegistryIsActive = registryRow.IsActive,
                CompanySchemaVersion = schemaVersion,
                InitialFinancialYearLabel = verifiedSeed.InitialFinancialYear.Label,
                InitialFinancialYearStartDate = verifiedSeed.InitialFinancialYear.StartDate,
                InitialFinancialYearEndDate = verifiedSeed.InitialFinancialYear.EndDate,
                SystemAccountCount = snapshot.Accounts.Count,
                DocumentSeriesCount = snapshot.DocumentSeries.Count,
                HasExistingRepairAuthorization = hasExistingRepair,
                OriginalSeedReviewFingerprint = verifiedSeed.OriginalSeedReviewFingerprint
            };
        }
        catch (Exception ex)
        {
            Exception sanitized = SanitizePublicException(ex, cancellationToken);
            primaryException = sanitized;
            LogProvisioningFailure(_logger, validatedId, "InspectP3RecoveryCandidate", sanitized.GetType().Name, GetSafeErrorCode(sanitized));
            throw sanitized;
        }
        finally
        {
            // Release lock #1 before returning to UI (separate Phase 1 / Phase 2 lock lifetimes).
            if (heldLock is not null)
            {
                await DisposeLockSafelyAsync(heldLock, validatedId, committedWork: false, primaryException)
                    .ConfigureAwait(false);
            }
        }
    }

    public async Task<P3RecoveryActivationResult> ConfirmP3RecoveryActivationAsync(
        ConfirmP3RecoveryActivationRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            throw ApplicationValidationException.Create("P3_REQUEST_REQUIRED", "Request");
        }

        string companyId = CompanyIdValidator.Validate(request.CompanyId, "CompanyId");
        string confirmedCompanyId = CompanyIdValidator.Validate(request.ConfirmedCompanyId, "ConfirmedCompanyId");

        if (!request.ConfirmActivation)
        {
            throw ApplicationValidationException.Create("P3_CONFIRMATION_REQUIRED", "ConfirmActivation");
        }

        if (!string.Equals(companyId, confirmedCompanyId, StringComparison.Ordinal))
        {
            throw ApplicationValidationException.Create("P3_CONFIRMATION_COMPANY_MISMATCH", "ConfirmedCompanyId");
        }

        if (request.Actor is null || !Enum.IsDefined(request.Actor.IdentitySource))
        {
            throw ApplicationValidationException.Create("P3_ACTOR_INVALID", "Actor");
        }

        string normalizedActorId = ValidateAuditTextField(
            request.Actor.ActorId,
            MaxOperatorIdLength,
            "P3_ACTOR_INVALID",
            "Actor.ActorId");
        string normalizedReason = ValidateAuditTextField(
            request.Reason,
            MaxReasonLength,
            "P3_REASON_REQUIRED",
            "Reason");

        if (string.IsNullOrWhiteSpace(request.ExpectedReviewStateFingerprint)
            || request.ExpectedReviewStateFingerprint.Length != 64
            || !Hex64LowerRegex().IsMatch(request.ExpectedReviewStateFingerprint))
        {
            throw ApplicationValidationException.Create("P3_FINGERPRINT_REQUIRED", "ExpectedReviewStateFingerprint");
        }

        OperatorRecoveryActor normalizedActor = new(normalizedActorId, request.Actor.IdentitySource);
        cancellationToken.ThrowIfCancellationRequested();

        IWorkspaceLockHandle? heldLock = null;
        Exception? primaryException = null;
        bool committedP3Work = false;

        try
        {
            // Phase 2 fresh lock #2 lifetime.
            heldLock = await AcquireWorkspaceLockSanitizedAsync(cancellationToken).ConfigureAwait(false);

            // Step 2: Mandatory Category A P9.4 recovery FIRST (NEVER rolled back on Category B failure).
            await EnsureExistingRegistryRecoveredForP3Async(heldLock, companyId, cancellationToken)
                .ConfigureAwait(false);

            // Step 3: Inspect Registry state strictly read-only and branch explicitly.
            CompanyRegistryRecord? registryRow = await _provisioningStore
                .GetCompanyReadOnlyAsync(companyId, heldLock, cancellationToken)
                .ConfigureAwait(false);

            if (registryRow is null)
            {
                throw BusinessRuleViolationException.Create("P3_REGISTRY_ROW_MISSING", "P3_REGISTRY_ROW_MISSING");
            }

            string expectedRelPath = _provisioningStore.GetExpectedRelativeDatabasePath(companyId);
            if (!_provisioningStore.IsCanonicalCompanyDatabasePathValid(companyId, registryRow.DatabasePath)
                || await _provisioningStore
                    .HasConflictingCompanyPathOrIdentityReadOnlyAsync(companyId, expectedRelPath, heldLock, cancellationToken)
                    .ConfigureAwait(false))
            {
                throw BusinessRuleViolationException.Create("P3_DATABASE_PATH_MISMATCH", "P3_DATABASE_PATH_MISMATCH");
            }

            if (registryRow.ProvisioningState == CompanyProvisioningState.Ready && !registryRow.IsActive)
            {
                throw BusinessRuleViolationException.Create(
                    "P3_REGISTRY_INTENTIONALLY_DEACTIVATED_OR_INCONSISTENT",
                    "P3_INTENTIONALLY_DEACTIVATED");
            }

            bool isBranch1 = registryRow.ProvisioningState == CompanyProvisioningState.Provisioning
                && !registryRow.IsActive
                && registryRow.LastOpenedAtUtc is null;
            bool isBranch2 = registryRow.ProvisioningState == CompanyProvisioningState.Ready
                && registryRow.IsActive;

            if (!isBranch1 && !isBranch2)
            {
                throw BusinessRuleViolationException.Create(
                    "P3_REGISTRY_INCONSISTENT_STATE",
                    "P3_ILLEGAL_REGISTRY_STATE");
            }

            // Domain 1 timestamp ordering sanity on Already-Ready Branch 2.
            if (isBranch2)
            {
                if (registryRow.CreatedAtUtc > registryRow.UpdatedAtUtc
                    || (registryRow.LastOpenedAtUtc.HasValue && registryRow.LastOpenedAtUtc.Value < registryRow.CreatedAtUtc))
                {
                    throw BusinessRuleViolationException.Create(
                        "P3_ALREADY_READY_MANUAL_INVESTIGATION_REQUIRED",
                        "P3_ALREADY_READY_TIMESTAMP_INCONSISTENT");
                }
            }

            // Domain 2 & Domain 3: Read-only schema v2, integrity/FK, 30-table OriginalSeedManifest & fingerprint.
            (CompanyProvisioningInspectionSnapshot snapshot, int schemaVersion) =
                await InspectP3CompanySchemaAndReadOnlySnapshotAsync(companyId, heldLock, cancellationToken)
                    .ConfigureAwait(false);

            VerifiedOriginalSeedState verifiedSeed = ReconstructAndVerifyOriginalSeedManifestForP3(
                companyId,
                registryRow,
                snapshot,
                isBranch2);

            if (!string.Equals(
                    verifiedSeed.OriginalSeedReviewFingerprint,
                    request.ExpectedReviewStateFingerprint,
                    StringComparison.Ordinal))
            {
                throw BusinessRuleViolationException.Create("P3_FINGERPRINT_MISMATCH", "P3_FINGERPRINT_MISMATCH");
            }

            // Domain 4: Exhaustive Shape A / 16-point Shape B inspection over ALL audit_logs rows.
            bool isShapeB = ValidateP3AuditShape(
                companyId,
                snapshot,
                verifiedSeed,
                isBranch2,
                out ParsedShapeBRepairAudit? existingRepair);

            // --- BRANCH 2: Already-Ready (STRICTLY P3-READ-ONLY AFTER CATEGORY A; ZERO WRITE UoWs) ---
            if (isBranch2)
            {
                if (!isShapeB || existingRepair is null)
                {
                    throw BusinessRuleViolationException.Create(
                        "P3_ALREADY_READY_MISSING_AUTHORIZATION_AUDIT",
                        "P3_ALREADY_READY_MANUAL_INVESTIGATION_REQUIRED");
                }

                VerifyShapeBActorConsistency(normalizedActor, existingRepair);

                await EvaluateP3ContinuationPolicyFailClosedAsync(
                        companyId,
                        normalizedActor,
                        existingRepair,
                        isAlreadyReadyReconciliation: true,
                        cancellationToken)
                    .ConfigureAwait(false);

                LogP3Completed(_logger, companyId, P3RecoveryActivationStatus.ReconciledAlreadyReady);

                return new P3RecoveryActivationResult(
                    companyId,
                    P3RecoveryActivationStatus.ReconciledAlreadyReady,
                    registryRow,
                    existingRepair.AuditLog.AuditLogId);
            }

            // --- BRANCH 1: Provisioning (is_active = 0, last_opened_at IS NULL) ---
            long authorizationAuditLogId;
            P3RecoveryActivationStatus status;

            if (!isShapeB)
            {
                // Shape A: Freshly evaluate initial activation authorization policy BEFORE any Tx A write.
                OperatorRecoveryAuthorizationDecision authDecision =
                    await EvaluateP3InitialActivationPolicyFailClosedAsync(
                            companyId,
                            normalizedActor,
                            normalizedReason,
                            verifiedSeed.OriginalSeedReviewFingerprint,
                            cancellationToken)
                        .ConfigureAwait(false);

                bool authVerified = normalizedActor.IdentitySource == AuditActorIdentitySource.AuthenticatedUser
                    && authDecision.AuthenticationVerified;

                DateTimeOffset repairAuthUtc = _timeProvider.GetUtcNow();
                if (repairAuthUtc < verifiedSeed.SeedAuditLog.OccurredAtUtc)
                {
                    repairAuthUtc = verifiedSeed.SeedAuditLog.OccurredAtUtc;
                }

                string repairPayloadJson = AuditPayloadSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["actorIdentitySource"] = normalizedActor.IdentitySource.ToString(),
                    ["authenticationVerified"] = authVerified,
                    ["authorizationMechanism"] = authDecision.AuthorizationMechanism,
                    ["companyId"] = companyId,
                    ["companySchemaVersion"] = schemaVersion,
                    ["defaultDocumentSeriesManifestVersion"] = SystemChartOfAccountsManifest.DefaultDocumentSeriesManifestVersion,
                    ["originalCallerInputAvailable"] = false,
                    ["recoveryClassification"] = "P3",
                    ["s1VerificationPassed"] = true,
                    ["systemCoaManifestVersion"] = SystemChartOfAccountsManifest.ManifestVersion
                });

                // Company DB Tx A: Commit truthful ProvisionRepairAuthorized BEFORE Registry Tx B.
                authorizationAuditLogId = await ExecuteAtomicWriteTransactionAsync(
                        createUnitOfWorkAsync: ct => _unitOfWorkFactory.CreateCompanyUnitOfWorkAsync(companyId, heldLock, ct),
                        workAsync: (compUow, ct) => _auditLogRepository.AppendAsync(
                            compUow,
                            new AuditLogRecord
                            {
                                EntityType = EntityTypeCompanyProvisioning,
                                EntityId = companyId,
                                Operation = OperationProvisionRepairAuthorized,
                                OccurredAtUtc = repairAuthUtc,
                                PreviousStateJson = null,
                                NewStateJson = repairPayloadJson,
                                Reason = normalizedReason,
                                OperatorId = normalizedActor.ActorId
                            },
                            ct),
                        operationName: "P3.CommitRepairAuthorizedTxA",
                        companyId: companyId,
                        cancellationToken)
                    .ConfigureAwait(false);

                committedP3Work = true;
                status = P3RecoveryActivationStatus.ActivatedFromShapeA;
                _faultHook?.Invoke(ProvisioningFaultStage.AfterP3TxABeforeRegistryTxB, companyId);
            }
            else
            {
                // Shape B Retry: Same-actor & source match (DEC-P10-07.6 Option A) + transient continuation
                // evaluation (DEC-P10-07.8 / DEC-P10-07.9 Option A); ZERO duplicate audit row written.
                VerifyShapeBActorConsistency(normalizedActor, existingRepair!);

                await EvaluateP3ContinuationPolicyFailClosedAsync(
                        companyId,
                        normalizedActor,
                        existingRepair!,
                        isAlreadyReadyReconciliation: false,
                        cancellationToken)
                    .ConfigureAwait(false);

                authorizationAuditLogId = existingRepair!.AuditLog.AuditLogId;
                status = P3RecoveryActivationStatus.ActivatedFromShapeBRetry;
            }

            // Registry Tx B: Guarded Provisioning -> Ready activation (zero Tx C per DEC-P10-07.5 Option A).
            DateTimeOffset activatedUtc = _timeProvider.GetUtcNow();
            bool activated = await ExecuteAtomicWriteTransactionAsync(
                    createUnitOfWorkAsync: ct => _unitOfWorkFactory.CreateRegistryUnitOfWorkAsync(heldLock, ct),
                    workAsync: (regUow, ct) => _provisioningStore.MarkProvisioningReadyAsync(
                        regUow,
                        companyId,
                        activatedUtc,
                        ct),
                    operationName: "P3.RegistryActivateTxB",
                    companyId: companyId,
                    cancellationToken)
                .ConfigureAwait(false);

            if (!activated)
            {
                throw BusinessRuleViolationException.Create(
                    "PROVISIONING_ACTIVATION_FAILED",
                    "P3_GUARDED_ACTIVATE_ZERO_ROWS");
            }

            committedP3Work = true;
            _faultHook?.Invoke(ProvisioningFaultStage.AfterP3RegistryTxBBeforeReadBack, companyId);

            // Post-commit read-back verification before lock release.
            CompanyRegistryRecord? verifiedReady = await _provisioningStore
                .GetCompanyReadOnlyAsync(companyId, heldLock, cancellationToken)
                .ConfigureAwait(false);

            if (verifiedReady is null
                || verifiedReady.ProvisioningState != CompanyProvisioningState.Ready
                || !verifiedReady.IsActive)
            {
                throw ApplicationServiceException.FromCode("PROVISIONING_ACTIVATION_FAILED");
            }

            LogP3Completed(_logger, companyId, status);

            return new P3RecoveryActivationResult(
                companyId,
                status,
                verifiedReady,
                authorizationAuditLogId);
        }
        catch (Exception ex)
        {
            Exception sanitized = SanitizePublicException(ex, cancellationToken);
            primaryException = sanitized;
            LogProvisioningFailure(_logger, companyId, "ConfirmP3RecoveryActivation", sanitized.GetType().Name, GetSafeErrorCode(sanitized));
            throw sanitized;
        }
        finally
        {
            if (heldLock is not null)
            {
                await DisposeLockSafelyAsync(heldLock, companyId, committedP3Work, primaryException)
                    .ConfigureAwait(false);
            }
        }
    }

    private async Task EnsureRegistryReadyAndRecoveredAsync(
        IWorkspaceLockHandle heldLock,
        bool isP3Context,
        CancellationToken cancellationToken)
    {
        bool registryExists = _provisioningStore.RegistryDatabaseExists();
        if (!registryExists)
        {
            // Fresh workspace (DEC-P95-02 compatible): run RecoverWorkspaceAsync fast path first
            // (acknowledging any abandoned OS mutex without creating registry.db), then bootstrap Registry v2.
            _ = await _recoveryService
                .RecoverWorkspaceAsync(heldLock, cancellationToken)
                .ConfigureAwait(false);

            await _migrationRunner
                .MigrateRegistryAsync(heldLock, cancellationToken)
                .ConfigureAwait(false);

            return;
        }

        // Existing registry.db: strictly read-only schema inspection FIRST (Case B1 / B2 / C-1 safety).
        SchemaMigrationStatus status = await _migrationRunner
            .InspectRegistrySchemaAsync(cancellationToken)
            .ConfigureAwait(false);

        if (status.CurrentVersion == 0)
        {
            throw BusinessRuleViolationException.Create(
                isP3Context ? "P3_BLOCKED_BY_INTEGRITY_OR_RECOVERY" : "PROVISIONING_REGISTRY_UNINITIALIZED",
                "REGISTRY_EXISTS_UNINITIALIZED");
        }

        // Mandatory Category A P9.4 recovery BEFORE any pending registry migration.
        WorkspaceRecoverySummary recoverySummary = await _recoveryService
            .RecoverWorkspaceAsync(heldLock, cancellationToken)
            .ConfigureAwait(false);

        if (recoverySummary.HasManualRecoveryRequired)
        {
            throw BusinessRuleViolationException.Create(
                isP3Context ? "P3_BLOCKED_BY_INTEGRITY_OR_RECOVERY" : "PROVISIONING_BLOCKED_BY_MANUAL_RECOVERY",
                "WORKSPACE_MANUAL_RECOVERY_REQUIRED");
        }

        if (status.HasPendingMigrations)
        {
            await _migrationRunner
                .MigrateRegistryAsync(heldLock, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task EnsureExistingRegistryRecoveredForP3Async(
        IWorkspaceLockHandle heldLock,
        string companyId,
        CancellationToken cancellationToken)
    {
        if (!_provisioningStore.RegistryDatabaseExists())
        {
            throw BusinessRuleViolationException.Create("P3_REGISTRY_ROW_MISSING", "P3_REGISTRY_ABSENT");
        }

        await EnsureRegistryReadyAndRecoveredAsync(heldLock, isP3Context: true, cancellationToken)
            .ConfigureAwait(false);

        bool hasActiveOp = await _provisioningStore
            .HasActiveWorkspaceOperationForCompanyReadOnlyAsync(companyId, heldLock, cancellationToken)
            .ConfigureAwait(false);

        if (hasActiveOp)
        {
            throw BusinessRuleViolationException.Create(
                "P3_BLOCKED_BY_INTEGRITY_OR_RECOVERY",
                "P3_ACTIVE_WORKSPACE_OPERATION");
        }
    }

    private async Task<(ExistingCompanyClassification Classification, long MatchedFinancialYearId)>
        ClassifyExistingProvisioningCompanyAsync(
            NormalizedProvisioningRequest normalized,
            IWorkspaceLockHandle heldLock,
            CancellationToken cancellationToken)
    {
        if (!_provisioningStore.CompanyDatabaseExists(normalized.CompanyId))
        {
            return (ExistingCompanyClassification.P0MissingDatabase, 0L);
        }

        SchemaMigrationStatus companySchema;
        try
        {
            companySchema = await _migrationRunner
                .InspectCompanySchemaAsync(normalized.CompanyId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SchemaMigrationException)
        {
            throw BusinessRuleViolationException.Create(
                "PROVISIONING_UNVERIFIED_COMPANY_STATE",
                "PROVISIONING_SCHEMA_INVALID");
        }

        if (companySchema.CurrentVersion < ExpectedCompanySchemaVersion)
        {
            return (ExistingCompanyClassification.P1PendingSchemaMigration, 0L);
        }

        if (companySchema.CurrentVersion > ExpectedCompanySchemaVersion)
        {
            throw BusinessRuleViolationException.Create(
                "PROVISIONING_UNVERIFIED_COMPANY_STATE",
                "PROVISIONING_SCHEMA_UNSUPPORTED");
        }

        CompanyProvisioningInspectionSnapshot snapshot = await _provisioningStore
            .InspectCompanyDatabaseReadOnlyAsync(normalized.CompanyId, heldLock, cancellationToken)
            .ConfigureAwait(false);

        if (!snapshot.IntegrityCheckPassed || !snapshot.ForeignKeyCheckPassed)
        {
            throw BusinessRuleViolationException.Create(
                "PROVISIONING_UNVERIFIED_COMPANY_STATE",
                "PROVISIONING_INTEGRITY_FAILED");
        }

        if (IsStrictlyEmptyS0(snapshot))
        {
            return (ExistingCompanyClassification.P2EmptySeededZero, 0L);
        }

        VerifiedOriginalSeedState verified = VerifyS1AgainstNormalizedRequest(normalized, snapshot);
        return (ExistingCompanyClassification.P3VerifiedSeededMatch, verified.InitialFinancialYear.FinancialYearId);
    }

    private async Task<long> SeedCompanyAtomicallyAsync(
        IUnitOfWork companyUnitOfWork,
        NormalizedProvisioningRequest normalized,
        DateTimeOffset seedUtc,
        CancellationToken cancellationToken)
    {
        // 1. Singleton company_profile (profile_id = 1)
        await _companyProfileRepository
            .UpsertAsync(
                companyUnitOfWork,
                new CompanyProfileRecord
                {
                    ProfileId = 1L,
                    CompanyName = normalized.CompanyName,
                    TradeName = normalized.TradeName,
                    EntityType = normalized.EntityType,
                    PriorFyTurnoverBand = normalized.PriorFyTurnoverBand,
                    AddressLine1 = normalized.AddressLine1,
                    AddressLine2 = normalized.AddressLine2,
                    City = normalized.City,
                    PostalCode = normalized.PostalCode,
                    StateName = normalized.StateName,
                    StateCode = normalized.StateCode,
                    CountryCode = normalized.CountryCode,
                    GstRegistrationType = normalized.GstRegistrationType,
                    AatoTier = normalized.AatoTier,
                    Gstin = normalized.Gstin,
                    Pan = normalized.Pan,
                    Tan = normalized.Tan,
                    DefaultCurrencyCode = normalized.DefaultCurrencyCode,
                    CurrencyDisplayScale = normalized.CurrencyDisplayScale,
                    FyStartMonth = normalized.FyStartMonth,
                    InvoiceDisplayJson = normalized.InvoiceDisplayJson,
                    CreatedAtUtc = seedUtc,
                    UpdatedAtUtc = seedUtc
                },
                cancellationToken)
            .ConfigureAwait(false);

        _faultHook?.Invoke(ProvisioningFaultStage.DuringCompanyTx2AfterProfile, normalized.CompanyId);

        // 2. Exact 40-account hierarchical COA-IN-V1 (DEC-P101D-01 Option A)
        SystemChartOfAccountsSeeder coaSeeder = new(_accountRepository);
        _ = await coaSeeder
            .SeedAsync(companyUnitOfWork, seedUtc, cancellationToken)
            .ConfigureAwait(false);

        _faultHook?.Invoke(ProvisioningFaultStage.DuringCompanyTx2AfterCoa, normalized.CompanyId);

        // 3. Initial open default Financial Year (DEC-P101D-03 Option A direct repo seed with P10.1b parity)
        long financialYearId = await _financialYearRepository
            .CreateAsync(
                companyUnitOfWork,
                new FinancialYearRecord
                {
                    Label = normalized.InitialFinancialYearLabel,
                    StartDate = normalized.InitialFinancialYearStartDate,
                    EndDate = normalized.InitialFinancialYearEndDate,
                    Status = FinancialYearStatus.Open,
                    LockDate = null,
                    IsDefault = true,
                    CreatedAtUtc = seedUtc,
                    UpdatedAtUtc = seedUtc
                },
                cancellationToken)
            .ConfigureAwait(false);

        // 4. Exact 10 default document series (DEC-P101D-02 Option A & DEC-P101D-03 Option A)
        foreach (DefaultDocumentSeriesDefinition seriesDef in SystemChartOfAccountsManifest.DefaultDocumentSeries)
        {
            _ = await _documentSeriesRepository
                .CreateAsync(
                    companyUnitOfWork,
                    new DocumentSeriesRecord
                    {
                        FinancialYearId = financialYearId,
                        DocumentType = seriesDef.DocumentType,
                        Prefix = seriesDef.Prefix,
                        NextNumber = seriesDef.NextNumber,
                        PaddingLength = seriesDef.PaddingLength,
                        ResetPolicy = seriesDef.ResetPolicy,
                        IsDefault = true,
                        IsActive = true,
                        AllocatedCount = 0L,
                        CreatedAtUtc = seedUtc,
                        UpdatedAtUtc = seedUtc
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }

        // 5. Sole consolidated non-PII ProvisionSeeded audit record (DEC-P101D-04 Option A)
        string seedPayloadJson = BuildProvisionSeededAuditPayloadJson(
            normalized.CompanyId,
            normalized.InitialFinancialYearLabel,
            normalized.InitialFinancialYearStartDate,
            normalized.InitialFinancialYearEndDate);

        _ = await _auditLogRepository
            .AppendAsync(
                companyUnitOfWork,
                new AuditLogRecord
                {
                    EntityType = EntityTypeCompanyProvisioning,
                    EntityId = normalized.CompanyId,
                    Operation = OperationProvisionSeeded,
                    OccurredAtUtc = seedUtc,
                    PreviousStateJson = null,
                    NewStateJson = seedPayloadJson,
                    Reason = normalized.Reason,
                    OperatorId = normalized.OperatorId
                },
                cancellationToken)
            .ConfigureAwait(false);

        return financialYearId;
    }

    private async Task<(CompanyProvisioningInspectionSnapshot Snapshot, int SchemaVersion)>
        InspectP3CompanySchemaAndReadOnlySnapshotAsync(
            string companyId,
            IWorkspaceLockHandle heldLock,
            CancellationToken cancellationToken)
    {
        if (!_provisioningStore.CompanyDatabaseExists(companyId))
        {
            throw BusinessRuleViolationException.Create("P3_COMPANY_DATABASE_MISSING", "P3_COMPANY_DB_MISSING");
        }

        SchemaMigrationStatus schemaStatus;
        try
        {
            schemaStatus = await _migrationRunner
                .InspectCompanySchemaAsync(companyId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SchemaMigrationException)
        {
            throw BusinessRuleViolationException.Create("P3_UNSUPPORTED_OR_CORRUPT_SCHEMA", "P3_SCHEMA_ERROR");
        }

        if (schemaStatus.CurrentVersion != ExpectedCompanySchemaVersion || schemaStatus.HasPendingMigrations)
        {
            throw BusinessRuleViolationException.Create("P3_UNSUPPORTED_OR_CORRUPT_SCHEMA", "P3_SCHEMA_VERSION_MISMATCH");
        }

        CompanyProvisioningInspectionSnapshot snapshot = await _provisioningStore
            .InspectCompanyDatabaseReadOnlyAsync(companyId, heldLock, cancellationToken)
            .ConfigureAwait(false);

        if (!snapshot.IntegrityCheckPassed || !snapshot.ForeignKeyCheckPassed)
        {
            throw BusinessRuleViolationException.Create(
                "P3_BLOCKED_BY_INTEGRITY_OR_RECOVERY",
                "P3_SQLITE_INTEGRITY_FAILED");
        }

        return (snapshot, schemaStatus.CurrentVersion);
    }

    private static bool IsStrictlyEmptyS0(CompanyProvisioningInspectionSnapshot snapshot) =>
        snapshot.CompanyProfile is null
        && snapshot.Accounts.Count == 0
        && snapshot.FinancialYears.Count == 0
        && snapshot.DocumentSeries.Count == 0
        && snapshot.AllAuditLogs.Count == 0
        && snapshot.Category3TableRowCounts.Count == 24
        && snapshot.Category3TableRowCounts.Values.All(static c => c == 0L);

    private static VerifiedOriginalSeedState VerifyS1AgainstNormalizedRequest(
        NormalizedProvisioningRequest normalized,
        CompanyProvisioningInspectionSnapshot snapshot)
    {
        if (!snapshot.IntegrityCheckPassed || !snapshot.ForeignKeyCheckPassed)
        {
            throw BusinessRuleViolationException.Create(
                "PROVISIONING_UNVERIFIED_COMPANY_STATE",
                "PROVISIONING_S1_INTEGRITY_FAILED");
        }

        // In normal provisioning/caller-retry S1, strictly 1 audit log (ProvisionSeeded) is permitted.
        if (snapshot.AllAuditLogs.Count != 1)
        {
            throw BusinessRuleViolationException.Create(
                "PROVISIONING_UNVERIFIED_COMPANY_STATE",
                "PROVISIONING_S1_AUDIT_COUNT_INVALID");
        }

        VerifiedOriginalSeedState reconstructed = VerifyCommonOriginalSeedInvariants(
            normalized.CompanyId,
            expectedCompanyName: normalized.CompanyName,
            snapshot,
            failureCodeOnOperationalOrS2: "PROVISIONING_UNVERIFIED_COMPANY_STATE",
            failureCodeOnIdentityMismatch: "PROVISIONING_UNVERIFIED_COMPANY_STATE");

        string expectedManifestJson = BuildExpectedManifestFromRequest(normalized);
        if (!string.Equals(reconstructed.CanonicalManifestJson, expectedManifestJson, StringComparison.Ordinal))
        {
            throw BusinessRuleViolationException.Create(
                "PROVISIONING_UNVERIFIED_COMPANY_STATE",
                "PROVISIONING_S1_REQUEST_MANIFEST_MISMATCH");
        }

        return reconstructed;
    }

    private static VerifiedOriginalSeedState ReconstructAndVerifyOriginalSeedManifestForP3(
        string companyId,
        CompanyRegistryRecord registryRow,
        CompanyProvisioningInspectionSnapshot snapshot,
        bool isAlreadyReadyBranch)
    {
        if (!isAlreadyReadyBranch && IsStrictlyEmptyS0(snapshot))
        {
            throw BusinessRuleViolationException.Create("P3_COMPANY_NOT_SEEDED", "P3_COMPANY_S0_UNSEEDED");
        }

        string s2FailureCode = isAlreadyReadyBranch
            ? "P3_ALREADY_READY_OPERATIONAL_OR_S2"
            : "PROVISIONING_UNVERIFIED_COMPANY_STATE";

        return VerifyCommonOriginalSeedInvariants(
            companyId,
            expectedCompanyName: registryRow.CompanyName,
            snapshot,
            failureCodeOnOperationalOrS2: s2FailureCode,
            failureCodeOnIdentityMismatch: "P3_COMPANY_IDENTITY_MISMATCH");
    }

    private static VerifiedOriginalSeedState VerifyCommonOriginalSeedInvariants(
        string companyId,
        string expectedCompanyName,
        CompanyProvisioningInspectionSnapshot snapshot,
        string failureCodeOnOperationalOrS2,
        string failureCodeOnIdentityMismatch)
    {
        // All 24 Category 3 tables must be strictly empty (COUNT(*) == 0).
        if (snapshot.Category3TableRowCounts.Count != 24
            || snapshot.Category3TableRowCounts.Values.Any(static count => count != 0L))
        {
            throw BusinessRuleViolationException.Create(failureCodeOnOperationalOrS2, "CATEGORY3_NON_EMPTY");
        }

        // 1. Company profile singleton
        CompanyProfileRecord? profile = snapshot.CompanyProfile;
        if (profile is null || profile.ProfileId != 1L)
        {
            throw BusinessRuleViolationException.Create(failureCodeOnOperationalOrS2, "PROFILE_MISSING");
        }

        if (!string.Equals(profile.CompanyName, expectedCompanyName, StringComparison.Ordinal))
        {
            throw BusinessRuleViolationException.Create(failureCodeOnIdentityMismatch, "COMPANY_NAME_MISMATCH");
        }

        DateTimeOffset seedUtc = profile.CreatedAtUtc;
        if (profile.UpdatedAtUtc != seedUtc)
        {
            throw BusinessRuleViolationException.Create(failureCodeOnOperationalOrS2, "PROFILE_TIMESTAMP_DRIFT");
        }

        string canonicalInvoiceDisplayJson;
        try
        {
            canonicalInvoiceDisplayJson = AuditPayloadSerializer.CanonicalizeJson(profile.InvoiceDisplayJson);
            using JsonDocument invDoc = JsonDocument.Parse(canonicalInvoiceDisplayJson);
            if (invDoc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw BusinessRuleViolationException.Create(failureCodeOnOperationalOrS2, "INVOICE_JSON_NOT_OBJECT");
            }
        }
        catch (ApplicationServiceException)
        {
            throw BusinessRuleViolationException.Create(failureCodeOnOperationalOrS2, "INVOICE_JSON_INVALID");
        }
        catch (JsonException)
        {
            throw BusinessRuleViolationException.Create(failureCodeOnOperationalOrS2, "INVOICE_JSON_INVALID");
        }

        // 2. Initial Financial Year (exact 1 row, Open, LockDate == null, IsDefault == true)
        if (snapshot.FinancialYears.Count != 1)
        {
            throw BusinessRuleViolationException.Create(failureCodeOnOperationalOrS2, "FY_COUNT_INVALID");
        }

        FinancialYearRecord fy = snapshot.FinancialYears[0];
        if (fy.Status != FinancialYearStatus.Open
            || fy.LockDate.HasValue
            || !fy.IsDefault
            || fy.StartDate >= fy.EndDate
            || fy.CreatedAtUtc != seedUtc
            || fy.UpdatedAtUtc != seedUtc)
        {
            throw BusinessRuleViolationException.Create(failureCodeOnOperationalOrS2, "FY_INVARIANT_FAILED");
        }

        // 3. System COA (exact 40 rows matching COA-IN-V1 including parent-code resolution)
        IReadOnlyList<SystemAccountDefinition> expectedAccounts = SystemChartOfAccountsManifest.Accounts;
        if (snapshot.Accounts.Count != expectedAccounts.Count)
        {
            throw BusinessRuleViolationException.Create(failureCodeOnOperationalOrS2, "COA_COUNT_INVALID");
        }

        Dictionary<long, string> idToCode = snapshot.Accounts.ToDictionary(
            static a => a.AccountId,
            static a => a.AccountCode);
        Dictionary<string, AccountRecord> actualByCode = new(snapshot.Accounts.Count, StringComparer.Ordinal);
        foreach (AccountRecord account in snapshot.Accounts)
        {
            if (!actualByCode.TryAdd(account.AccountCode, account))
            {
                throw BusinessRuleViolationException.Create(failureCodeOnOperationalOrS2, "COA_DUPLICATE_CODE");
            }
        }

        foreach (SystemAccountDefinition def in expectedAccounts)
        {
            if (!actualByCode.TryGetValue(def.AccountCode, out AccountRecord? actual))
            {
                throw BusinessRuleViolationException.Create(failureCodeOnOperationalOrS2, "COA_MISSING_ACCOUNT");
            }

            string? actualParentCode = null;
            if (actual.ParentAccountId.HasValue)
            {
                if (!idToCode.TryGetValue(actual.ParentAccountId.Value, out actualParentCode))
                {
                    throw BusinessRuleViolationException.Create(failureCodeOnOperationalOrS2, "COA_ORPHAN_PARENT");
                }
            }

            if (!string.Equals(actual.AccountName, def.AccountName, StringComparison.Ordinal)
                || !string.Equals(actualParentCode, def.ParentAccountCode, StringComparison.Ordinal)
                || actual.AccountClass != def.AccountClass
                || !string.Equals(actual.AccountSubType, def.AccountSubType, StringComparison.Ordinal)
                || actual.NormalSide != def.NormalSide
                || !actual.IsSystem
                || !actual.IsActive
                || actual.CreatedAtUtc != seedUtc
                || actual.UpdatedAtUtc != seedUtc)
            {
                throw BusinessRuleViolationException.Create(failureCodeOnOperationalOrS2, "COA_ACCOUNT_MISMATCH");
            }
        }

        // 4. Ten default Document Series bound to initial FY (allocated_count == 0, next_number == 1)
        IReadOnlyList<DefaultDocumentSeriesDefinition> expectedSeries = SystemChartOfAccountsManifest.DefaultDocumentSeries;
        if (snapshot.DocumentSeries.Count != expectedSeries.Count)
        {
            throw BusinessRuleViolationException.Create(failureCodeOnOperationalOrS2, "SERIES_COUNT_INVALID");
        }

        Dictionary<DocumentSeriesType, DocumentSeriesRecord> seriesByType = new(snapshot.DocumentSeries.Count);
        foreach (DocumentSeriesRecord row in snapshot.DocumentSeries)
        {
            if (!seriesByType.TryAdd(row.DocumentType, row))
            {
                throw BusinessRuleViolationException.Create(failureCodeOnOperationalOrS2, "SERIES_DUPLICATE_TYPE");
            }
        }

        foreach (DefaultDocumentSeriesDefinition def in expectedSeries)
        {
            if (!seriesByType.TryGetValue(def.DocumentType, out DocumentSeriesRecord? actual))
            {
                throw BusinessRuleViolationException.Create(failureCodeOnOperationalOrS2, "SERIES_MISSING_TYPE");
            }

            if (actual.FinancialYearId != fy.FinancialYearId
                || !string.Equals(actual.Prefix, def.Prefix, StringComparison.Ordinal)
                || actual.NextNumber != def.NextNumber
                || actual.PaddingLength != def.PaddingLength
                || actual.ResetPolicy != def.ResetPolicy
                || !actual.IsDefault
                || !actual.IsActive
                || actual.AllocatedCount != 0L
                || actual.CreatedAtUtc != seedUtc
                || actual.UpdatedAtUtc != seedUtc)
            {
                throw BusinessRuleViolationException.Create(failureCodeOnOperationalOrS2, "SERIES_INVARIANT_FAILED");
            }
        }

        // 5. Locate sole ProvisionSeeded audit log (strictly 1 ProvisionSeeded row; zero duplicates)
        List<AuditLogRecord> seedAuditRows = snapshot.AllAuditLogs
            .Where(static a => string.Equals(a.Operation, OperationProvisionSeeded, StringComparison.Ordinal))
            .ToList();
        if (seedAuditRows.Count != 1)
        {
            throw BusinessRuleViolationException.Create("P3_AUDIT_INVARIANT_VIOLATION", "SEED_AUDIT_COUNT_INVALID");
        }

        AuditLogRecord seedAudit = seedAuditRows[0];
        string expectedSeedPayloadJson = BuildProvisionSeededAuditPayloadJson(
            companyId,
            fy.Label,
            fy.StartDate,
            fy.EndDate);

        if (!string.Equals(seedAudit.EntityType, EntityTypeCompanyProvisioning, StringComparison.Ordinal)
            || !string.Equals(seedAudit.EntityId, companyId, StringComparison.Ordinal)
            || seedAudit.OccurredAtUtc != seedUtc
            || seedAudit.PreviousStateJson is not null
            || string.IsNullOrWhiteSpace(seedAudit.Reason)
            || string.IsNullOrWhiteSpace(seedAudit.OperatorId)
            || !string.Equals(seedAudit.NewStateJson, expectedSeedPayloadJson, StringComparison.Ordinal))
        {
            throw BusinessRuleViolationException.Create("P3_AUDIT_INVARIANT_VIOLATION", "SEED_AUDIT_PAYLOAD_INVALID");
        }

        string canonicalManifestJson = BuildCanonicalManifestJson(
            companyId,
            profile,
            canonicalInvoiceDisplayJson,
            fy,
            seedAudit.Reason!,
            seedAudit.OperatorId!);

        string fingerprint = ComputeSha256HexLower(canonicalManifestJson);

        return new VerifiedOriginalSeedState(
            profile,
            fy,
            seedAudit,
            canonicalManifestJson,
            fingerprint);
    }

    private static bool ValidateP3AuditShape(
        string companyId,
        CompanyProvisioningInspectionSnapshot snapshot,
        VerifiedOriginalSeedState verifiedSeed,
        bool isAlreadyReadyBranch,
        out ParsedShapeBRepairAudit? parsedRepair)
    {
        parsedRepair = null;

        if (snapshot.AllAuditLogs.Count == 1)
        {
            // Shape A: strictly 1 valid ProvisionSeeded row.
            if (isAlreadyReadyBranch)
            {
                throw BusinessRuleViolationException.Create(
                    "P3_ALREADY_READY_MISSING_AUTHORIZATION_AUDIT",
                    "P3_ALREADY_READY_SHAPE_A_ONLY");
            }

            return false;
        }

        if (snapshot.AllAuditLogs.Count != 2)
        {
            throw BusinessRuleViolationException.Create(
                "P3_AUDIT_INVARIANT_VIOLATION",
                "P3_UNEXPECTED_AUDIT_ROW_COUNT");
        }

        // Shape B: exhaustive 16-point contract over the second audit row.
        List<AuditLogRecord> repairRows = snapshot.AllAuditLogs
            .Where(a => a.AuditLogId != verifiedSeed.SeedAuditLog.AuditLogId)
            .ToList();

        if (repairRows.Count != 1)
        {
            throw BusinessRuleViolationException.Create(
                "P3_AUDIT_INVARIANT_VIOLATION",
                "P3_REPAIR_ROW_COUNT_INVALID");
        }

        AuditLogRecord repair = repairRows[0];
        string invalidCode = isAlreadyReadyBranch
            ? "P3_ALREADY_READY_INVALID_AUDIT_EVIDENCE"
            : "P3_AUDIT_INVARIANT_VIOLATION";

        if (!string.Equals(repair.EntityType, EntityTypeCompanyProvisioning, StringComparison.Ordinal)
            || !string.Equals(repair.EntityId, companyId, StringComparison.Ordinal)
            || !string.Equals(repair.Operation, OperationProvisionRepairAuthorized, StringComparison.Ordinal)
            || repair.PreviousStateJson is not null
            || repair.OccurredAtUtc < verifiedSeed.SeedAuditLog.OccurredAtUtc
            || !IsValidStoredAuditMetadata(repair.OperatorId, MaxOperatorIdLength)
            || !IsValidStoredAuditMetadata(repair.Reason, MaxReasonLength)
            || string.IsNullOrWhiteSpace(repair.NewStateJson))
        {
            throw BusinessRuleViolationException.Create(invalidCode, "P3_SHAPE_B_HEADER_INVALID");
        }

        parsedRepair = ParseAndValidateShapeBPayload(companyId, repair, invalidCode);
        return true;
    }

    private static ParsedShapeBRepairAudit ParseAndValidateShapeBPayload(
        string companyId,
        AuditLogRecord repair,
        string invalidErrorCode)
    {
        string canonicalJson;
        try
        {
            canonicalJson = AuditPayloadSerializer.CanonicalizeJson(repair.NewStateJson!);
        }
        catch (ApplicationServiceException)
        {
            throw BusinessRuleViolationException.Create(invalidErrorCode, "P3_SHAPE_B_JSON_MALFORMED");
        }

        if (!string.Equals(repair.NewStateJson, canonicalJson, StringComparison.Ordinal))
        {
            throw BusinessRuleViolationException.Create(invalidErrorCode, "P3_SHAPE_B_JSON_NON_CANONICAL");
        }

        using JsonDocument doc = JsonDocument.Parse(canonicalJson);
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw BusinessRuleViolationException.Create(invalidErrorCode, "P3_SHAPE_B_JSON_NOT_OBJECT");
        }

        // Exact 10-property set (zero missing, zero extra).
        string[] expectedProps =
        [
            "actorIdentitySource",
            "authenticationVerified",
            "authorizationMechanism",
            "companyId",
            "companySchemaVersion",
            "defaultDocumentSeriesManifestVersion",
            "originalCallerInputAvailable",
            "recoveryClassification",
            "s1VerificationPassed",
            "systemCoaManifestVersion"
        ];

        List<string> actualProps = root.EnumerateObject().Select(static p => p.Name).ToList();
        if (actualProps.Count != expectedProps.Length
            || !actualProps.SequenceEqual(expectedProps, StringComparer.Ordinal))
        {
            throw BusinessRuleViolationException.Create(invalidErrorCode, "P3_SHAPE_B_SCHEMA_MISMATCH");
        }

        if (!TryGetString(root, "actorIdentitySource", out string actorSourceStr)
            || !Enum.TryParse(actorSourceStr, ignoreCase: false, out AuditActorIdentitySource actorSource)
            || !Enum.IsDefined(actorSource)
            || !string.Equals(actorSource.ToString(), actorSourceStr, StringComparison.Ordinal)
            || !TryGetBool(root, "authenticationVerified", out bool authVerified)
            || !TryGetString(root, "authorizationMechanism", out string authMechanism)
            || string.IsNullOrWhiteSpace(authMechanism)
            || !TryGetString(root, "companyId", out string payloadCompanyId)
            || !TryGetInt32(root, "companySchemaVersion", out int payloadSchemaVersion)
            || !TryGetString(root, "defaultDocumentSeriesManifestVersion", out string payloadSeriesVer)
            || !TryGetBool(root, "originalCallerInputAvailable", out bool originalCallerAvail)
            || !TryGetString(root, "recoveryClassification", out string classification)
            || !TryGetBool(root, "s1VerificationPassed", out bool s1Passed)
            || !TryGetString(root, "systemCoaManifestVersion", out string payloadCoaVer))
        {
            throw BusinessRuleViolationException.Create(invalidErrorCode, "P3_SHAPE_B_FIELD_TYPES_INVALID");
        }

        // Invariants 11-15: exact companyId, versions, P3 classification, S1 pass, truthful auth flag.
        if (!string.Equals(payloadCompanyId, companyId, StringComparison.Ordinal)
            || payloadSchemaVersion != ExpectedCompanySchemaVersion
            || !string.Equals(payloadCoaVer, SystemChartOfAccountsManifest.ManifestVersion, StringComparison.Ordinal)
            || !string.Equals(payloadSeriesVer, SystemChartOfAccountsManifest.DefaultDocumentSeriesManifestVersion, StringComparison.Ordinal)
            || !string.Equals(classification, "P3", StringComparison.Ordinal)
            || originalCallerAvail
            || !s1Passed
            || (actorSource != AuditActorIdentitySource.AuthenticatedUser && authVerified))
        {
            throw BusinessRuleViolationException.Create(invalidErrorCode, "P3_SHAPE_B_INVARIANTS_FAILED");
        }

        return new ParsedShapeBRepairAudit(
            repair,
            payloadCompanyId,
            payloadSchemaVersion,
            payloadCoaVer,
            payloadSeriesVer,
            classification,
            originalCallerAvail,
            s1Passed,
            actorSource,
            authVerified,
            authMechanism);
    }

    private static void VerifyShapeBActorConsistency(
        OperatorRecoveryActor retryActor,
        ParsedShapeBRepairAudit existingRepair)
    {
        if (!string.Equals(retryActor.ActorId, existingRepair.AuditLog.OperatorId, StringComparison.Ordinal)
            || retryActor.IdentitySource != existingRepair.ActorIdentitySource)
        {
            throw BusinessRuleViolationException.Create("P3_SHAPE_B_ACTOR_MISMATCH", "P3_SHAPE_B_ACTOR_MISMATCH");
        }
    }

    private async Task<OperatorRecoveryAuthorizationDecision> EvaluateP3InitialActivationPolicyFailClosedAsync(
        string companyId,
        OperatorRecoveryActor actor,
        string reason,
        string fingerprint,
        CancellationToken cancellationToken)
    {
        OperatorRecoveryAuthorizationDecision? decision;
        try
        {
            decision = await _recoveryAuthorizationPolicy
                .AuthorizeInitialActivationAsync(
                    new OperatorRecoveryActivationAuthorizationContext(companyId, actor, reason, fingerprint),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(SanitizedCancellationMessage, cancellationToken);
        }
        catch
        {
            throw BusinessRuleViolationException.Create(
                "P3_OPERATOR_AUTHORIZATION_DENIED",
                "P3_POLICY_EVALUATION_EXCEPTION");
        }

        if (decision is null || !decision.IsAuthorized || string.IsNullOrWhiteSpace(decision.AuthorizationMechanism))
        {
            string code = decision?.DenialErrorCode is not null && ApplicationServiceException.IsKnownErrorCode(decision.DenialErrorCode)
                ? decision.DenialErrorCode
                : "P3_OPERATOR_AUTHORIZATION_DENIED";
            throw BusinessRuleViolationException.Create(code, "P3_INITIAL_AUTHORIZATION_DENIED");
        }

        return decision;
    }

    private async Task EvaluateP3ContinuationPolicyFailClosedAsync(
        string companyId,
        OperatorRecoveryActor retryActor,
        ParsedShapeBRepairAudit existingRepair,
        bool isAlreadyReadyReconciliation,
        CancellationToken cancellationToken)
    {
        OperatorRecoveryAuthorizationDecision? decision;
        try
        {
            decision = await _recoveryAuthorizationPolicy
                .EvaluateRetryContinuationAsync(
                    new OperatorRecoveryContinuationContext(
                        companyId,
                        retryActor,
                        existingRepair.AuditLog.AuditLogId,
                        existingRepair.AuditLog.OperatorId!,
                        existingRepair.ActorIdentitySource,
                        existingRepair.AuthenticationVerified,
                        existingRepair.AuthorizationMechanism,
                        isAlreadyReadyReconciliation),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(SanitizedCancellationMessage, cancellationToken);
        }
        catch
        {
            throw BusinessRuleViolationException.Create(
                "P3_CONTINUATION_POLICY_REJECTED",
                "P3_CONTINUATION_POLICY_EXCEPTION");
        }

        if (decision is null || !decision.IsAuthorized)
        {
            string code = decision?.DenialErrorCode is not null && ApplicationServiceException.IsKnownErrorCode(decision.DenialErrorCode)
                ? decision.DenialErrorCode
                : "P3_CONTINUATION_POLICY_REJECTED";
            throw BusinessRuleViolationException.Create(code, "P3_CONTINUATION_REJECTED");
        }
    }

    private static NormalizedProvisioningRequest ValidateAndNormalizeProvisionRequest(ProvisionCompanyRequest request)
    {
        string companyId = CompanyIdValidator.Validate(request.CompanyId, "CompanyId");

        string companyName = ValidateRequiredText(
            request.CompanyName,
            MaxCompanyNameLength,
            "PROVISIONING_COMPANY_NAME_REQUIRED",
            "PROVISIONING_COMPANY_NAME_TOO_LONG",
            "PROVISIONING_COMPANY_NAME_INVALID",
            "CompanyName");

        string? tradeName = ValidateOptionalNullableText(
            request.TradeName,
            MaxCompanyNameLength,
            "PROVISIONING_PROFILE_FIELD_TOO_LONG",
            "PROVISIONING_PROFILE_FIELD_INVALID",
            "TradeName");

        if (!Enum.IsDefined(request.EntityType))
        {
            throw ApplicationValidationException.Create("PROVISIONING_ENTITY_TYPE_INVALID", "EntityType");
        }

        if (!Enum.IsDefined(request.PriorFyTurnoverBand))
        {
            throw ApplicationValidationException.Create("PROVISIONING_TURNOVER_BAND_INVALID", "PriorFyTurnoverBand");
        }

        // company_profile CHECK strictly permits Regular, Composition, Unregistered (rejects UIN).
        if (!Enum.IsDefined(request.GstRegistrationType) || request.GstRegistrationType == GstRegistrationType.Uin)
        {
            throw ApplicationValidationException.Create("PROVISIONING_GST_REGISTRATION_TYPE_INVALID", "GstRegistrationType");
        }

        if (!Enum.IsDefined(request.AatoTier))
        {
            throw ApplicationValidationException.Create("PROVISIONING_AATO_TIER_INVALID", "AatoTier");
        }

        string addressLine1 = ValidateOptionalNonNullText(request.AddressLine1, MaxProfileTextLength, "AddressLine1");
        string addressLine2 = ValidateOptionalNonNullText(request.AddressLine2, MaxProfileTextLength, "AddressLine2");
        string city = ValidateOptionalNonNullText(request.City, MaxProfileTextLength, "City");
        string postalCode = ValidateOptionalNonNullText(request.PostalCode, 32, "PostalCode");
        string stateName = ValidateOptionalNonNullText(request.StateName, MaxProfileTextLength, "StateName");

        // DEC-P101D-07 (Rev 4): Strict 5-step ASCII pre-case-conversion pipeline for all 6 identifier/code fields.
        string stateCode = ValidateStrictAsciiOptionalNonNullCode(
            request.StateCode,
            StateCodeRegex(),
            "PROVISIONING_STATE_CODE_INVALID",
            "StateCode");

        string countryCode = ValidateStrictAsciiRequiredCode(
            request.CountryCode,
            CountryCodeRegex(),
            "PROVISIONING_COUNTRY_CODE_INVALID",
            "CountryCode");

        string defaultCurrencyCode = ValidateStrictAsciiRequiredCode(
            request.DefaultCurrencyCode,
            CurrencyCodeRegex(),
            "PROVISIONING_CURRENCY_CODE_INVALID",
            "DefaultCurrencyCode");

        string? gstin = ValidateStrictAsciiOptionalNullableCode(
            request.Gstin,
            GstinRegex(),
            "PROVISIONING_GSTIN_INVALID",
            "Gstin");

        if (gstin is not null && request.GstRegistrationType == GstRegistrationType.Unregistered)
        {
            throw ApplicationValidationException.Create(
                "PROVISIONING_GSTIN_NOT_ALLOWED_FOR_UNREGISTERED",
                "Gstin");
        }

        string? pan = ValidateStrictAsciiOptionalNullableCode(
            request.Pan,
            PanRegex(),
            "PROVISIONING_PAN_INVALID",
            "Pan");

        string? tan = ValidateStrictAsciiOptionalNullableCode(
            request.Tan,
            TanRegex(),
            "PROVISIONING_TAN_INVALID",
            "Tan");

        if (request.CurrencyDisplayScale < 0 || request.CurrencyDisplayScale > 4)
        {
            throw ApplicationValidationException.Create("PROVISIONING_CURRENCY_SCALE_INVALID", "CurrencyDisplayScale");
        }

        if (request.FyStartMonth < 1 || request.FyStartMonth > 12)
        {
            throw ApplicationValidationException.Create("PROVISIONING_FY_START_MONTH_INVALID", "FyStartMonth");
        }

        string invoiceDisplayJson = ValidateAndCanonicalizeInvoiceDisplayJson(request.InvoiceDisplayJson);

        // P10.1b FinancialYearService exact validation parity (DEC-P101D-03 Option A).
        string fyLabel = ValidateRequiredText(
            request.InitialFinancialYearLabel,
            MaxFyLabelLength,
            "FY_LABEL_REQUIRED",
            "FY_LABEL_TOO_LONG",
            "FY_LABEL_INVALID",
            "InitialFinancialYearLabel");

        if (request.InitialFinancialYearStartDate >= request.InitialFinancialYearEndDate)
        {
            throw ApplicationValidationException.Create("FY_DATE_RANGE_INVALID", "InitialFinancialYearStartDate");
        }

        // Audit metadata hygiene (DEC-P101D-04 Option A).
        string operatorId = ValidateAuditTextField(
            request.OperatorId,
            MaxOperatorIdLength,
            "PROVISIONING_OPERATOR_ID_REQUIRED",
            "OperatorId");

        string rawReason = string.IsNullOrWhiteSpace(request.Reason)
            ? "InitialCompanyProvisioning"
            : request.Reason;
        string reason = ValidateAuditTextField(
            rawReason,
            MaxReasonLength,
            "PROVISIONING_REASON_REQUIRED",
            "Reason");

        return new NormalizedProvisioningRequest
        {
            CompanyId = companyId,
            CompanyName = companyName,
            TradeName = tradeName,
            EntityType = request.EntityType,
            PriorFyTurnoverBand = request.PriorFyTurnoverBand,
            AddressLine1 = addressLine1,
            AddressLine2 = addressLine2,
            City = city,
            PostalCode = postalCode,
            StateName = stateName,
            StateCode = stateCode,
            CountryCode = countryCode,
            GstRegistrationType = request.GstRegistrationType,
            AatoTier = request.AatoTier,
            Gstin = gstin,
            Pan = pan,
            Tan = tan,
            DefaultCurrencyCode = defaultCurrencyCode,
            CurrencyDisplayScale = request.CurrencyDisplayScale,
            FyStartMonth = request.FyStartMonth,
            InvoiceDisplayJson = invoiceDisplayJson,
            InitialFinancialYearLabel = fyLabel,
            InitialFinancialYearStartDate = request.InitialFinancialYearStartDate,
            InitialFinancialYearEndDate = request.InitialFinancialYearEndDate,
            OperatorId = operatorId,
            Reason = reason
        };
    }

    /// <summary>
    /// Validates compiled default document-series entries against exact <c>P10.1c</c>
    /// <c>DocumentSeriesService</c> technical hygiene invariants (<c>DEC-P101C-02</c>, <c>DEC-P101D-03</c>).
    /// </summary>
    private static void ValidateCompiledDefaultDocumentSeriesManifest()
    {
        IReadOnlyList<DefaultDocumentSeriesDefinition> defaults = SystemChartOfAccountsManifest.DefaultDocumentSeries;
        DocumentSeriesType[] allTypes = Enum.GetValues<DocumentSeriesType>();
        if (defaults.Count != allTypes.Length)
        {
            throw ApplicationServiceException.FromCode("PROVISIONING_MANIFEST_INVALID");
        }

        HashSet<DocumentSeriesType> seen = [];
        foreach (DefaultDocumentSeriesDefinition def in defaults)
        {
            if (!Enum.IsDefined(def.DocumentType) || !seen.Add(def.DocumentType))
            {
                throw ApplicationValidationException.Create("DOC_SERIES_TYPE_INVALID", "DocumentType");
            }

            if (!Enum.IsDefined(def.ResetPolicy))
            {
                throw ApplicationValidationException.Create("DOC_SERIES_RESET_POLICY_INVALID", "ResetPolicy");
            }

            ValidateDocumentSeriesPrefixParity(def.Prefix);

            if (def.PaddingLength < 0 || def.PaddingLength > 12)
            {
                throw ApplicationValidationException.Create("DOC_SERIES_PADDING_INVALID", "PaddingLength");
            }

            if (def.NextNumber != 1L)
            {
                throw ApplicationValidationException.Create("DOC_SERIES_NEXT_NUMBER_INVALID", "NextNumber");
            }
        }
    }

    internal static void ValidateDocumentSeriesPrefixParity(string? prefix)
    {
        if (prefix is null)
        {
            throw ApplicationValidationException.Create("DOC_SERIES_PREFIX_INVALID", "Prefix");
        }

        if (prefix.Length > MaxSeriesPrefixLength)
        {
            throw ApplicationValidationException.Create("DOC_SERIES_PREFIX_TOO_LONG", "Prefix");
        }

        if (prefix.Length > 0 && (char.IsWhiteSpace(prefix[0]) || char.IsWhiteSpace(prefix[^1])))
        {
            throw ApplicationValidationException.Create("DOC_SERIES_PREFIX_INVALID", "Prefix");
        }

        if (HasInvalidUnicodeOrControlChars(prefix))
        {
            throw ApplicationValidationException.Create("DOC_SERIES_PREFIX_INVALID", "Prefix");
        }
    }

    /// <summary>
    /// Exact Rev 4 five-step strict ASCII pipeline for required code fields (<c>CountryCode</c>, <c>DefaultCurrencyCode</c>).
    /// Step 1: Trim + control/surrogate check + NFC; Step 2: reject any non-ASCII (&gt; U+007F) BEFORE ToUpperInvariant();
    /// Step 3: ToUpperInvariant() on verified ASCII only; Step 4: structural regex.
    /// </summary>
    private static string ValidateStrictAsciiRequiredCode(
        string? rawValue,
        Regex structuralRegex,
        string errorCode,
        string fieldName)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            throw ApplicationValidationException.Create(errorCode, fieldName);
        }

        string trimmed = rawValue.Trim();
        if (HasInvalidUnicodeOrControlChars(trimmed))
        {
            throw ApplicationValidationException.Create(errorCode, fieldName);
        }

        string nfc = trimmed.Normalize(NormalizationForm.FormC);

        // Step 2: Reject EVERY non-ASCII character strictly BEFORE calling ToUpperInvariant() (Rev 4).
        if (!IsStrictAscii(nfc))
        {
            throw ApplicationValidationException.Create(errorCode, fieldName);
        }

        string upper = nfc.ToUpperInvariant();
        if (!structuralRegex.IsMatch(upper))
        {
            throw ApplicationValidationException.Create(errorCode, fieldName);
        }

        return upper;
    }

    /// <summary>
    /// Exact Rev 4 five-step strict ASCII pipeline for optional nullable identifier fields (<c>Gstin</c>, <c>Pan</c>, <c>Tan</c>).
    /// Blank/null normalizes to <c>null</c>; non-blank rejects any non-ASCII character strictly BEFORE <c>ToUpperInvariant()</c>.
    /// </summary>
    private static string? ValidateStrictAsciiOptionalNullableCode(
        string? rawValue,
        Regex structuralRegex,
        string errorCode,
        string fieldName)
    {
        if (rawValue is null)
        {
            return null;
        }

        if (HasInvalidUnicodeOrControlChars(rawValue))
        {
            throw ApplicationValidationException.Create(errorCode, fieldName);
        }

        string trimmed = rawValue.Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        string nfc = trimmed.Normalize(NormalizationForm.FormC);

        // Step 2: Reject EVERY non-ASCII character strictly BEFORE calling ToUpperInvariant() (Rev 4).
        if (!IsStrictAscii(nfc))
        {
            throw ApplicationValidationException.Create(errorCode, fieldName);
        }

        string upper = nfc.ToUpperInvariant();
        if (!structuralRegex.IsMatch(upper))
        {
            throw ApplicationValidationException.Create(errorCode, fieldName);
        }

        return upper;
    }

    /// <summary>
    /// Exact Rev 4 five-step strict ASCII pipeline for optional non-null code fields (<c>StateCode</c>).
    /// Blank/null normalizes to <c>""</c>; non-blank rejects any non-ASCII character strictly BEFORE <c>ToUpperInvariant()</c>.
    /// </summary>
    private static string ValidateStrictAsciiOptionalNonNullCode(
        string? rawValue,
        Regex structuralRegex,
        string errorCode,
        string fieldName)
    {
        if (rawValue is null)
        {
            return string.Empty;
        }

        if (HasInvalidUnicodeOrControlChars(rawValue))
        {
            throw ApplicationValidationException.Create(errorCode, fieldName);
        }

        string trimmed = rawValue.Trim();
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        string nfc = trimmed.Normalize(NormalizationForm.FormC);

        // Step 2: Reject EVERY non-ASCII character strictly BEFORE calling ToUpperInvariant() (Rev 4).
        if (!IsStrictAscii(nfc))
        {
            throw ApplicationValidationException.Create(errorCode, fieldName);
        }

        string upper = nfc.ToUpperInvariant();
        if (!structuralRegex.IsMatch(upper))
        {
            throw ApplicationValidationException.Create(errorCode, fieldName);
        }

        return upper;
    }

    private static bool IsStrictAscii(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            if (!char.IsAscii(value[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static string ValidateRequiredText(
        string? rawValue,
        int maxLength,
        string requiredCode,
        string tooLongCode,
        string invalidCode,
        string fieldName)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            throw ApplicationValidationException.Create(requiredCode, fieldName);
        }

        if (HasInvalidUnicodeOrControlChars(rawValue))
        {
            throw ApplicationValidationException.Create(invalidCode, fieldName);
        }

        string normalized = rawValue.Trim().Normalize(NormalizationForm.FormC);
        if (normalized.Length == 0)
        {
            throw ApplicationValidationException.Create(requiredCode, fieldName);
        }

        if (normalized.Length > maxLength)
        {
            throw ApplicationValidationException.Create(tooLongCode, fieldName);
        }

        return normalized;
    }

    private static string? ValidateOptionalNullableText(
        string? rawValue,
        int maxLength,
        string tooLongCode,
        string invalidCode,
        string fieldName)
    {
        if (rawValue is null)
        {
            return null;
        }

        if (HasInvalidUnicodeOrControlChars(rawValue))
        {
            throw ApplicationValidationException.Create(invalidCode, fieldName);
        }

        string normalized = rawValue.Trim().Normalize(NormalizationForm.FormC);
        if (normalized.Length == 0)
        {
            return null;
        }

        if (normalized.Length > maxLength)
        {
            throw ApplicationValidationException.Create(tooLongCode, fieldName);
        }

        return normalized;
    }

    private static string ValidateOptionalNonNullText(string? rawValue, int maxLength, string fieldName)
    {
        if (rawValue is null)
        {
            return string.Empty;
        }

        if (HasInvalidUnicodeOrControlChars(rawValue))
        {
            throw ApplicationValidationException.Create("PROVISIONING_PROFILE_FIELD_INVALID", fieldName);
        }

        string normalized = rawValue.Trim().Normalize(NormalizationForm.FormC);
        if (normalized.Length > maxLength)
        {
            throw ApplicationValidationException.Create("PROVISIONING_PROFILE_FIELD_TOO_LONG", fieldName);
        }

        return normalized;
    }

    private static string ValidateAuditTextField(
        string? rawValue,
        int maxLength,
        string errorCode,
        string fieldName)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            throw ApplicationValidationException.Create(errorCode, fieldName);
        }

        if (HasInvalidUnicodeOrControlChars(rawValue))
        {
            throw ApplicationValidationException.Create("AUDIT_METADATA_INVALID", fieldName);
        }

        string normalized = rawValue.Trim().Normalize(NormalizationForm.FormC);
        if (normalized.Length == 0 || normalized.Length > maxLength)
        {
            throw ApplicationValidationException.Create("AUDIT_METADATA_INVALID", fieldName);
        }

        return normalized;
    }

    private static bool IsValidStoredAuditMetadata(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maxLength)
        {
            return false;
        }

        if (HasInvalidUnicodeOrControlChars(value))
        {
            return false;
        }

        string normalized = value.Trim().Normalize(NormalizationForm.FormC);
        return string.Equals(value, normalized, StringComparison.Ordinal);
    }

    private static string ValidateAndCanonicalizeInvoiceDisplayJson(string? rawJson)
    {
        string input = string.IsNullOrWhiteSpace(rawJson) ? "{}" : rawJson;
        try
        {
            string canonical = AuditPayloadSerializer.CanonicalizeJson(input);
            using JsonDocument doc = JsonDocument.Parse(canonical);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw ApplicationValidationException.Create("PROVISIONING_INVOICE_DISPLAY_JSON_INVALID", "InvoiceDisplayJson");
            }

            return canonical;
        }
        catch (ApplicationServiceException)
        {
            throw ApplicationValidationException.Create("PROVISIONING_INVOICE_DISPLAY_JSON_INVALID", "InvoiceDisplayJson");
        }
        catch (JsonException)
        {
            throw ApplicationValidationException.Create("PROVISIONING_INVOICE_DISPLAY_JSON_INVALID", "InvoiceDisplayJson");
        }
    }

    private static bool HasInvalidUnicodeOrControlChars(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                {
                    return true;
                }

                i++;
                continue;
            }

            if (char.IsLowSurrogate(c))
            {
                return true;
            }

            if (c == '\0' || char.IsControl(c))
            {
                return true;
            }
        }

        return false;
    }

    private static string BuildProvisionSeededAuditPayloadJson(
        string companyId,
        string fyLabel,
        DateOnly fyStartDate,
        DateOnly fyEndDate)
    {
        return AuditPayloadSerializer.Serialize(new Dictionary<string, object?>
        {
            ["actorIdentitySource"] = AuditActorIdentitySource.SelfAttested.ToString(),
            ["authenticationVerified"] = false,
            ["companyId"] = companyId,
            ["companySchemaVersion"] = ExpectedCompanySchemaVersion,
            ["defaultDocumentSeriesCount"] = SystemChartOfAccountsManifest.DefaultDocumentSeries.Count,
            ["defaultDocumentSeriesManifestVersion"] = SystemChartOfAccountsManifest.DefaultDocumentSeriesManifestVersion,
            ["initialFinancialYearEndDate"] = fyEndDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["initialFinancialYearLabel"] = fyLabel,
            ["initialFinancialYearStartDate"] = fyStartDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["manifestFormatVersion"] = ManifestFormatVersion,
            ["systemAccountCount"] = SystemChartOfAccountsManifest.Accounts.Count,
            ["systemCoaManifestVersion"] = SystemChartOfAccountsManifest.ManifestVersion
        });
    }

    private static string BuildExpectedManifestFromRequest(NormalizedProvisioningRequest normalized)
    {
        CompanyProfileRecord profile = new()
        {
            ProfileId = 1L,
            CompanyName = normalized.CompanyName,
            TradeName = normalized.TradeName,
            EntityType = normalized.EntityType,
            PriorFyTurnoverBand = normalized.PriorFyTurnoverBand,
            AddressLine1 = normalized.AddressLine1,
            AddressLine2 = normalized.AddressLine2,
            City = normalized.City,
            PostalCode = normalized.PostalCode,
            StateName = normalized.StateName,
            StateCode = normalized.StateCode,
            CountryCode = normalized.CountryCode,
            GstRegistrationType = normalized.GstRegistrationType,
            AatoTier = normalized.AatoTier,
            Gstin = normalized.Gstin,
            Pan = normalized.Pan,
            Tan = normalized.Tan,
            DefaultCurrencyCode = normalized.DefaultCurrencyCode,
            CurrencyDisplayScale = normalized.CurrencyDisplayScale,
            FyStartMonth = normalized.FyStartMonth,
            InvoiceDisplayJson = normalized.InvoiceDisplayJson,
            CreatedAtUtc = DateTimeOffset.UnixEpoch,
            UpdatedAtUtc = DateTimeOffset.UnixEpoch
        };

        FinancialYearRecord fy = new()
        {
            Label = normalized.InitialFinancialYearLabel,
            StartDate = normalized.InitialFinancialYearStartDate,
            EndDate = normalized.InitialFinancialYearEndDate,
            Status = FinancialYearStatus.Open,
            LockDate = null,
            IsDefault = true,
            CreatedAtUtc = DateTimeOffset.UnixEpoch,
            UpdatedAtUtc = DateTimeOffset.UnixEpoch
        };

        return BuildCanonicalManifestJson(
            normalized.CompanyId,
            profile,
            normalized.InvoiceDisplayJson,
            fy,
            normalized.Reason,
            normalized.OperatorId);
    }

    private static string BuildCanonicalManifestJson(
        string companyId,
        CompanyProfileRecord profile,
        string canonicalInvoiceDisplayJson,
        FinancialYearRecord fy,
        string auditReason,
        string auditOperatorId)
    {
        object[] sortedAccounts = SystemChartOfAccountsManifest.Accounts
            .OrderBy(static a => a.AccountCode, StringComparer.Ordinal)
            .Select(static a => (object)new Dictionary<string, object?>
            {
                ["accountClass"] = a.AccountClass.ToString(),
                ["accountCode"] = a.AccountCode,
                ["accountName"] = a.AccountName,
                ["accountSubType"] = a.AccountSubType,
                ["isActive"] = true,
                ["isSystem"] = true,
                ["normalSide"] = a.NormalSide.ToString(),
                ["parentAccountCode"] = a.ParentAccountCode
            })
            .ToArray();

        object[] sortedSeries = SystemChartOfAccountsManifest.DefaultDocumentSeries
            .OrderBy(static s => s.DocumentType.ToString(), StringComparer.Ordinal)
            .Select(static s => (object)new Dictionary<string, object?>
            {
                ["allocatedCount"] = 0L,
                ["documentType"] = s.DocumentType.ToString(),
                ["isActive"] = true,
                ["isDefault"] = true,
                ["nextNumber"] = s.NextNumber,
                ["paddingLength"] = s.PaddingLength,
                ["prefix"] = s.Prefix,
                ["resetPolicy"] = s.ResetPolicy.ToString()
            })
            .ToArray();

        using JsonDocument invoiceDoc = JsonDocument.Parse(canonicalInvoiceDisplayJson);

        return AuditPayloadSerializer.Serialize(new Dictionary<string, object?>
        {
            ["auditEntityId"] = companyId,
            ["auditEntityType"] = EntityTypeCompanyProvisioning,
            ["auditOperation"] = OperationProvisionSeeded,
            ["auditOperatorId"] = auditOperatorId,
            ["auditReason"] = auditReason,
            ["companyId"] = companyId,
            ["companyProfile"] = new Dictionary<string, object?>
            {
                ["aatoTier"] = profile.AatoTier.ToString(),
                ["addressLine1"] = profile.AddressLine1,
                ["addressLine2"] = profile.AddressLine2,
                ["city"] = profile.City,
                ["companyName"] = profile.CompanyName,
                ["countryCode"] = profile.CountryCode,
                ["currencyDisplayScale"] = profile.CurrencyDisplayScale,
                ["defaultCurrencyCode"] = profile.DefaultCurrencyCode,
                ["entityType"] = profile.EntityType.ToString(),
                ["fyStartMonth"] = profile.FyStartMonth,
                ["gstRegistrationType"] = profile.GstRegistrationType.ToString(),
                ["gstin"] = profile.Gstin,
                ["invoiceDisplayJson"] = invoiceDoc.RootElement.Clone(),
                ["pan"] = profile.Pan,
                ["postalCode"] = profile.PostalCode,
                ["priorFyTurnoverBand"] = profile.PriorFyTurnoverBand.ToString(),
                ["stateCode"] = profile.StateCode,
                ["stateName"] = profile.StateName,
                ["tan"] = profile.Tan,
                ["tradeName"] = profile.TradeName
            },
            ["companySchemaVersion"] = ExpectedCompanySchemaVersion,
            ["defaultDocumentSeriesCount"] = sortedSeries.Length,
            ["defaultDocumentSeriesManifestVersion"] = SystemChartOfAccountsManifest.DefaultDocumentSeriesManifestVersion,
            ["documentSeries"] = sortedSeries,
            ["initialFinancialYear"] = new Dictionary<string, object?>
            {
                ["endDate"] = fy.EndDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["label"] = fy.Label,
                ["startDate"] = fy.StartDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            },
            ["manifestFormatVersion"] = ManifestFormatVersion,
            ["systemAccountCount"] = sortedAccounts.Length,
            ["systemAccounts"] = sortedAccounts,
            ["systemCoaManifestVersion"] = SystemChartOfAccountsManifest.ManifestVersion
        });
    }

    private static string ComputeSha256HexLower(string canonicalJson)
    {
        byte[] bytes = Utf8NoBom.GetBytes(canonicalJson);
        byte[] hash = SHA256.HashData(bytes);
        return Convert.ToHexStringLower(hash);
    }

    private async Task<IWorkspaceLockHandle> AcquireWorkspaceLockSanitizedAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _workspaceLock
                .AcquireAsync(_lockTimeout, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(SanitizedCancellationMessage, cancellationToken);
        }
        catch (WorkspaceLockUnavailableException)
        {
            throw new WorkspaceLockUnavailableException(SanitizedLockUnavailableMessage);
        }
    }

    private async Task ExecuteAtomicWriteTransactionAsync(
        Func<CancellationToken, Task<IUnitOfWork>> createUnitOfWorkAsync,
        Func<IUnitOfWork, CancellationToken, Task> workAsync,
        string operationName,
        string companyId,
        CancellationToken cancellationToken)
    {
        _ = await ExecuteAtomicWriteTransactionAsync<bool>(
                createUnitOfWorkAsync,
                async (uow, ct) =>
                {
                    await workAsync(uow, ct).ConfigureAwait(false);
                    return true;
                },
                operationName,
                companyId,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<TResult> ExecuteAtomicWriteTransactionAsync<TResult>(
        Func<CancellationToken, Task<IUnitOfWork>> createUnitOfWorkAsync,
        Func<IUnitOfWork, CancellationToken, Task<TResult>> workAsync,
        string operationName,
        string companyId,
        CancellationToken cancellationToken)
    {
        IUnitOfWork? unitOfWork = null;
        bool commitEntered = false;
        Exception? primaryPublicException = null;
        Exception? cleanupException = null;
        TResult result = default!;

        try
        {
            unitOfWork = await createUnitOfWorkAsync(cancellationToken).ConfigureAwait(false);
            await unitOfWork.BeginImmediateAsync(cancellationToken).ConfigureAwait(false);

            result = await workAsync(unitOfWork, cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            commitEntered = true;
            await unitOfWork.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            UnitOfWorkTransactionOutcome outcome = unitOfWork?.LastTransactionOutcome ?? UnitOfWorkTransactionOutcome.NotStarted;

            if (outcome == UnitOfWorkTransactionOutcome.CommitUncertain
                || (commitEntered
                    && outcome != UnitOfWorkTransactionOutcome.Committed
                    && outcome != UnitOfWorkTransactionOutcome.RolledBack
                    && outcome != UnitOfWorkTransactionOutcome.PreCommitCanceled))
            {
                // NEVER call RollbackAsync and NEVER auto-retry when SQLite COMMIT outcome is uncertain.
                primaryPublicException = ApplicationServiceException.FromCode("PROVISIONING_TRANSACTION_OUTCOME_UNKNOWN");
                throw primaryPublicException;
            }

            if (unitOfWork is not null
                && !commitEntered
                && unitOfWork.HasActiveTransaction
                && outcome is UnitOfWorkTransactionOutcome.Active or UnitOfWorkTransactionOutcome.PreCommitCanceled)
            {
                try
                {
                    await unitOfWork.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception rollbackEx)
                {
                    LogCleanupFailure(_logger, companyId, operationName, "Rollback", rollbackEx.GetType().Name);
                }
            }

            primaryPublicException = SanitizePublicException(ex, cancellationToken);
            throw primaryPublicException;
        }
        finally
        {
            if (unitOfWork is not null)
            {
                UnitOfWorkTransactionOutcome outcomeBeforeDispose = unitOfWork.LastTransactionOutcome;
                try
                {
                    await unitOfWork.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception disposeEx)
                {
                    LogCleanupFailure(_logger, companyId, operationName, "UnitOfWorkDispose", disposeEx.GetType().Name);
                    if (primaryPublicException is null)
                    {
                        cleanupException = outcomeBeforeDispose == UnitOfWorkTransactionOutcome.Committed
                            ? ApplicationServiceException.FromCode("PROVISIONING_COMMITTED_DISPOSAL_FAILED")
                            : ApplicationServiceException.FromCode("PROVISIONING_OPERATION_FAILED");
                    }
                }
            }
        }

        if (cleanupException is not null)
        {
            throw cleanupException;
        }

        return result;
    }

    private async Task DisposeLockSafelyAsync(
        IWorkspaceLockHandle lockHandle,
        string companyId,
        bool committedWork,
        Exception? primaryException)
    {
        try
        {
            await lockHandle.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception releaseEx)
        {
            LogCleanupFailure(_logger, companyId, "WorkspaceLock", "Dispose", releaseEx.GetType().Name);
            if (primaryException is null)
            {
                throw ApplicationServiceException.FromCode(
                    committedWork
                        ? "PROVISIONING_COMMITTED_WORKSPACE_LOCK_RELEASE_FAILED"
                        : "PROVISIONING_WORKSPACE_LOCK_RELEASE_FAILED");
            }
        }
    }

    private static Exception SanitizePublicException(Exception ex, CancellationToken cancellationToken)
    {
        if (ex is ApplicationServiceException)
        {
            return ex;
        }

        if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
        {
            return new OperationCanceledException(SanitizedCancellationMessage, cancellationToken);
        }

        if (ex is WorkspaceLockUnavailableException)
        {
            return new WorkspaceLockUnavailableException(SanitizedLockUnavailableMessage);
        }

        if (ex is IOException or UnauthorizedAccessException or PersistenceCorruptionException)
        {
            return ApplicationServiceException.FromCode("PROVISIONING_STORAGE_IO_FAILED");
        }

        return ApplicationServiceException.FromCode("PROVISIONING_OPERATION_FAILED");
    }

    private static string GetSafeErrorCode(Exception ex) =>
        ex is ApplicationServiceException appEx ? appEx.ErrorCode : ex.GetType().Name;

    private static bool TryGetString(JsonElement obj, string name, out string value)
    {
        if (obj.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.String)
        {
            value = prop.GetString() ?? string.Empty;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static bool TryGetBool(JsonElement obj, string name, out bool value)
    {
        if (obj.TryGetProperty(name, out JsonElement prop)
            && prop.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            value = prop.GetBoolean();
            return true;
        }

        value = false;
        return false;
    }

    private static bool TryGetInt32(JsonElement obj, string name, out int value)
    {
        if (obj.TryGetProperty(name, out JsonElement prop)
            && prop.ValueKind == JsonValueKind.Number
            && prop.TryGetInt32(out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    [GeneratedRegex("^[0-9]{2}[A-Z]{5}[0-9]{4}[A-Z][1-9A-Z]Z[0-9A-Z]$", RegexOptions.CultureInvariant)]
    private static partial Regex GstinRegex();

    [GeneratedRegex("^[A-Z]{5}[0-9]{4}[A-Z]$", RegexOptions.CultureInvariant)]
    private static partial Regex PanRegex();

    [GeneratedRegex("^[A-Z]{4}[0-9]{5}[A-Z]$", RegexOptions.CultureInvariant)]
    private static partial Regex TanRegex();

    [GeneratedRegex("^[0-9]{2}$", RegexOptions.CultureInvariant)]
    private static partial Regex StateCodeRegex();

    [GeneratedRegex("^[A-Z]{2}$", RegexOptions.CultureInvariant)]
    private static partial Regex CountryCodeRegex();

    [GeneratedRegex("^[A-Z]{3}$", RegexOptions.CultureInvariant)]
    private static partial Regex CurrencyCodeRegex();

    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Hex64LowerRegex();

    [LoggerMessage(
        EventId = 10401,
        Level = LogLevel.Information,
        Message = "Company provisioning completed. CompanyId={CompanyId} Resumed={Resumed}")]
    private static partial void LogProvisioningCompleted(ILogger logger, string companyId, bool resumed);

    [LoggerMessage(
        EventId = 10402,
        Level = LogLevel.Information,
        Message = "P3 company recovery completed. CompanyId={CompanyId} Status={Status}")]
    private static partial void LogP3Completed(ILogger logger, string companyId, P3RecoveryActivationStatus status);

    [LoggerMessage(
        EventId = 10403,
        Level = LogLevel.Warning,
        Message = "Company provisioning operation failed. CompanyId={CompanyId} Operation={Operation} ExceptionType={ExceptionType} ErrorCode={ErrorCode}")]
    private static partial void LogProvisioningFailure(
        ILogger logger,
        string companyId,
        string operation,
        string exceptionType,
        string errorCode);

    [LoggerMessage(
        EventId = 10404,
        Level = LogLevel.Warning,
        Message = "Company provisioning cleanup failed. CompanyId={CompanyId} Operation={Operation} Stage={Stage} ExceptionType={ExceptionType}")]
    private static partial void LogCleanupFailure(
        ILogger logger,
        string companyId,
        string operation,
        string stage,
        string exceptionType);
}
