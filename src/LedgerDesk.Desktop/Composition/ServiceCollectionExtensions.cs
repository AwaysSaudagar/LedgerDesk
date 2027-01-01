using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Application.Abstractions.Services;
using LedgerDesk.Application.Reporting;
using LedgerDesk.Application.Services;
using LedgerDesk.DataAccess.Reporting;
using LedgerDesk.DataAccess.Repositories;
using LedgerDesk.DataAccess.TypeHandlers;
using LedgerDesk.Desktop.Startup;
using LedgerDesk.Desktop.ViewModels;
using LedgerDesk.Desktop.Views;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Backup;
using LedgerDesk.Persistence.Concurrency;
using LedgerDesk.Persistence.Configuration;
using LedgerDesk.Persistence.Connections;
using LedgerDesk.Persistence.Migrations;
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
    internal static readonly Type[] CompanyRepositoryInterfaces =
    [
        typeof(IAccountRepository),
        typeof(IAuditLogRepository),
        typeof(IBankTransferRepository),
        typeof(ICompanyProfileRepository),
        typeof(ICompanySettingsRepository),
        typeof(IDocumentSeriesRepository),
        typeof(IExpenseCategoryRepository),
        typeof(IFinancialYearRepository),
        typeof(IItemCategoryRepository),
        typeof(IItemRepository),
        typeof(IJournalEntryRepository),
        typeof(IPartyRepository),
        typeof(IPaymentRepository),
        typeof(IStockAdjustmentRepository),
        typeof(IStockLedgerRepository),
        typeof(ITaxRateRepository),
        typeof(IUnitRepository),
        typeof(IVoucherRepository),
        typeof(IWithholdingEventRepository),
        typeof(IWithholdingTaxRuleRepository)
    ];

    public static IServiceCollection AddLedgerDeskDesktop(
        this IServiceCollection services,
        SqliteWorkspaceOptions workspaceOptions,
        Serilog.ILogger serilogLogger,
        TimeSpan? startupLockTimeout = null)
    {
        Guard.NotNull(services);
        Guard.NotNull(workspaceOptions);
        Guard.NotNull(serilogLogger);

        // Explicit idempotent registration of all numeric, date/UTC-timestamp, and 48 persisted enum Dapper handlers.
        DapperTypeHandlerRegistrar.RegisterAll();

        string appVersion = typeof(ServiceCollectionExtensions).Assembly.GetName().Version?.ToString() ?? "0.1.0";

        services.AddSingleton(workspaceOptions);
        services.AddLogging(loggingBuilder =>
        {
            loggingBuilder.ClearProviders();
            loggingBuilder.AddSerilog(serilogLogger, dispose: false);
        });

        // Persistence implementations of Application abstractions (DEC-P95-05: legacy direct IUnitOfWork removed)
        services.AddSingleton<ISqliteConnectionFactory, SqliteConnectionFactory>();
        services.AddSingleton<IWorkspaceLock>(static sp =>
            new WorkspaceMutexLock(sp.GetRequiredService<SqliteWorkspaceOptions>()));
        services.AddSingleton<ISchemaMigrationRunner>(sp =>
            new SqliteMigrationRunner(
                sp.GetRequiredService<SqliteWorkspaceOptions>(),
                sp.GetRequiredService<ISqliteConnectionFactory>(),
                sp.GetRequiredService<IWorkspaceLock>(),
                appVersion));
        services.AddSingleton(static sp =>
            new SqliteUnitOfWorkFactory(
                sp.GetRequiredService<SqliteWorkspaceOptions>(),
                sp.GetRequiredService<ISqliteConnectionFactory>(),
                sp.GetRequiredService<IWorkspaceLock>(),
                sp.GetRequiredService<ISchemaMigrationRunner>(),
                sp.GetRequiredService<ILoggerFactory>()));
        services.AddSingleton<IUnitOfWorkFactory>(static sp =>
            sp.GetRequiredService<SqliteUnitOfWorkFactory>());
        services.AddSingleton<IWorkspaceBackupService>(sp =>
            new WorkspaceBackupService(
                sp.GetRequiredService<SqliteWorkspaceOptions>(),
                sp.GetRequiredService<ISqliteConnectionFactory>(),
                sp.GetRequiredService<IWorkspaceLock>(),
                sp.GetRequiredService<ILogger<WorkspaceBackupService>>(),
                appVersion));
        services.AddSingleton<IWorkspaceRestoreService>(static sp =>
            new WorkspaceRestoreService(
                sp.GetRequiredService<SqliteWorkspaceOptions>(),
                sp.GetRequiredService<ISqliteConnectionFactory>(),
                sp.GetRequiredService<IWorkspaceLock>(),
                sp.GetRequiredService<ISchemaMigrationRunner>(),
                sp.GetRequiredService<ILogger<WorkspaceRestoreService>>()));
        services.AddSingleton<IWorkspaceRecoveryService>(static sp =>
            new WorkspaceRecoveryService(
                sp.GetRequiredService<SqliteWorkspaceOptions>(),
                sp.GetRequiredService<ISqliteConnectionFactory>(),
                sp.GetRequiredService<IWorkspaceLock>(),
                sp.GetRequiredService<ISchemaMigrationRunner>(),
                sp.GetRequiredService<ILogger<WorkspaceRecoveryService>>()));

        // DataAccess implementations of Application repository & report query abstractions (DEC-P95-03: all 20 company repos)
        services.AddSingleton<ICompanyRegistryRepository, CompanyRegistryRepository>();
        services.AddSingleton<IAccountRepository, AccountRepository>();
        services.AddSingleton<IAuditLogRepository, AuditLogRepository>();
        services.AddSingleton<IBankTransferRepository, BankTransferRepository>();
        services.AddSingleton<ICompanyProfileRepository, CompanyProfileRepository>();
        services.AddSingleton<ICompanySettingsRepository, CompanySettingsRepository>();
        services.AddSingleton<IDocumentSeriesRepository, DocumentSeriesRepository>();
        services.AddSingleton<IExpenseCategoryRepository, ExpenseCategoryRepository>();
        services.AddSingleton<IFinancialYearRepository, FinancialYearRepository>();
        services.AddSingleton<IItemCategoryRepository, ItemCategoryRepository>();
        services.AddSingleton<IItemRepository, ItemRepository>();
        services.AddSingleton<IJournalEntryRepository, JournalEntryRepository>();
        services.AddSingleton<IPartyRepository, PartyRepository>();
        services.AddSingleton<IPaymentRepository, PaymentRepository>();
        services.AddSingleton<IStockAdjustmentRepository, StockAdjustmentRepository>();
        services.AddSingleton<IStockLedgerRepository, StockLedgerRepository>();
        services.AddSingleton<ITaxRateRepository, TaxRateRepository>();
        services.AddSingleton<IUnitRepository, UnitRepository>();
        services.AddSingleton<IVoucherRepository, VoucherRepository>();
        services.AddSingleton<IWithholdingEventRepository, WithholdingEventRepository>();
        services.AddSingleton<IWithholdingTaxRuleRepository, WithholdingTaxRuleRepository>();
        services.AddTransient<IApplicationHealthReportQuery, ApplicationHealthReportQuery>();

        // Application services (P10.1a: TimeProvider, redaction policy, and audited company settings;
        // P10.1b: fail-closed financial year privilege policy and audited financial year service;
        // P10.1c: audited & FY-guarded document series service;
        // P10.1d: fail-closed P3 operator recovery policy and privately wired CompanyProvisioningService;
        // P10.2: core General Ledger JournalPostingService)
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(CompanySettingRedactionPolicy.CreateDefault());
        services.AddTransient<ICompanySettingsService, CompanySettingsService>();
        services.AddSingleton<IFinancialYearPrivilegePolicy, FailClosedFinancialYearPrivilegePolicy>();
        services.AddTransient<IFinancialYearService, FinancialYearService>();
        services.AddTransient<IDocumentSeriesService, DocumentSeriesService>();
        services.AddSingleton<IOperatorRecoveryAuthorizationPolicy, FailClosedOperatorRecoveryAuthorizationPolicy>();
        services.AddTransient<ICompanyProvisioningService>(static sp =>
        {
            // DEC-P10-02 Option A: ICompanyProvisioningRegistryStore is constructed privately here
            // and NEVER registered in IServiceCollection.
            CompanyProvisioningRegistryStore provisioningStore = new(
                sp.GetRequiredService<SqliteWorkspaceOptions>(),
                sp.GetRequiredService<ISqliteConnectionFactory>(),
                sp.GetRequiredService<SqliteUnitOfWorkFactory>());

            return new CompanyProvisioningService(
                sp.GetRequiredService<IWorkspaceLock>(),
                sp.GetRequiredService<IWorkspaceRecoveryService>(),
                sp.GetRequiredService<ISchemaMigrationRunner>(),
                sp.GetRequiredService<IUnitOfWorkFactory>(),
                sp.GetRequiredService<ICompanyRegistryRepository>(),
                provisioningStore,
                sp.GetRequiredService<ICompanyProfileRepository>(),
                sp.GetRequiredService<IAccountRepository>(),
                sp.GetRequiredService<IFinancialYearRepository>(),
                sp.GetRequiredService<IDocumentSeriesRepository>(),
                sp.GetRequiredService<IAuditLogRepository>(),
                sp.GetRequiredService<IOperatorRecoveryAuthorizationPolicy>(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<ILogger<CompanyProvisioningService>>());
        });
        services.AddTransient<IJournalPostingService, JournalPostingService>();
        services.AddTransient<IWorkspaceDiagnosticsService, WorkspaceDiagnosticsService>();

        // Reporting adapters (consume Application abstractions only — zero DataAccess ref)
        services.AddTransient<IReportExportCoordinator, ReportExportCoordinator>();

        // Desktop startup orchestration (DEC-P95-06: default 5s lock timeout)
        TimeSpan effectiveStartupTimeout = startupLockTimeout ?? DesktopStartupCoordinator.DefaultStartupLockTimeout;
        services.AddSingleton(sp =>
            new DesktopStartupCoordinator(
                sp.GetRequiredService<ISqliteConnectionFactory>(),
                sp.GetRequiredService<IWorkspaceLock>(),
                sp.GetRequiredService<IWorkspaceRecoveryService>(),
                sp.GetRequiredService<ISchemaMigrationRunner>(),
                sp.GetRequiredService<ILogger<DesktopStartupCoordinator>>(),
                effectiveStartupTimeout));

        // Presentation (WPF Views & MVVM ViewModels)
        services.AddTransient<MainWindowViewModel>();
        services.AddTransient<MainWindow>();

        return services;
    }

    public static void VerifySmokeTestComposition(IServiceProvider serviceProvider)
    {
        Guard.NotNull(serviceProvider);

        if (!DapperTypeHandlerRegistrar.IsRegistered)
        {
            throw new InvalidOperationException("DapperTypeHandlerRegistrar must be registered before startup verification.");
        }

        if (serviceProvider.GetService<IUnitOfWork>() is not null)
        {
            throw new InvalidOperationException("Legacy direct IUnitOfWork registration must not be present (DEC-P95-05).");
        }

        _ = serviceProvider.GetRequiredService<SqliteWorkspaceOptions>();
        _ = serviceProvider.GetRequiredService<ISqliteConnectionFactory>();
        _ = serviceProvider.GetRequiredService<IWorkspaceLock>();
        _ = serviceProvider.GetRequiredService<ISchemaMigrationRunner>();
        SqliteUnitOfWorkFactory concreteFactory = serviceProvider.GetRequiredService<SqliteUnitOfWorkFactory>();
        IUnitOfWorkFactory interfaceFactory = serviceProvider.GetRequiredService<IUnitOfWorkFactory>();
        if (!ReferenceEquals(concreteFactory, interfaceFactory))
        {
            throw new InvalidOperationException("SqliteUnitOfWorkFactory and IUnitOfWorkFactory must share a single singleton instance.");
        }

        _ = serviceProvider.GetRequiredService<IWorkspaceBackupService>();
        _ = serviceProvider.GetRequiredService<IWorkspaceRestoreService>();
        _ = serviceProvider.GetRequiredService<IWorkspaceRecoveryService>();
        _ = serviceProvider.GetRequiredService<ICompanyRegistryRepository>();
        _ = serviceProvider.GetRequiredService<IApplicationHealthReportQuery>();
        _ = serviceProvider.GetRequiredService<TimeProvider>();
        _ = serviceProvider.GetRequiredService<CompanySettingRedactionPolicy>();
        _ = serviceProvider.GetRequiredService<ICompanySettingsService>();
        IFinancialYearPrivilegePolicy fyPrivilegePolicy = serviceProvider.GetRequiredService<IFinancialYearPrivilegePolicy>();
        if (fyPrivilegePolicy is not FailClosedFinancialYearPrivilegePolicy)
        {
            throw new InvalidOperationException(
                "Production Desktop DI must bind IFinancialYearPrivilegePolicy exclusively to FailClosedFinancialYearPrivilegePolicy (DEC-P101B-01 Option A).");
        }

        _ = serviceProvider.GetRequiredService<IFinancialYearService>();
        _ = serviceProvider.GetRequiredService<IDocumentSeriesService>();

        if (serviceProvider.GetService(typeof(ICompanyProvisioningRegistryStore)) is not null)
        {
            throw new InvalidOperationException(
                "Internal ICompanyProvisioningRegistryStore must never be registered in IServiceCollection (DEC-P10-02 Option A).");
        }

        IOperatorRecoveryAuthorizationPolicy recoveryPolicy = serviceProvider.GetRequiredService<IOperatorRecoveryAuthorizationPolicy>();
        if (recoveryPolicy is not FailClosedOperatorRecoveryAuthorizationPolicy)
        {
            throw new InvalidOperationException(
                "Production Desktop DI must bind IOperatorRecoveryAuthorizationPolicy exclusively to FailClosedOperatorRecoveryAuthorizationPolicy (DEC-P10-07.4 Option A).");
        }

        _ = serviceProvider.GetRequiredService<ICompanyProvisioningService>();
        _ = serviceProvider.GetRequiredService<IJournalPostingService>();
        _ = serviceProvider.GetRequiredService<IWorkspaceDiagnosticsService>();
        _ = serviceProvider.GetRequiredService<IReportExportCoordinator>();
        _ = serviceProvider.GetRequiredService<DesktopStartupCoordinator>();

        foreach (Type repositoryInterface in CompanyRepositoryInterfaces)
        {
            _ = serviceProvider.GetRequiredService(repositoryInterface);
        }
    }
}

