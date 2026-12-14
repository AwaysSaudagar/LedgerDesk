namespace LedgerDesk.Application.Abstractions;

/// <summary>
/// Read-only registry probe contract owned by <c>LedgerDesk.Application</c> and
/// implemented by <c>LedgerDesk.DataAccess</c>.
/// </summary>
public interface ICompanyRegistryRepository : IRepository
{
    string WorkspaceRootDirectory { get; }

    string LogDirectory { get; }

    Task<bool> IsRegistryInitializedAsync(CancellationToken cancellationToken = default);

    Task<int> GetRegisteredCompanyCountAsync(CancellationToken cancellationToken = default);
}

