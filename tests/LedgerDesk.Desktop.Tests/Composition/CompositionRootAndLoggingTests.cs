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
using LedgerDesk.Domain.Accounting;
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

    [Fact]
    public async Task T_P101B_01_CompositionRoot_ResolvesFinancialYearServiceAndExclusivelyBindsFailClosedPrivilegePolicy()
    {
        string tempWorkspace = Path.Combine(Path.GetTempPath(), $"ld_p101b_di1_{Guid.NewGuid():N}");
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

                // DEC-P101B-01 Option A: IFinancialYearPrivilegePolicy binds exclusively to FailClosedFinancialYearPrivilegePolicy.
                IFinancialYearPrivilegePolicy[] allPolicies = provider.GetServices<IFinancialYearPrivilegePolicy>().ToArray();
                IFinancialYearPrivilegePolicy singlePolicy = Assert.Single(allPolicies);
                Assert.IsType<FailClosedFinancialYearPrivilegePolicy>(singlePolicy);
                Assert.Same(singlePolicy, provider.GetRequiredService<IFinancialYearPrivilegePolicy>());

                // IFinancialYearService is transient and binds to FinancialYearService.
                IFinancialYearService fySvc1 = provider.GetRequiredService<IFinancialYearService>();
                IFinancialYearService fySvc2 = provider.GetRequiredService<IFinancialYearService>();
                Assert.IsType<FinancialYearService>(fySvc1);
                Assert.IsType<FinancialYearService>(fySvc2);
                Assert.NotSame(fySvc1, fySvc2);
            }

            // Synchronous disposal compatibility for WPF OnExit.
            using ServiceProvider syncProvider = new ServiceCollection()
                .AddLedgerDeskDesktop(options, serilogLogger)
                .BuildServiceProvider(new ServiceProviderOptions
                {
                    ValidateScopes = true,
                    ValidateOnBuild = true
                });
            Assert.IsType<FailClosedFinancialYearPrivilegePolicy>(syncProvider.GetRequiredService<IFinancialYearPrivilegePolicy>());
            Assert.IsType<FinancialYearService>(syncProvider.GetRequiredService<IFinancialYearService>());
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
    public void T_P101B_02_CompositionRoot_VerifySmokeTestComposition_ValidatesFinancialYearRegistrationsAndFailClosedPolicy()
    {
        string tempWorkspace = Path.Combine(Path.GetTempPath(), $"ld_p101b_di2_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempWorkspace);

        try
        {
            SqliteWorkspaceOptions options = new(tempWorkspace);
            using Logger serilogLogger = LoggingConfiguration.CreateLogger(options);

            using ServiceProvider validProvider = new ServiceCollection()
                .AddLedgerDeskDesktop(options, serilogLogger)
                .BuildServiceProvider(new ServiceProviderOptions
                {
                    ValidateScopes = true,
                    ValidateOnBuild = true
                });

            LedgerDesk.Desktop.Composition.ServiceCollectionExtensions.VerifySmokeTestComposition(validProvider);

            // Missing IFinancialYearService must fail smoke verification.
            ServiceCollection missingService = new();
            missingService.AddLedgerDeskDesktop(options, serilogLogger);
            ServiceDescriptor? fySvcDescriptor = missingService.FirstOrDefault(
                static d => d.ServiceType == typeof(IFinancialYearService));
            Assert.NotNull(fySvcDescriptor);
            missingService.Remove(fySvcDescriptor);

            using ServiceProvider missingServiceProvider = missingService.BuildServiceProvider();
            Assert.Throws<InvalidOperationException>(
                () => LedgerDesk.Desktop.Composition.ServiceCollectionExtensions.VerifySmokeTestComposition(missingServiceProvider));

            // Replacing FailClosedFinancialYearPrivilegePolicy with a permissive test double must fail smoke verification.
            ServiceCollection overriddenPolicy = new();
            overriddenPolicy.AddLedgerDeskDesktop(options, serilogLogger);
            ServiceDescriptor? policyDescriptor = overriddenPolicy.FirstOrDefault(
                static d => d.ServiceType == typeof(IFinancialYearPrivilegePolicy));
            Assert.NotNull(policyDescriptor);
            overriddenPolicy.Remove(policyDescriptor);
            overriddenPolicy.AddSingleton<IFinancialYearPrivilegePolicy, TestOnlyPermissivePrivilegePolicy>();

            using ServiceProvider overriddenProvider = overriddenPolicy.BuildServiceProvider();
            Assert.Throws<InvalidOperationException>(
                () => LedgerDesk.Desktop.Composition.ServiceCollectionExtensions.VerifySmokeTestComposition(overriddenProvider));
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
    public async Task T_P101B_03_ProductionDesktopDi_ReopenAsync_FailsClosedWithZeroDatabaseOrAuditWrites()
    {
        string tempWorkspace = Path.Combine(Path.GetTempPath(), $"ld_p101b_di3_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempWorkspace);
        const string companyId = "3fa85f64-5717-4562-b3fc-2c963f66afa6";

        try
        {
            SqliteWorkspaceOptions options = new(tempWorkspace);
            using Logger serilogLogger = LoggingConfiguration.CreateLogger(options);

            await using ServiceProvider provider = new ServiceCollection()
                .AddLedgerDeskDesktop(options, serilogLogger)
                .BuildServiceProvider(new ServiceProviderOptions
                {
                    ValidateScopes = true,
                    ValidateOnBuild = true
                });

            ISchemaMigrationRunner migrationRunner = provider.GetRequiredService<ISchemaMigrationRunner>();
            await migrationRunner.MigrateRegistryAsync();
            await migrationRunner.MigrateCompanyAsync(companyId);

            IFinancialYearService fyService = provider.GetRequiredService<IFinancialYearService>();
            IAuditLogRepository auditRepository = provider.GetRequiredService<IAuditLogRepository>();

            FinancialYearMutationResult created = await fyService.CreateAsync(
                new CreateFinancialYearRequest(
                    companyId,
                    "FY 2025-26",
                    new DateOnly(2025, 4, 1),
                    new DateOnly(2026, 3, 31),
                    SetAsDefault: true,
                    Reason: "Initial setup",
                    OperatorId: "owner-local"));

            FinancialYearMutationResult locked = await fyService.LockAsync(
                new LockFinancialYearRequest(
                    companyId,
                    created.FinancialYear.FinancialYearId,
                    Reason: "Annual close complete",
                    OperatorId: "owner-local"));

            Assert.Equal(FinancialYearStatus.Locked, locked.FinancialYear.Status);
            Assert.NotNull(locked.FinancialYear.LockDate);

            IReadOnlyList<AuditLogRecord> auditBefore = await auditRepository.GetByEntityAsync(
                companyId,
                "FinancialYear",
                created.FinancialYear.FinancialYearId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal(2, auditBefore.Count);

            // DEC-P101B-01 Option A: Production Desktop DI MUST fail closed on ReopenAsync.
            BusinessRuleViolationException ex = await Assert.ThrowsAsync<BusinessRuleViolationException>(
                () => fyService.ReopenAsync(
                    new ReopenFinancialYearRequest(
                        companyId,
                        created.FinancialYear.FinancialYearId,
                        Reason: "Attempting unauthenticated production reopen",
                        OperatorId: "owner-local")));

            Assert.Equal("FY_REOPEN_AUTHORIZATION_UNAVAILABLE", ex.ErrorCode);
            Assert.Equal("FY_REOPEN_UNAUTHORIZED", ex.RuleCode);
            Assert.Null(ex.InnerException);
            Assert.Empty(ex.Data);

            // Prove zero database mutation and zero audit writes occurred.
            FinancialYearRecord? after = await fyService.GetByIdAsync(companyId, created.FinancialYear.FinancialYearId);
            Assert.NotNull(after);
            Assert.Equal(FinancialYearStatus.Locked, after.Status);
            Assert.Equal(locked.FinancialYear.LockDate, after.LockDate);
            Assert.Equal(locked.FinancialYear.UpdatedAtUtc, after.UpdatedAtUtc);

            IReadOnlyList<AuditLogRecord> auditAfter = await auditRepository.GetByEntityAsync(
                companyId,
                "FinancialYear",
                created.FinancialYear.FinancialYearId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal(auditBefore.Count, auditAfter.Count);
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
    public async Task T_P101C_01_CompositionRoot_ResolvesDocumentSeriesService_WithExpectedTransientLifetimeAndBoundary()
    {
        string tempWorkspace = Path.Combine(Path.GetTempPath(), $"ld_p101c_di1_{Guid.NewGuid():N}");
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

                // IDocumentSeriesService is transient and binds to concrete DocumentSeriesService.
                IDocumentSeriesService ds1 = provider.GetRequiredService<IDocumentSeriesService>();
                IDocumentSeriesService ds2 = provider.GetRequiredService<IDocumentSeriesService>();
                Assert.IsType<DocumentSeriesService>(ds1);
                Assert.IsType<DocumentSeriesService>(ds2);
                Assert.NotSame(ds1, ds2);
            }

            // Synchronous disposal compatibility for WPF OnExit.
            using ServiceProvider syncProvider = new ServiceCollection()
                .AddLedgerDeskDesktop(options, serilogLogger)
                .BuildServiceProvider(new ServiceProviderOptions
                {
                    ValidateScopes = true,
                    ValidateOnBuild = true
                });
            Assert.IsType<DocumentSeriesService>(syncProvider.GetRequiredService<IDocumentSeriesService>());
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
    public void T_P101C_02_CompositionRoot_VerifySmokeTestComposition_ValidatesDocumentSeriesServiceRegistration()
    {
        string tempWorkspace = Path.Combine(Path.GetTempPath(), $"ld_p101c_di2_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempWorkspace);

        try
        {
            SqliteWorkspaceOptions options = new(tempWorkspace);
            using Logger serilogLogger = LoggingConfiguration.CreateLogger(options);

            using ServiceProvider validProvider = new ServiceCollection()
                .AddLedgerDeskDesktop(options, serilogLogger)
                .BuildServiceProvider(new ServiceProviderOptions
                {
                    ValidateScopes = true,
                    ValidateOnBuild = true
                });

            LedgerDesk.Desktop.Composition.ServiceCollectionExtensions.VerifySmokeTestComposition(validProvider);

            // Removing IDocumentSeriesService must fail smoke verification cleanly.
            ServiceCollection missingSeriesService = new();
            missingSeriesService.AddLedgerDeskDesktop(options, serilogLogger);
            ServiceDescriptor? dsDescriptor = missingSeriesService.FirstOrDefault(
                static d => d.ServiceType == typeof(IDocumentSeriesService));
            Assert.NotNull(dsDescriptor);
            missingSeriesService.Remove(dsDescriptor);

            using ServiceProvider missingProvider = missingSeriesService.BuildServiceProvider();
            Assert.Throws<InvalidOperationException>(
                () => LedgerDesk.Desktop.Composition.ServiceCollectionExtensions.VerifySmokeTestComposition(missingProvider));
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
    public async Task T_P101D_01_CompositionRoot_ResolvesCompanyProvisioningService_ExclusivelyBindsFailClosedP3Policy_AndKeepsStoreInternal()
    {
        string tempWorkspace = Path.Combine(Path.GetTempPath(), $"ld_p101d_di1_{Guid.NewGuid():N}");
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

                // DEC-P10-07.4 Option A: IOperatorRecoveryAuthorizationPolicy binds exclusively to FailClosedOperatorRecoveryAuthorizationPolicy.
                IOperatorRecoveryAuthorizationPolicy[] policies = provider.GetServices<IOperatorRecoveryAuthorizationPolicy>().ToArray();
                IOperatorRecoveryAuthorizationPolicy singlePolicy = Assert.Single(policies);
                Assert.IsType<FailClosedOperatorRecoveryAuthorizationPolicy>(singlePolicy);
                Assert.Same(singlePolicy, provider.GetRequiredService<IOperatorRecoveryAuthorizationPolicy>());

                // Internal ICompanyProvisioningRegistryStore MUST NOT be exposed as a public/DI service.
                Type? internalStoreInterface = typeof(ICompanyProvisioningService).Assembly.GetType(
                    "LedgerDesk.Application.Abstractions.ICompanyProvisioningRegistryStore",
                    throwOnError: false);
                Assert.NotNull(internalStoreInterface);
                Assert.Null(provider.GetService(internalStoreInterface!));

                // ICompanyProvisioningService is transient and binds to CompanyProvisioningService.
                ICompanyProvisioningService svc1 = provider.GetRequiredService<ICompanyProvisioningService>();
                ICompanyProvisioningService svc2 = provider.GetRequiredService<ICompanyProvisioningService>();
                Assert.IsType<CompanyProvisioningService>(svc1);
                Assert.IsType<CompanyProvisioningService>(svc2);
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
            Assert.IsType<FailClosedOperatorRecoveryAuthorizationPolicy>(syncProvider.GetRequiredService<IOperatorRecoveryAuthorizationPolicy>());
            Assert.IsType<CompanyProvisioningService>(syncProvider.GetRequiredService<ICompanyProvisioningService>());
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
    public void T_P101D_02_CompositionRoot_VerifySmokeTestComposition_ValidatesProvisioningServiceAndExclusiveFailClosedP3Policy()
    {
        string tempWorkspace = Path.Combine(Path.GetTempPath(), $"ld_p101d_di2_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempWorkspace);

        try
        {
            SqliteWorkspaceOptions options = new(tempWorkspace);
            using Logger serilogLogger = LoggingConfiguration.CreateLogger(options);

            using ServiceProvider validProvider = new ServiceCollection()
                .AddLedgerDeskDesktop(options, serilogLogger)
                .BuildServiceProvider(new ServiceProviderOptions
                {
                    ValidateScopes = true,
                    ValidateOnBuild = true
                });

            LedgerDesk.Desktop.Composition.ServiceCollectionExtensions.VerifySmokeTestComposition(validProvider);

            // Missing ICompanyProvisioningService must fail smoke verification cleanly.
            ServiceCollection missingProvisioning = new();
            missingProvisioning.AddLedgerDeskDesktop(options, serilogLogger);
            ServiceDescriptor? provDescriptor = missingProvisioning.FirstOrDefault(
                static d => d.ServiceType == typeof(ICompanyProvisioningService));
            Assert.NotNull(provDescriptor);
            missingProvisioning.Remove(provDescriptor);

            using ServiceProvider missingProvisioningProvider = missingProvisioning.BuildServiceProvider();
            Assert.Throws<InvalidOperationException>(
                () => LedgerDesk.Desktop.Composition.ServiceCollectionExtensions.VerifySmokeTestComposition(missingProvisioningProvider));

            // Replacing FailClosedOperatorRecoveryAuthorizationPolicy with a permissive test double must fail smoke verification.
            ServiceCollection overriddenP3Policy = new();
            overriddenP3Policy.AddLedgerDeskDesktop(options, serilogLogger);
            ServiceDescriptor? p3PolicyDescriptor = overriddenP3Policy.FirstOrDefault(
                static d => d.ServiceType == typeof(IOperatorRecoveryAuthorizationPolicy));
            Assert.NotNull(p3PolicyDescriptor);
            overriddenP3Policy.Remove(p3PolicyDescriptor);
            overriddenP3Policy.AddSingleton<IOperatorRecoveryAuthorizationPolicy, TestOnlyPermissiveRecoveryPolicy>();

            using ServiceProvider overriddenProvider = overriddenP3Policy.BuildServiceProvider();
            Assert.Throws<InvalidOperationException>(
                () => LedgerDesk.Desktop.Composition.ServiceCollectionExtensions.VerifySmokeTestComposition(overriddenProvider));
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
    public async Task T_P101D_03_ProductionDesktopDi_P3ConfirmActivation_FailsClosedWithZeroMutations()
    {
        string tempWorkspace = Path.Combine(Path.GetTempPath(), $"ld_p101d_di3_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempWorkspace);

        try
        {
            SqliteWorkspaceOptions options = new(tempWorkspace);
            using Logger serilogLogger = LoggingConfiguration.CreateLogger(options);

            await using ServiceProvider provider = new ServiceCollection()
                .AddLedgerDeskDesktop(options, serilogLogger)
                .BuildServiceProvider(new ServiceProviderOptions
                {
                    ValidateScopes = true,
                    ValidateOnBuild = true
                });

            ICompanyProvisioningService provisioningService = provider.GetRequiredService<ICompanyProvisioningService>();
            string companyId = CompanyIdValidator.CreateNewCompanyId();

            // Provision a company normally (DEC-P101D-04 Option A: offline provisioning succeeds).
            ProvisionCompanyResult created = await provisioningService.ProvisionCompanyAsync(
                new ProvisionCompanyRequest
                {
                    CompanyId = companyId,
                    CompanyName = "DI Test Traders Private Limited",
                    TradeName = "DI Test Traders",
                    EntityType = PartyEntityType.Company,
                    GstRegistrationType = GstRegistrationType.Unregistered,
                    StateCode = "27",
                    CountryCode = "IN",
                    DefaultCurrencyCode = "INR",
                    InvoiceDisplayJson = "{}",
                    InitialFinancialYearLabel = "FY 2026-27",
                    InitialFinancialYearStartDate = new DateOnly(2026, 4, 1),
                    InitialFinancialYearEndDate = new DateOnly(2027, 3, 31),
                    Reason = "Production DI verification",
                    OperatorId = "owner-local"
                });

            Assert.Equal(CompanyProvisioningState.Ready, created.RegistryEntry.ProvisioningState);

            // Inspecting a normally-provisioned Ready company (Shape A only, zero ProvisionRepairAuthorized)
            // fails closed right in Phase 1 with P3_ALREADY_READY_MISSING_AUTHORIZATION_AUDIT.
            BusinessRuleViolationException inspectEx = await Assert.ThrowsAsync<BusinessRuleViolationException>(
                () => provisioningService.InspectP3RecoveryCandidateAsync(companyId));

            Assert.Equal("P3_ALREADY_READY_MISSING_AUTHORIZATION_AUDIT", inspectEx.ErrorCode);
            Assert.Null(inspectEx.InnerException);
            Assert.Empty(inspectEx.Data);

            // Production DI-bound FailClosedOperatorRecoveryAuthorizationPolicy unconditionally denies both initial activation and continuation.
            IOperatorRecoveryAuthorizationPolicy p3Policy = provider.GetRequiredService<IOperatorRecoveryAuthorizationPolicy>();
            Assert.IsType<FailClosedOperatorRecoveryAuthorizationPolicy>(p3Policy);
            OperatorRecoveryActor actor = new("owner-local", AuditActorIdentitySource.SelfAttested);

            OperatorRecoveryAuthorizationDecision initialDecision = await p3Policy.AuthorizeInitialActivationAsync(
                new OperatorRecoveryActivationAuthorizationContext(companyId, actor, "Attempt", new string('a', 64)));
            Assert.False(initialDecision.IsAuthorized);
            Assert.False(initialDecision.AuthenticationVerified);
            Assert.Equal("P3_OPERATOR_AUTHORIZATION_DENIED", initialDecision.DenialErrorCode);

            OperatorRecoveryAuthorizationDecision continuationDecision = await p3Policy.EvaluateRetryContinuationAsync(
                new OperatorRecoveryContinuationContext(
                    companyId,
                    actor,
                    OriginalAuthorizationAuditLogId: 2L,
                    OriginalOperatorId: "owner-local",
                    OriginalIdentitySource: AuditActorIdentitySource.SelfAttested,
                    OriginalAuthenticationVerified: false,
                    OriginalAuthorizationMechanism: "Test",
                    IsAlreadyReadyReconciliation: true));
            Assert.False(continuationDecision.IsAuthorized);
            Assert.False(continuationDecision.AuthenticationVerified);
            Assert.Equal("P3_CONTINUATION_POLICY_REJECTED", continuationDecision.DenialErrorCode);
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
    public async Task T_P102_01_CompositionRoot_ResolvesJournalPostingService_WithExpectedTransientLifetimeAndBoundary()
    {
        string tempWorkspace = Path.Combine(Path.GetTempPath(), $"ld_p102_di1_{Guid.NewGuid():N}");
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

                // IJournalPostingService is transient and binds to concrete JournalPostingService.
                IJournalPostingService jrn1 = provider.GetRequiredService<IJournalPostingService>();
                IJournalPostingService jrn2 = provider.GetRequiredService<IJournalPostingService>();
                Assert.IsType<JournalPostingService>(jrn1);
                Assert.IsType<JournalPostingService>(jrn2);
                Assert.NotSame(jrn1, jrn2);
            }

            // Synchronous disposal compatibility for WPF OnExit.
            using ServiceProvider syncProvider = new ServiceCollection()
                .AddLedgerDeskDesktop(options, serilogLogger)
                .BuildServiceProvider(new ServiceProviderOptions
                {
                    ValidateScopes = true,
                    ValidateOnBuild = true
                });
            Assert.IsType<JournalPostingService>(syncProvider.GetRequiredService<IJournalPostingService>());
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
    public void T_P102_02_CompositionRoot_VerifySmokeTestComposition_ValidatesJournalPostingServiceRegistration()
    {
        string tempWorkspace = Path.Combine(Path.GetTempPath(), $"ld_p102_di2_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempWorkspace);

        try
        {
            SqliteWorkspaceOptions options = new(tempWorkspace);
            using Logger serilogLogger = LoggingConfiguration.CreateLogger(options);

            using ServiceProvider validProvider = new ServiceCollection()
                .AddLedgerDeskDesktop(options, serilogLogger)
                .BuildServiceProvider(new ServiceProviderOptions
                {
                    ValidateScopes = true,
                    ValidateOnBuild = true
                });

            LedgerDesk.Desktop.Composition.ServiceCollectionExtensions.VerifySmokeTestComposition(validProvider);

            // Removing IJournalPostingService must fail smoke verification cleanly.
            ServiceCollection missingJournalService = new();
            missingJournalService.AddLedgerDeskDesktop(options, serilogLogger);
            ServiceDescriptor? jrnDescriptor = missingJournalService.FirstOrDefault(
                static d => d.ServiceType == typeof(IJournalPostingService));
            Assert.NotNull(jrnDescriptor);
            missingJournalService.Remove(jrnDescriptor);

            using ServiceProvider missingProvider = missingJournalService.BuildServiceProvider();
            Assert.Throws<InvalidOperationException>(
                () => LedgerDesk.Desktop.Composition.ServiceCollectionExtensions.VerifySmokeTestComposition(missingProvider));
        }
        finally
        {
            if (Directory.Exists(tempWorkspace))
            {
                Directory.Delete(tempWorkspace, recursive: true);
            }
        }
    }

    private sealed class TestOnlyPermissivePrivilegePolicy : IFinancialYearPrivilegePolicy
    {
        public Task<FinancialYearPrivilegeDecision> AuthorizeReopenAsync(
            string companyId,
            long financialYearId,
            string operatorId,
            string reason,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(FinancialYearPrivilegeDecision.Authorized(
                authenticationVerified: true,
                identitySource: "TestOnlyPolicy"));
    }

    private sealed class TestOnlyPermissiveRecoveryPolicy : IOperatorRecoveryAuthorizationPolicy
    {
        public Task<OperatorRecoveryAuthorizationDecision> AuthorizeInitialActivationAsync(
            OperatorRecoveryActivationAuthorizationContext context,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(OperatorRecoveryAuthorizationDecision.Authorized(
                authenticationVerified: true,
                authorizationMechanism: "TestOnlyRecoveryPolicy"));

        public Task<OperatorRecoveryAuthorizationDecision> EvaluateRetryContinuationAsync(
            OperatorRecoveryContinuationContext context,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(OperatorRecoveryAuthorizationDecision.Authorized(
                authenticationVerified: true,
                authorizationMechanism: "TestOnlyRecoveryPolicy"));
    }
}

