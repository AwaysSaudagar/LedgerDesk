using LedgerDesk.Domain.Accounting;

namespace LedgerDesk.Application.Abstractions.Services;

/// <summary>
/// Request to provision a new company database or perform deterministic caller-driven crash recovery
/// (<c>DEC-P101D-01</c> through <c>DEC-P101D-07</c>).
/// </summary>
/// <remarks>
/// <b>Mandatory caller-retention prerequisite (<c>DEC-P101D-05</c> Option A):</b> The calling layer
/// (including the future Phase 11 Desktop provisioning wizard) MUST generate <see cref="CompanyId"/>
/// via a pure side-effect-free helper (<c>CompanyIdValidator.CreateNewCompanyId()</c>) and durably
/// retain both <see cref="CompanyId"/> and the complete canonical normalized request BEFORE invoking
/// <see cref="ICompanyProvisioningService.ProvisionCompanyAsync"/> so any crash or uncertain commit
/// (<c>F4c</c>, <c>P0</c>–<c>P3</c>, <c>F8</c>, <c>F10</c>) can be inspected read-only and retried
/// deterministically without creating a duplicate reservation.
/// </remarks>
public sealed record ProvisionCompanyRequest
{
    public required string CompanyId { get; init; }

    public required string CompanyName { get; init; }

    public string? TradeName { get; init; }

    public required PartyEntityType EntityType { get; init; }

    public PriorFyTurnoverBand PriorFyTurnoverBand { get; init; } = PriorFyTurnoverBand.Unknown;

    public string AddressLine1 { get; init; } = string.Empty;

    public string AddressLine2 { get; init; } = string.Empty;

    public string City { get; init; } = string.Empty;

    public string PostalCode { get; init; } = string.Empty;

    public string StateName { get; init; } = string.Empty;

    public string StateCode { get; init; } = string.Empty;

    public string CountryCode { get; init; } = "IN";

    public required GstRegistrationType GstRegistrationType { get; init; }

    public AatoTier AatoTier { get; init; } = AatoTier.UpTo5Cr;

    public string? Gstin { get; init; }

    public string? Pan { get; init; }

    public string? Tan { get; init; }

    public string DefaultCurrencyCode { get; init; } = "INR";

    public int CurrencyDisplayScale { get; init; } = 2;

    public int FyStartMonth { get; init; } = 4;

    public string InvoiceDisplayJson { get; init; } = "{}";

    public required string InitialFinancialYearLabel { get; init; }

    public required DateOnly InitialFinancialYearStartDate { get; init; }

    public required DateOnly InitialFinancialYearEndDate { get; init; }

    public required string OperatorId { get; init; }

    public string Reason { get; init; } = "InitialCompanyProvisioning";
}

/// <summary>
/// Result returned after a company is durably seeded, exhaustively verified (<c>S1</c>),
/// activated to <see cref="CompanyProvisioningState.Ready"/>, and confirmed via read-back.
/// </summary>
public sealed record ProvisionCompanyResult(
    CompanyRegistryRecord RegistryEntry,
    long InitialFinancialYearId,
    int SeededAccountCount,
    int SeededDocumentSeriesCount,
    bool ResumedFromIncompleteProvisioning);

/// <summary>
/// Actor-neutral, non-PII Phase 1 P3 recovery review summary paired with its deterministic
/// <see cref="OriginalSeedReviewFingerprint"/> computed strictly from <c>OriginalSeedManifest</c>
/// (independent of any <c>ProvisionRepairAuthorized</c> row).
/// </summary>
public sealed record P3RecoveryReviewSummary
{
    public required string CompanyId { get; init; }

    public required string CompanyName { get; init; }

    public required CompanyProvisioningState RegistryProvisioningState { get; init; }

    public required bool RegistryIsActive { get; init; }

    public required int CompanySchemaVersion { get; init; }

    public required string InitialFinancialYearLabel { get; init; }

    public required DateOnly InitialFinancialYearStartDate { get; init; }

