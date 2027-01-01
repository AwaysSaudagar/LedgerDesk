using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Desktop.Composition;
using LedgerDesk.Desktop.Startup;
using LedgerDesk.Desktop.ViewModels;
using LedgerDesk.Persistence.Concurrency;
using LedgerDesk.Persistence.Configuration;
using LedgerDesk.Persistence.Connections;
using LedgerDesk.Persistence.Security;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Serilog.Core;
using Xunit;

namespace LedgerDesk.Desktop.Tests.Composition;

/// <summary>
/// Comprehensive P9.5 Desktop startup orchestration, four-case registry bootstrap (including
/// independent Case C-1 and Case C-2 corruption scenarios), 8-state recovery outcome classification,
/// lock-contention, CLI parsing, and out-of-process <c>--smoke-test</c> integration tests
/// (<c>T-P95-02A</c> through <c>T-P95-14</c>).
/// All tests operate strictly against isolated <c>%TEMP%</c> workspaces and never touch
/// <c>%LocalAppData%\LedgerDesk</c>.
/// </summary>
public sealed class DesktopStartupAndSmokeTestTests
{
    private const string CompanyIdAlpha = "3fa85f64-5717-4562-b3fc-2c963f66afa6";
    private const string CompanyIdMissing = "9b1deb4d-3b7d-4bad-9bdd-2b0d7b3dcb6d";
    private const string ValidTimestampUtc = "2026-12-30T00:00:00.000Z";

    [Fact]
    public async Task T_P95_02A_CaseA_FreshWorkspace_NonMutatingStartup_AcknowledgesAbandonedLock_AndReleasesLock()
    {
        using DesktopTestHarness harness = new();

        DesktopStartupCoordinator coordinator = harness.Provider.GetRequiredService<DesktopStartupCoordinator>();
        DesktopStartupOutcome outcome = await coordinator.ExecuteStartupAsync();

        Assert.Equal(DesktopStartupStatus.Clean, outcome.Status);
        Assert.Equal(DesktopExitCodes.Success, outcome.ExitCode);
        Assert.True(outcome.CanContinueToShell);
        Assert.False(outcome.RegistryWasInitialized);
        Assert.False(File.Exists(harness.Options.RegistryDatabasePath));

        // Startup lock MUST be released before post-startup callers run.
        IWorkspaceLock workspaceLock = harness.Provider.GetRequiredService<IWorkspaceLock>();
        await using (IWorkspaceLockHandle afterHandle = await workspaceLock.AcquireAsync(TimeSpan.FromSeconds(2)))
        {
            Assert.True(afterHandle.IsHeld);
        }

        // Opening a Registry UoW on an uninitialized workspace fails closed with DatabaseNotReadyException (zero deadlock).
        IUnitOfWorkFactory uowFactory = harness.Provider.GetRequiredService<IUnitOfWorkFactory>();
        await Assert.ThrowsAsync<DatabaseNotReadyException>(() => uowFactory.CreateRegistryUnitOfWorkAsync());

        // MainWindowViewModel diagnostics remain read-only and safe on Case A.
        MainWindowViewModel vm = harness.Provider.GetRequiredService<MainWindowViewModel>();
        vm.ApplyStartupOutcome(outcome);
        await vm.RefreshStatusCommand.ExecuteAsync(null);
        Assert.True(vm.IsReady);
        Assert.False(File.Exists(harness.Options.RegistryDatabasePath));

        // Abandoned OS mutex on Case A MUST be acknowledged via RecoverWorkspaceAsync's non-mutating fast path.
        using Mutex keeper = AbandonWorkspaceMutexDeterministically(WorkspaceMutexLock.ComputeMutexName(harness.Options.WorkspaceRootDirectory));
        DesktopStartupOutcome abandonedOutcome = await coordinator.ExecuteStartupAsync();
        GC.KeepAlive(keeper);

        Assert.Equal(DesktopStartupStatus.Clean, abandonedOutcome.Status);
        Assert.True(abandonedOutcome.AbandonedLockRecovered);
        Assert.False(File.Exists(harness.Options.RegistryDatabasePath));
    }

    [Fact]
    public async Task T_P95_02B_CaseD_InitializedCleanRegistry_SucceedsAndReleasesStartupLock()
    {
        using DesktopTestHarness harness = new();
        await harness.InitializeRegistryAsync();

        DesktopStartupCoordinator coordinator = harness.Provider.GetRequiredService<DesktopStartupCoordinator>();
        DesktopStartupOutcome outcome = await coordinator.ExecuteStartupAsync();

        Assert.Equal(DesktopStartupStatus.Clean, outcome.Status);
        Assert.Equal(DesktopExitCodes.Success, outcome.ExitCode);
        Assert.True(outcome.CanContinueToShell);
        Assert.True(outcome.RegistryWasInitialized);
        Assert.NotNull(outcome.RegistrySchemaStatus);
        Assert.Equal(2, outcome.RegistrySchemaStatus!.CurrentVersion);

        // Immediately opening a Registry UoW proves startup lock was released with zero deadlock.
        IUnitOfWorkFactory uowFactory = harness.Provider.GetRequiredService<IUnitOfWorkFactory>();
        await using IUnitOfWork uow = await uowFactory.CreateRegistryUnitOfWorkAsync();
        await uow.BeginImmediateAsync();
        await uow.RollbackAsync();
    }

    [Fact]
    public async Task T_P95_03_CaseB1AndB2_EmptyAndUnversionedRegistry_FailClosedWithoutMutationOrAbandonedAck()
    {
        // Case B1: Existing empty 0-table SQLite file at registry.db.
        using (DesktopTestHarness b1 = new())
        {
            await CreateEmptySqliteFileAsync(b1.Options.RegistryDatabasePath);
            DirectoryTreeSnapshot before = await CaptureDirectoryTreeAsync(b1.WorkspaceRoot);

            SpyWorkspaceLock spyLock = new(b1.Provider.GetRequiredService<IWorkspaceLock>());
            DesktopStartupCoordinator coordinator = CreateCoordinatorWithLock(b1, spyLock);

            using Mutex keeper = AbandonWorkspaceMutexDeterministically(WorkspaceMutexLock.ComputeMutexName(b1.Options.WorkspaceRootDirectory));
            DesktopStartupOutcome outcome = await coordinator.ExecuteStartupAsync();
            GC.KeepAlive(keeper);

            Assert.Equal(DesktopStartupStatus.RecoveryOrSchemaFailed, outcome.Status);
            Assert.Equal(DesktopExitCodes.RecoveryOrSchemaFailed, outcome.ExitCode);
            Assert.False(outcome.CanContinueToShell);
            Assert.Equal("REGISTRY_EXISTS_UNINITIALIZED", outcome.DiagnosticCode);
            Assert.NotNull(spyLock.LastHandle);
            Assert.True(spyLock.LastHandle!.WasAbandoned);
            Assert.False(spyLock.LastHandle.IsAbandonedRecoveryCompleted);
            await AssertDirectoryTreeUnchangedAsync(before);
        }

        // Case B2: Existing SQLite file with user objects but no schema_migrations table.
        using (DesktopTestHarness b2 = new())
        {
            await CreateUnversionedSqliteFileWithObjectAsync(b2.Options.RegistryDatabasePath);
            DirectoryTreeSnapshot before = await CaptureDirectoryTreeAsync(b2.WorkspaceRoot);

            SpyWorkspaceLock spyLock = new(b2.Provider.GetRequiredService<IWorkspaceLock>());
            DesktopStartupCoordinator coordinator = CreateCoordinatorWithLock(b2, spyLock);

            using Mutex keeper = AbandonWorkspaceMutexDeterministically(WorkspaceMutexLock.ComputeMutexName(b2.Options.WorkspaceRootDirectory));
            DesktopStartupOutcome outcome = await coordinator.ExecuteStartupAsync();
            GC.KeepAlive(keeper);

            Assert.Equal(DesktopStartupStatus.RecoveryOrSchemaFailed, outcome.Status);
            Assert.Equal(DesktopExitCodes.RecoveryOrSchemaFailed, outcome.ExitCode);
            Assert.False(outcome.CanContinueToShell);
            Assert.Equal("REGISTRY_SCHEMA_HISTORY_INVALID", outcome.DiagnosticCode);
            Assert.NotNull(spyLock.LastHandle);
            Assert.True(spyLock.LastHandle!.WasAbandoned);
            Assert.False(spyLock.LastHandle.IsAbandonedRecoveryCompleted);
            await AssertDirectoryTreeUnchangedAsync(before);
        }
    }

