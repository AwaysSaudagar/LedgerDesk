using LedgerDesk.Application.Reporting;
using LedgerDesk.Domain.Common;

namespace LedgerDesk.Reporting.Exports;

/// <summary>
/// Presentation/export coordinator consuming Application-owned report query contracts (ARCH-01).
/// Never references <c>LedgerDesk.DataAccess</c>, <c>LedgerDesk.Persistence</c>, <c>Dapper</c>, or <c>Microsoft.Data.Sqlite</c>.
/// </summary>
public interface IReportExportCoordinator
{
    Task<string> BuildHealthSummaryAsync(CancellationToken cancellationToken = default);
}

public sealed class ReportExportCoordinator : IReportExportCoordinator
{
    private readonly IApplicationHealthReportQuery _healthReportQuery;

    public ReportExportCoordinator(IApplicationHealthReportQuery healthReportQuery)
    {
        _healthReportQuery = Guard.NotNull(healthReportQuery);
    }

    public async Task<string> BuildHealthSummaryAsync(CancellationToken cancellationToken = default)
    {
        ApplicationHealthReportReadModel model = await _healthReportQuery
            .GetAsync(cancellationToken)
            .ConfigureAwait(false);

        string registryState = model.IsRegistryInitialized
            ? $"Initialized ({model.RegisteredCompanyCount} active company/companies)"
            : "Not initialized yet (Milestone 3 persistence migrations pending)";

        return $"{model.ApplicationName} Reporting Pipeline Ready | Registry: {registryState}";
    }
}

