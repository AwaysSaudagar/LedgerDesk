using System.Runtime.InteropServices;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Domain.Common;
using Microsoft.Extensions.Logging;

namespace LedgerDesk.Application.Services;

/// <summary>
/// Coordinates workspace startup diagnostics strictly through Application abstractions.
/// </summary>
public sealed partial class WorkspaceDiagnosticsService : IWorkspaceDiagnosticsService
{
    private readonly ICompanyRegistryRepository _registryRepository;
    private readonly ILogger<WorkspaceDiagnosticsService> _logger;

    public WorkspaceDiagnosticsService(
        ICompanyRegistryRepository registryRepository,
        ILogger<WorkspaceDiagnosticsService> logger)
    {
        _registryRepository = Guard.NotNull(registryRepository);
        _logger = Guard.NotNull(logger);
    }

    public async Task<WorkspaceDiagnosticsSnapshot> GetDiagnosticsAsync(CancellationToken cancellationToken = default)
    {
        bool initialized = await _registryRepository
            .IsRegistryInitializedAsync(cancellationToken)
            .ConfigureAwait(false);
        int companyCount = initialized
            ? await _registryRepository.GetRegisteredCompanyCountAsync(cancellationToken).ConfigureAwait(false)
            : 0;

        LogDiagnosticsCollected(_logger, initialized, companyCount);

        return new WorkspaceDiagnosticsSnapshot(
            LedgerDeskConstants.ApplicationName,
            RuntimeInformation.FrameworkDescription,
            _registryRepository.WorkspaceRootDirectory,
            _registryRepository.LogDirectory,
            initialized,
            companyCount);
    }

    [LoggerMessage(
        EventId = 1001,
        Level = LogLevel.Information,
        Message = "Workspace diagnostics collected. RegistryInitialized={RegistryInitialized}, RegisteredCompanyCount={RegisteredCompanyCount}")]
    private static partial void LogDiagnosticsCollected(
        ILogger logger,
        bool registryInitialized,
        int registeredCompanyCount);
}