    [Fact]
    public async Task T_P95_04A_CaseC1_PreflightCorruptHeaderFutureVersionAndChecksumMismatch_FailsClosedWithoutCallingRecovery()
    {
        // Subcase 1: Truncated / non-SQLite header corruption caught during InspectRegistrySchemaAsync.
        using (DesktopTestHarness hCorrupt = new())
        {
            await hCorrupt.InitializeRegistryAsync();
            SqliteConnection.ClearAllPools();
            await File.WriteAllBytesAsync(hCorrupt.Options.RegistryDatabasePath, Encoding.UTF8.GetBytes("NOT-A-VALID-SQLITE-HEADER"));

            DirectoryTreeSnapshot before = await CaptureDirectoryTreeAsync(hCorrupt.WorkspaceRoot);
            SpyWorkspaceLock spyLock = new(hCorrupt.Provider.GetRequiredService<IWorkspaceLock>());
            IWorkspaceRecoveryService recoverySpy = Substitute.For<IWorkspaceRecoveryService>();

            DesktopStartupCoordinator coordinator = new(
                hCorrupt.Provider.GetRequiredService<ISqliteConnectionFactory>(),
                spyLock,
                recoverySpy,
                hCorrupt.Provider.GetRequiredService<ISchemaMigrationRunner>(),
                NullLogger<DesktopStartupCoordinator>.Instance);

            using Mutex keeper = AbandonWorkspaceMutexDeterministically(WorkspaceMutexLock.ComputeMutexName(hCorrupt.Options.WorkspaceRootDirectory));
            DesktopStartupOutcome outcome = await coordinator.ExecuteStartupAsync();
            GC.KeepAlive(keeper);

            Assert.Equal(DesktopStartupStatus.RecoveryOrSchemaFailed, outcome.Status);
            Assert.Equal(DesktopExitCodes.RecoveryOrSchemaFailed, outcome.ExitCode);
            Assert.Equal("REGISTRY_SQLITE_CORRUPT", outcome.DiagnosticCode);
            Assert.False(outcome.CanContinueToShell);
            Assert.DoesNotContain("SQLite Error", outcome.UserMessage, StringComparison.OrdinalIgnoreCase);
            await recoverySpy.DidNotReceiveWithAnyArgs().RecoverWorkspaceAsync(default!, default);
            Assert.True(spyLock.LastHandle!.WasAbandoned);
            Assert.False(spyLock.LastHandle.IsAbandonedRecoveryCompleted);
            await AssertDirectoryTreeUnchangedAsync(before);
        }

        // Subcase 2: Incompatible future schema version (v3 > maxSupported 2).
        using (DesktopTestHarness hFuture = new())
        {
            await hFuture.InitializeRegistryAsync();
            await ExecuteRawSqliteNonQueryAsync(
                hFuture.Options.RegistryDatabasePath,
                "INSERT INTO schema_migrations (version, name, sha256_checksum, app_version, applied_at) " +
                "VALUES (3, '0003_FutureRegistry', '0000000000000000000000000000000000000000000000000000000000000000', '9.9.9', '2026-12-30T00:00:00.000Z');");

            DirectoryTreeSnapshot before = await CaptureDirectoryTreeAsync(hFuture.WorkspaceRoot);
            SpyWorkspaceLock spyLock = new(hFuture.Provider.GetRequiredService<IWorkspaceLock>());
            IWorkspaceRecoveryService recoverySpy = Substitute.For<IWorkspaceRecoveryService>();

            DesktopStartupCoordinator coordinator = new(
                hFuture.Provider.GetRequiredService<ISqliteConnectionFactory>(),
                spyLock,
                recoverySpy,
                hFuture.Provider.GetRequiredService<ISchemaMigrationRunner>(),
                NullLogger<DesktopStartupCoordinator>.Instance);

            using Mutex keeper = AbandonWorkspaceMutexDeterministically(WorkspaceMutexLock.ComputeMutexName(hFuture.Options.WorkspaceRootDirectory));
            DesktopStartupOutcome outcome = await coordinator.ExecuteStartupAsync();
            GC.KeepAlive(keeper);

            Assert.Equal(DesktopStartupStatus.RecoveryOrSchemaFailed, outcome.Status);
            Assert.Equal(DesktopExitCodes.RecoveryOrSchemaFailed, outcome.ExitCode);
            Assert.Equal("REGISTRY_SCHEMA_INCOMPATIBLE", outcome.DiagnosticCode);
            await recoverySpy.DidNotReceiveWithAnyArgs().RecoverWorkspaceAsync(default!, default);
            Assert.True(spyLock.LastHandle!.WasAbandoned);
            Assert.False(spyLock.LastHandle.IsAbandonedRecoveryCompleted);
            await AssertDirectoryTreeUnchangedAsync(before);
        }

        // Subcase 3: Tampered SHA-256 checksum in schema_migrations.
        using (DesktopTestHarness hChecksum = new())
        {
            await hChecksum.InitializeRegistryAsync();
            await TamperRegistryMigrationChecksumAsync(hChecksum.Options.RegistryDatabasePath);

            DirectoryTreeSnapshot before = await CaptureDirectoryTreeAsync(hChecksum.WorkspaceRoot);
            SpyWorkspaceLock spyLock = new(hChecksum.Provider.GetRequiredService<IWorkspaceLock>());
            IWorkspaceRecoveryService recoverySpy = Substitute.For<IWorkspaceRecoveryService>();

            DesktopStartupCoordinator coordinator = new(
                hChecksum.Provider.GetRequiredService<ISqliteConnectionFactory>(),
                spyLock,
                recoverySpy,
                hChecksum.Provider.GetRequiredService<ISchemaMigrationRunner>(),
                NullLogger<DesktopStartupCoordinator>.Instance);

            using Mutex keeper = AbandonWorkspaceMutexDeterministically(WorkspaceMutexLock.ComputeMutexName(hChecksum.Options.WorkspaceRootDirectory));
            DesktopStartupOutcome outcome = await coordinator.ExecuteStartupAsync();
            GC.KeepAlive(keeper);

            Assert.Equal(DesktopStartupStatus.RecoveryOrSchemaFailed, outcome.Status);
            Assert.Equal(DesktopExitCodes.RecoveryOrSchemaFailed, outcome.ExitCode);
            Assert.Equal("REGISTRY_SCHEMA_CHECKSUM_MISMATCH", outcome.DiagnosticCode);
            await recoverySpy.DidNotReceiveWithAnyArgs().RecoverWorkspaceAsync(default!, default);
            Assert.True(spyLock.LastHandle!.WasAbandoned);
            Assert.False(spyLock.LastHandle.IsAbandonedRecoveryCompleted);
            await AssertDirectoryTreeUnchangedAsync(before);
        }
    }

    [Fact]
    public async Task T_P95_04B_CaseC2_RecoveryForeignKeyAndLocalizedBTreeCorruption_FailClosedAfterPreflightWithZeroMutations()
    {
        // Independent Case C-2 Scenario 1: PRAGMA foreign_key_check violation in registry.db
        // (header, sqlite_master, and schema_migrations are intact, so InspectRegistrySchemaAsync PASSES).
        using (DesktopTestHarness hFk = new())
        {
            await hFk.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "Alpha Co");
            string sentinelOp = Guid.NewGuid().ToString("D").ToLowerInvariant();
            string preRestoreDir = hFk.Options.PathGuard.GetPreRestoreOperationDirectory(sentinelOp);
            string stagingDir = hFk.Options.PathGuard.GetStagingOperationDirectory(sentinelOp);
            Directory.CreateDirectory(preRestoreDir);
            Directory.CreateDirectory(stagingDir);
            await File.WriteAllBytesAsync(Path.Combine(preRestoreDir, "sentinel.bin"), Encoding.UTF8.GetBytes("PRE-RESTORE-SENTINEL"));
            await File.WriteAllBytesAsync(Path.Combine(stagingDir, "sentinel.bin"), Encoding.UTF8.GetBytes("STAGING-SENTINEL"));

            await InjectRegistryForeignKeyCorruptionAsync(hFk.Options.RegistryDatabasePath);

            // Prove pre-flight read-only schema inspection SUCCEEDS (CurrentVersion == 2), so execution
            // genuinely progresses beyond InspectRegistrySchemaAsync into WorkspaceRecoveryService.
            ISchemaMigrationRunner migrationRunner = hFk.Provider.GetRequiredService<ISchemaMigrationRunner>();
            SchemaMigrationStatus preflightStatus = await migrationRunner.InspectRegistrySchemaAsync();
            Assert.Equal(2, preflightStatus.CurrentVersion);

            DirectoryTreeSnapshot before = await CaptureDirectoryTreeAsync(hFk.WorkspaceRoot);
            SpyWorkspaceLock spyLock = new(hFk.Provider.GetRequiredService<IWorkspaceLock>());
            DesktopStartupCoordinator coordinator = CreateCoordinatorWithLock(hFk, spyLock);

            using Mutex keeper = AbandonWorkspaceMutexDeterministically(WorkspaceMutexLock.ComputeMutexName(hFk.Options.WorkspaceRootDirectory));
            DesktopStartupOutcome outcome = await coordinator.ExecuteStartupAsync();
            GC.KeepAlive(keeper);

            Assert.Equal(DesktopStartupStatus.RecoveryOrSchemaFailed, outcome.Status);
            Assert.Equal(DesktopExitCodes.RecoveryOrSchemaFailed, outcome.ExitCode);
            Assert.Equal("REGISTRY_CORRUPT", outcome.DiagnosticCode);
            Assert.False(outcome.CanContinueToShell);
            Assert.DoesNotContain("ARCHIVE_SQLITE_FK_FAILED", outcome.UserMessage, StringComparison.Ordinal);
            Assert.True(spyLock.LastHandle!.WasAbandoned);
            Assert.False(spyLock.LastHandle.IsAbandonedRecoveryCompleted);
            await AssertDirectoryTreeUnchangedAsync(before);
        }