    public required DateOnly InitialFinancialYearEndDate { get; init; }

    public required int SystemAccountCount { get; init; }

    public required int DocumentSeriesCount { get; init; }

    public required bool HasExistingRepairAuthorization { get; init; }

    public required string OriginalSeedReviewFingerprint { get; init; }
}

/// <summary>
/// Phase 2 P3 operator-confirmed recovery activation or Already-Ready reconciliation request.
/// </summary>
public sealed record ConfirmP3RecoveryActivationRequest
{
    public required string CompanyId { get; init; }

    public required string ConfirmedCompanyId { get; init; }

    public required bool ConfirmActivation { get; init; }

    public required string ExpectedReviewStateFingerprint { get; init; }

    public required OperatorRecoveryActor Actor { get; init; }

    public required string Reason { get; init; }
}

/// <summary>
/// Explicit deterministic outcome of P3 Phase 2 recovery.
/// </summary>
public enum P3RecoveryActivationStatus
{
    ActivatedFromShapeA = 0,
    ActivatedFromShapeBRetry = 1,
    ReconciledAlreadyReady = 2
}

/// <summary>
/// Result returned when P3 Phase 2 succeeds (never returned for unauthenticated production v1 calls
/// bound to <see cref="FailClosedOperatorRecoveryAuthorizationPolicy"/>).
/// </summary>
public sealed record P3RecoveryActivationResult(
    string CompanyId,
    P3RecoveryActivationStatus Status,
    CompanyRegistryRecord RegistryEntry,
    long AuthorizationAuditLogId);

/// <summary>
/// Application-layer service owning controlled company provisioning, fresh-workspace Registry bootstrap,
/// caller-driven crash retry (<c>F4c</c>, <c>P0</c>–<c>P3</c>), P3 Phase 1/2 recovery, and
/// <see cref="CompanyProvisioningState.Ready"/> company lookup/listing/last-opened tracking
/// (<c>DEC-P101D-01</c> through <c>DEC-P101D-07</c>).
/// Deliberately exposes ZERO post-provisioning financial-year/document-series mutation methods and
/// ZERO cross-database <c>Deactivate</c>/<c>Reactivate</c> methods.
/// </summary>
public interface ICompanyProvisioningService
{
    Task<ProvisionCompanyResult> ProvisionCompanyAsync(
        ProvisionCompanyRequest request,
        CancellationToken cancellationToken = default);

    Task<CompanyRegistryRecord?> GetCompanyByIdAsync(
        string companyId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CompanyRegistryRecord>> ListCompaniesAsync(
        bool includeInactive = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates <c>last_opened_at</c> in <c>registry.db</c> using injected <see cref="TimeProvider.GetUtcNow"/>.
    /// Returns <c>false</c> for missing, <see cref="CompanyProvisioningState.Provisioning"/>, or inactive
    /// companies; returns <c>true</c> only when an active <see cref="CompanyProvisioningState.Ready"/> row is updated.
    /// </summary>
    Task<bool> TouchCompanyLastOpenedAsync(
        string companyId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Actor-neutral P3 Phase 1 inspection. Acquires <c>lock #1</c>, runs mandatory Category A P9.4
    /// recovery, inspects Registry &amp; 30-table company DB strictly read-only, closes all connections,
    /// and releases <c>lock #1</c> before returning.
    /// </summary>
    Task<P3RecoveryReviewSummary> InspectP3RecoveryCandidateAsync(
        string companyId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// P3 Phase 2 activation (Branch 1) or five-domain P3-read-only Already-Ready reconciliation (Branch 2).
    /// Acquires fresh <c>lock #2</c> and runs mandatory Category A P9.4 recovery first.
    /// Fails closed in production v1 under <see cref="FailClosedOperatorRecoveryAuthorizationPolicy"/>.
    /// </summary>
    Task<P3RecoveryActivationResult> ConfirmP3RecoveryActivationAsync(
        ConfirmP3RecoveryActivationRequest request,
        CancellationToken cancellationToken = default);
}
