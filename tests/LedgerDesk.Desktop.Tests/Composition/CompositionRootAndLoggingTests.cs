using System.IO;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Reporting;
using LedgerDesk.Desktop.Composition;
using LedgerDesk.Desktop.ViewModels;
using LedgerDesk.Persistence.Configuration;
using LedgerDesk.Reporting.Exports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog.Core;
using Xunit;

namespace LedgerDesk.Desktop.Tests.Composition;

/// <summary>
/// Verifies Milestone 1 DI Composition Root service resolution and Serilog structured logging initialization.
/// </summary>
public sealed class CompositionRootAndLoggingTests
{
    [Fact]
    public async Task CompositionRoot_ResolvesAllServices_AndInitializesStructuredFileLogging()
    {
        string tempWorkspace = Path.Combine(Path.GetTempPath(), $"ld_m1_di_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempWorkspace);

        try
        {
            SqliteWorkspaceOptions options = new(tempWorkspace);
            Logger serilogLogger = LoggingConfiguration.CreateLogger(options);

            await using ServiceProvider provider = new ServiceCollection()
                .AddLedgerDeskDesktop(options, serilogLogger)
                .BuildServiceProvider(new ServiceProviderOptions
                {
                    ValidateScopes = true,
                    ValidateOnBuild = true
                });

            IUnitOfWork unitOfWork = provider.GetRequiredService<IUnitOfWork>();
            ICompanyRegistryRepository registryRepository = provider.GetRequiredService<ICompanyRegistryRepository>();
            IApplicationHealthReportQuery healthQuery = provider.GetRequiredService<IApplicationHealthReportQuery>();
            IWorkspaceDiagnosticsService diagnosticsService = provider.GetRequiredService<IWorkspaceDiagnosticsService>();
            IReportExportCoordinator reportCoordinator = provider.GetRequiredService<IReportExportCoordinator>();
            ILoggerFactory loggerFactory = provider.GetRequiredService<ILoggerFactory>();
            MainWindowViewModel viewModel = provider.GetRequiredService<MainWindowViewModel>();

            Assert.NotNull(unitOfWork);
            Assert.NotNull(registryRepository);
            Assert.NotNull(healthQuery);
            Assert.NotNull(diagnosticsService);
            Assert.NotNull(reportCoordinator);
            Assert.NotNull(loggerFactory);
            Assert.NotNull(viewModel);

            await unitOfWork.DisposeAsync();

            await viewModel.RefreshStatusCommand.ExecuteAsync(null);
            Assert.True(viewModel.IsReady);
            Assert.Contains("LedgerDesk", viewModel.ReportingStatus, StringComparison.Ordinal);
            Assert.Equal(options.WorkspaceRootDirectory, viewModel.WorkspaceDirectory);
            Assert.Equal(options.LogDirectory, viewModel.LogDirectory);

            serilogLogger.Dispose();

            string[] logFiles = Directory.GetFiles(options.LogDirectory, "ledgerdesk-*.log");
            Assert.NotEmpty(logFiles);

            string logText = await File.ReadAllTextAsync(logFiles[0]);
            Assert.Contains("Workspace diagnostics collected", logText, StringComparison.Ordinal);
            Assert.Contains("MainWindowViewModel status refreshed", logText, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempWorkspace))
            {
                Directory.Delete(tempWorkspace, recursive: true);
            }
        }
    }
}