        // Independent Case C-2 Scenario 2: Localized B-tree data-page corruption (PRAGMA integrity_check failure)
        // on a companies data page outside page 1 / schema_migrations so InspectRegistrySchemaAsync PASSES.
        using (DesktopTestHarness hBTree = new())
        {
            await hBTree.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "Alpha Co");
            string sentinelOp = Guid.NewGuid().ToString("D").ToLowerInvariant();
            string preRestoreDir = hBTree.Options.PathGuard.GetPreRestoreOperationDirectory(sentinelOp);
            Directory.CreateDirectory(preRestoreDir);
            await File.WriteAllBytesAsync(Path.Combine(preRestoreDir, "sentinel.bin"), Encoding.UTF8.GetBytes("BTREE-PRE-RESTORE"));

            await InjectLocalizedCompaniesDataPageBTreeCorruptionAsync(hBTree.Options.RegistryDatabasePath);

            // Prove read-only schema pre-flight STILL PASSES (header, sqlite_master, and schema_migrations intact).
            ISchemaMigrationRunner migrationRunner = hBTree.Provider.GetRequiredService<ISchemaMigrationRunner>();
            SchemaMigrationStatus preflightStatus = await migrationRunner.InspectRegistrySchemaAsync();
            Assert.Equal(2, preflightStatus.CurrentVersion);

            DirectoryTreeSnapshot before = await CaptureDirectoryTreeAsync(hBTree.WorkspaceRoot);
            SpyWorkspaceLock spyLock = new(hBTree.Provider.GetRequiredService<IWorkspaceLock>());
            DesktopStartupCoordinator coordinator = CreateCoordinatorWithLock(hBTree, spyLock);

            using Mutex keeper = AbandonWorkspaceMutexDeterministically(WorkspaceMutexLock.ComputeMutexName(hBTree.Options.WorkspaceRootDirectory));
            DesktopStartupOutcome outcome = await coordinator.ExecuteStartupAsync();
            GC.KeepAlive(keeper);

