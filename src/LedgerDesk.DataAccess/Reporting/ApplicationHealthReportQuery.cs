using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Reporting;
using LedgerDesk.Domain.Common;

namespace LedgerDesk.DataAccess.Reporting;

/// <summary>
/// Concrete report query implementation living in <c>LedgerDesk.DataAccess</c> and implementing
/// the <see cref="IApplicationHealthReportQuery"/> contract owned by <c>LedgerDesk.Application</c> (ARCH-01).
/// </summary>
public sealed class ApplicationHealthReportQuery : IApplicationHealthReportQuery
{
    private readonly ICompanyRegistryRepository _registryRepository;

    public ApplicationHealthReportQuery(ICompanyRegistryRepository registryRepository)
    {
        _registryRepository = Guard.NotNull(registryRepository);
    }

    public async Task<ApplicationHealthReportReadModel> GetAsync(CancellationToken cancellationToken = default)
    {
        bool initialized = await _registryRepository
            .IsRegistryInitializedAsync(cancellationToken)
            .ConfigureAwait(false);
        int count = initialized
            ? await _registryRepository.GetRegisteredCompanyCountAsync(cancellationToken).ConfigureAwait(false)
            : 0;

        return new ApplicationHealthReportReadModel(
            LedgerDeskConstants.ApplicationName,
            _registryRepository.WorkspaceRootDirectory,
            initialized,
            count,
            DateTimeOffset.UtcNow);
    }
}

