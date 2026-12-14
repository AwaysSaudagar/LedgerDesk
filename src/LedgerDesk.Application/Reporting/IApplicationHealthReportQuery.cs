namespace LedgerDesk.Application.Reporting;

/// <summary>
/// Marker contract for report query interfaces owned by <c>LedgerDesk.Application</c> per ARCH-01.
/// Implemented in <c>LedgerDesk.DataAccess</c> and consumed by <c>LedgerDesk.Reporting</c>.
/// </summary>
public interface IReportQuery;

/// <summary>
/// Minimal read-model DTO validating the ARCH-01 Application-owned reporting contract boundary.
/// </summary>
public sealed record ApplicationHealthReportReadModel(
    string ApplicationName,
    string WorkspaceRootDirectory,
    bool IsRegistryInitialized,
    int RegisteredCompanyCount,
    DateTimeOffset GeneratedAtUtc);

/// <summary>
/// Report query contract owned by <c>LedgerDesk.Application</c> (ARCH-01).
/// </summary>
public interface IApplicationHealthReportQuery : IReportQuery
{
    Task<ApplicationHealthReportReadModel> GetAsync(CancellationToken cancellationToken = default);
}