            Assert.Equal(DesktopStartupStatus.RecoveryOrSchemaFailed, outcome.Status);
            Assert.Equal(DesktopExitCodes.RecoveryOrSchemaFailed, outcome.ExitCode);
            Assert.Equal("REGISTRY_CORRUPT", outcome.DiagnosticCode);
            Assert.False(outcome.CanContinueToShell);
            Assert.DoesNotContain("ARCHIVE_SQLITE_INTEGRITY_FAILED", outcome.UserMessage, StringComparison.Ordinal);
            Assert.True(spyLock.LastHandle!.WasAbandoned);
            Assert.False(spyLock.LastHandle.IsAbandonedRecoveryCompleted);
            await AssertDirectoryTreeUnchangedAsync(before);
        }
    }

    [Fact]
    public async Task T_P95_05_CaseD_AutomaticForwardRecovery_CompletesAndReleasesLock()
    {
        using DesktopTestHarness harness = new();
        await harness.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "Recovery Co");

        // Create a real valid .abak backup, then simulate an interrupted ArchiveStaged journal row
        // pointing to that already-published archive (BKP-FI-13).
        IWorkspaceBackupService backupService = harness.Provider.GetRequiredService<IWorkspaceBackupService>();
        string archivePath = Path.Combine(harness.ExternalRoot, "published_backup.abak");
        WorkspaceBackupResult completed = await backupService.CreateBackupAsync(CompanyIdAlpha, archivePath);

        string opUuid = Guid.NewGuid().ToString("D").ToLowerInvariant();
        await InsertWorkspaceOperationRowAsync(
            harness.Options.RegistryDatabasePath,
            opUuid,
            companyId: CompanyIdAlpha,
            targetCompanyId: CompanyIdAlpha,
            operationType: "Backup",
            state: "ArchiveStaged",
            archiveSha256: completed.ArchiveSha256,
            destinationArchivePath: archivePath,
            detailsJson: "{\"isSameVolume\":true,\"destinationTempPartPath\":null,\"destinationVolumeGuid\":null,\"destinationVolumeSerial\":null,\"hadLiveDatabase\":null,\"recoveryAttempts\":0}");

        DesktopStartupCoordinator coordinator = harness.Provider.GetRequiredService<DesktopStartupCoordinator>();
        DesktopStartupOutcome outcome = await coordinator.ExecuteStartupAsync();

        Assert.Equal(DesktopStartupStatus.CompletedWithRecovery, outcome.Status);
        Assert.Equal(DesktopExitCodes.Success, outcome.ExitCode);
        Assert.True(outcome.CanContinueToShell);
        Assert.Equal(1, outcome.CompletedCount);
        Assert.Equal(0, outcome.RolledBackCount);
        Assert.Equal(0, outcome.FailedBackupCount);
        Assert.Equal(0, outcome.QuarantinedBackupCount);
        Assert.Equal(DesktopStartupBannerSeverity.Info, outcome.BannerSeverity);

        // Lock released -> subsequent company repository read succeeds cleanly.
        ICompanyProfileRepository profileRepo = harness.Provider.GetRequiredService<ICompanyProfileRepository>();
        _ = await profileRepo.GetAsync(CompanyIdAlpha);
    }

    [Fact]
    public async Task T_P95_06_CaseD_InterruptedRestoreRollback_ReportsRollbackDistinctFromCompletedRecovery()
    {
        using DesktopTestHarness harness = new();
        await harness.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "Rollback Co");

        string opUuid = Guid.NewGuid().ToString("D").ToLowerInvariant();
        string stagingDir = harness.Options.PathGuard.GetStagingOperationDirectory(opUuid);
        Directory.CreateDirectory(stagingDir);
        await File.WriteAllBytesAsync(Path.Combine(stagingDir, "company.db"), Encoding.UTF8.GetBytes("STAGED-COPY"));

        await InsertWorkspaceOperationRowAsync(
            harness.Options.RegistryDatabasePath,
            opUuid,
            companyId: CompanyIdAlpha,
            targetCompanyId: CompanyIdAlpha,
            operationType: "Restore",
            state: "Staged",
            archiveSha256: new string('a', 64),
            destinationArchivePath: null,
            detailsJson: "{\"isSameVolume\":true,\"destinationTempPartPath\":null,\"destinationVolumeGuid\":null,\"destinationVolumeSerial\":null,\"hadLiveDatabase\":null,\"recoveryAttempts\":0}");

        DesktopStartupCoordinator coordinator = harness.Provider.GetRequiredService<DesktopStartupCoordinator>();
        DesktopStartupOutcome outcome = await coordinator.ExecuteStartupAsync();

        Assert.Equal(DesktopStartupStatus.CompletedWithRollback, outcome.Status);
        Assert.Equal(DesktopExitCodes.Success, outcome.ExitCode);
        Assert.True(outcome.CanContinueToShell);
        Assert.Equal(1, outcome.RolledBackCount);
        Assert.Equal(0, outcome.CompletedCount);
        Assert.Contains("rolled back", outcome.UserMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("NOT applied", outcome.UserMessage, StringComparison.Ordinal);
        Assert.False(Directory.Exists(stagingDir));
    }

    [Fact]
    public async Task T_P95_07_CaseD_FailedAndQuarantinedBackups_ReportedWithWarningBanner()
    {
        // Subcase A: Pre-publish interrupted backup (no destination archive) -> Failed.
        using (DesktopTestHarness hFailed = new())
        {
            await hFailed.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "Failed Backup Co");
            string opUuid = Guid.NewGuid().ToString("D").ToLowerInvariant();
            string missingArchive = Path.Combine(hFailed.ExternalRoot, "never_published.abak");
            await InsertWorkspaceOperationRowAsync(
                hFailed.Options.RegistryDatabasePath,
                opUuid,
                companyId: CompanyIdAlpha,
                targetCompanyId: CompanyIdAlpha,
                operationType: "Backup",
                state: "Staged",
                archiveSha256: null,
                destinationArchivePath: missingArchive,
                detailsJson: "{\"isSameVolume\":true,\"destinationTempPartPath\":null,\"destinationVolumeGuid\":null,\"destinationVolumeSerial\":null,\"hadLiveDatabase\":null,\"recoveryAttempts\":0}");

            DesktopStartupOutcome outcome = await hFailed.Provider.GetRequiredService<DesktopStartupCoordinator>().ExecuteStartupAsync();
            Assert.Equal(DesktopStartupStatus.CompletedWithFailedOrQuarantinedBackup, outcome.Status);
            Assert.Equal(DesktopExitCodes.Success, outcome.ExitCode);
            Assert.True(outcome.CanContinueToShell);
            Assert.Equal(1, outcome.FailedBackupCount);
            Assert.Equal(0, outcome.QuarantinedBackupCount);
            Assert.Equal(DesktopStartupBannerSeverity.Warning, outcome.BannerSeverity);
        }

        // Subcase B: Corrupt published .abak -> FailedQuarantined.
        using (DesktopTestHarness hQuarantined = new())
        {
            await hQuarantined.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "Quarantined Backup Co");
            string opUuid = Guid.NewGuid().ToString("D").ToLowerInvariant();
            string corruptArchive = Path.Combine(hQuarantined.ExternalRoot, "corrupt_published.abak");
            await File.WriteAllBytesAsync(corruptArchive, Encoding.UTF8.GetBytes("TRUNCATED-CORRUPT-ARCHIVE"));

            await InsertWorkspaceOperationRowAsync(
                hQuarantined.Options.RegistryDatabasePath,
                opUuid,
                companyId: CompanyIdAlpha,
                targetCompanyId: CompanyIdAlpha,
                operationType: "Backup",
                state: "ArchiveStaged",
                archiveSha256: new string('b', 64),
                destinationArchivePath: corruptArchive,
                detailsJson: "{\"isSameVolume\":true,\"destinationTempPartPath\":null,\"destinationVolumeGuid\":null,\"destinationVolumeSerial\":null,\"hadLiveDatabase\":null,\"recoveryAttempts\":0}");

            DesktopStartupOutcome outcome = await hQuarantined.Provider.GetRequiredService<DesktopStartupCoordinator>().ExecuteStartupAsync();
            Assert.Equal(DesktopStartupStatus.CompletedWithFailedOrQuarantinedBackup, outcome.Status);
            Assert.Equal(DesktopExitCodes.Success, outcome.ExitCode);
            Assert.True(outcome.CanContinueToShell);
            Assert.Equal(0, outcome.FailedBackupCount);
            Assert.Equal(1, outcome.QuarantinedBackupCount);
            Assert.Equal("BACKUP_FAILED_QUARANTINED", outcome.DiagnosticCode);
            Assert.Equal(DesktopStartupBannerSeverity.Warning, outcome.BannerSeverity);
        }
    }

    [Fact]
    public async Task T_P95_08_CaseD_DeferredOperations_ContinuesWithWarningBanner()
    {
        using DesktopTestHarness harness = new();
        await harness.InitializeRegistryAsync();

        string opUuid = Guid.NewGuid().ToString("D").ToLowerInvariant();
        IWorkspaceRecoveryService stubRecovery = Substitute.For<IWorkspaceRecoveryService>();
        stubRecovery
            .RecoverWorkspaceAsync(Arg.Any<IWorkspaceLockHandle>(), Arg.Any<CancellationToken>())
            .Returns(new WorkspaceRecoverySummary(
                registryWasInitialized: true,
                abandonedLockRecovered: false,
                items:
                [
                    new WorkspaceRecoveryItemResult(
                        opUuid,
                        CompanyIdAlpha,
                        WorkspaceOperationType.Backup,
                        WorkspaceOperationState.ArchiveStaged,
                        WorkspaceOperationState.ArchiveStaged,
                        WorkspaceRecoveryOutcome.DeferredDestinationUnavailable,
                        "DESTINATION_VOLUME_UNAVAILABLE")
                ],
                manualRecoveryRequiredCompanyIds: [],
                deferredOperationUuids: [opUuid]));

        DesktopStartupCoordinator coordinator = new(
            harness.Provider.GetRequiredService<ISqliteConnectionFactory>(),
            harness.Provider.GetRequiredService<IWorkspaceLock>(),
            stubRecovery,
            harness.Provider.GetRequiredService<ISchemaMigrationRunner>(),
            NullLogger<DesktopStartupCoordinator>.Instance);

        DesktopStartupOutcome outcome = await coordinator.ExecuteStartupAsync();
        Assert.Equal(DesktopStartupStatus.DeferredOperationsPending, outcome.Status);
        Assert.Equal(DesktopExitCodes.Success, outcome.ExitCode);
        Assert.True(outcome.CanContinueToShell);
        Assert.Equal(1, outcome.DeferredCount);
        Assert.Equal(DesktopStartupBannerSeverity.Warning, outcome.BannerSeverity);
        Assert.Contains("deferred", outcome.UserMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task T_P95_09_CaseD_ManualRecoveryRequired_StopsStartupWithExitCode2AndSkipsMigration()
    {
        using DesktopTestHarness harness = new();
        await harness.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "Manual Recovery Co");

        string opUuid = Guid.NewGuid().ToString("D").ToLowerInvariant();
        string preRestoreDir = harness.Options.PathGuard.GetPreRestoreOperationDirectory(opUuid);
        Directory.CreateDirectory(preRestoreDir);
        string preRestoreDb = Path.Combine(preRestoreDir, WorkspacePathGuard.CompanyDatabaseFileName);
        await File.WriteAllBytesAsync(preRestoreDb, Encoding.UTF8.GetBytes("PRESERVED-PRE-RESTORE-BYTES"));
        string preRestoreShaBefore = await ComputeFileSha256Async(preRestoreDb);

        await InsertWorkspaceOperationRowAsync(
            harness.Options.RegistryDatabasePath,
            opUuid,
            companyId: CompanyIdAlpha,
            targetCompanyId: CompanyIdAlpha,
            operationType: "Restore",
            state: "RollbackInProgress",
            archiveSha256: new string('c', 64),
            destinationArchivePath: null,
            detailsJson: "{corrupt-json");

        // Spy migration runner reports HasPendingMigrations == true to prove MigrateRegistryAsync is NOT called on ManualRecoveryRequired.
        ISchemaMigrationRunner realRunner = harness.Provider.GetRequiredService<ISchemaMigrationRunner>();
        ISchemaMigrationRunner migrationSpy = Substitute.For<ISchemaMigrationRunner>();
        migrationSpy.InspectRegistrySchemaAsync(Arg.Any<CancellationToken>())
            .Returns(async callInfo =>
            {
                SchemaMigrationStatus real = await realRunner.InspectRegistrySchemaAsync(callInfo.Arg<CancellationToken>());
                return new SchemaMigrationStatus(DatabaseKind.Registry, real.CurrentVersion, real.LatestAvailableVersion + 1, real.AppliedMigrations);
            });

        DesktopStartupCoordinator coordinator = new(
            harness.Provider.GetRequiredService<ISqliteConnectionFactory>(),
            harness.Provider.GetRequiredService<IWorkspaceLock>(),
            harness.Provider.GetRequiredService<IWorkspaceRecoveryService>(),
            migrationSpy,
            NullLogger<DesktopStartupCoordinator>.Instance);

        DesktopStartupOutcome outcome = await coordinator.ExecuteStartupAsync();

        Assert.Equal(DesktopStartupStatus.ManualRecoveryRequired, outcome.Status);
        Assert.Equal(DesktopExitCodes.ManualRecoveryRequired, outcome.ExitCode);
        Assert.False(outcome.CanContinueToShell);
        Assert.Contains(CompanyIdAlpha, outcome.ManualRecoveryCompanyIds);
        Assert.Equal(preRestoreShaBefore, await ComputeFileSha256Async(preRestoreDb));
        await migrationSpy.DidNotReceiveWithAnyArgs().MigrateRegistryAsync(default!, default);
    }

    [Fact]
    public void T_P95_10_MixedSeverityPrecedence_HigherSeverityWinsWhilePreservingAllCounts()
    {
        string op1 = Guid.NewGuid().ToString("D").ToLowerInvariant();
        string op2 = Guid.NewGuid().ToString("D").ToLowerInvariant();

        // Completed + Quarantined -> CompletedWithFailedOrQuarantinedBackup wins, both counts kept.
        WorkspaceRecoverySummary mixedBackup = new(
            registryWasInitialized: true,
            abandonedLockRecovered: false,
            items:
            [
                new WorkspaceRecoveryItemResult(op1, CompanyIdAlpha, WorkspaceOperationType.Backup, WorkspaceOperationState.ArchiveStaged, WorkspaceOperationState.Completed, WorkspaceRecoveryOutcome.CompletedFromRecoveredArchive, "OK"),
                new WorkspaceRecoveryItemResult(op2, CompanyIdMissing, WorkspaceOperationType.Backup, WorkspaceOperationState.ArchiveStaged, WorkspaceOperationState.Failed, WorkspaceRecoveryOutcome.FailedQuarantined, "CORRUPT")
            ],
            manualRecoveryRequiredCompanyIds: [],
            deferredOperationUuids: []);

        DesktopStartupOutcome o1 = DesktopStartupOutcome.FromRecoverySummary(mixedBackup, null, "C:\\Logs");
        Assert.Equal(DesktopStartupStatus.CompletedWithFailedOrQuarantinedBackup, o1.Status);
        Assert.Equal(1, o1.CompletedCount);
        Assert.Equal(1, o1.QuarantinedBackupCount);

        // Rollback + Deferred -> DeferredOperationsPending wins, both counts kept.
        WorkspaceRecoverySummary mixedDeferred = new(
            registryWasInitialized: true,
            abandonedLockRecovered: false,
            items:
            [
                new WorkspaceRecoveryItemResult(op1, CompanyIdAlpha, WorkspaceOperationType.Restore, WorkspaceOperationState.TargetReplaced, WorkspaceOperationState.RolledBack, WorkspaceRecoveryOutcome.RolledBack, "RB"),
                new WorkspaceRecoveryItemResult(op2, CompanyIdMissing, WorkspaceOperationType.Backup, WorkspaceOperationState.ArchiveStaged, WorkspaceOperationState.ArchiveStaged, WorkspaceRecoveryOutcome.DeferredDestinationUnavailable, "OFFLINE")
            ],
            manualRecoveryRequiredCompanyIds: [],
            deferredOperationUuids: [op2]);

        DesktopStartupOutcome o2 = DesktopStartupOutcome.FromRecoverySummary(mixedDeferred, null, "C:\\Logs");
        Assert.Equal(DesktopStartupStatus.DeferredOperationsPending, o2.Status);
        Assert.Equal(1, o2.RolledBackCount);
        Assert.Equal(1, o2.DeferredCount);

        // Deferred + ManualRecoveryRequired -> ManualRecoveryRequired wins (ExitCode 2).
        WorkspaceRecoverySummary mixedManual = new(
            registryWasInitialized: true,
            abandonedLockRecovered: false,
            items: mixedDeferred.Items,
            manualRecoveryRequiredCompanyIds: [CompanyIdAlpha],
            deferredOperationUuids: [op2]);

        DesktopStartupOutcome o3 = DesktopStartupOutcome.FromRecoverySummary(mixedManual, null, "C:\\Logs");
        Assert.Equal(DesktopStartupStatus.ManualRecoveryRequired, o3.Status);
        Assert.Equal(DesktopExitCodes.ManualRecoveryRequired, o3.ExitCode);
        Assert.False(o3.CanContinueToShell);
    }

    [Fact]
    public async Task T_P95_11_PreSwapInvalidMetadata_FailsClosedWithExitCode3AndNoAbandonedAck()
    {
        using DesktopTestHarness harness = new();
        await harness.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "PreSwap Co");

        string opUuid = Guid.NewGuid().ToString("D").ToLowerInvariant();
        await InsertWorkspaceOperationRowAsync(
            harness.Options.RegistryDatabasePath,
            opUuid,
            companyId: CompanyIdAlpha,
            targetCompanyId: CompanyIdAlpha,
            operationType: "Restore",
            state: "Staged",
            archiveSha256: new string('d', 64),
            destinationArchivePath: null,
            detailsJson: "{invalid-preswap-json");

        DirectoryTreeSnapshot before = await CaptureDirectoryTreeAsync(harness.WorkspaceRoot);
        SpyWorkspaceLock spyLock = new(harness.Provider.GetRequiredService<IWorkspaceLock>());
        DesktopStartupCoordinator coordinator = CreateCoordinatorWithLock(harness, spyLock);

        using Mutex keeper = AbandonWorkspaceMutexDeterministically(WorkspaceMutexLock.ComputeMutexName(harness.Options.WorkspaceRootDirectory));
        DesktopStartupOutcome outcome = await coordinator.ExecuteStartupAsync();
        GC.KeepAlive(keeper);

        Assert.Equal(DesktopStartupStatus.RecoveryOrSchemaFailed, outcome.Status);
        Assert.Equal(DesktopExitCodes.RecoveryOrSchemaFailed, outcome.ExitCode);
        Assert.Equal("RECOVERY_DETAILS_MALFORMED_JSON", outcome.DiagnosticCode);
        Assert.False(outcome.CanContinueToShell);
        Assert.True(spyLock.LastHandle!.WasAbandoned);
        Assert.False(spyLock.LastHandle.IsAbandonedRecoveryCompleted);
        await AssertDirectoryTreeUnchangedAsync(before);
    }

    [Fact]
    public async Task T_P95_12_WorkspaceLockUnavailable_EnforcesDefault5sTimeoutAndFailsClosedWithExitCode4()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), DesktopStartupCoordinator.DefaultStartupLockTimeout);

        using DesktopTestHarness harness = new(startupLockTimeout: TimeSpan.FromMilliseconds(250));
        WorkspaceMutexLock externalHolder = new(harness.Options);

        await using IWorkspaceLockHandle heldLock = await externalHolder.AcquireAsync(TimeSpan.FromSeconds(5));

        DesktopStartupCoordinator coordinator = harness.Provider.GetRequiredService<DesktopStartupCoordinator>();
        DesktopStartupOutcome outcome = await coordinator.ExecuteStartupAsync();

        Assert.Equal(DesktopStartupStatus.WorkspaceLockUnavailable, outcome.Status);
        Assert.Equal(DesktopExitCodes.WorkspaceLockUnavailable, outcome.ExitCode);
        Assert.False(outcome.CanContinueToShell);
        Assert.Equal("WORKSPACE_LOCK_UNAVAILABLE", outcome.DiagnosticCode);
    }

    [Fact]
    public void T_P95_13_DesktopLaunchOptions_CliParsingAndProductionWorkspaceProtection()
    {
        string prodRoot = SqliteWorkspaceOptions.CreateDefault().WorkspaceRootDirectory;

        // Bare --smoke-test provisions isolated %TEMP% directory distinct from %LocalAppData%\LedgerDesk.
        DesktopLaunchOptions bare = DesktopLaunchOptions.Parse(["--smoke-test"]);
        Assert.True(bare.SmokeTestMode);
        Assert.True(bare.OwnsEphemeralWorkspace);
        Assert.NotNull(bare.EphemeralWorkspaceRoot);
        Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), Path.GetFullPath(bare.EphemeralWorkspaceRoot!), StringComparison.OrdinalIgnoreCase);
        Assert.False(string.Equals(Path.GetFullPath(bare.EphemeralWorkspaceRoot!), Path.GetFullPath(prodRoot), StringComparison.OrdinalIgnoreCase));

        // Explicit --workspace-dir + --lock-timeout-ms does NOT own ephemeral workspace.
        string explicitDir = Path.Combine(Path.GetTempPath(), $"ld_cli_test_{Guid.NewGuid():N}");
        DesktopLaunchOptions explicitOpts = DesktopLaunchOptions.Parse(["--smoke-test", "--workspace-dir", explicitDir, "--lock-timeout-ms", "500"]);
        Assert.True(explicitOpts.SmokeTestMode);
        Assert.False(explicitOpts.OwnsEphemeralWorkspace);
        Assert.Equal(explicitDir, explicitOpts.ExplicitWorkspaceDirectory);
        Assert.Equal(TimeSpan.FromMilliseconds(500), explicitOpts.StartupLockTimeoutOverride);

        // Malformed / missing-value / duplicate / unknown args rejected cleanly.
        Assert.Throws<ArgumentException>(() => DesktopLaunchOptions.Parse(["--workspace-dir"]));
        Assert.Throws<ArgumentException>(() => DesktopLaunchOptions.Parse(["--workspace-dir", "--smoke-test"]));
        Assert.Throws<ArgumentException>(() => DesktopLaunchOptions.Parse(["--log-dir"]));
        Assert.Throws<ArgumentException>(() => DesktopLaunchOptions.Parse(["--lock-timeout-ms", "0"]));
        Assert.Throws<ArgumentException>(() => DesktopLaunchOptions.Parse(["--lock-timeout-ms", "-10"]));
        Assert.Throws<ArgumentException>(() => DesktopLaunchOptions.Parse(["--lock-timeout-ms", "abc"]));
        Assert.Throws<ArgumentException>(() => DesktopLaunchOptions.Parse(["--unknown-flag"]));
        Assert.Throws<ArgumentException>(() => DesktopLaunchOptions.Parse(["--workspace-dir", explicitDir, "--workspace-dir", explicitDir]));

        // Unsafe traversal path rejected by SqliteWorkspaceOptions / WorkspacePathGuard.
        DesktopLaunchOptions traversalOpts = DesktopLaunchOptions.Parse(["--smoke-test", "--workspace-dir", @"C:\Temp\..\Evil"]);
        Assert.Throws<UnsafeWorkspacePathException>(() => traversalOpts.ResolveWorkspaceOptions());
    }

    [Fact]
    public async Task T_P95_14_OutOfProcessSmokeTest_VerifiesAllExitCodesAndIsolation()
    {
        string exePath = LocateDesktopExecutable();

        // (a) Bare --smoke-test -> exit 0, %LocalAppData%\LedgerDesk untouched, ephemeral temp workspace cleaned up.
        string prodRoot = SqliteWorkspaceOptions.CreateDefault().WorkspaceRootDirectory;
        bool prodExistedBefore = Directory.Exists(prodRoot);
        string[] tempBefore = Directory.GetDirectories(Path.GetTempPath(), "LedgerDesk_SmokeTest_*");

        int bareExit = await RunDesktopProcessAsync(exePath, ["--smoke-test"]);
        Assert.Equal(DesktopExitCodes.Success, bareExit);
        Assert.Equal(prodExistedBefore, Directory.Exists(prodRoot));
        string[] tempAfter = Directory.GetDirectories(Path.GetTempPath(), "LedgerDesk_SmokeTest_*");
        Assert.Empty(tempAfter.Except(tempBefore, StringComparer.OrdinalIgnoreCase));

        // (b) Explicit --workspace-dir with crashed recoverable Staged restore -> recovers cleanly, exit 0, caller dir preserved.
        using (DesktopTestHarness hRec = new())
        {
            await hRec.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "E2E Recover Co");
            string opUuid = Guid.NewGuid().ToString("D").ToLowerInvariant();
            string stagingDir = hRec.Options.PathGuard.GetStagingOperationDirectory(opUuid);
            Directory.CreateDirectory(stagingDir);
            await InsertWorkspaceOperationRowAsync(
                hRec.Options.RegistryDatabasePath,
                opUuid,
                CompanyIdAlpha,
                CompanyIdAlpha,
                "Restore",
                "Staged",
                new string('e', 64),
                null,
                "{\"isSameVolume\":true,\"destinationTempPartPath\":null,\"destinationVolumeGuid\":null,\"destinationVolumeSerial\":null,\"hadLiveDatabase\":null,\"recoveryAttempts\":0}");
            SqliteConnection.ClearAllPools();

            int recExit = await RunDesktopProcessAsync(exePath, ["--smoke-test", "--workspace-dir", hRec.WorkspaceRoot]);
            Assert.Equal(DesktopExitCodes.Success, recExit);
            Assert.True(Directory.Exists(hRec.WorkspaceRoot));
            Assert.False(Directory.Exists(stagingDir));
        }

        // (c1) Explicit --workspace-dir Case C-1 (corrupt header) -> exit 3, zero mutations, zero modal hang.
        using (DesktopTestHarness hC1 = new())
        {
            await hC1.InitializeRegistryAsync();
            SqliteConnection.ClearAllPools();
            await File.WriteAllBytesAsync(hC1.Options.RegistryDatabasePath, Encoding.UTF8.GetBytes("E2E-CORRUPT-HEADER"));
            string beforeSha = await ComputeFileSha256Async(hC1.Options.RegistryDatabasePath);

            int c1Exit = await RunDesktopProcessAsync(exePath, ["--smoke-test", "--workspace-dir", hC1.WorkspaceRoot]);
            Assert.Equal(DesktopExitCodes.RecoveryOrSchemaFailed, c1Exit);
            Assert.Equal(beforeSha, await ComputeFileSha256Async(hC1.Options.RegistryDatabasePath));
        }

        // (c2) Explicit --workspace-dir Case C-2 (FK corruption caught inside RecoverWorkspaceAsync) -> exit 3, zero mutations.
        using (DesktopTestHarness hC2 = new())
        {
            await hC2.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "E2E FK Corrupt");
            await InjectRegistryForeignKeyCorruptionAsync(hC2.Options.RegistryDatabasePath);
            string beforeSha = await ComputeFileSha256Async(hC2.Options.RegistryDatabasePath);

            int c2Exit = await RunDesktopProcessAsync(exePath, ["--smoke-test", "--workspace-dir", hC2.WorkspaceRoot]);
            Assert.Equal(DesktopExitCodes.RecoveryOrSchemaFailed, c2Exit);
            Assert.Equal(beforeSha, await ComputeFileSha256Async(hC2.Options.RegistryDatabasePath));
        }

        // (d) Explicit --workspace-dir ManualRecoveryRequired -> exit 2, .pre-restore preserved, zero hang.
        using (DesktopTestHarness hManual = new())
        {
            await hManual.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "E2E Manual Co");
            string opUuid = Guid.NewGuid().ToString("D").ToLowerInvariant();
            string preRestoreDir = hManual.Options.PathGuard.GetPreRestoreOperationDirectory(opUuid);
            Directory.CreateDirectory(preRestoreDir);
            string preRestoreDb = Path.Combine(preRestoreDir, WorkspacePathGuard.CompanyDatabaseFileName);
            await File.WriteAllBytesAsync(preRestoreDb, Encoding.UTF8.GetBytes("E2E-MANUAL-PRE-RESTORE"));
            string preSha = await ComputeFileSha256Async(preRestoreDb);

            await InsertWorkspaceOperationRowAsync(
                hManual.Options.RegistryDatabasePath,
                opUuid,
                CompanyIdAlpha,
                CompanyIdAlpha,
                "Restore",
                "RollbackInProgress",
                new string('f', 64),
                null,
                "{bad-json");
            SqliteConnection.ClearAllPools();

            int manualExit = await RunDesktopProcessAsync(exePath, ["--smoke-test", "--workspace-dir", hManual.WorkspaceRoot]);
            Assert.Equal(DesktopExitCodes.ManualRecoveryRequired, manualExit);
            Assert.Equal(preSha, await ComputeFileSha256Async(preRestoreDb));
        }

        // (e) Explicit --workspace-dir externally locked -> exit 4 with --lock-timeout-ms 500, zero hang.
        using (DesktopTestHarness hLocked = new())
        {
            await hLocked.InitializeRegistryAsync();
            SqliteConnection.ClearAllPools();
            WorkspaceMutexLock externalHolder = new(hLocked.Options);
            await using IWorkspaceLockHandle held = await externalHolder.AcquireAsync(TimeSpan.FromSeconds(5));

            int lockedExit = await RunDesktopProcessAsync(
                exePath,
                ["--smoke-test", "--workspace-dir", hLocked.WorkspaceRoot, "--lock-timeout-ms", "500"]);
            Assert.Equal(DesktopExitCodes.WorkspaceLockUnavailable, lockedExit);
        }
    }

    private static DesktopStartupCoordinator CreateCoordinatorWithLock(DesktopTestHarness harness, IWorkspaceLock workspaceLock) =>
        new(
            harness.Provider.GetRequiredService<ISqliteConnectionFactory>(),
            workspaceLock,
            harness.Provider.GetRequiredService<IWorkspaceRecoveryService>(),
            harness.Provider.GetRequiredService<ISchemaMigrationRunner>(),
            NullLogger<DesktopStartupCoordinator>.Instance,
            harness.StartupLockTimeout);

    private static string LocateDesktopExecutable()
    {
        string exePath = Path.Combine(AppContext.BaseDirectory, "LedgerDesk.Desktop.exe");
        Assert.True(File.Exists(exePath), $"Compiled LedgerDesk.Desktop.exe not found at '{exePath}'.");
        return exePath;
    }

    private static async Task<int> RunDesktopProcessAsync(string exePath, string[] args)
    {
        ProcessStartInfo startInfo = new()
        {
            FileName = exePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (string arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start LedgerDesk.Desktop.exe.");

        using CancellationTokenSource timeoutCts = new(TimeSpan.FromSeconds(30));
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
            return process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Already exited.
            }

            throw new TimeoutException($"LedgerDesk.Desktop.exe did not exit within 30 seconds for args: {string.Join(' ', args)}");
        }
    }

    private static Mutex AbandonWorkspaceMutexDeterministically(string mutexName)
    {
        Mutex keeper = new(initiallyOwned: false, name: mutexName);
        ManualResetEventSlim acquired = new(initialState: false);
        Exception? threadError = null;

        Thread abandoner = new(() =>
        {
            try
            {
                using Mutex worker = new(initiallyOwned: false, name: mutexName);
                try
                {
                    worker.WaitOne(TimeSpan.FromSeconds(5));
                }
                catch (AbandonedMutexException)
                {
                    // Now owned by this worker thread.
                }

                acquired.Set();
                // Intentionally exit thread without calling ReleaseMutex() -> OS marks mutex abandoned.
            }
            catch (Exception ex)
            {
                threadError = ex;
                acquired.Set();
            }
        })
        {
            IsBackground = true
        };

        abandoner.Start();
        Assert.True(acquired.Wait(TimeSpan.FromSeconds(5)), "Timed out waiting to abandon workspace mutex.");
        Assert.True(abandoner.Join(TimeSpan.FromSeconds(5)), "Abandoning thread did not terminate.");
        Assert.Null(threadError);
        acquired.Dispose();
        return keeper;
    }

    private static async Task CreateEmptySqliteFileAsync(string dbPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
        SqliteConnectionStringBuilder builder = new()
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        };
        await using SqliteConnection conn = new(builder.ToString());
        await conn.OpenAsync();
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode = DELETE;";
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task CreateUnversionedSqliteFileWithObjectAsync(string dbPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
        SqliteConnectionStringBuilder builder = new()
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        };
        await using SqliteConnection conn = new(builder.ToString());
        await conn.OpenAsync();
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode = DELETE; CREATE TABLE unversioned_table (id INTEGER PRIMARY KEY);";
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteRawSqliteNonQueryAsync(string dbPath, string sql)
    {
        SqliteConnection.ClearAllPools();
        SqliteConnectionStringBuilder builder = new()
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        };
        await using SqliteConnection conn = new(builder.ToString());
        await conn.OpenAsync();
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
        await using SqliteCommand ckpt = conn.CreateCommand();
        ckpt.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        await ckpt.ExecuteNonQueryAsync();
    }

    private static async Task TamperRegistryMigrationChecksumAsync(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        SqliteConnectionStringBuilder builder = new()
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        };
        await using SqliteConnection conn = new(builder.ToString());
        await conn.OpenAsync();

        List<(string Name, string Sql)> triggers = [];
        await using (SqliteCommand readTrg = conn.CreateCommand())
        {
            readTrg.CommandText = "SELECT name, sql FROM sqlite_master WHERE type = 'trigger' AND tbl_name = 'schema_migrations';";
            await using SqliteDataReader reader = await readTrg.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                triggers.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        foreach ((string name, _) in triggers)
        {
            await using SqliteCommand drop = conn.CreateCommand();
            drop.CommandText = $"DROP TRIGGER \"{name}\";";
            await drop.ExecuteNonQueryAsync();
        }

        await using (SqliteCommand upd = conn.CreateCommand())
        {
            upd.CommandText = "UPDATE schema_migrations SET sha256_checksum = 'ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff' WHERE version = 1;";
            await upd.ExecuteNonQueryAsync();
        }

        foreach ((_, string sql) in triggers)
        {
            await using SqliteCommand restore = conn.CreateCommand();
            restore.CommandText = sql;
            await restore.ExecuteNonQueryAsync();
        }

        await using SqliteCommand ckpt = conn.CreateCommand();
        ckpt.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        await ckpt.ExecuteNonQueryAsync();
    }

    private static async Task InjectRegistryForeignKeyCorruptionAsync(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        SqliteConnectionStringBuilder builder = new()
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
            ForeignKeys = false
        };
        await using SqliteConnection conn = new(builder.ToString());
        await conn.OpenAsync();

        string opUuid = Guid.NewGuid().ToString("D").ToLowerInvariant();
        await using (SqliteCommand cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                PRAGMA foreign_keys = OFF;
                INSERT INTO workspace_operations_log (
                    operation_uuid,
                    company_id,
                    target_company_id,
                    operation_type,
                    state,
                    archive_sha256,
                    staging_rel_path,
                    pre_restore_rel_path,
                    destination_archive_path,
                    details_json,
                    started_at,
                    updated_at
                )
                VALUES (
                    @OpUuid,
                    @MissingCompanyId,
                    @MissingCompanyId,
                    'Backup',
                    'Staged',
                    NULL,
                    '.staging/' || @OpUuid,
                    NULL,
                    'C:\Temp\fk_broken.abak',
                    '{"isSameVolume":true,"destinationTempPartPath":null,"destinationVolumeGuid":null,"destinationVolumeSerial":null,"hadLiveDatabase":null,"recoveryAttempts":0}',
                    @Ts,
                    @Ts
                );
                PRAGMA wal_checkpoint(TRUNCATE);
                PRAGMA journal_mode = DELETE;
                """;
            cmd.Parameters.AddWithValue("@OpUuid", opUuid);
            cmd.Parameters.AddWithValue("@MissingCompanyId", CompanyIdMissing);
            cmd.Parameters.AddWithValue("@Ts", ValidTimestampUtc);
            await cmd.ExecuteNonQueryAsync();
        }

        SqliteConnection.ClearAllPools();
    }

    private static async Task InjectLocalizedCompaniesDataPageBTreeCorruptionAsync(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        SqliteConnectionStringBuilder builder = new()
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        };

        int pageSize;
        int pageCount;

        await using (SqliteConnection conn = new(builder.ToString()))
        {
            await conn.OpenAsync();

            // Insert enough companies rows so the companies table spans multiple dedicated leaf pages
            // well separated from page 1 (sqlite_master) and schema_migrations.
            string paddedPayload = new('X', 300);
            for (int i = 0; i < 60; i++)
            {
                string cid = Guid.NewGuid().ToString("D").ToLowerInvariant();
                await using SqliteCommand ins = conn.CreateCommand();
                ins.CommandText = """
                    INSERT INTO companies (company_id, company_name, database_path, created_at, updated_at, is_active, provisioning_state)
                    VALUES (@Id, @Name, 'Companies/' || @Id || '/company.db', @Ts, @Ts, 0, 'Provisioning');
                    UPDATE companies SET provisioning_state = 'Ready', is_active = 1 WHERE company_id = @Id;
                    """;
                ins.Parameters.AddWithValue("@Id", cid);
                ins.Parameters.AddWithValue("@Name", $"Bulk Co {i:D3} {paddedPayload}");
                ins.Parameters.AddWithValue("@Ts", ValidTimestampUtc);
                await ins.ExecuteNonQueryAsync();
            }

            await using (SqliteCommand modeCmd = conn.CreateCommand())
            {
                modeCmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE); PRAGMA journal_mode = DELETE;";
                await modeCmd.ExecuteNonQueryAsync();
            }

            await using (SqliteCommand psCmd = conn.CreateCommand())
            {
                psCmd.CommandText = "PRAGMA page_size;";
                pageSize = Convert.ToInt32(await psCmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
            }

            await using (SqliteCommand pcCmd = conn.CreateCommand())
            {
                pcCmd.CommandText = "PRAGMA page_count;";
                pageCount = Convert.ToInt32(await pcCmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
            }
        }

        SqliteConnection.ClearAllPools();
        Assert.True(pageCount >= 4, $"Expected at least 4 SQLite pages for localized B-tree corruption, got {pageCount}.");

        // Corrupt the B-tree page header of the final page (a companies leaf data page, leaving page 1
        // and schema_migrations completely untouched so InspectRegistrySchemaAsync still passes!).
        byte[] dbBytes = await File.ReadAllBytesAsync(dbPath);
        int lastPageOffset = (pageCount - 1) * pageSize;
        Assert.True(lastPageOffset + 32 <= dbBytes.Length);
        for (int offset = 0; offset < 32; offset++)
        {
            dbBytes[lastPageOffset + offset] = 0xFF;
        }

        await File.WriteAllBytesAsync(dbPath, dbBytes);
    }

    private static async Task InsertWorkspaceOperationRowAsync(
        string registryDbPath,
        string opUuid,
        string? companyId,
        string targetCompanyId,
        string operationType,
        string state,
        string? archiveSha256,
        string? destinationArchivePath,
        string detailsJson)
    {
        SqliteConnection.ClearAllPools();
        SqliteConnectionStringBuilder builder = new()
        {
            DataSource = registryDbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        };
        await using SqliteConnection conn = new(builder.ToString());
        await conn.OpenAsync();

        string? preRestoreRel = state is "LiveBackedUp" or "TargetReplaced" or "RollbackInProgress" or "RegistryCommitted"
            ? $".pre-restore/{opUuid}"
            : null;

        await using SqliteCommand ins = conn.CreateCommand();
        ins.CommandText = """
            INSERT INTO workspace_operations_log (
                operation_uuid,
                company_id,
                target_company_id,
                operation_type,
                state,
                archive_sha256,
                staging_rel_path,
                pre_restore_rel_path,
                destination_archive_path,
                details_json,
                started_at,
                updated_at
            )
            VALUES (
                @OpUuid,
                @CompanyId,
                @TargetCompanyId,
                @OpType,
                'Staged',
                @ArchiveSha,
                '.staging/' || @OpUuid,
                @PreRestoreRel,
                @DestPath,
                @DetailsJson,
                @Ts,
                @Ts
            );
            """;
        ins.Parameters.AddWithValue("@OpUuid", opUuid);
        ins.Parameters.AddWithValue("@CompanyId", (object?)companyId ?? DBNull.Value);
        ins.Parameters.AddWithValue("@TargetCompanyId", targetCompanyId);
        ins.Parameters.AddWithValue("@OpType", operationType);
        ins.Parameters.AddWithValue("@ArchiveSha", (object?)archiveSha256 ?? DBNull.Value);
        ins.Parameters.AddWithValue("@PreRestoreRel", (object?)preRestoreRel ?? DBNull.Value);
        ins.Parameters.AddWithValue("@DestPath", (object?)destinationArchivePath ?? DBNull.Value);
        ins.Parameters.AddWithValue("@DetailsJson", detailsJson);
        ins.Parameters.AddWithValue("@Ts", ValidTimestampUtc);
        await ins.ExecuteNonQueryAsync();

        if (!string.Equals(state, "Staged", StringComparison.Ordinal))
        {
            string[] transitions = (operationType, state) switch
            {
                ("Backup", "ArchiveStaged") => ["ArchiveStaged"],
                ("Restore", "RollbackInProgress") => ["Quiesced", "LiveBackedUp", "RollbackInProgress"],
                _ => throw new InvalidOperationException($"Unsupported test transition {operationType} -> {state}.")
            };

            foreach (string next in transitions)
            {
                await using SqliteCommand upd = conn.CreateCommand();
                upd.CommandText = "UPDATE workspace_operations_log SET state = @Next, updated_at = @Ts WHERE operation_uuid = @OpUuid;";
                upd.Parameters.AddWithValue("@Next", next);
                upd.Parameters.AddWithValue("@Ts", ValidTimestampUtc);
                upd.Parameters.AddWithValue("@OpUuid", opUuid);
                await upd.ExecuteNonQueryAsync();
            }
        }

        await using SqliteCommand ckpt = conn.CreateCommand();
        ckpt.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        await ckpt.ExecuteNonQueryAsync();
        SqliteConnection.ClearAllPools();
    }

    private static async Task<string> ComputeFileSha256Async(string filePath)
    {
        await using FileStream stream = new(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        byte[] hash = await SHA256.HashDataAsync(stream);
        return Convert.ToHexStringLower(hash);
    }

    private static async Task<DirectoryTreeSnapshot> CaptureDirectoryTreeAsync(string rootPath)
    {
        SqliteConnection.ClearAllPools();
        Dictionary<string, string?> entries = new(StringComparer.OrdinalIgnoreCase);

        void Walk(string dir)
        {
            foreach (string path in Directory.EnumerateFileSystemEntries(dir))
            {
                string rel = Path.GetRelativePath(rootPath, path).Replace('\\', '/');
                // Ignore Serilog's own log directory because startup writes structured log entries there.
                if (rel.Equals("Logs", StringComparison.OrdinalIgnoreCase)
                    || rel.StartsWith("Logs/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (Directory.Exists(path))
                {
                    entries[rel] = "<DIR>";
                    Walk(path);
                }
                else
                {
                    entries[rel] = null;
                }
            }
        }

        Walk(rootPath);

        foreach (string rel in entries.Keys.ToArray())
        {
            if (entries[rel] is null)
            {
                string full = Path.Combine(rootPath, rel.Replace('/', Path.DirectorySeparatorChar));
                entries[rel] = await ComputeFileSha256Async(full);
            }
        }

        return new DirectoryTreeSnapshot(rootPath, entries);
    }

    private static async Task AssertDirectoryTreeUnchangedAsync(DirectoryTreeSnapshot before)
    {
        DirectoryTreeSnapshot after = await CaptureDirectoryTreeAsync(before.RootPath);

        foreach ((string rel, string? expectedHash) in before.Entries)
        {
            Assert.True(after.Entries.TryGetValue(rel, out string? actualHash), $"Entry disappeared: {rel}");
            Assert.Equal(expectedHash, actualHash);
        }

        foreach (string actualRel in after.Entries.Keys)
        {
            if (before.Entries.ContainsKey(actualRel))
            {
                continue;
            }

            // SQLite opening an existing WAL-mode registry.db in ReadOnly mode may create an empty
            // 0-byte registry.db-wal and registry.db-shm reader index; verify strictly 0 WAL bytes written.
            if (string.Equals(actualRel, "registry.db-wal", StringComparison.OrdinalIgnoreCase))
            {
                string walFullPath = Path.Combine(before.RootPath, "registry.db-wal");
                Assert.Equal(0L, new FileInfo(walFullPath).Length);
                continue;
            }

            if (string.Equals(actualRel, "registry.db-shm", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Assert.Fail($"Unexpected filesystem entry created during fail-closed startup: '{actualRel}'.");
        }
    }

    private sealed record DirectoryTreeSnapshot(string RootPath, Dictionary<string, string?> Entries);

    private sealed class SpyWorkspaceLock : IWorkspaceLock
    {
        private readonly IWorkspaceLock _inner;

        public SpyWorkspaceLock(IWorkspaceLock inner)
        {
            _inner = inner;
        }

        public IWorkspaceLockHandle? LastHandle { get; private set; }

        public async Task<IWorkspaceLockHandle> AcquireAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            IWorkspaceLockHandle handle = await _inner.AcquireAsync(timeout, cancellationToken).ConfigureAwait(false);
            LastHandle = handle;
            return handle;
        }

        public bool OwnsActiveHandle(IWorkspaceLockHandle handle) => _inner.OwnsActiveHandle(handle);
    }

    private sealed class DesktopTestHarness : IDisposable
    {
        private readonly Logger _serilogLogger;

        public DesktopTestHarness(TimeSpan? startupLockTimeout = null)
        {
            RootDir = Path.Combine(Path.GetTempPath(), $"ld_p95_st_{Guid.NewGuid():N}");
            WorkspaceRoot = Path.Combine(RootDir, "Workspace");
            ExternalRoot = Path.Combine(RootDir, "External");
            Directory.CreateDirectory(WorkspaceRoot);
            Directory.CreateDirectory(ExternalRoot);

            StartupLockTimeout = startupLockTimeout ?? DesktopStartupCoordinator.DefaultStartupLockTimeout;
            Options = new SqliteWorkspaceOptions(WorkspaceRoot);
            _serilogLogger = LoggingConfiguration.CreateLogger(Options);

            Provider = new ServiceCollection()
                .AddLedgerDeskDesktop(Options, _serilogLogger, StartupLockTimeout)
                .BuildServiceProvider(new ServiceProviderOptions
                {
                    ValidateScopes = true,
                    ValidateOnBuild = true
                });
        }

        public string RootDir { get; }

        public string WorkspaceRoot { get; }

        public string ExternalRoot { get; }

        public TimeSpan StartupLockTimeout { get; }

        public SqliteWorkspaceOptions Options { get; }

        public ServiceProvider Provider { get; }

        public async Task InitializeRegistryAsync()
        {
            ISchemaMigrationRunner runner = Provider.GetRequiredService<ISchemaMigrationRunner>();
            await runner.MigrateRegistryAsync();
        }

        public async Task InitializeRegistryAndCompanyAsync(string companyId, string companyName)
        {
            ISchemaMigrationRunner runner = Provider.GetRequiredService<ISchemaMigrationRunner>();
            await runner.MigrateRegistryAsync();
            await runner.MigrateCompanyAsync(companyId);

            await ExecuteRawSqliteNonQueryAsync(
                Options.RegistryDatabasePath,
                $"INSERT INTO companies (company_id, company_name, database_path, created_at, updated_at, is_active, provisioning_state) " +
                $"VALUES ('{companyId}', '{companyName}', 'Companies/{companyId}/company.db', '{ValidTimestampUtc}', '{ValidTimestampUtc}', 0, 'Provisioning'); " +
                $"UPDATE companies SET provisioning_state = 'Ready', is_active = 1 WHERE company_id = '{companyId}';");
        }

        public void Dispose()
        {
            Provider.Dispose();
            SqliteConnection.ClearAllPools();
            _serilogLogger.Dispose();

            if (Directory.Exists(RootDir))
            {
                try
                {
                    Directory.Delete(RootDir, recursive: true);
                }
                catch (IOException)
                {
                    // Best-effort temp cleanup.
                }
            }
        }
    }
}

