using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Reporting;
using LedgerDesk.Application.Services;
using LedgerDesk.DataAccess.Reporting;
using LedgerDesk.DataAccess.Repositories;
using LedgerDesk.Desktop.ViewModels;
using LedgerDesk.Desktop.Views;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Configuration;
using LedgerDesk.Persistence.Connections;
using LedgerDesk.Persistence.Transactions;
using LedgerDesk.Reporting.Exports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;

namespace LedgerDesk.Desktop.Composition;

/// <summary>
/// Sole Composition Root for <c>LedgerDesk.Desktop</c> (ADR-002 / ARCH-01).
/// All concrete Persistence and DataAccess registrations are strictly isolated here.
/// </summary>
public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddLedgerDeskDesktop(
        this IServiceCollection services,
        SqliteWorkspaceOptions workspaceOptions,
        Serilog.ILogger serilogLogger)
    {
        Guard.NotNull(services);
        Guard.NotNull(workspaceOptions);
        Guard.NotNull(serilogLogger);

        services.AddSingleton(workspaceOptions);
        services.AddLogging(loggingBuilder =>
        {
            loggingBuilder.ClearProviders();
            loggingBuilder.AddSerilog(serilogLogger, dispose: false);
        });

        // Persistence implementations of Application abstractions
        services.AddSingleton<ISqliteConnectionFactory, SqliteConnectionFactory>();
        services.AddTransient<IUnitOfWork, SqliteUnitOfWork>();

        // DataAccess implementations of Application repository & report query abstractions
        services.AddSingleton<ICompanyRegistryRepository, CompanyRegistryRepository>();
        services.AddTransient<IApplicationHealthReportQuery, ApplicationHealthReportQuery>();

        // Application services
        services.AddTransient<IWorkspaceDiagnosticsService, WorkspaceDiagnosticsService>();

        // Reporting adapters (consume Application abstractions only — zero DataAccess ref)
        services.AddTransient<IReportExportCoordinator, ReportExportCoordinator>();

        // Presentation (WPF Views & MVVM ViewModels)
        services.AddTransient<MainWindowViewModel>();
        services.AddTransient<MainWindow>();

        return services;
    }
}

