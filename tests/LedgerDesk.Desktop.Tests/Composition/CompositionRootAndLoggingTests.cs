using System.IO;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Application.Abstractions.Services;
using LedgerDesk.Application.Reporting;
using LedgerDesk.Application.Services;
using LedgerDesk.DataAccess.TypeHandlers;
using LedgerDesk.Desktop.Composition;
using LedgerDesk.Desktop.Startup;
using LedgerDesk.Desktop.ViewModels;
using LedgerDesk.Persistence.Configuration;
using LedgerDesk.Persistence.Connections;
using LedgerDesk.Persistence.Transactions;
using LedgerDesk.Reporting.Exports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog.Core;
using Xunit;

namespace LedgerDesk.Desktop.Tests.Composition;

/// <summary>
/// Verifies Phase 9 DI Composition Root service resolution, all 20 company repositories,
/// Dapper type-handler registration, singleton lock/factory identities, removal of legacy
/// direct <see cref="IUnitOfWork"/> registration (<c>DEC-P95-05</c>), disposal safety, and
/// Serilog structured logging initialization (<c>T-P95-01</c>).
/// </summary>
public sealed class CompositionRootAndLoggingTests
{
    private static readonly Type[] ExpectedCompanyRepositoryInterfaces =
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

    [Fact]
    public async Task T_P95_01_CompositionRoot_ResolvesAllPhase9ServicesAndRepositories_AndDisposesCleanly()
    {
        string tempWorkspace = Path.Combine(Path.GetTempPath(), $"ld_p95_di_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempWorkspace);

        try
        {
            SqliteWorkspaceOptions options = new(tempWorkspace);
            Logger serilogLogger = LoggingConfiguration.CreateLogger(options);

            await using (ServiceProvider provider = new ServiceCollection()
                .AddLedgerDeskDesktop(options, serilogLogger)
                .BuildServiceProvider(new ServiceProviderOptions
                {
                    ValidateScopes = true,
                    ValidateOnBuild = true
                }))
            {
                // Dapper type handlers must be registered eagerly by AddLedgerDeskDesktop.
                Assert.True(DapperTypeHandlerRegistrar.IsRegistered);

                // DEC-P95-05 Option A: legacy unsafe direct IUnitOfWork registration must be removed.
                Assert.Null(provider.GetService<IUnitOfWork>());

                // Core Persistence singletons & shared factory identity.
                ISqliteConnectionFactory connectionFactory = provider.GetRequiredService<ISqliteConnectionFactory>();
                IWorkspaceLock workspaceLock1 = provider.GetRequiredService<IWorkspaceLock>();
                IWorkspaceLock workspaceLock2 = provider.GetRequiredService<IWorkspaceLock>();
                ISchemaMigrationRunner migrationRunner = provider.GetRequiredService<ISchemaMigrationRunner>();
                SqliteUnitOfWorkFactory concreteUowFactory = provider.GetRequiredService<SqliteUnitOfWorkFactory>();
                IUnitOfWorkFactory interfaceUowFactory = provider.GetRequiredService<IUnitOfWorkFactory>();
                IWorkspaceBackupService backupService = provider.GetRequiredService<IWorkspaceBackupService>();
                IWorkspaceRestoreService restoreService = provider.GetRequiredService<IWorkspaceRestoreService>();
                IWorkspaceRecoveryService recoveryService = provider.GetRequiredService<IWorkspaceRecoveryService>();
                DesktopStartupCoordinator startupCoordinator = provider.GetRequiredService<DesktopStartupCoordinator>();

                Assert.NotNull(connectionFactory);
                Assert.Same(workspaceLock1, workspaceLock2);
                Assert.NotNull(migrationRunner);
                Assert.Same(concreteUowFactory, interfaceUowFactory);
                Assert.NotNull(backupService);
                Assert.NotNull(restoreService);
                Assert.NotNull(recoveryService);
                Assert.Same(recoveryService, provider.GetRequiredService<IWorkspaceRecoveryService>());

                // DEC-P95-06 Option A: default startup lock timeout is 5 seconds.
                Assert.Equal(TimeSpan.FromSeconds(5), DesktopStartupCoordinator.DefaultStartupLockTimeout);
                Assert.Equal(TimeSpan.FromSeconds(5), startupCoordinator.StartupLockTimeout);

                // DEC-P95-03 Option A: all 20 stateless company repositories registered as singletons.
                Assert.Equal(20, ExpectedCompanyRepositoryInterfaces.Length);
                foreach (Type repoInterface in ExpectedCompanyRepositoryInterfaces)
                {
                    object repo1 = provider.GetRequiredService(repoInterface);
                    object repo2 = provider.GetRequiredService(repoInterface);
                    Assert.NotNull(repo1);
                    Assert.Same(repo1, repo2);
                }

                // Existing Application, Reporting, and Presentation services (extended in place for P10.1a).
                ICompanyRegistryRepository registryRepository = provider.GetRequiredService<ICompanyRegistryRepository>();
                IApplicationHealthReportQuery healthQuery = provider.GetRequiredService<IApplicationHealthReportQuery>();
                TimeProvider timeProvider = provider.GetRequiredService<TimeProvider>();
                CompanySettingRedactionPolicy redactionPolicy = provider.GetRequiredService<CompanySettingRedactionPolicy>();
                ICompanySettingsService companySettingsService = provider.GetRequiredService<ICompanySettingsService>();
                IWorkspaceDiagnosticsService diagnosticsService = provider.GetRequiredService<IWorkspaceDiagnosticsService>();
                IReportExportCoordinator reportCoordinator = provider.GetRequiredService<IReportExportCoordinator>();
                ILoggerFactory loggerFactory = provider.GetRequiredService<ILoggerFactory>();
                MainWindowViewModel viewModel = provider.GetRequiredService<MainWindowViewModel>();

                Assert.NotNull(registryRepository);
                Assert.NotNull(healthQuery);
                Assert.Same(TimeProvider.System, timeProvider);
                Assert.NotNull(redactionPolicy);
                Assert.Empty(redactionPolicy.SafeKeyAllowlist);
                Assert.IsType<CompanySettingsService>(companySettingsService);
                Assert.NotNull(diagnosticsService);
                Assert.NotNull(reportCoordinator);
                Assert.NotNull(loggerFactory);
                Assert.NotNull(viewModel);

                // Fresh uninitialized workspace diagnostics remain read-only and never auto-create registry.db.
                await viewModel.RefreshStatusCommand.ExecuteAsync(null);
                Assert.True(viewModel.IsReady);
                Assert.False(File.Exists(options.RegistryDatabasePath));
                Assert.Contains("LedgerDesk", viewModel.ReportingStatus, StringComparison.Ordinal);
                Assert.Equal(options.WorkspaceRootDirectory, viewModel.WorkspaceDirectory);
                Assert.Equal(options.LogDirectory, viewModel.LogDirectory);
            }

            // Verify synchronous ServiceProvider.Dispose() also succeeds (required for WPF synchronous OnExit).
            using (ServiceProvider syncProvider = new ServiceCollection()
                .AddLedgerDeskDesktop(options, serilogLogger)
                .BuildServiceProvider(new ServiceProviderOptions
                {
                    ValidateScopes = true,
                    ValidateOnBuild = true
                }))
            {
                _ = syncProvider.GetRequiredService<DesktopStartupCoordinator>();
                _ = syncProvider.GetRequiredService<IUnitOfWorkFactory>();
            }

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

    [Fact]
    public async Task T_P101A_01_CompositionRoot_ResolvesP101aServices_WithExpectedLifetimesAndEmptyDefaultAllowlist()
    {
        string tempWorkspace = Path.Combine(Path.GetTempPath(), $"ld_p101a_di1_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempWorkspace);

        try
        {
            SqliteWorkspaceOptions options = new(tempWorkspace);
            using Logger serilogLogger = LoggingConfiguration.CreateLogger(options);

            await using (ServiceProvider provider = new ServiceCollection()
                .AddLedgerDeskDesktop(options, serilogLogger)
                .BuildServiceProvider(new ServiceProviderOptions
                {
                    ValidateScopes = true,
                    ValidateOnBuild = true
                }))
            {
                // DEC-P95-05 remains enforced: direct IUnitOfWork is never registered.
                Assert.Null(provider.GetService<IUnitOfWork>());

                // TimeProvider and CompanySettingRedactionPolicy are singletons (DEC-P101A-01 empty default allowlist).
                TimeProvider timeProvider1 = provider.GetRequiredService<TimeProvider>();
                TimeProvider timeProvider2 = provider.GetRequiredService<TimeProvider>();
                Assert.Same(TimeProvider.System, timeProvider1);
                Assert.Same(timeProvider1, timeProvider2);

                CompanySettingRedactionPolicy policy1 = provider.GetRequiredService<CompanySettingRedactionPolicy>();
                CompanySettingRedactionPolicy policy2 = provider.GetRequiredService<CompanySettingRedactionPolicy>();
                Assert.Same(policy1, policy2);
                Assert.Empty(policy1.SafeKeyAllowlist);

                // ICompanySettingsService is transient and binds to concrete CompanySettingsService.
                ICompanySettingsService svc1 = provider.GetRequiredService<ICompanySettingsService>();
                ICompanySettingsService svc2 = provider.GetRequiredService<ICompanySettingsService>();
                Assert.IsType<CompanySettingsService>(svc1);
                Assert.IsType<CompanySettingsService>(svc2);
                Assert.NotSame(svc1, svc2);
            }

            // Synchronous disposal compatibility for WPF OnExit.
            using ServiceProvider syncProvider = new ServiceCollection()
                .AddLedgerDeskDesktop(options, serilogLogger)
                .BuildServiceProvider(new ServiceProviderOptions
                {
                    ValidateScopes = true,
                    ValidateOnBuild = true
                });
            Assert.NotNull(syncProvider.GetRequiredService<ICompanySettingsService>());
            Assert.NotNull(syncProvider.GetRequiredService<CompanySettingRedactionPolicy>());
        }
        finally
        {
            if (Directory.Exists(tempWorkspace))
            {
                Directory.Delete(tempWorkspace, recursive: true);
            }
        }
    }

    [Fact]
    public void T_P101A_02_CompositionRoot_VerifySmokeTestComposition_ValidatesP101aRegistrationsAndPreservesBoundary()
    {
        string tempWorkspace = Path.Combine(Path.GetTempPath(), $"ld_p101a_di2_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempWorkspace);

        try
        {
            SqliteWorkspaceOptions options = new(tempWorkspace);
            using Logger serilogLogger = LoggingConfiguration.CreateLogger(options);

            using ServiceProvider provider = new ServiceCollection()
                .AddLedgerDeskDesktop(options, serilogLogger)
                .BuildServiceProvider(new ServiceProviderOptions
                {
                    ValidateScopes = true,
                    ValidateOnBuild = true
                });

            LedgerDesk.Desktop.Composition.ServiceCollectionExtensions.VerifySmokeTestComposition(provider);

            // Missing ICompanySettingsService must fail smoke verification cleanly.
            ServiceCollection incompleteServices = new();
            incompleteServices.AddLedgerDeskDesktop(options, serilogLogger);
            ServiceDescriptor? settingsDescriptor = incompleteServices.FirstOrDefault(
                static d => d.ServiceType == typeof(ICompanySettingsService));
            Assert.NotNull(settingsDescriptor);
            incompleteServices.Remove(settingsDescriptor);

            using ServiceProvider incompleteProvider = incompleteServices.BuildServiceProvider();
            Assert.Throws<InvalidOperationException>(
                () => LedgerDesk.Desktop.Composition.ServiceCollectionExtensions.VerifySmokeTestComposition(incompleteProvider));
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

