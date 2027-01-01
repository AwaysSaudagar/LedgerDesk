namespace LedgerDesk.Application.Abstractions;

/// <summary>
/// Immutable persistence record for a row in <c>registry.db</c> <c>companies</c>
/// (cumulative Registry v2, <c>DEC-P10-07</c> Option A, <c>DEC-P101D-05</c> Option A).
/// Exposes both <see cref="ProvisioningState"/> and <see cref="IsActive"/> so callers can
/// unambiguously distinguish absent, <see cref="CompanyProvisioningState.Provisioning"/>,
/// inactive <see cref="CompanyProvisioningState.Ready"/>, and active <see cref="CompanyProvisioningState.Ready"/> states.
/// </summary>
public sealed record CompanyRegistryRecord
{
    public required string CompanyId { get; init; }

    public required string CompanyName { get; init; }

    public required string DatabasePath { get; init; }

    public required DateTimeOffset CreatedAtUtc { get; init; }

    public required DateTimeOffset UpdatedAtUtc { get; init; }

    public required bool IsActive { get; init; }

    public DateTimeOffset? LastOpenedAtUtc { get; init; }

    public required CompanyProvisioningState ProvisioningState { get; init; }
}

/// <summary>
/// Public registry read and <see cref="CompanyProvisioningState.Ready"/>-company lookup/tracking contract
/// owned by <c>LedgerDesk.Application</c> and implemented by <c>LedgerDesk.DataAccess</c>
/// (<c>DEC-P10-02</c> Option A, <c>DEC-P101D-06</c> Option B).
/// Deliberately exposes ZERO provisioning creation or <c>Provisioning -&gt; Ready</c> transition methods
/// and ZERO cross-database <c>Deactivate</c>/<c>Reactivate</c> methods.
/// </summary>
public interface ICompanyRegistryRepository : IRepository
{
    string WorkspaceRootDirectory { get; }

    string LogDirectory { get; }

    Task<bool> IsRegistryInitializedAsync(CancellationToken cancellationToken = default);

    Task<int> GetRegisteredCompanyCountAsync(CancellationToken cancellationToken = default);

    Task<CompanyRegistryRecord?> GetByIdAsync(
        string companyId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads a company registry record from <c>registry.db</c> using the caller's already-held
    /// <see cref="IWorkspaceLockHandle"/> in a strictly read-only SQLite session
    /// (<c>DEC-P102-01</c> Option A, <c>DEC-P102-09</c> Option A).
    /// Never acquires or releases the workspace lock.
    /// </summary>
    Task<CompanyRegistryRecord?> GetByIdAsync(
        string companyId,
        IWorkspaceLockHandle heldWorkspaceLock,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CompanyRegistryRecord>> ListReadyCompaniesAsync(
        bool includeInactive = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates <c>last_opened_at</c> and <c>updated_at</c> inside the caller's active Registry
    /// transaction strictly when the target company is <see cref="CompanyProvisioningState.Ready"/>
    /// and <c>is_active = 1</c> (<c>DEC-P101D-06</c> Option B). Returns <c>false</c> for missing,
    /// <see cref="CompanyProvisioningState.Provisioning"/>, or inactive companies.
    /// </summary>
    Task<bool> TouchLastOpenedAsync(
        IUnitOfWork registryUnitOfWork,
        string companyId,
        DateTimeOffset openedAtUtc,
        CancellationToken cancellationToken = default);
}

