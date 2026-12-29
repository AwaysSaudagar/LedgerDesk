using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Desktop.Startup;
using LedgerDesk.Domain.Common;
using LedgerDesk.Reporting.Exports;
using Microsoft.Extensions.Logging;

namespace LedgerDesk.Desktop.ViewModels;

/// <summary>
/// Shell ViewModel for the main desktop window.
/// Depends exclusively on Application, Reporting, Domain, and Persistence-free Desktop startup
/// contracts (enforced by ARCH-TEST-04).
/// </summary>
public sealed partial class MainWindowViewModel : ObservableObject
{
    private readonly IWorkspaceDiagnosticsService _diagnosticsService;
    private readonly IReportExportCoordinator _reportExportCoordinator;
    private readonly ILogger<MainWindowViewModel> _logger;

    [ObservableProperty]
    private string _windowTitle = $"{LedgerDeskConstants.ApplicationName} — Offline Accounting Foundation (Phase 9)";

    [ObservableProperty]
    private string _statusMessage = "Initializing application services...";

    [ObservableProperty]
    private string _startupRecoveryMessage = "Pending startup crash-recovery verification...";

    [ObservableProperty]
    private DesktopStartupBannerSeverity _startupBannerSeverity = DesktopStartupBannerSeverity.None;

    [ObservableProperty]
    private string _frameworkInfo = "Detecting runtime...";

    [ObservableProperty]
    private string _workspaceDirectory = string.Empty;

    [ObservableProperty]
    private string _logDirectory = string.Empty;

    [ObservableProperty]
    private string _reportingStatus = "Pending diagnostics...";

    [ObservableProperty]
    private bool _isReady;

    public MainWindowViewModel(
        IWorkspaceDiagnosticsService diagnosticsService,
        IReportExportCoordinator reportExportCoordinator,
        ILogger<MainWindowViewModel> logger)
    {
        _diagnosticsService = Guard.NotNull(diagnosticsService);
        _reportExportCoordinator = Guard.NotNull(reportExportCoordinator);
        _logger = Guard.NotNull(logger);
    }

    public void ApplyStartupOutcome(DesktopStartupOutcome outcome)
    {
        Guard.NotNull(outcome);
        StartupRecoveryMessage = outcome.UserMessage;
        StartupBannerSeverity = outcome.BannerSeverity;
    }

    [RelayCommand]
    private async Task RefreshStatusAsync(CancellationToken cancellationToken)
    {
        WorkspaceDiagnosticsSnapshot snapshot = await _diagnosticsService
            .GetDiagnosticsAsync(cancellationToken)
            .ConfigureAwait(true);

        string reportSummary = await _reportExportCoordinator
            .BuildHealthSummaryAsync(cancellationToken)
            .ConfigureAwait(true);

        FrameworkInfo = snapshot.FrameworkDescription;
        WorkspaceDirectory = snapshot.WorkspaceRootDirectory;
        LogDirectory = snapshot.LogDirectory;
        ReportingStatus = reportSummary;
        StatusMessage = snapshot.IsRegistryInitialized
            ? $"Offline workspace ready ({snapshot.RegisteredCompanyCount} active company/companies)."
            : "Offline workspace shell ready (registry not yet initialized).";
        IsReady = true;

        LogShellInitialized(_logger, snapshot.FrameworkDescription, snapshot.IsRegistryInitialized);
    }

    [LoggerMessage(
        EventId = 2001,
        Level = LogLevel.Information,
        Message = "MainWindowViewModel status refreshed. Runtime={Framework}, RegistryInitialized={RegistryInitialized}")]
    private static partial void LogShellInitialized(
        ILogger logger,
        string framework,
        bool registryInitialized);
}

