namespace LedgerDesk.Application.Abstractions;

/// <summary>
/// Read-only startup diagnostics snapshot exposed to the desktop shell ViewModel.
/// </summary>
public sealed record WorkspaceDiagnosticsSnapshot(
    string ApplicationName,
    string FrameworkDescription,
    string WorkspaceRootDirectory,
    string LogDirectory,
    bool IsRegistryInitialized,
    int RegisteredCompanyCount);

/// <summary>
/// Application service contract providing shell startup diagnostics without exposing infrastructure types.
/// </summary>
public interface IWorkspaceDiagnosticsService
{
    Task<WorkspaceDiagnosticsSnapshot> GetDiagnosticsAsync(CancellationToken cancellationToken = default);
}

