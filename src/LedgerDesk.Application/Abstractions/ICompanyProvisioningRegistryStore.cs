using LedgerDesk.Application.Abstractions.Repositories;

namespace LedgerDesk.Application.Abstractions;

/// <summary>
/// Exhaustive strictly read-only inspection snapshot of a company SQLite database collected under
/// a caller-held <see cref="IWorkspaceLockHandle"/> via <c>SqliteOpenMode.ReadOnly</c> +
/// <c>PRAGMA query_only = ON</c>. Used by <c>CompanyProvisioningService</c> for <c>S0</c>/<c>S1</c>/<c>S2</c>
/// classification, P3 Phase 1 review, and P3 Phase 2 Branch 1 / Branch 2 verification without
/// acquiring a second workspace lock or opening a write transaction.
/// </summary>
internal sealed record CompanyProvisioningInspectionSnapshot
{
    public required bool IntegrityCheckPassed { get; init; }

    public required bool ForeignKeyCheckPassed { get; init; }

    public required CompanyProfileRecord? CompanyProfile { get; init; }

    public required IReadOnlyList<AccountRecord> Accounts { get; init; }

    public required IReadOnlyList<FinancialYearRecord> FinancialYears { get; init; }

    public required IReadOnlyList<DocumentSeriesRecord> DocumentSeries { get; init; }

    public required IReadOnlyList<AuditLogRecord> AllAuditLogs { get; init; }

    /// <summary>
    /// Exact row counts across all 24 Category 3 (non-seed, non-migration) tables in <c>company-schema.sql</c>.
    /// Every entry MUST equal <c>0</c> in both <c>S0</c> and <c>S1</c>.
    /// </summary>
    public required IReadOnlyDictionary<string, long> Category3TableRowCounts { get; init; }
}

/// <summary>
/// Strictly internal provisioning-ownership store isolated from public DI (<c>DEC-P10-02</c> Option A).
/// Wired privately inside Desktop Composition Root for <c>CompanyProvisioningService</c> ONLY and
/// enforced across all seven production assemblies by <c>ARCH-TEST-09</c>.
/// </summary>
internal interface ICompanyProvisioningRegistryStore
{
    bool RegistryDatabaseExists();

    bool CompanyDatabaseExists(string companyId);

    string GetExpectedRelativeDatabasePath(string companyId);

    /// <summary>
    /// Validates that <paramref name="databasePath"/> equals the canonical relative path for
    /// <paramref name="companyId"/> and resolves cleanly through <c>WorkspacePathGuard</c>
    /// (workspace containment and zero NTFS reparse points).
    /// </summary>
    bool IsCanonicalCompanyDatabasePathValid(string companyId, string databasePath);

    Task<CompanyRegistryRecord?> GetCompanyReadOnlyAsync(
        string companyId,
        IWorkspaceLockHandle heldWorkspaceLock,
        CancellationToken cancellationToken = default);

    Task<bool> HasConflictingCompanyPathOrIdentityReadOnlyAsync(
        string companyId,
        string expectedRelativeDatabasePath,
        IWorkspaceLockHandle heldWorkspaceLock,
        CancellationToken cancellationToken = default);

    Task<bool> HasActiveWorkspaceOperationForCompanyReadOnlyAsync(
        string companyId,
        IWorkspaceLockHandle heldWorkspaceLock,
        CancellationToken cancellationToken = default);

    Task<CompanyProvisioningInspectionSnapshot> InspectCompanyDatabaseReadOnlyAsync(
        string companyId,
        IWorkspaceLockHandle heldWorkspaceLock,
        CancellationToken cancellationToken = default);

    Task CreateProvisioningAsync(
        IUnitOfWork registryUnitOfWork,
        string companyId,
        string companyName,
        string databasePath,
        DateTimeOffset createdAtUtc,
        CancellationToken cancellationToken = default);

    Task<bool> MarkProvisioningReadyAsync(
        IUnitOfWork registryUnitOfWork,
        string companyId,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default);
}
