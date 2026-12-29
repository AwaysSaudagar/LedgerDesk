using System.Diagnostics;
using System.Globalization;
using System.Text;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Persistence.Backup;
using LedgerDesk.Persistence.Concurrency;
using LedgerDesk.Persistence.Migrations;
using LedgerDesk.Persistence.Security;
using LedgerDesk.Persistence.Transactions;
using Microsoft.Data.Sqlite;
using Xunit;
using BackupRestoreTestHarness = LedgerDesk.Integration.Tests.Persistence.WorkspaceBackupAndRestoreTests.BackupRestoreTestHarness;

namespace LedgerDesk.Integration.Tests.Persistence;

public sealed class WorkspaceRecoveryFaultInjectionTests
{
    private const string CompanyIdAlpha = "3fa85f64-5717-4562-b3fc-2c963f66afa6";
    private const string CompanyIdBeta = "9b1deb4d-3b7d-4bad-9bdd-2b0d7b3dcb6d";
    private const int HrErrorDiskFull = unchecked((int)0x80070070);

    [Fact]
    public async Task BKP_FI_01_CrashAfterStaged_RecoveryDeletesStagingMarksRolledBackAndLeavesLiveUntouched()
    {
        using BackupRestoreTestHarness harness = new();
        await harness.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "Original Live Co");
        await harness.SeedCompanyDomainDataAsync(CompanyIdAlpha, "Original Live Co", "ACC-ORIG", "Party Orig");

        string archivePath = Path.Combine(harness.ExternalRoot, "fi01.abak");
        await harness.BackupService.CreateBackupAsync(CompanyIdAlpha, archivePath);
        await harness.UpdateCompanyDisplayNameInLiveAndRegistryAsync(CompanyIdAlpha, "Current Live Co", "Party Current");

        string? crashedOpUuid = null;
        WorkspaceRestoreService crashingRestore = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            harness.MigrationRunner,
            archiveLimits: null,
            faultHook: (stage, opUuid, _, _, _) =>
            {
                if (stage == RestoreFaultStage.AfterStaged)
                {
                    crashedOpUuid = opUuid;
                    throw new BackupSimulatedCrashException(nameof(RestoreFaultStage.AfterStaged));
                }
            });

        await Assert.ThrowsAsync<BackupSimulatedCrashException>(
            () => crashingRestore.RestoreBackupAsync(archivePath, CompanyIdAlpha));

        Assert.NotNull(crashedOpUuid);
        Assert.True(Directory.Exists(harness.Options.PathGuard.GetStagingOperationDirectory(crashedOpUuid!)));

        WorkspaceRecoverySummary summary = await harness.RecoveryService.RecoverWorkspaceAsync();
        Assert.True(summary.RegistryWasInitialized);
        WorkspaceRecoveryItemResult item = Assert.Single(summary.Items);
        Assert.Equal(crashedOpUuid, item.OperationUuid);
        Assert.Equal(WorkspaceOperationState.Staged, item.InitialState);
        Assert.Equal(WorkspaceOperationState.RolledBack, item.FinalState);
        Assert.Equal(WorkspaceRecoveryOutcome.RolledBack, item.Outcome);

        Assert.False(Directory.Exists(harness.Options.PathGuard.GetStagingOperationDirectory(crashedOpUuid!)));
        Assert.Equal("Current Live Co", await harness.ReadCompanyLegalNameAsync(CompanyIdAlpha));
        Assert.Equal("Current Live Co", await harness.ReadRegistryCompanyNameAsync(CompanyIdAlpha));
    }

    [Fact]
    public async Task BKP_FI_02_CrashAfterLiveBackedUp_RecoveryRestoresPreRestoreAndMarksRolledBack()
    {
        using BackupRestoreTestHarness harness = new();
        await harness.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "Backup Snapshot Co");
        await harness.SeedCompanyDomainDataAsync(CompanyIdAlpha, "Backup Snapshot Co", "ACC-SNAP", "Party Snap");

        string archivePath = Path.Combine(harness.ExternalRoot, "fi02.abak");
        await harness.BackupService.CreateBackupAsync(CompanyIdAlpha, archivePath);
        await harness.UpdateCompanyDisplayNameInLiveAndRegistryAsync(CompanyIdAlpha, "Live Before Crash", "Party Live");

        string? crashedOpUuid = null;
        WorkspaceRestoreService crashingRestore = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            harness.MigrationRunner,
            archiveLimits: null,
            faultHook: (stage, opUuid, _, _, _) =>
            {
                if (stage == RestoreFaultStage.AfterLiveBackedUp)
                {
                    crashedOpUuid = opUuid;
                    throw new BackupSimulatedCrashException(nameof(RestoreFaultStage.AfterLiveBackedUp));
                }
            });

        await Assert.ThrowsAsync<BackupSimulatedCrashException>(
            () => crashingRestore.RestoreBackupAsync(archivePath, CompanyIdAlpha));

        Assert.NotNull(crashedOpUuid);
        Assert.False(File.Exists(harness.Options.PathGuard.GetCompanyDatabasePath(CompanyIdAlpha)));
        Assert.True(Directory.Exists(harness.Options.PathGuard.GetPreRestoreOperationDirectory(crashedOpUuid!)));

        WorkspaceRecoverySummary summary = await harness.RecoveryService.RecoverWorkspaceAsync();
        WorkspaceRecoveryItemResult item = Assert.Single(summary.Items);
        Assert.Equal(WorkspaceOperationState.LiveBackedUp, item.InitialState);
        Assert.Equal(WorkspaceOperationState.RolledBack, item.FinalState);
        Assert.Equal(WorkspaceRecoveryOutcome.RolledBack, item.Outcome);

        Assert.Equal("Live Before Crash", await harness.ReadCompanyLegalNameAsync(CompanyIdAlpha));
        Assert.Equal("Live Before Crash", await harness.ReadRegistryCompanyNameAsync(CompanyIdAlpha));
        Assert.False(Directory.Exists(harness.Options.PathGuard.GetPreRestoreOperationDirectory(crashedOpUuid!)));
        Assert.False(Directory.Exists(harness.Options.PathGuard.GetStagingOperationDirectory(crashedOpUuid!)));
    }

    [Fact]
    public async Task BKP_FI_03_CrashAfterTargetReplaced_RecoveryRollsBackPreRestoreAndAgreesWithRegistry()
    {
        using BackupRestoreTestHarness harness = new();
        await harness.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "Archived Co");
        await harness.SeedCompanyDomainDataAsync(CompanyIdAlpha, "Archived Co", "ACC-ARC", "Party Arc");

        string archivePath = Path.Combine(harness.ExternalRoot, "fi03.abak");
        await harness.BackupService.CreateBackupAsync(CompanyIdAlpha, archivePath);
        await harness.UpdateCompanyDisplayNameInLiveAndRegistryAsync(CompanyIdAlpha, "PreRestore Live Co", "Party Pre");

        string? crashedOpUuid = null;
        WorkspaceRestoreService crashingRestore = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            harness.MigrationRunner,
            archiveLimits: null,
            faultHook: (stage, opUuid, _, _, _) =>
            {
                if (stage == RestoreFaultStage.AfterTargetReplaced)
                {
                    crashedOpUuid = opUuid;
                    throw new BackupSimulatedCrashException(nameof(RestoreFaultStage.AfterTargetReplaced));
                }
            });

        await Assert.ThrowsAsync<BackupSimulatedCrashException>(
            () => crashingRestore.RestoreBackupAsync(archivePath, CompanyIdAlpha));

        Assert.NotNull(crashedOpUuid);
        // At TargetReplaced, live DB has archived data while registry still has "PreRestore Live Co".
        Assert.Equal("Archived Co", await harness.ReadCompanyLegalNameAsync(CompanyIdAlpha));
        Assert.Equal("PreRestore Live Co", await harness.ReadRegistryCompanyNameAsync(CompanyIdAlpha));

        WorkspaceRecoverySummary summary = await harness.RecoveryService.RecoverWorkspaceAsync();
        WorkspaceRecoveryItemResult item = Assert.Single(summary.Items);
        Assert.Equal(WorkspaceOperationState.TargetReplaced, item.InitialState);
        Assert.Equal(WorkspaceOperationState.RolledBack, item.FinalState);
        Assert.Equal(WorkspaceRecoveryOutcome.RolledBack, item.Outcome);

        // Live DB rolled back to match pre-restore registry state.
        Assert.Equal("PreRestore Live Co", await harness.ReadCompanyLegalNameAsync(CompanyIdAlpha));
        Assert.Equal("PreRestore Live Co", await harness.ReadRegistryCompanyNameAsync(CompanyIdAlpha));
        Assert.False(Directory.Exists(harness.Options.PathGuard.GetPreRestoreOperationDirectory(crashedOpUuid!)));
    }

    [Fact]
    public async Task BKP_FI_04_CrashAfterRegistryCommitted_RecoveryRollsForwardVerifiesAndCleansPreRestore()
    {
        using BackupRestoreTestHarness harness = new();
        await harness.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "Restored Target Co");
        await harness.SeedCompanyDomainDataAsync(CompanyIdAlpha, "Restored Target Co", "ACC-TGT", "Party Tgt");

        string archivePath = Path.Combine(harness.ExternalRoot, "fi04.abak");
        await harness.BackupService.CreateBackupAsync(CompanyIdAlpha, archivePath);
        await harness.UpdateCompanyDisplayNameInLiveAndRegistryAsync(CompanyIdAlpha, "Old Live Co", "Party Old");

        string? crashedOpUuid = null;
        WorkspaceRestoreService crashingRestore = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            harness.MigrationRunner,
            archiveLimits: null,
            faultHook: (stage, opUuid, _, _, _) =>
            {
                if (stage == RestoreFaultStage.AfterRegistryCommittedBeforePostChecks)
                {
                    crashedOpUuid = opUuid;
                    throw new BackupSimulatedCrashException(nameof(RestoreFaultStage.AfterRegistryCommittedBeforePostChecks));
                }
            });

        await Assert.ThrowsAsync<BackupSimulatedCrashException>(
            () => crashingRestore.RestoreBackupAsync(archivePath, CompanyIdAlpha));

        Assert.NotNull(crashedOpUuid);
        Assert.True(Directory.Exists(harness.Options.PathGuard.GetPreRestoreOperationDirectory(crashedOpUuid!)));

        WorkspaceRecoverySummary summary = await harness.RecoveryService.RecoverWorkspaceAsync();
        WorkspaceRecoveryItemResult item = Assert.Single(summary.Items);
        Assert.Equal(WorkspaceOperationState.RegistryCommitted, item.InitialState);
        Assert.Equal(WorkspaceOperationState.Completed, item.FinalState);
        Assert.Equal(WorkspaceRecoveryOutcome.CompletedForwardCleanup, item.Outcome);

        Assert.Equal("Restored Target Co", await harness.ReadCompanyLegalNameAsync(CompanyIdAlpha));
        Assert.Equal("Restored Target Co", await harness.ReadRegistryCompanyNameAsync(CompanyIdAlpha));
        Assert.False(Directory.Exists(harness.Options.PathGuard.GetPreRestoreOperationDirectory(crashedOpUuid!)));
        Assert.False(Directory.Exists(harness.Options.PathGuard.GetStagingOperationDirectory(crashedOpUuid!)));
    }

    [Fact]
    public async Task BKP_FI_05_ExternalLockOnLiveWal_AbortsRestoreAtQuiescedWithoutMovingFiles()
    {
        using BackupRestoreTestHarness harness = new();
        await harness.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "Archived Wal Co");
        await harness.SeedCompanyDomainDataAsync(CompanyIdAlpha, "Archived Wal Co", "ACC-WAL", "Party Wal");

        string archivePath = Path.Combine(harness.ExternalRoot, "fi05.abak");
        await harness.BackupService.CreateBackupAsync(CompanyIdAlpha, archivePath);
        await harness.UpdateCompanyDisplayNameInLiveAndRegistryAsync(CompanyIdAlpha, "Live Locked Co", "Party Locked");

        string liveDbPath = harness.Options.PathGuard.GetCompanyDatabasePath(CompanyIdAlpha);
        string liveWalPath = liveDbPath + "-wal";
        FileStream? walLocker = null;
        string? observedOpUuid = null;

        try
        {
            WorkspaceRestoreService lockedRestore = new(
                harness.Options,
                harness.ConnectionFactory,
                harness.WorkspaceLock,
                harness.MigrationRunner,
                archiveLimits: null,
                faultHook: (stage, opUuid, _, _, _) =>
                {
                    if (stage == RestoreFaultStage.AfterQuiescedBeforeHandleProbe)
                    {
                        observedOpUuid = opUuid;
                        // Hold an exclusive OS handle on live company.db-wal right before the handle probe.
                        walLocker = new FileStream(liveWalPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    }
                });

            WorkspaceRestoreException ex = await Assert.ThrowsAsync<WorkspaceRestoreException>(
                () => lockedRestore.RestoreBackupAsync(archivePath, CompanyIdAlpha));
            Assert.Equal("RESTORE_LIVE_FILE_LOCKED", ex.FailureCode);
        }
        finally
        {
            walLocker?.Dispose();
        }

        Assert.NotNull(observedOpUuid);
        WorkspaceOperationRecord? op = await harness.ReadOperationAsync(observedOpUuid!);
        Assert.NotNull(op);
        Assert.Equal(WorkspaceOperationState.Failed, op!.State);
        Assert.True(File.Exists(liveDbPath));
        Assert.Equal("Live Locked Co", await harness.ReadCompanyLegalNameAsync(CompanyIdAlpha));
        Assert.False(Directory.Exists(harness.Options.PathGuard.GetPreRestoreOperationDirectory(observedOpUuid!)));
    }

    [Fact]
    public async Task BKP_FI_08_CrashDuringRollbackInProgress_SecondRecoveryResumesIdempotentlyToRolledBack()
    {
        using BackupRestoreTestHarness harness = new();
        await harness.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "FI08 Archive Co");
        await harness.SeedCompanyDomainDataAsync(CompanyIdAlpha, "FI08 Archive Co", "ACC-08", "Party 08");

        string archivePath = Path.Combine(harness.ExternalRoot, "fi08.abak");
        await harness.BackupService.CreateBackupAsync(CompanyIdAlpha, archivePath);
        await harness.UpdateCompanyDisplayNameInLiveAndRegistryAsync(CompanyIdAlpha, "FI08 Live Co", "Party Live 08");

        string? crashedOpUuid = null;
        WorkspaceRestoreService crashingRestore = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            harness.MigrationRunner,
            archiveLimits: null,
            faultHook: (stage, opUuid, _, _, _) =>
            {
                if (stage == RestoreFaultStage.AfterTargetReplaced)
                {
                    crashedOpUuid = opUuid;
                    throw new BackupSimulatedCrashException(nameof(RestoreFaultStage.AfterTargetReplaced));
                }
            });

        await Assert.ThrowsAsync<BackupSimulatedCrashException>(
            () => crashingRestore.RestoreBackupAsync(archivePath, CompanyIdAlpha));

        // First recovery enters RollbackInProgress and crashes before completing!
        WorkspaceRecoveryService crashingRecovery = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            harness.MigrationRunner,
            archiveLimits: null,
            faultHook: (stage, _, _) =>
            {
                if (stage == RecoveryFaultStage.DuringRestoreRollbackBeforeComplete)
                {
                    throw new BackupSimulatedCrashException(nameof(RecoveryFaultStage.DuringRestoreRollbackBeforeComplete));
                }
            });

        await Assert.ThrowsAsync<BackupSimulatedCrashException>(
            () => crashingRecovery.RecoverWorkspaceAsync());

        WorkspaceOperationRecord? midOp = await harness.ReadOperationAsync(crashedOpUuid!);
        Assert.NotNull(midOp);
        Assert.Equal(WorkspaceOperationState.RollbackInProgress, midOp!.State);

        // Second recovery cleanly resumes from RollbackInProgress -> RolledBack.
        WorkspaceRecoverySummary summary = await harness.RecoveryService.RecoverWorkspaceAsync();
        WorkspaceRecoveryItemResult item = Assert.Single(summary.Items);
        Assert.Equal(WorkspaceOperationState.RollbackInProgress, item.InitialState);
        Assert.Equal(WorkspaceOperationState.RolledBack, item.FinalState);
        Assert.Equal(WorkspaceRecoveryOutcome.RolledBack, item.Outcome);

        Assert.Equal("FI08 Live Co", await harness.ReadCompanyLegalNameAsync(CompanyIdAlpha));
        Assert.False(Directory.Exists(harness.Options.PathGuard.GetPreRestoreOperationDirectory(crashedOpUuid!)));
    }

    [Fact]
    public async Task BKP_FI_09_LockedPreRestoreDirectory_DefersCleanupRetryThenCompletesOnceUnlocked()
    {
        using BackupRestoreTestHarness harness = new();
        await harness.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "FI09 Target Co");
        await harness.SeedCompanyDomainDataAsync(CompanyIdAlpha, "FI09 Target Co", "ACC-09", "Party 09");

        string archivePath = Path.Combine(harness.ExternalRoot, "fi09.abak");
        await harness.BackupService.CreateBackupAsync(CompanyIdAlpha, archivePath);
        await harness.UpdateCompanyDisplayNameInLiveAndRegistryAsync(CompanyIdAlpha, "FI09 Old Co", "Party Old 09");

        string? crashedOpUuid = null;
        WorkspaceRestoreService crashingRestore = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            harness.MigrationRunner,
            archiveLimits: null,
            faultHook: (stage, opUuid, _, _, _) =>
            {
                if (stage == RestoreFaultStage.AfterRegistryCommittedBeforePostChecks)
                {
                    crashedOpUuid = opUuid;
                    throw new BackupSimulatedCrashException(nameof(RestoreFaultStage.AfterRegistryCommittedBeforePostChecks));
                }
            });

        await Assert.ThrowsAsync<BackupSimulatedCrashException>(
            () => crashingRestore.RestoreBackupAsync(archivePath, CompanyIdAlpha));

        string preRestoreDir = harness.Options.PathGuard.GetPreRestoreOperationDirectory(crashedOpUuid!);
        string lockFilePath = Path.Combine(preRestoreDir, "company.db");

        // Hold an exclusive handle inside .pre-restore/<op_uuid>/ so cleanup cannot delete it.
        using (FileStream hold = new(lockFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            WorkspaceRecoverySummary deferred = await harness.RecoveryService.RecoverWorkspaceAsync();
            WorkspaceRecoveryItemResult deferredItem = Assert.Single(deferred.Items);
            Assert.Equal(WorkspaceOperationState.RegistryCommitted, deferredItem.InitialState);
            Assert.Equal(WorkspaceOperationState.RegistryCommitted, deferredItem.FinalState);
            Assert.Equal(WorkspaceRecoveryOutcome.DeferredCleanupRetryRequired, deferredItem.Outcome);
            Assert.Single(deferred.DeferredOperationUuids);
            Assert.Equal("FI09 Target Co", await harness.ReadCompanyLegalNameAsync(CompanyIdAlpha));
        }

        // Release lock and re-run recovery -> cleans .pre-restore and finishes Completed!
        WorkspaceRecoverySummary completed = await harness.RecoveryService.RecoverWorkspaceAsync();
        WorkspaceRecoveryItemResult completedItem = Assert.Single(completed.Items);
        Assert.Equal(WorkspaceOperationState.RegistryCommitted, completedItem.InitialState);
        Assert.Equal(WorkspaceOperationState.Completed, completedItem.FinalState);
        Assert.Equal(WorkspaceRecoveryOutcome.CompletedForwardCleanup, completedItem.Outcome);
        Assert.False(Directory.Exists(preRestoreDir));
    }

    [Fact]
    public async Task BKP_FI_10_CorruptPostCommitTargetOrMissingPreRestore_EscalatesToManualRecoveryRequired()
    {
        // Case A: Target company.db corrupted after RegistryCommitted -> preserves .pre-restore and escalates!
        using (BackupRestoreTestHarness harnessA = new())
        {
            await harnessA.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "FI10A Target Co");
            await harnessA.SeedCompanyDomainDataAsync(CompanyIdAlpha, "FI10A Target Co", "ACC-10A", "Party 10A");

            string archivePath = Path.Combine(harnessA.ExternalRoot, "fi10a.abak");
            await harnessA.BackupService.CreateBackupAsync(CompanyIdAlpha, archivePath);
            await harnessA.UpdateCompanyDisplayNameInLiveAndRegistryAsync(CompanyIdAlpha, "FI10A Old Co", "Party Old");

            string? opUuid = null;
            WorkspaceRestoreService crashingRestore = new(
                harnessA.Options,
                harnessA.ConnectionFactory,
                harnessA.WorkspaceLock,
                harnessA.MigrationRunner,
                archiveLimits: null,
                faultHook: (stage, id, _, _, _) =>
                {
                    if (stage == RestoreFaultStage.AfterRegistryCommittedBeforePostChecks)
                    {
                        opUuid = id;
                        throw new BackupSimulatedCrashException("FI10A");
                    }
                });

            await Assert.ThrowsAsync<BackupSimulatedCrashException>(
                () => crashingRestore.RestoreBackupAsync(archivePath, CompanyIdAlpha));

            // Corrupt the live target company.db before recovery runs.
            SqliteConnection.ClearAllPools();
            await File.WriteAllBytesAsync(
                harnessA.Options.PathGuard.GetCompanyDatabasePath(CompanyIdAlpha),
                Encoding.UTF8.GetBytes("CORRUPT-POST-COMMIT-TARGET"));

            WorkspaceRecoverySummary summary = await harnessA.RecoveryService.RecoverWorkspaceAsync();
            WorkspaceRecoveryItemResult item = Assert.Single(summary.Items);
            Assert.Equal(WorkspaceOperationState.ManualRecoveryRequired, item.FinalState);
            Assert.Equal(WorkspaceRecoveryOutcome.ManualRecoveryRequired, item.Outcome);
            Assert.Single(summary.ManualRecoveryRequiredCompanyIds);
            Assert.Equal(CompanyIdAlpha, summary.ManualRecoveryRequiredCompanyIds[0]);

            // CRITICAL: .pre-restore MUST be preserved intact!
            string preRestoreDb = Path.Combine(
                harnessA.Options.PathGuard.GetPreRestoreOperationDirectory(opUuid!),
                WorkspacePathGuard.CompanyDatabaseFileName);
            Assert.True(File.Exists(preRestoreDb));
        }

        // Case B: Missing .pre-restore during RollbackInProgress -> escalates to ManualRecoveryRequired!
        using (BackupRestoreTestHarness harnessB = new())
        {
            await harnessB.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "FI10B Target Co");
            await harnessB.SeedCompanyDomainDataAsync(CompanyIdAlpha, "FI10B Target Co", "ACC-10B", "Party 10B");

            string archivePath = Path.Combine(harnessB.ExternalRoot, "fi10b.abak");
            await harnessB.BackupService.CreateBackupAsync(CompanyIdAlpha, archivePath);

            string? opUuid = null;
            WorkspaceRestoreService crashingRestore = new(
                harnessB.Options,
                harnessB.ConnectionFactory,
                harnessB.WorkspaceLock,
                harnessB.MigrationRunner,
                archiveLimits: null,
                faultHook: (stage, id, _, _, _) =>
                {
                    if (stage == RestoreFaultStage.AfterLiveBackedUp)
                    {
                        opUuid = id;
                        throw new BackupSimulatedCrashException("FI10B");
                    }
                });

            await Assert.ThrowsAsync<BackupSimulatedCrashException>(
                () => crashingRestore.RestoreBackupAsync(archivePath, CompanyIdAlpha));

            // Delete .pre-restore to simulate missing rollback backup.
            Directory.Delete(harnessB.Options.PathGuard.GetPreRestoreOperationDirectory(opUuid!), recursive: true);

            WorkspaceRecoverySummary summary = await harnessB.RecoveryService.RecoverWorkspaceAsync();
            WorkspaceRecoveryItemResult item = Assert.Single(summary.Items);
            Assert.Equal(WorkspaceOperationState.ManualRecoveryRequired, item.FinalState);
            Assert.Equal(WorkspaceRecoveryOutcome.ManualRecoveryRequired, item.Outcome);
            Assert.Contains(CompanyIdAlpha, summary.ManualRecoveryRequiredCompanyIds);
        }
    }

    [Fact]
    public async Task BKP_FI_13_And_15_BackupCrashAfterValidPublishBeforeCompleted_RecoversToCompletedAndIsIdempotent()
    {
        using BackupRestoreTestHarness harness = new();
        await harness.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "FI13 Co");
        await harness.SeedCompanyDomainDataAsync(CompanyIdAlpha, "FI13 Co", "ACC-13", "Party 13");

        // Subcase 1: Crash in ArchiveStaged after valid final .abak published and .staging removed.
        string dest1 = Path.Combine(harness.ExternalRoot, "fi13_archive_staged.abak");
        string? op1 = null;
        WorkspaceBackupService crashAfterPublish = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            archiveLimits: null,
            faultHook: (stage, id, _, _) =>
            {
                if (stage == BackupFaultStage.AfterFinalArchivePublishedBeforeCompleted)
                {
                    op1 = id;
                    throw new BackupSimulatedCrashException("FI13-ArchiveStaged");
                }
            });

        await Assert.ThrowsAsync<BackupSimulatedCrashException>(
            () => crashAfterPublish.CreateBackupAsync(CompanyIdAlpha, dest1));
        Assert.NotNull(op1);
        Assert.True(File.Exists(dest1));
        string shaBefore = await BackupArchivePackage.ComputeFileSha256Async(dest1, CancellationToken.None);

        WorkspaceRecoverySummary rec1 = await harness.RecoveryService.RecoverWorkspaceAsync();
        WorkspaceRecoveryItemResult item1 = Assert.Single(rec1.Items);
        Assert.Equal(op1, item1.OperationUuid);
        Assert.Equal(WorkspaceOperationState.ArchiveStaged, item1.InitialState);
        Assert.Equal(WorkspaceOperationState.Completed, item1.FinalState);
        Assert.Equal(WorkspaceRecoveryOutcome.CompletedFromRecoveredArchive, item1.Outcome);
        Assert.True(File.Exists(dest1));
        Assert.Equal(shaBefore, await BackupArchivePackage.ComputeFileSha256Async(dest1, CancellationToken.None));

        // BKP-FI-15: Repeated RecoverWorkspaceAsync is a strict idempotent no-op!
        WorkspaceRecoverySummary repeat1 = await harness.RecoveryService.RecoverWorkspaceAsync();
        Assert.Empty(repeat1.Items);
        Assert.Equal(shaBefore, await BackupArchivePackage.ComputeFileSha256Async(dest1, CancellationToken.None));

        // Subcase 2: Crash while journal is STILL in Staged (archive_sha256 IS NULL) yet valid final .abak exists at destination.
        string dest2 = Path.Combine(harness.ExternalRoot, "fi13_staged_only.abak");
        File.Copy(dest1, dest2);
        string op2 = Guid.NewGuid().ToString("D").ToLowerInvariant();
        await using (SqliteConnection reg = await harness.ConnectionFactory.OpenExistingRegistryWriteConnectionAsync())
        {
            await WorkspaceOperationsJournal.InsertStagedOperationAsync(
                reg,
                new WorkspaceOperationRecord
                {
                    OperationUuid = op2,
                    CompanyId = CompanyIdAlpha,
                    TargetCompanyId = CompanyIdAlpha,
                    OperationType = WorkspaceOperationType.Backup,
                    State = WorkspaceOperationState.Staged,
                    ArchiveSha256 = null,
                    StagingRelPath = $".staging/{op2}",
                    DestinationArchivePath = dest2,
                    DetailsJson = WorkspaceOperationsJournal.SerializeDetails(new WorkspaceOperationDetails { IsSameVolume = true }),
                    StartedAtUtc = DateTimeOffset.UtcNow,
                    UpdatedAtUtc = DateTimeOffset.UtcNow
                },
                CancellationToken.None);
        }

        WorkspaceRecoverySummary rec2 = await harness.RecoveryService.RecoverWorkspaceAsync();
        WorkspaceRecoveryItemResult item2 = Assert.Single(rec2.Items);
        Assert.Equal(op2, item2.OperationUuid);
        Assert.Equal(WorkspaceOperationState.Staged, item2.InitialState);
        Assert.Equal(WorkspaceOperationState.Completed, item2.FinalState);
        Assert.Equal(WorkspaceRecoveryOutcome.CompletedFromRecoveredArchive, item2.Outcome);
        Assert.True(File.Exists(dest2));
    }

    [Fact]
    public async Task BKP_FI_14_BackupCrashWithCorruptOrMismatchedDestinationArchive_QuarantinesAndMarksFailed()
    {
        using BackupRestoreTestHarness harness = new();
        await harness.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "FI14 Co");
        await harness.SeedCompanyDomainDataAsync(CompanyIdAlpha, "FI14 Co", "ACC-14", "Party 14");

        string dest = Path.Combine(harness.ExternalRoot, "fi14_corrupt.abak");
        string? opUuid = null;
        WorkspaceBackupService crashAfterPublish = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            archiveLimits: null,
            faultHook: (stage, id, _, _) =>
            {
                if (stage == BackupFaultStage.AfterFinalArchivePublishedBeforeCompleted)
                {
                    opUuid = id;
                    throw new BackupSimulatedCrashException("FI14");
                }
            });

        await Assert.ThrowsAsync<BackupSimulatedCrashException>(
            () => crashAfterPublish.CreateBackupAsync(CompanyIdAlpha, dest));

        // Truncate/corrupt the published archive at destination.
        byte[] orig = await File.ReadAllBytesAsync(dest);
        await File.WriteAllBytesAsync(dest, orig[..(orig.Length / 2)]);

        WorkspaceRecoverySummary summary = await harness.RecoveryService.RecoverWorkspaceAsync();
        WorkspaceRecoveryItemResult item = Assert.Single(summary.Items);
        Assert.Equal(opUuid, item.OperationUuid);
        Assert.Equal(WorkspaceOperationState.Failed, item.FinalState);
        Assert.Equal(WorkspaceRecoveryOutcome.FailedQuarantined, item.Outcome);
        Assert.False(File.Exists(dest));
        Assert.NotNull(item.QuarantinePath);
        Assert.True(File.Exists(item.QuarantinePath));
        string quarantineDir = Path.Combine(harness.WorkspaceRoot, WorkspacePathGuard.QuarantineFolderName);
        Assert.StartsWith(quarantineDir, item.QuarantinePath!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task T_P94_06B_RuntimeDiskFullHandling_NonDestructiveAcrossBackupRestoreAndRecovery()
    {
        using BackupRestoreTestHarness harness = new();
        await harness.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "DiskFull Co");
        await harness.SeedCompanyDomainDataAsync(CompanyIdAlpha, "DiskFull Co", "ACC-DF", "Party DF");

        // 1. Runtime ERROR_DISK_FULL during cross-volume .part copy -> clean Failed, no leftover .part/.staging.
        string crossDest = Path.Combine(harness.ExternalRoot, "df_cross.abak");
        string? dfBackupOp = null;
        WorkspaceBackupService diskFullBackup = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            archiveLimits: null,
            isCrossVolumeProvider: _ => true,
            faultHook: (stage, id, _, _) =>
            {
                if (stage == BackupFaultStage.DuringCrossVolumePartCopy)
                {
                    dfBackupOp = id;
                    throw CreateDiskFullException();
                }
            });

        WorkspaceBackupException bEx = await Assert.ThrowsAsync<WorkspaceBackupException>(
            () => diskFullBackup.CreateBackupAsync(CompanyIdAlpha, crossDest));
        Assert.Equal("BACKUP_DISK_FULL", bEx.FailureCode);
        Assert.False(File.Exists(crossDest));
        Assert.False(Directory.Exists(harness.Options.PathGuard.GetStagingOperationDirectory(dfBackupOp!)));
        WorkspaceOperationRecord? bRow = await harness.ReadOperationAsync(dfBackupOp!);
        Assert.Equal(WorkspaceOperationState.Failed, bRow!.State);

        // 2. Runtime ERROR_DISK_FULL during post-RegistryCommitted forward migration (v1 -> v2) ->
        //    MUST preserve .pre-restore, stay RegistryCommitted, and allow later recovery completion!
        IReadOnlyList<MigrationScriptDefinition> fullManifest = MigrationScriptDefinition.LoadBuiltInManifest(DatabaseKind.Company);
        SqliteMigrationRunner v1Runner = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            registryManifest: null,
            companyManifest: [fullManifest[0]],
            faultHook: null);
        await v1Runner.MigrateCompanyAsync(CompanyIdBeta);
        await harness.InsertRegistryCompanyRowAsync(CompanyIdBeta, "V1 DiskFull Co");
        await harness.SeedCompanyDomainDataAsync(CompanyIdBeta, "V1 DiskFull Co", "ACC-V1DF", "Party V1DF");

        string v1Archive = Path.Combine(harness.ExternalRoot, "v1_df.abak");
        await harness.BackupService.CreateBackupAsync(CompanyIdBeta, v1Archive);

        string? dfRestoreOp = null;
        WorkspaceRestoreService diskFullMigrationRestore = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            harness.MigrationRunner,
            archiveLimits: null,
            faultHook: (stage, id, _, _, _) =>
            {
                if (stage == RestoreFaultStage.BeforePostCommitForwardMigration)
                {
                    dfRestoreOp = id;
                    throw CreateDiskFullException();
                }
            });

        WorkspaceRestoreException rEx = await Assert.ThrowsAsync<WorkspaceRestoreException>(
            () => diskFullMigrationRestore.RestoreBackupAsync(v1Archive, CompanyIdBeta));
        Assert.Equal("POST_COMMIT_MIGRATION_DISK_FULL", rEx.FailureCode);
        Assert.True(Directory.Exists(harness.Options.PathGuard.GetPreRestoreOperationDirectory(dfRestoreOp!)));
        WorkspaceOperationRecord? rRow = await harness.ReadOperationAsync(dfRestoreOp!);
        Assert.Equal(WorkspaceOperationState.RegistryCommitted, rRow!.State);

        // Once disk space recovers, startup recovery completes forward migration & cleanup!
        WorkspaceRecoverySummary postDfRecovery = await harness.RecoveryService.RecoverWorkspaceAsync();
        WorkspaceRecoveryItemResult postDfItem = Assert.Single(postDfRecovery.Items);
        Assert.Equal(dfRestoreOp, postDfItem.OperationUuid);
        Assert.Equal(WorkspaceOperationState.Completed, postDfItem.FinalState);
        Assert.Equal(fullManifest.Count, (await harness.MigrationRunner.InspectCompanySchemaAsync(CompanyIdBeta)).CurrentVersion);

        // 3. Runtime ERROR_DISK_FULL during BKP-13 recovery verification -> NEVER deletes valid .abak, defers safely!
        string dest3 = Path.Combine(harness.ExternalRoot, "df_recovery_verify.abak");
        WorkspaceBackupService crash3 = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            archiveLimits: null,
            faultHook: (stage, _, _, _) =>
            {
                if (stage == BackupFaultStage.AfterFinalArchivePublishedBeforeCompleted)
                {
                    throw new BackupSimulatedCrashException("DF-RecoveryVerify");
                }
            });
        await Assert.ThrowsAsync<BackupSimulatedCrashException>(
            () => crash3.CreateBackupAsync(CompanyIdAlpha, dest3));

        WorkspaceRecoveryService dfRecovery = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            harness.MigrationRunner,
            archiveLimits: null,
            faultHook: (stage, _, _) =>
            {
                if (stage == RecoveryFaultStage.DuringBackupRecoveryVerification)
                {
                    throw CreateDiskFullException();
                }
            });

        WorkspaceRecoverySummary dfRecSummary = await dfRecovery.RecoverWorkspaceAsync();
        WorkspaceRecoveryItemResult dfRecItem = Assert.Single(dfRecSummary.Items);
        Assert.Equal(WorkspaceRecoveryOutcome.DeferredDestinationUnavailable, dfRecItem.Outcome);
        Assert.Equal("RECOVERY_VERIFICATION_DISK_FULL", dfRecItem.DiagnosticCode);
        Assert.True(File.Exists(dest3)); // Original .abak MUST NEVER be deleted!

        // Normal recovery afterward completes cleanly!
        WorkspaceRecoverySummary cleanFinish = await harness.RecoveryService.RecoverWorkspaceAsync();
        Assert.Equal(WorkspaceOperationState.Completed, Assert.Single(cleanFinish.Items).FinalState);
    }

    [Fact]
    public async Task T_P94_19_AbandonedOsMutex_BlocksNormalOperations_AcknowledgesOnIntactRegistry_FailsClosedOnCorruptRegistry()
    {
        // Part A: Registry intact, one company isolated in ManualRecoveryRequired -> recovery acknowledges abandoned lock!
        using (BackupRestoreTestHarness harness = new())
        {
            await harness.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "Healthy Co");
            await harness.InitializeRegistryAndCompanyAsync(CompanyIdBeta, "Damaged Co");
            await harness.SeedCompanyDomainDataAsync(CompanyIdAlpha, "Healthy Co", "ACC-H", "Party H");
            await harness.SeedCompanyDomainDataAsync(CompanyIdBeta, "Damaged Co", "ACC-D", "Party D");

            string betaArchive = Path.Combine(harness.ExternalRoot, "beta_abandoned.abak");
            await harness.BackupService.CreateBackupAsync(CompanyIdBeta, betaArchive);

            // Simulate crashed restore on Beta with corrupt live target so recovery isolates Beta in ManualRecoveryRequired.
            WorkspaceRestoreService crashingBeta = new(
                harness.Options,
                harness.ConnectionFactory,
                harness.WorkspaceLock,
                harness.MigrationRunner,
                archiveLimits: null,
                faultHook: (stage, _, _, _, _) =>
                {
                    if (stage == RestoreFaultStage.AfterRegistryCommittedBeforePostChecks)
                    {
                        throw new BackupSimulatedCrashException("AbandonedBeta");
                    }
                });
            await Assert.ThrowsAsync<BackupSimulatedCrashException>(
                () => crashingBeta.RestoreBackupAsync(betaArchive, CompanyIdBeta));
            SqliteConnection.ClearAllPools();
            await File.WriteAllBytesAsync(
                harness.Options.PathGuard.GetCompanyDatabasePath(CompanyIdBeta),
                Encoding.UTF8.GetBytes("CORRUPT-BETA-FOR-ISOLATION"));

            // Deterministically abandon the OS mutex while keeping a rooted kernel-object keeper handle.
            using Mutex keeper = AbandonWorkspaceMutexDeterministically(harness.WorkspaceLock.MutexName);
            await using IWorkspaceLockHandle abandonedHandle = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
            GC.KeepAlive(keeper);

            Assert.True(abandonedHandle.WasAbandoned);
            Assert.False(abandonedHandle.IsAbandonedRecoveryCompleted);

            // Normal operations MUST reject the unrecovered abandoned handle!
            SqliteUnitOfWorkFactory uowFactory = new(harness.Options, harness.ConnectionFactory, harness.WorkspaceLock, harness.MigrationRunner);
            await Assert.ThrowsAsync<WorkspaceLockUnavailableException>(
                () => uowFactory.CreateRegistryUnitOfWorkAsync(abandonedHandle));
            await Assert.ThrowsAsync<WorkspaceLockUnavailableException>(
                () => harness.BackupService.CreateBackupAsync(CompanyIdAlpha, abandonedHandle, Path.Combine(harness.ExternalRoot, "blocked.abak")));
            await Assert.ThrowsAsync<WorkspaceLockUnavailableException>(
                () => harness.RestoreService.RestoreBackupAsync(betaArchive, abandonedHandle, CompanyIdBeta));

            // Run startup recovery with the abandoned handle -> Beta isolated in ManualRecoveryRequired, registry intact -> ACKNOWLEDGED!
            WorkspaceRecoverySummary summary = await harness.RecoveryService.RecoverWorkspaceAsync(abandonedHandle);
            Assert.True(summary.AbandonedLockRecovered);
            Assert.True(abandonedHandle.IsAbandonedRecoveryCompleted);
            Assert.Contains(CompanyIdBeta, summary.ManualRecoveryRequiredCompanyIds);

            // Subsequent UoW & backup for healthy CompanyIdAlpha succeed on the SAME handle!
            await using (IUnitOfWork uow = await uowFactory.CreateCompanyUnitOfWorkAsync(CompanyIdAlpha, abandonedHandle))
            {
                await uow.BeginImmediateAsync();
                await uow.RollbackAsync();
            }

            WorkspaceBackupResult healthyBackup = await harness.BackupService.CreateBackupAsync(
                CompanyIdAlpha,
                abandonedHandle,
                Path.Combine(harness.ExternalRoot, "alpha_after_recovery.abak"));
            Assert.Equal(WorkspaceOperationState.Completed, healthyBackup.FinalState);
        }

        // Part B: Corrupt registry.db -> recovery MUST fail closed and NEVER acknowledge abandoned lock!
        using (BackupRestoreTestHarness corruptHarness = new())
        {
            await corruptHarness.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "Corrupt Reg Co");
            SqliteConnection.ClearAllPools();
            await File.WriteAllBytesAsync(
                corruptHarness.Options.RegistryDatabasePath,
                Encoding.UTF8.GetBytes("CORRUPT-REGISTRY-HEADER-BYTES"));

            using Mutex keeper = AbandonWorkspaceMutexDeterministically(corruptHarness.WorkspaceLock.MutexName);
            await using IWorkspaceLockHandle abandonedHandle = await corruptHarness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
            GC.KeepAlive(keeper);

            Assert.True(abandonedHandle.WasAbandoned);
            Assert.False(abandonedHandle.IsAbandonedRecoveryCompleted);

            WorkspaceRecoveryException regEx = await Assert.ThrowsAsync<WorkspaceRecoveryException>(
                () => corruptHarness.RecoveryService.RecoverWorkspaceAsync(abandonedHandle));
            Assert.Equal("REGISTRY_CORRUPT", regEx.FailureCode);
            Assert.False(abandonedHandle.IsAbandonedRecoveryCompleted);
        }
    }

    [Fact]
    public async Task T_P94_20_OfflineExternalVolumeAndWrongVolumeMount_DefersWithoutMutatingJournalThenCompletesOnReconnect()
    {
        using BackupRestoreTestHarness harness = new();
        await harness.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "Offline Vol Co");
        await harness.SeedCompanyDomainDataAsync(CompanyIdAlpha, "Offline Vol Co", "ACC-OFF", "Party Off");

        string dest = Path.Combine(harness.ExternalRoot, "external_vol.abak");
        string? opUuid = null;
        WorkspaceBackupService crashAfterPublish = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            archiveLimits: null,
            faultHook: (stage, id, _, _) =>
            {
                if (stage == BackupFaultStage.AfterFinalArchivePublishedBeforeCompleted)
                {
                    opUuid = id;
                    throw new BackupSimulatedCrashException("OfflineVol");
                }
            });

        await Assert.ThrowsAsync<BackupSimulatedCrashException>(
            () => crashAfterPublish.CreateBackupAsync(CompanyIdAlpha, dest));

        WorkspaceOperationRecord beforeRow = (await harness.ReadOperationAsync(opUuid!))!;
        Assert.Equal(WorkspaceOperationState.ArchiveStaged, beforeRow.State);

        // 1. Simulate external drive disconnected (VolumeUnavailable).
        WorkspaceRecoveryService offlineRecovery = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            harness.MigrationRunner,
            archiveLimits: null,
            availabilityProbe: (path, _) => new ExternalArchiveAvailabilityProbeResult(
                ExternalArchiveAvailabilityStatus.VolumeUnavailable,
                CanonicalPath: path,
                ObservedVolume: null,
                DiagnosticCode: "DESTINATION_VOLUME_OFFLINE"));

        WorkspaceRecoverySummary off1 = await offlineRecovery.RecoverWorkspaceAsync();
        WorkspaceRecoveryItemResult offItem1 = Assert.Single(off1.Items);
        Assert.Equal(WorkspaceRecoveryOutcome.DeferredDestinationUnavailable, offItem1.Outcome);
        Assert.Equal(WorkspaceOperationState.ArchiveStaged, offItem1.FinalState);
        Assert.Equal("DESTINATION_VOLUME_OFFLINE", offItem1.DiagnosticCode);
        Assert.Single(off1.DeferredOperationUuids);

        // DEC-P94-08 Option A: Journal row MUST be completely untouched (same state, details_json, updated_at).
        WorkspaceOperationRecord afterOff1 = (await harness.ReadOperationAsync(opUuid!))!;
        Assert.Equal(beforeRow.State, afterOff1.State);
        Assert.Equal(beforeRow.DetailsJson, afterOff1.DetailsJson);
        Assert.Equal(beforeRow.UpdatedAtUtc, afterOff1.UpdatedAtUtc);

        // 2. Simulate different drive mounted at same letter (wrong VolumeGuidPath/Serial).
        WorkspaceRecoveryService wrongVolRecovery = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            harness.MigrationRunner,
            archiveLimits: null,
            availabilityProbe: (path, _) => new ExternalArchiveAvailabilityProbeResult(
                ExternalArchiveAvailabilityStatus.VolumeUnavailable,
                CanonicalPath: path,
                ObservedVolume: null,
                DiagnosticCode: "DESTINATION_VOLUME_IDENTITY_MISMATCH"));

        WorkspaceRecoverySummary wrongVolSummary = await wrongVolRecovery.RecoverWorkspaceAsync();
        WorkspaceRecoveryItemResult wrongItem = Assert.Single(wrongVolSummary.Items);
        Assert.Equal(WorkspaceRecoveryOutcome.DeferredDestinationUnavailable, wrongItem.Outcome);
        Assert.Equal("DESTINATION_VOLUME_IDENTITY_MISMATCH", wrongItem.DiagnosticCode);

        // 3. Original drive reconnected -> normal recovery completes to Completed!
        WorkspaceRecoverySummary reconnected = await harness.RecoveryService.RecoverWorkspaceAsync();
        WorkspaceRecoveryItemResult okItem = Assert.Single(reconnected.Items);
        Assert.Equal(WorkspaceOperationState.Completed, okItem.FinalState);
        Assert.Equal(WorkspaceRecoveryOutcome.CompletedFromRecoveredArchive, okItem.Outcome);
    }

    [Fact]
    public async Task T_P94_21_CrossVolumeIncompleteOrTruncatedPart_CleansOnlyOwnedPartAndPreservesUnrelatedFiles()
    {
        using BackupRestoreTestHarness harness = new();
        await harness.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "CrossVol Partial Co");
        await harness.SeedCompanyDomainDataAsync(CompanyIdAlpha, "CrossVol Partial Co", "ACC-CV1", "Party CV1");

        // Place unrelated .abak and unrelated .part files in the same destination folder.
        string unrelatedArchive = Path.Combine(harness.ExternalRoot, "unrelated_good.abak");
        string unrelatedPart = Path.Combine(harness.ExternalRoot, "unrelated_other.abak.00000000-0000-4000-8000-000000000000.part");
        await File.WriteAllBytesAsync(unrelatedArchive, Encoding.UTF8.GetBytes("UNRELATED-ARCHIVE"));
        await File.WriteAllBytesAsync(unrelatedPart, Encoding.UTF8.GetBytes("UNRELATED-PART"));

        string dest = Path.Combine(harness.ExternalRoot, "cross_truncated.abak");
        string? opUuid = null;
        string? ownedPartPath = null;

        WorkspaceBackupService crashingCross = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            archiveLimits: null,
            isCrossVolumeProvider: _ => true,
            faultHook: (stage, id, _, partPath) =>
            {
                if (stage == BackupFaultStage.DuringCrossVolumePartCopy && partPath is not null)
                {
                    opUuid = id;
                    ownedPartPath = partPath;
                    // Write a truncated/corrupt .part file as if crash happened mid-copy.
                    File.WriteAllBytes(partPath, Encoding.UTF8.GetBytes("TRUNCATED-HALF-WRITTEN-PART"));
                    throw new BackupSimulatedCrashException("CrossVolMidCopy");
                }
            });

        await Assert.ThrowsAsync<BackupSimulatedCrashException>(
            () => crashingCross.CreateBackupAsync(CompanyIdAlpha, dest));

        Assert.NotNull(opUuid);
        Assert.NotNull(ownedPartPath);
        Assert.True(File.Exists(ownedPartPath));
        Assert.False(File.Exists(dest));

        WorkspaceRecoverySummary summary = await harness.RecoveryService.RecoverWorkspaceAsync();
        WorkspaceRecoveryItemResult item = Assert.Single(summary.Items);
        Assert.Equal(opUuid, item.OperationUuid);
        Assert.Equal(WorkspaceOperationState.Failed, item.FinalState);
        Assert.Equal(WorkspaceRecoveryOutcome.Failed, item.Outcome);

        // Owned .part and .staging removed; unrelated files untouched!
        Assert.False(File.Exists(ownedPartPath));
        Assert.False(Directory.Exists(harness.Options.PathGuard.GetStagingOperationDirectory(opUuid!)));
        Assert.True(File.Exists(unrelatedArchive));
        Assert.True(File.Exists(unrelatedPart));
    }

    [Fact]
    public async Task T_P94_22_CrossVolumeCrashAfterPartFlushBeforeRename_RecoveryValidatesPromotesAndCompletes()
    {
        using BackupRestoreTestHarness harness = new();
        await harness.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "CrossVol Promote Co");
        await harness.SeedCompanyDomainDataAsync(CompanyIdAlpha, "CrossVol Promote Co", "ACC-CV4", "Party CV4");

        string dest = Path.Combine(harness.ExternalRoot, "cross_promote.abak");
        string? opUuid = null;
        string? ownedPartPath = null;

        WorkspaceBackupService crashBeforeRename = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            archiveLimits: null,
            isCrossVolumeProvider: _ => true,
            faultHook: (stage, id, _, partPath) =>
            {
                if (stage == BackupFaultStage.AfterCrossVolumePartFlushBeforeRename)
                {
                    opUuid = id;
                    ownedPartPath = partPath;
                    throw new BackupSimulatedCrashException("CrossVolBeforeRename");
                }
            });

        await Assert.ThrowsAsync<BackupSimulatedCrashException>(
            () => crashBeforeRename.CreateBackupAsync(CompanyIdAlpha, dest));

        Assert.NotNull(opUuid);
        Assert.NotNull(ownedPartPath);
        Assert.True(File.Exists(ownedPartPath));
        Assert.False(File.Exists(dest));

        WorkspaceRecoverySummary summary = await harness.RecoveryService.RecoverWorkspaceAsync();
        WorkspaceRecoveryItemResult item = Assert.Single(summary.Items);
        Assert.Equal(opUuid, item.OperationUuid);
        Assert.Equal(WorkspaceOperationState.Completed, item.FinalState);
        Assert.Equal(WorkspaceRecoveryOutcome.CompletedFromRecoveredArchive, item.Outcome);
        Assert.Equal("BKP13_PROMOTED_VERIFIED_PART", item.DiagnosticCode);

        // Valid .part promoted to final destination; .part and .staging gone!
        Assert.True(File.Exists(dest));
        Assert.False(File.Exists(ownedPartPath));
        Assert.False(Directory.Exists(harness.Options.PathGuard.GetStagingOperationDirectory(opUuid!)));

        // Final destination verifies cleanly & repeated recovery is idempotent!
        BackupArchiveVerificationResult verified = await harness.BackupService.VerifyBackupArchiveAsync(dest, CompanyIdAlpha);
        Assert.Equal(CompanyIdAlpha, verified.Manifest.CompanyId);
        Assert.Empty((await harness.RecoveryService.RecoverWorkspaceAsync()).Items);
    }

    [Fact]
    public async Task T_P94_23_CrossVolumeBothPartAndFinalExist_HandlesScenario6aValidFinalAnd6bCorruptFinalSafely()
    {
        // Scenario 6a: Valid final .abak AND redundant owned .part both exist -> preserve final, delete redundant .part, Completed.
        using (BackupRestoreTestHarness harness6a = new())
        {
            await harness6a.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "Scenario 6a Co");
            await harness6a.SeedCompanyDomainDataAsync(CompanyIdAlpha, "Scenario 6a Co", "ACC-6A", "Party 6A");

            string dest = Path.Combine(harness6a.ExternalRoot, "s6a.abak");
            string? opUuid = null;
            string? ownedPartPath = null;

            WorkspaceBackupService crash = new(
                harness6a.Options,
                harness6a.ConnectionFactory,
                harness6a.WorkspaceLock,
                archiveLimits: null,
                isCrossVolumeProvider: _ => true,
                faultHook: (stage, id, _, partPath) =>
                {
                    if (stage == BackupFaultStage.AfterCrossVolumePartFlushBeforeRename)
                    {
                        opUuid = id;
                        ownedPartPath = partPath;
                        // Copy valid .part to final destination so BOTH exist simultaneously.
                        File.Copy(partPath!, dest, overwrite: false);
                        throw new BackupSimulatedCrashException("Scenario6a");
                    }
                });

            await Assert.ThrowsAsync<BackupSimulatedCrashException>(
                () => crash.CreateBackupAsync(CompanyIdAlpha, dest));

            Assert.True(File.Exists(dest));
            Assert.True(File.Exists(ownedPartPath));

            WorkspaceRecoverySummary summary = await harness6a.RecoveryService.RecoverWorkspaceAsync();
            WorkspaceRecoveryItemResult item = Assert.Single(summary.Items);
            Assert.Equal(WorkspaceOperationState.Completed, item.FinalState);
            Assert.Equal(WorkspaceRecoveryOutcome.CompletedFromRecoveredArchive, item.Outcome);
            Assert.True(File.Exists(dest));
            Assert.False(File.Exists(ownedPartPath));
        }

        // Scenario 6b: Corrupt final .abak AND owned .part both exist -> quarantine corrupt final, handle .part safely, Failed (no silent overwrite!).
        using (BackupRestoreTestHarness harness6b = new())
        {
            await harness6b.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "Scenario 6b Co");
            await harness6b.SeedCompanyDomainDataAsync(CompanyIdAlpha, "Scenario 6b Co", "ACC-6B", "Party 6B");

            string dest = Path.Combine(harness6b.ExternalRoot, "s6b.abak");
            string? opUuid = null;
            string? ownedPartPath = null;

            WorkspaceBackupService crash = new(
                harness6b.Options,
                harness6b.ConnectionFactory,
                harness6b.WorkspaceLock,
                archiveLimits: null,
                isCrossVolumeProvider: _ => true,
                faultHook: (stage, id, _, partPath) =>
                {
                    if (stage == BackupFaultStage.AfterCrossVolumePartFlushBeforeRename)
                    {
                        opUuid = id;
                        ownedPartPath = partPath;
                        // Write a corrupt final destination file while valid .part also exists.
                        File.WriteAllBytes(dest, Encoding.UTF8.GetBytes("CORRUPT-FINAL-AT-DESTINATION"));
                        throw new BackupSimulatedCrashException("Scenario6b");
                    }
                });

            await Assert.ThrowsAsync<BackupSimulatedCrashException>(
                () => crash.CreateBackupAsync(CompanyIdAlpha, dest));

            WorkspaceRecoverySummary summary = await harness6b.RecoveryService.RecoverWorkspaceAsync();
            WorkspaceRecoveryItemResult item = Assert.Single(summary.Items);
            Assert.Equal(opUuid, item.OperationUuid);
            Assert.Equal(WorkspaceOperationState.Failed, item.FinalState);
            Assert.Equal(WorkspaceRecoveryOutcome.FailedQuarantined, item.Outcome);
            Assert.False(File.Exists(dest)); // Never silently overwritten!
            Assert.NotNull(item.QuarantinePath);
            Assert.True(File.Exists(item.QuarantinePath));
            Assert.False(File.Exists(ownedPartPath));
        }
    }

    [Fact]
    public async Task T_P94_24_RepeatedRecoveryIdempotency_AcrossCompletedRolledBackFailedManualAndDeferredStates()
    {
        using BackupRestoreTestHarness harness = new();
        await harness.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "Idem Co");
        await harness.SeedCompanyDomainDataAsync(CompanyIdAlpha, "Idem Co", "ACC-IDEM", "Party Idem");

        // Run a normal backup -> Completed.
        string archive = Path.Combine(harness.ExternalRoot, "idem.abak");
        await harness.BackupService.CreateBackupAsync(CompanyIdAlpha, archive);

        // Clean workspace recovery #1 & #2 -> empty items, zero side effects.
        WorkspaceRecoverySummary clean1 = await harness.RecoveryService.RecoverWorkspaceAsync();
        WorkspaceRecoverySummary clean2 = await harness.RecoveryService.RecoverWorkspaceAsync();
        Assert.True(clean1.RegistryWasInitialized);
        Assert.Empty(clean1.Items);
        Assert.Empty(clean2.Items);

        // Seed a ManualRecoveryRequired company (CompanyIdBeta) and confirm repeated recovery reports it idempotently without mutating state.
        await harness.InitializeRegistryAndCompanyAsync(CompanyIdBeta, "Idem Manual Co");
        await harness.SeedCompanyDomainDataAsync(CompanyIdBeta, "Idem Manual Co", "ACC-MAN", "Party Man");
        string betaArchive = Path.Combine(harness.ExternalRoot, "idem_beta.abak");
        await harness.BackupService.CreateBackupAsync(CompanyIdBeta, betaArchive);

        WorkspaceRestoreService crashBeta = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            harness.MigrationRunner,
            archiveLimits: null,
            faultHook: (stage, _, _, _, _) =>
            {
                if (stage == RestoreFaultStage.AfterRegistryCommittedBeforePostChecks)
                {
                    throw new BackupSimulatedCrashException("IdemManual");
                }
            });
        await Assert.ThrowsAsync<BackupSimulatedCrashException>(
            () => crashBeta.RestoreBackupAsync(betaArchive, CompanyIdBeta));

        SqliteConnection.ClearAllPools();
        await File.WriteAllBytesAsync(
            harness.Options.PathGuard.GetCompanyDatabasePath(CompanyIdBeta),
            Encoding.UTF8.GetBytes("CORRUPT-IDEM-BETA"));

        WorkspaceRecoverySummary m1 = await harness.RecoveryService.RecoverWorkspaceAsync();
        Assert.Single(m1.Items);
        Assert.Equal(WorkspaceOperationState.ManualRecoveryRequired, m1.Items[0].FinalState);
        Assert.Contains(CompanyIdBeta, m1.ManualRecoveryRequiredCompanyIds);

        // Second recovery must NOT re-process ManualRecoveryRequired as a mutable action, yet still report Beta in ManualRecoveryRequiredCompanyIds!
        WorkspaceRecoverySummary m2 = await harness.RecoveryService.RecoverWorkspaceAsync();
        Assert.Empty(m2.Items);
        Assert.Contains(CompanyIdBeta, m2.ManualRecoveryRequiredCompanyIds);
        Assert.True(m2.HasManualRecoveryRequired);
    }

    // =========================================================================
    // P9.4 Post-Implementation Safety Correction Tests (SC-01 through SC-21.8)
    // =========================================================================

    [Theory]
    [InlineData("", "RECOVERY_DETAILS_MISSING_OR_BLANK")]
    [InlineData("   \t\r\n  ", "RECOVERY_DETAILS_MISSING_OR_BLANK")]
    [InlineData("{corrupt-json", "RECOVERY_DETAILS_MALFORMED_JSON")]
    [InlineData("null", "RECOVERY_DETAILS_JSON_NULL")]
    [InlineData("{\"isSameVolume\":true,\"recoveryAttempts\":0}", "RECOVERY_MISSING_HAD_LIVE_DATABASE")]
    [InlineData("{\"isSameVolume\":true,\"hadLiveDatabase\":null,\"recoveryAttempts\":0}", "RECOVERY_NULL_HAD_LIVE_DATABASE")]
    [InlineData("{\"isSameVolume\":true,\"hadLiveDatabase\":\"true\",\"recoveryAttempts\":0}", "RECOVERY_DETAILS_INVALID_PROPERTY_TYPE")]
    [InlineData("{\"isSameVolume\":true,\"hadLiveDatabase\":1,\"recoveryAttempts\":0}", "RECOVERY_DETAILS_INVALID_PROPERTY_TYPE")]
    [InlineData("[]", "RECOVERY_DETAILS_NOT_JSON_OBJECT")]
    [InlineData("{\"isSameVolume\":true,\"hadLiveDatabase\":false,\"recoveryAttempts\":0}", "RECOVERY_HAD_LIVE_DATABASE_CONTRADICTS_PRE_RESTORE")]
    public async Task SC_01_To_06_RollbackInProgress_InvalidMissingNullOrContradictoryDetails_EscalatesWithoutDestruction(
        string injectedDetailsJson,
        string expectedDiagnosticCode)
    {
        using BackupRestoreTestHarness harness = new();
        CrashedRestoreFixture fixture = await SetupCrashedRestoreAtStateAsync(harness, WorkspaceOperationState.RollbackInProgress);
        await OverwriteOperationDetailsJsonAsync(harness, fixture.OperationUuid, injectedDetailsJson);

        PreservedFilesSnapshot before = await CaptureRestoreFixtureSnapshotAsync(harness, fixture);

        WorkspaceRecoverySummary summary = await harness.RecoveryService.RecoverWorkspaceAsync();
        WorkspaceRecoveryItemResult item = Assert.Single(summary.Items);
        Assert.Equal(fixture.OperationUuid, item.OperationUuid);
        Assert.Equal(WorkspaceOperationState.RollbackInProgress, item.InitialState);
        Assert.Equal(WorkspaceOperationState.ManualRecoveryRequired, item.FinalState);
        Assert.Equal(WorkspaceRecoveryOutcome.ManualRecoveryRequired, item.Outcome);
        Assert.Equal(expectedDiagnosticCode, item.DiagnosticCode);
        Assert.Contains(CompanyIdAlpha, summary.ManualRecoveryRequiredCompanyIds);

        await AssertPreservedAfterFailureAsync(
            harness,
            fixture.OperationUuid,
            WorkspaceOperationState.ManualRecoveryRequired,
            injectedDetailsJson,
            fixture.QuarantineOpDir,
            before);
    }

    [Theory]
    [InlineData("", "RECOVERY_DETAILS_MISSING_OR_BLANK")]
    [InlineData("{corrupt-json", "RECOVERY_DETAILS_MALFORMED_JSON")]
    [InlineData("null", "RECOVERY_DETAILS_JSON_NULL")]
    [InlineData("{\"isSameVolume\":true,\"recoveryAttempts\":0}", "RECOVERY_MISSING_HAD_LIVE_DATABASE")]
    [InlineData("{\"isSameVolume\":true,\"hadLiveDatabase\":null,\"recoveryAttempts\":0}", "RECOVERY_NULL_HAD_LIVE_DATABASE")]
    [InlineData("{\"isSameVolume\":true,\"hadLiveDatabase\":\"true\",\"recoveryAttempts\":0}", "RECOVERY_DETAILS_INVALID_PROPERTY_TYPE")]
    [InlineData("{\"isSameVolume\":true,\"hadLiveDatabase\":false,\"recoveryAttempts\":0}", "RECOVERY_HAD_LIVE_DATABASE_CONTRADICTS_PRE_RESTORE")]
    public async Task SC_07_LiveBackedUp_InvalidOrMissingDetails_AtomicallyEscalatesAndPreservesPreRestore(
        string injectedDetailsJson,
        string expectedDiagnosticCode)
    {
        using BackupRestoreTestHarness harness = new();
        CrashedRestoreFixture fixture = await SetupCrashedRestoreAtStateAsync(harness, WorkspaceOperationState.LiveBackedUp);
        await OverwriteOperationDetailsJsonAsync(harness, fixture.OperationUuid, injectedDetailsJson);

        Assert.False(File.Exists(fixture.LiveDbPath));
        Assert.True(File.Exists(fixture.PreRestoreDbPath));
        PreservedFilesSnapshot before = await CaptureRestoreFixtureSnapshotAsync(harness, fixture);

        WorkspaceRecoverySummary summary = await harness.RecoveryService.RecoverWorkspaceAsync();
        WorkspaceRecoveryItemResult item = Assert.Single(summary.Items);
        Assert.Equal(WorkspaceOperationState.LiveBackedUp, item.InitialState);
        Assert.Equal(WorkspaceOperationState.ManualRecoveryRequired, item.FinalState);
        Assert.Equal(WorkspaceRecoveryOutcome.ManualRecoveryRequired, item.Outcome);
        Assert.Equal(expectedDiagnosticCode, item.DiagnosticCode);

        await AssertPreservedAfterFailureAsync(
            harness,
            fixture.OperationUuid,
            WorkspaceOperationState.ManualRecoveryRequired,
            injectedDetailsJson,
            fixture.QuarantineOpDir,
            before);
    }

    [Theory]
    [InlineData("", "RECOVERY_DETAILS_MISSING_OR_BLANK")]
    [InlineData("{corrupt-json", "RECOVERY_DETAILS_MALFORMED_JSON")]
    [InlineData("null", "RECOVERY_DETAILS_JSON_NULL")]
    [InlineData("{\"isSameVolume\":true,\"recoveryAttempts\":0}", "RECOVERY_MISSING_HAD_LIVE_DATABASE")]
    [InlineData("{\"isSameVolume\":true,\"hadLiveDatabase\":null,\"recoveryAttempts\":0}", "RECOVERY_NULL_HAD_LIVE_DATABASE")]
    [InlineData("{\"isSameVolume\":true,\"hadLiveDatabase\":false,\"recoveryAttempts\":0}", "RECOVERY_HAD_LIVE_DATABASE_CONTRADICTS_PRE_RESTORE")]
    public async Task SC_08_TargetReplaced_InvalidOrContradictoryDetails_AtomicallyEscalatesAndPreservesLiveAndPreRestore(
        string injectedDetailsJson,
        string expectedDiagnosticCode)
    {
        using BackupRestoreTestHarness harness = new();
        CrashedRestoreFixture fixture = await SetupCrashedRestoreAtStateAsync(harness, WorkspaceOperationState.TargetReplaced);
        await OverwriteOperationDetailsJsonAsync(harness, fixture.OperationUuid, injectedDetailsJson);

        Assert.True(File.Exists(fixture.LiveDbPath));
        Assert.True(File.Exists(fixture.PreRestoreDbPath));
        PreservedFilesSnapshot before = await CaptureRestoreFixtureSnapshotAsync(harness, fixture);

        WorkspaceRecoverySummary summary = await harness.RecoveryService.RecoverWorkspaceAsync();
        WorkspaceRecoveryItemResult item = Assert.Single(summary.Items);
        Assert.Equal(WorkspaceOperationState.TargetReplaced, item.InitialState);
        Assert.Equal(WorkspaceOperationState.ManualRecoveryRequired, item.FinalState);
        Assert.Equal(WorkspaceRecoveryOutcome.ManualRecoveryRequired, item.Outcome);
        Assert.Equal(expectedDiagnosticCode, item.DiagnosticCode);

        await AssertPreservedAfterFailureAsync(
            harness,
            fixture.OperationUuid,
            WorkspaceOperationState.ManualRecoveryRequired,
            injectedDetailsJson,
            fixture.QuarantineOpDir,
            before);
    }

    [Theory]
    [InlineData("{corrupt-json", "RECOVERY_DETAILS_MALFORMED_JSON")]
    [InlineData("{\"isSameVolume\":true,\"recoveryAttempts\":0}", "RECOVERY_MISSING_HAD_LIVE_DATABASE")]
    [InlineData("{\"isSameVolume\":true,\"hadLiveDatabase\":null,\"recoveryAttempts\":0}", "RECOVERY_NULL_HAD_LIVE_DATABASE")]
    [InlineData("{\"isSameVolume\":true,\"hadLiveDatabase\":false,\"recoveryAttempts\":0}", "RECOVERY_HAD_LIVE_DATABASE_CONTRADICTS_PRE_RESTORE")]
    public async Task SC_09_RegistryCommitted_InvalidMissingOrContradictoryDetails_EscalatesDirectlyWithZeroMigrationAndZeroCleanup(
        string injectedDetailsJson,
        string expectedDiagnosticCode)
    {
        using BackupRestoreTestHarness harness = new();
        // Use a v1 backup restored on a v2 app so any accidental forward migration is provably detected!
        CrashedRestoreFixture fixture = await SetupCrashedRestoreAtStateAsync(
            harness,
            WorkspaceOperationState.RegistryCommitted,
            useV1Archive: true);
        await OverwriteOperationDetailsJsonAsync(harness, fixture.OperationUuid, injectedDetailsJson);

        Assert.Equal(1, (await harness.MigrationRunner.InspectCompanySchemaAsync(CompanyIdAlpha)).CurrentVersion);
        Assert.True(File.Exists(fixture.PreRestoreDbPath));

        PreservedFilesSnapshot before = await CaptureRestoreFixtureSnapshotAsync(harness, fixture);

        WorkspaceRecoverySummary summary = await harness.RecoveryService.RecoverWorkspaceAsync();
        WorkspaceRecoveryItemResult item = Assert.Single(summary.Items);
        Assert.Equal(WorkspaceOperationState.RegistryCommitted, item.InitialState);
        Assert.Equal(WorkspaceOperationState.ManualRecoveryRequired, item.FinalState);
        Assert.Equal(WorkspaceRecoveryOutcome.ManualRecoveryRequired, item.Outcome);
        Assert.Equal(expectedDiagnosticCode, item.DiagnosticCode);

        // Live DB MUST still be schema version 1 (zero migration attempted) and byte-for-byte identical.
        Assert.Equal(1, (await harness.MigrationRunner.InspectCompanySchemaAsync(CompanyIdAlpha)).CurrentVersion);

        await AssertPreservedAfterFailureAsync(
            harness,
            fixture.OperationUuid,
            WorkspaceOperationState.ManualRecoveryRequired,
            injectedDetailsJson,
            fixture.QuarantineOpDir,
            before);
    }

    [Theory]
    [InlineData(WorkspaceOperationState.Staged, "", "RECOVERY_DETAILS_MISSING_OR_BLANK", false)]
    [InlineData(WorkspaceOperationState.Staged, "{corrupt", "RECOVERY_DETAILS_MALFORMED_JSON", false)]
    [InlineData(WorkspaceOperationState.Staged, "null", "RECOVERY_DETAILS_JSON_NULL", false)]
    [InlineData(WorkspaceOperationState.Staged, "{\"isSameVolume\":true,\"recoveryAttempts\":0}", "RECOVERY_PRE_SWAP_MISSING_HAD_LIVE_PROPERTY", false)]
    [InlineData(WorkspaceOperationState.Staged, "{\"isSameVolume\":true,\"hadLiveDatabase\":true,\"recoveryAttempts\":0}", "RECOVERY_PRE_SWAP_UNEXPECTED_HAD_LIVE_FLAG", false)]
    [InlineData(WorkspaceOperationState.Staged, "{\"isSameVolume\":true,\"hadLiveDatabase\":false,\"recoveryAttempts\":0}", "RECOVERY_PRE_SWAP_UNEXPECTED_HAD_LIVE_FLAG", false)]
    [InlineData(WorkspaceOperationState.Quiesced, "{corrupt", "RECOVERY_DETAILS_MALFORMED_JSON", false)]
    [InlineData(WorkspaceOperationState.Quiesced, "{\"isSameVolume\":true,\"recoveryAttempts\":0}", "RECOVERY_PRE_SWAP_MISSING_HAD_LIVE_PROPERTY", false)]
    [InlineData(WorkspaceOperationState.Quiesced, "{\"isSameVolume\":true,\"hadLiveDatabase\":true,\"recoveryAttempts\":0}", "RECOVERY_PRE_SWAP_UNEXPECTED_HAD_LIVE_FLAG", false)]
    [InlineData(WorkspaceOperationState.Quiesced, "{\"isSameVolume\":true,\"hadLiveDatabase\":null,\"recoveryAttempts\":0}", "RECOVERY_PRE_SWAP_UNEXPECTED_PRE_RESTORE_FILES", true)]
    public async Task SC_10_PreSwapRestoreStagedAndQuiesced_InvalidDetailsOrUnexpectedPreRestore_FailsClosedPreservingAll(
        WorkspaceOperationState initialState,
        string injectedDetailsJson,
        string expectedFailureCode,
        bool plantUnexpectedPreRestoreFile)
    {
        using BackupRestoreTestHarness harness = new();
        CrashedRestoreFixture fixture = await SetupCrashedRestoreAtStateAsync(harness, initialState);
        await OverwriteOperationDetailsJsonAsync(harness, fixture.OperationUuid, injectedDetailsJson);

        if (plantUnexpectedPreRestoreFile)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(fixture.PreRestoreDbPath)!);
            await File.WriteAllBytesAsync(fixture.PreRestoreDbPath, Encoding.UTF8.GetBytes("UNEXPECTED-PRE-RESTORE-DB"));
        }

        PreservedFilesSnapshot before = await CaptureRestoreFixtureSnapshotAsync(harness, fixture);

        using Mutex keeper = AbandonWorkspaceMutexDeterministically(harness.WorkspaceLock.MutexName);
        await using IWorkspaceLockHandle abandonedHandle = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
        GC.KeepAlive(keeper);

        WorkspaceRecoveryException ex = await Assert.ThrowsAsync<WorkspaceRecoveryException>(
            () => harness.RecoveryService.RecoverWorkspaceAsync(abandonedHandle));
        Assert.Equal(expectedFailureCode, ex.FailureCode);
        Assert.False(abandonedHandle.IsAbandonedRecoveryCompleted);

        await AssertPreservedAfterFailureAsync(
            harness,
            fixture.OperationUuid,
            initialState,
            injectedDetailsJson,
            fixture.QuarantineOpDir,
            before);
    }

    [Theory]
    [InlineData(WorkspaceOperationState.Staged, false, "{corrupt", "RECOVERY_DETAILS_MALFORMED_JSON")]
    [InlineData(WorkspaceOperationState.ArchiveStaged, false, "null", "RECOVERY_DETAILS_JSON_NULL")]
    [InlineData(WorkspaceOperationState.ArchiveStaged, false, "{\"destinationTempPartPath\":null,\"destinationVolumeGuid\":null,\"destinationVolumeSerial\":null,\"hadLiveDatabase\":null,\"recoveryAttempts\":0}", "RECOVERY_BACKUP_MISSING_IS_SAME_VOLUME")]
    [InlineData(WorkspaceOperationState.Staged, false, "{\"isSameVolume\":null,\"destinationTempPartPath\":null,\"destinationVolumeGuid\":null,\"destinationVolumeSerial\":null,\"hadLiveDatabase\":null,\"recoveryAttempts\":0}", "RECOVERY_BACKUP_NULL_IS_SAME_VOLUME")]
    [InlineData(WorkspaceOperationState.ArchiveStaged, false, "{\"isSameVolume\":true,\"destinationTempPartPath\":null,\"destinationVolumeGuid\":\"\\\\\\\\?\\\\Volume{abc}\",\"destinationVolumeSerial\":null,\"hadLiveDatabase\":null,\"recoveryAttempts\":0}", "RECOVERY_BACKUP_PARTIAL_VOLUME_IDENTITY")]
    [InlineData(WorkspaceOperationState.ArchiveStaged, true, "{\"isSameVolume\":false,\"destinationTempPartPath\":\"C:\\\\fake.part\",\"destinationVolumeGuid\":null,\"destinationVolumeSerial\":null,\"hadLiveDatabase\":null,\"recoveryAttempts\":0}", "RECOVERY_BACKUP_MISSING_VOLUME_IDENTITY")]
    [InlineData(WorkspaceOperationState.ArchiveStaged, false, "{\"isSameVolume\":true,\"destinationTempPartPath\":null,\"destinationVolumeGuid\":null,\"destinationVolumeSerial\":null,\"hadLiveDatabase\":true,\"recoveryAttempts\":0}", "RECOVERY_BACKUP_UNEXPECTED_HAD_LIVE_FLAG")]
    [InlineData(WorkspaceOperationState.ArchiveStaged, false, "{\"isSameVolume\":true,\"destinationTempPartPath\":\"C:\\\\unexpected.part\",\"destinationVolumeGuid\":null,\"destinationVolumeSerial\":null,\"hadLiveDatabase\":null,\"recoveryAttempts\":0}", "RECOVERY_BACKUP_UNEXPECTED_TEMP_PART_PATH")]
    public async Task SC_11_And_SC_15_BackupStagedAndArchiveStaged_InvalidMissingVolumeOrIsSameVolume_FailsClosedPreservingAll(
        WorkspaceOperationState initialState,
        bool isCrossVolume,
        string injectedDetailsJson,
        string expectedFailureCode)
    {
        using BackupRestoreTestHarness harness = new();
        CrashedBackupFixture fixture = await SetupCrashedBackupAtStateAsync(harness, initialState, isCrossVolume);
        await OverwriteOperationDetailsJsonAsync(harness, fixture.OperationUuid, injectedDetailsJson);

        PreservedFilesSnapshot before = await CaptureBackupFixtureSnapshotAsync(harness, fixture);

        using Mutex keeper = AbandonWorkspaceMutexDeterministically(harness.WorkspaceLock.MutexName);
        await using IWorkspaceLockHandle abandonedHandle = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
        GC.KeepAlive(keeper);

        WorkspaceRecoveryException ex = await Assert.ThrowsAsync<WorkspaceRecoveryException>(
            () => harness.RecoveryService.RecoverWorkspaceAsync(abandonedHandle));
        Assert.Equal(expectedFailureCode, ex.FailureCode);
        Assert.False(abandonedHandle.IsAbandonedRecoveryCompleted);

        await AssertPreservedAfterFailureAsync(
            harness,
            fixture.OperationUuid,
            initialState,
            injectedDetailsJson,
            fixture.QuarantineOpDir,
            before);
    }

    [Fact]
    public async Task SC_12_And_SC_13_RepeatedRecoveryIdempotency_AndValidForwardCompatibleRegression()
    {
        // Part A (SC-12): Repeated recovery after ManualRecoveryRequired and after WorkspaceRecoveryException is strictly idempotent.
        using (BackupRestoreTestHarness harness = new())
        {
            CrashedRestoreFixture fixture = await SetupCrashedRestoreAtStateAsync(harness, WorkspaceOperationState.TargetReplaced);
            const string malformed = "{corrupt-for-idempotency";
            await OverwriteOperationDetailsJsonAsync(harness, fixture.OperationUuid, malformed);
            PreservedFilesSnapshot before = await CaptureRestoreFixtureSnapshotAsync(harness, fixture);

            WorkspaceRecoverySummary r1 = await harness.RecoveryService.RecoverWorkspaceAsync();
            Assert.Equal(WorkspaceOperationState.ManualRecoveryRequired, Assert.Single(r1.Items).FinalState);

            WorkspaceRecoverySummary r2 = await harness.RecoveryService.RecoverWorkspaceAsync();
            Assert.Empty(r2.Items);
            Assert.Contains(CompanyIdAlpha, r2.ManualRecoveryRequiredCompanyIds);
            Assert.True(r2.HasManualRecoveryRequired);

            await AssertPreservedAfterFailureAsync(
                harness,
                fixture.OperationUuid,
                WorkspaceOperationState.ManualRecoveryRequired,
                malformed,
                fixture.QuarantineOpDir,
                before);
        }

        using (BackupRestoreTestHarness harnessFail = new())
        {
            CrashedRestoreFixture stagedFix = await SetupCrashedRestoreAtStateAsync(harnessFail, WorkspaceOperationState.Staged);
            const string bad = "{corrupt-staged";
            await OverwriteOperationDetailsJsonAsync(harnessFail, stagedFix.OperationUuid, bad);
            PreservedFilesSnapshot before = await CaptureRestoreFixtureSnapshotAsync(harnessFail, stagedFix);

            WorkspaceRecoveryException ex1 = await Assert.ThrowsAsync<WorkspaceRecoveryException>(() => harnessFail.RecoveryService.RecoverWorkspaceAsync());
            WorkspaceRecoveryException ex2 = await Assert.ThrowsAsync<WorkspaceRecoveryException>(() => harnessFail.RecoveryService.RecoverWorkspaceAsync());
            Assert.Equal("RECOVERY_DETAILS_MALFORMED_JSON", ex1.FailureCode);
            Assert.Equal(ex1.FailureCode, ex2.FailureCode);
            await AssertPreservedAfterFailureAsync(harnessFail, stagedFix.OperationUuid, WorkspaceOperationState.Staged, bad, stagedFix.QuarantineOpDir, before);
        }

        // Part B (SC-13): Valid forward-compatible unknown additive property ("futureAppHint":"v2") succeeds cleanly,
        // AND valid HadLiveDatabase == false with empty .pre-restore succeeds cleanly!
        using (BackupRestoreTestHarness harnessCompat = new())
        {
            CrashedRestoreFixture targetFix = await SetupCrashedRestoreAtStateAsync(harnessCompat, WorkspaceOperationState.TargetReplaced);
            const string validWithUnknownAdditive =
                "{\"isSameVolume\":true,\"destinationTempPartPath\":null,\"destinationVolumeGuid\":null,\"destinationVolumeSerial\":null,\"hadLiveDatabase\":true,\"recoveryAttempts\":0,\"diagnosticCode\":null,\"quarantinePath\":null,\"checkpointWarning\":null,\"futureAppHint\":\"v2\"}";
            await OverwriteOperationDetailsJsonAsync(harnessCompat, targetFix.OperationUuid, validWithUnknownAdditive);

            WorkspaceRecoverySummary ok = await harnessCompat.RecoveryService.RecoverWorkspaceAsync();
            Assert.Equal(WorkspaceOperationState.RolledBack, Assert.Single(ok.Items).FinalState);
            Assert.Equal("Current Live Co", await harnessCompat.ReadCompanyLegalNameAsync(CompanyIdAlpha));
        }

        // Valid HadLiveDatabase == false (brand-new company restore crashed at TargetReplaced with empty .pre-restore/) rolls back cleanly!
        using (BackupRestoreTestHarness src = new())
        using (BackupRestoreTestHarness dst = new())
        {
            await src.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "New Co Backup");
            await src.SeedCompanyDomainDataAsync(CompanyIdAlpha, "New Co Backup", "ACC-NEW", "Party New");
            string archive = Path.Combine(src.ExternalRoot, "new_co.abak");
            await src.BackupService.CreateBackupAsync(CompanyIdAlpha, archive);

            await dst.MigrationRunner.MigrateRegistryAsync();
            WorkspaceRestoreService crashingNew = new(
                dst.Options,
                dst.ConnectionFactory,
                dst.WorkspaceLock,
                dst.MigrationRunner,
                archiveLimits: null,
                faultHook: (stage, _, _, _, _) =>
                {
                    if (stage == RestoreFaultStage.AfterTargetReplaced)
                    {
                        throw new BackupSimulatedCrashException("NewCoTargetReplaced");
                    }
                });
            await Assert.ThrowsAsync<BackupSimulatedCrashException>(() => crashingNew.RestoreBackupAsync(archive, expectedCompanyId: null));

            WorkspaceRecoverySummary newRec = await dst.RecoveryService.RecoverWorkspaceAsync();
            Assert.Equal(WorkspaceOperationState.RolledBack, Assert.Single(newRec.Items).FinalState);
            Assert.False(File.Exists(dst.Options.PathGuard.GetCompanyDatabasePath(CompanyIdAlpha)));
        }
    }

    [Theory]
    [InlineData("{\"isSameVolume\":true,\"hadLiveDatabase\":true,\"hadLiveDatabase\":false,\"recoveryAttempts\":0}", "RECOVERY_DETAILS_DUPLICATE_PROPERTY")]
    [InlineData("{\"isSameVolume\":true,\"hadLiveDatabase\":true,\"HadLiveDatabase\":false,\"recoveryAttempts\":0}", "RECOVERY_DETAILS_DUPLICATE_PROPERTY")]
    [InlineData("{\"isSameVolume\":true,\"HadLiveDatabase\":true,\"recoveryAttempts\":0}", "RECOVERY_DETAILS_INVALID_PROPERTY_CASING")]
    [InlineData("{\"isSameVolume\":true,\"hadLiveDatabase\":true,\"recoveryAttempts\":0,\"extra\":1,\"Extra\":2}", "RECOVERY_DETAILS_DUPLICATE_PROPERTY")]
    public async Task SC_14_DuplicateAndCaseVariantPropertyNames_RejectedWithoutDestruction(
        string injectedDetailsJson,
        string expectedCode)
    {
        // Restore RollbackInProgress -> ManualRecoveryRequired preserving all files & details_json verbatim.
        using (BackupRestoreTestHarness restoreHarness = new())
        {
            CrashedRestoreFixture fixture = await SetupCrashedRestoreAtStateAsync(restoreHarness, WorkspaceOperationState.RollbackInProgress);
            await OverwriteOperationDetailsJsonAsync(restoreHarness, fixture.OperationUuid, injectedDetailsJson);
            PreservedFilesSnapshot before = await CaptureRestoreFixtureSnapshotAsync(restoreHarness, fixture);

            WorkspaceRecoverySummary summary = await restoreHarness.RecoveryService.RecoverWorkspaceAsync();
            WorkspaceRecoveryItemResult item = Assert.Single(summary.Items);
            Assert.Equal(WorkspaceOperationState.ManualRecoveryRequired, item.FinalState);
            Assert.Equal(expectedCode, item.DiagnosticCode);

            await AssertPreservedAfterFailureAsync(
                restoreHarness,
                fixture.OperationUuid,
                WorkspaceOperationState.ManualRecoveryRequired,
                injectedDetailsJson,
                fixture.QuarantineOpDir,
                before);
        }

        // Backup ArchiveStaged -> WorkspaceRecoveryException preserving all files & details_json verbatim.
        using (BackupRestoreTestHarness backupHarness = new())
        {
            CrashedBackupFixture fixture = await SetupCrashedBackupAtStateAsync(backupHarness, WorkspaceOperationState.ArchiveStaged, isCrossVolume: false);
            await OverwriteOperationDetailsJsonAsync(backupHarness, fixture.OperationUuid, injectedDetailsJson);
            PreservedFilesSnapshot before = await CaptureBackupFixtureSnapshotAsync(backupHarness, fixture);

            WorkspaceRecoveryException ex = await Assert.ThrowsAsync<WorkspaceRecoveryException>(
                () => backupHarness.RecoveryService.RecoverWorkspaceAsync());
            Assert.Equal(expectedCode, ex.FailureCode);

            await AssertPreservedAfterFailureAsync(
                backupHarness,
                fixture.OperationUuid,
                WorkspaceOperationState.ArchiveStaged,
                injectedDetailsJson,
                fixture.QuarantineOpDir,
                before);
        }
    }

    [Fact]
    public async Task SC_16_To_19_CrossVolumeBackupPartPathMismatchOutsideUuidAndJunctionReparse_FailsClosedPreservingAll()
    {
        // SC-16: Same directory, wrong filename.
        using (BackupRestoreTestHarness h16 = new())
        {
            CrashedBackupFixture f = await SetupCrashedBackupAtStateAsync(h16, WorkspaceOperationState.ArchiveStaged, isCrossVolume: true);
            string wrongNamePart = Path.Combine(Path.GetDirectoryName(f.DestArchivePath)!, $"other.abak.{f.OperationUuid}.part");
            await File.WriteAllBytesAsync(wrongNamePart, Encoding.UTF8.GetBytes("WRONG-NAME-PART"));
            string badJson = BuildCrossVolumeBackupDetailsJson(h16, wrongNamePart, recoveryAttempts: 0);
            await OverwriteOperationDetailsJsonAsync(h16, f.OperationUuid, badJson);

            PreservedFilesSnapshot before = await CaptureBackupFixtureSnapshotAsync(h16, f, extraTrackedFiles: [wrongNamePart]);
            WorkspaceRecoveryException ex = await Assert.ThrowsAsync<WorkspaceRecoveryException>(() => h16.RecoveryService.RecoverWorkspaceAsync());
            Assert.Equal("RECOVERY_BACKUP_TEMP_PART_PATH_MISMATCH", ex.FailureCode);
            await AssertPreservedAfterFailureAsync(h16, f.OperationUuid, WorkspaceOperationState.ArchiveStaged, badJson, f.QuarantineOpDir, before);
        }

        // SC-17: Outside approved destination directory AND .. traversal.
        using (BackupRestoreTestHarness h17 = new())
        {
            CrashedBackupFixture f = await SetupCrashedBackupAtStateAsync(h17, WorkspaceOperationState.ArchiveStaged, isCrossVolume: true);
            string outsideDir = Path.Combine(h17.ExternalRoot, "outside_dir");
            Directory.CreateDirectory(outsideDir);
            string outsidePart = Path.Combine(outsideDir, $"{Path.GetFileName(f.DestArchivePath)}.{f.OperationUuid}.part");
            await File.WriteAllBytesAsync(outsidePart, Encoding.UTF8.GetBytes("OUTSIDE-PART"));

            foreach (string candidate in new[]
            {
                outsidePart,
                Path.Combine(Path.GetDirectoryName(f.DestArchivePath)!, "..", "outside_dir", $"{Path.GetFileName(f.DestArchivePath)}.{f.OperationUuid}.part")
            })
            {
                string badJson = BuildCrossVolumeBackupDetailsJson(h17, candidate, recoveryAttempts: 0);
                await OverwriteOperationDetailsJsonAsync(h17, f.OperationUuid, badJson);
                PreservedFilesSnapshot before = await CaptureBackupFixtureSnapshotAsync(
                    h17,
                    f,
                    extraTrackedFiles: [outsidePart],
                    extraTrackedDirectories: [outsideDir]);

                WorkspaceRecoveryException ex = await Assert.ThrowsAsync<WorkspaceRecoveryException>(() => h17.RecoveryService.RecoverWorkspaceAsync());
                Assert.Equal("RECOVERY_BACKUP_TEMP_PART_PATH_MISMATCH", ex.FailureCode);
                await AssertPreservedAfterFailureAsync(h17, f.OperationUuid, WorkspaceOperationState.ArchiveStaged, badJson, f.QuarantineOpDir, before);
            }
        }

        // SC-18: Operation UUID mismatch in .part filename.
        using (BackupRestoreTestHarness h18 = new())
        {
            CrashedBackupFixture f = await SetupCrashedBackupAtStateAsync(h18, WorkspaceOperationState.ArchiveStaged, isCrossVolume: true);
            string foreignUuid = Guid.NewGuid().ToString("D").ToLowerInvariant();
            string foreignPart = $"{f.DestArchivePath}.{foreignUuid}.part";
            await File.WriteAllBytesAsync(foreignPart, Encoding.UTF8.GetBytes("FOREIGN-UUID-PART"));
            string badJson = BuildCrossVolumeBackupDetailsJson(h18, foreignPart, recoveryAttempts: 0);
            await OverwriteOperationDetailsJsonAsync(h18, f.OperationUuid, badJson);

            PreservedFilesSnapshot before = await CaptureBackupFixtureSnapshotAsync(h18, f, extraTrackedFiles: [foreignPart]);
            WorkspaceRecoveryException ex = await Assert.ThrowsAsync<WorkspaceRecoveryException>(() => h18.RecoveryService.RecoverWorkspaceAsync());
            Assert.Equal("RECOVERY_BACKUP_TEMP_PART_PATH_MISMATCH", ex.FailureCode);
            await AssertPreservedAfterFailureAsync(h18, f.OperationUuid, WorkspaceOperationState.ArchiveStaged, badJson, f.QuarantineOpDir, before);
        }

        // SC-19: Reparse-point / NTFS junction substitution on .part ancestor directory AND UnsafePath probe!
        using (BackupRestoreTestHarness h19 = new())
        {
            CrashedBackupFixture f = await SetupCrashedBackupAtStateAsync(h19, WorkspaceOperationState.ArchiveStaged, isCrossVolume: true);
            string originalDetails = (await h19.ReadOperationAsync(f.OperationUuid))!.DetailsJson;
            PreservedFilesSnapshot before19a = await CaptureBackupFixtureSnapshotAsync(h19, f);

            // Subcase 19a: Injected UnsafePath probe on .part -> fail closed without deleting .staging or .part, and do NOT acknowledge abandoned mutex.
            WorkspaceRecoveryService unsafePartProbeRecovery = new(
                h19.Options,
                h19.ConnectionFactory,
                h19.WorkspaceLock,
                h19.MigrationRunner,
                archiveLimits: null,
                availabilityProbe: (path, expectedVol) => path.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
                    ? new ExternalArchiveAvailabilityProbeResult(ExternalArchiveAvailabilityStatus.UnsafePath, path, null, "PATH_REPARSE_POINT")
                    : WorkspacePathGuard.ProbeExternalArchiveAvailability(path, expectedVol));

            using (Mutex keeper = AbandonWorkspaceMutexDeterministically(h19.WorkspaceLock.MutexName))
            await using (IWorkspaceLockHandle abandonedHandle = await h19.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5)))
            {
                GC.KeepAlive(keeper);
                WorkspaceRecoveryException exProbe = await Assert.ThrowsAsync<WorkspaceRecoveryException>(
                    () => unsafePartProbeRecovery.RecoverWorkspaceAsync(abandonedHandle));
                Assert.Equal("RECOVERY_BACKUP_TEMP_PART_UNSAFE_PATH", exProbe.FailureCode);
                Assert.False(abandonedHandle.IsAbandonedRecoveryCompleted);
            }

            await AssertPreservedAfterFailureAsync(h19, f.OperationUuid, WorkspaceOperationState.ArchiveStaged, originalDetails, f.QuarantineOpDir, before19a);

            // Subcase 19b: Real NTFS junction substituted in place of the destination directory!
            string destDir = Path.GetDirectoryName(f.DestArchivePath)!;
            string realTargetDir = Path.Combine(h19.ExternalRoot, "junction_real_target");
            Directory.Move(destDir, realTargetDir);
            CreateNtfsDirectoryJunction(destDir, realTargetDir);

            try
            {
                PreservedFilesSnapshot before19b = await CaptureFileSnapshotAsync(
                    trackedFiles: [f.LiveDbPath, f.StagingSentinelPath, Path.Combine(realTargetDir, Path.GetFileName(f.OwnedPartPath!))],
                    trackedDirectories:
                    [
                        h19.Options.PathGuard.GetCompanyDirectoryPath(CompanyIdAlpha),
                        h19.Options.PathGuard.GetStagingOperationDirectory(f.OperationUuid),
                        Path.Combine(h19.WorkspaceRoot, WorkspacePathGuard.QuarantineFolderName),
                        realTargetDir
                    ]);

                using Mutex keeperJ = AbandonWorkspaceMutexDeterministically(h19.WorkspaceLock.MutexName);
                await using IWorkspaceLockHandle abandonedHandleJ = await h19.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
                GC.KeepAlive(keeperJ);

                WorkspaceRecoveryException exJunc = await Assert.ThrowsAsync<WorkspaceRecoveryException>(
                    () => h19.RecoveryService.RecoverWorkspaceAsync(abandonedHandleJ));
                Assert.Equal("RECOVERY_BACKUP_UNSAFE_DESTINATION", exJunc.FailureCode);
                Assert.False(abandonedHandleJ.IsAbandonedRecoveryCompleted);

                await AssertPreservedAfterFailureAsync(h19, f.OperationUuid, WorkspaceOperationState.ArchiveStaged, originalDetails, f.QuarantineOpDir, before19b);
            }
            finally
            {
                // Remove junction safely (Directory.Delete on junction removes only the link, not target contents).
                if (Directory.Exists(destDir))
                {
                    Directory.Delete(destDir, recursive: false);
                }
            }
        }
    }

    [Fact]
    public async Task SC_20_AbandonedMutex_NotAcknowledgedWhenPreSwapOrBackupFailsClosed()
    {
        // Pre-swap Restore Staged with corrupt details -> throws WorkspaceRecoveryException & abandoned lock NOT acknowledged.
        using (BackupRestoreTestHarness hRestore = new())
        {
            CrashedRestoreFixture f = await SetupCrashedRestoreAtStateAsync(hRestore, WorkspaceOperationState.Staged);
            await OverwriteOperationDetailsJsonAsync(hRestore, f.OperationUuid, "{bad-json");
            PreservedFilesSnapshot before = await CaptureRestoreFixtureSnapshotAsync(hRestore, f);

            using Mutex keeper = AbandonWorkspaceMutexDeterministically(hRestore.WorkspaceLock.MutexName);
            await using IWorkspaceLockHandle handle = await hRestore.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
            GC.KeepAlive(keeper);

            WorkspaceRecoveryException ex = await Assert.ThrowsAsync<WorkspaceRecoveryException>(
                () => hRestore.RecoveryService.RecoverWorkspaceAsync(handle));
            Assert.Equal("RECOVERY_DETAILS_MALFORMED_JSON", ex.FailureCode);
            Assert.False(handle.IsAbandonedRecoveryCompleted);

            await AssertPreservedAfterFailureAsync(hRestore, f.OperationUuid, WorkspaceOperationState.Staged, "{bad-json", f.QuarantineOpDir, before);
        }

        // Backup ArchiveStaged with corrupt details -> throws WorkspaceRecoveryException & abandoned lock NOT acknowledged.
        using (BackupRestoreTestHarness hBackup = new())
        {
            CrashedBackupFixture f = await SetupCrashedBackupAtStateAsync(hBackup, WorkspaceOperationState.ArchiveStaged, isCrossVolume: false);
            await OverwriteOperationDetailsJsonAsync(hBackup, f.OperationUuid, "{bad-json");
            PreservedFilesSnapshot before = await CaptureBackupFixtureSnapshotAsync(hBackup, f);

            using Mutex keeper = AbandonWorkspaceMutexDeterministically(hBackup.WorkspaceLock.MutexName);
            await using IWorkspaceLockHandle handle = await hBackup.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
            GC.KeepAlive(keeper);

            WorkspaceRecoveryException ex = await Assert.ThrowsAsync<WorkspaceRecoveryException>(
                () => hBackup.RecoveryService.RecoverWorkspaceAsync(handle));
            Assert.Equal("RECOVERY_DETAILS_MALFORMED_JSON", ex.FailureCode);
            Assert.False(handle.IsAbandonedRecoveryCompleted);

            await AssertPreservedAfterFailureAsync(hBackup, f.OperationUuid, WorkspaceOperationState.ArchiveStaged, "{bad-json", f.QuarantineOpDir, before);
        }
    }

    [Fact]
    public async Task SC_SnapshotVerifier_DetectsUnexpectedFilesDeletedEmptyDirsTypeChangesAndContentModifications()
    {
        using BackupRestoreTestHarness harness = new();
        string root = Path.Combine(harness.ExternalRoot, "snapshot_probe");
        string nestedDir = Path.Combine(root, "nested");
        string emptyDir = Path.Combine(root, "empty_sub");
        string trackedFile = Path.Combine(nestedDir, "data.bin");
        Directory.CreateDirectory(nestedDir);
        Directory.CreateDirectory(emptyDir);
        await File.WriteAllBytesAsync(trackedFile, Encoding.UTF8.GetBytes("ORIGINAL"));

        PreservedFilesSnapshot baseline = await CaptureFileSnapshotAsync(
            trackedFiles: [trackedFile],
            trackedDirectories: [root]);

        // Unchanged tree passes.
        await AssertDirectoryTreesAndFilesUnchangedAsync(baseline);

        // 1. Unexpected file created inside tracked directory tree MUST be detected.
        string unexpectedFile = Path.Combine(emptyDir, "rogue.tmp");
        await File.WriteAllBytesAsync(unexpectedFile, Encoding.UTF8.GetBytes("ROGUE"));
        await Assert.ThrowsAnyAsync<Xunit.Sdk.XunitException>(() => AssertDirectoryTreesAndFilesUnchangedAsync(baseline));
        File.Delete(unexpectedFile);

        // 2. Deleted empty directory MUST be detected.
        Directory.Delete(emptyDir);
        await Assert.ThrowsAnyAsync<Xunit.Sdk.XunitException>(() => AssertDirectoryTreesAndFilesUnchangedAsync(baseline));
        Directory.CreateDirectory(emptyDir);

        // 3. Entry type change (empty directory replaced by file of same relative path) MUST be detected.
        Directory.Delete(emptyDir);
        await File.WriteAllBytesAsync(emptyDir, Encoding.UTF8.GetBytes("NOW-A-FILE"));
        await Assert.ThrowsAnyAsync<Xunit.Sdk.XunitException>(() => AssertDirectoryTreesAndFilesUnchangedAsync(baseline));
        File.Delete(emptyDir);
        Directory.CreateDirectory(emptyDir);

        // 4. Single-byte content modification in nested file MUST be detected.
        await File.WriteAllBytesAsync(trackedFile, Encoding.UTF8.GetBytes("MODIFIED"));
        await Assert.ThrowsAnyAsync<Xunit.Sdk.XunitException>(() => AssertDirectoryTreesAndFilesUnchangedAsync(baseline));
    }

    [Fact]
    public async Task SC_21_1_RestoreStaged_RecoveryAttemptsAllSevenVariants() =>
        await VerifyRestoreRecoveryAttemptsAllSevenVariantsAsync(WorkspaceOperationState.Staged);

    [Fact]
    public async Task SC_21_2_RestoreQuiesced_RecoveryAttemptsAllSevenVariants() =>
        await VerifyRestoreRecoveryAttemptsAllSevenVariantsAsync(WorkspaceOperationState.Quiesced);

    [Fact]
    public async Task SC_21_3_RestoreLiveBackedUp_RecoveryAttemptsAllSevenVariants() =>
        await VerifyRestoreRecoveryAttemptsAllSevenVariantsAsync(WorkspaceOperationState.LiveBackedUp);

    [Fact]
    public async Task SC_21_4_RestoreTargetReplaced_RecoveryAttemptsAllSevenVariants() =>
        await VerifyRestoreRecoveryAttemptsAllSevenVariantsAsync(WorkspaceOperationState.TargetReplaced);

    [Fact]
    public async Task SC_21_5_RestoreRollbackInProgress_RecoveryAttemptsAllSevenVariants() =>
        await VerifyRestoreRecoveryAttemptsAllSevenVariantsAsync(WorkspaceOperationState.RollbackInProgress);

    [Fact]
    public async Task SC_21_6_RestoreRegistryCommitted_RecoveryAttemptsAllSevenVariants() =>
        await VerifyRestoreRecoveryAttemptsAllSevenVariantsAsync(WorkspaceOperationState.RegistryCommitted);

    [Fact]
    public async Task SC_21_7_BackupStaged_RecoveryAttemptsAllSevenVariants() =>
        await VerifyBackupRecoveryAttemptsAllSevenVariantsAsync(WorkspaceOperationState.Staged, isCrossVolume: false);

    [Fact]
    public async Task SC_21_8_BackupArchiveStaged_RecoveryAttemptsAllSevenVariants()
    {
        // Same-volume published .abak AND cross-volume flushed .part.
        await VerifyBackupRecoveryAttemptsAllSevenVariantsAsync(WorkspaceOperationState.ArchiveStaged, isCrossVolume: false);
        await VerifyBackupRecoveryAttemptsAllSevenVariantsAsync(WorkspaceOperationState.ArchiveStaged, isCrossVolume: true);
    }

    private enum SnapshotEntryKind
    {
        File = 0,
        Directory = 1,
        ReparsePoint = 2
    }

    private sealed record SnapshotEntry(
        string RelativePath,
        SnapshotEntryKind Kind,
        string? Sha256);

    private sealed record DirectoryTreeSnapshot(
        string RootPath,
        bool RootExists,
        IReadOnlyDictionary<string, SnapshotEntry> Entries);

    private sealed record PreservedFilesSnapshot(
        IReadOnlyDictionary<string, string?> TrackedFileSha256,
        IReadOnlyList<DirectoryTreeSnapshot> TrackedDirectoryTrees);

    private sealed record CrashedRestoreFixture(
        string OperationUuid,
        string LiveDbPath,
        string PreRestoreDbPath,
        string StagingDbPath,
        string QuarantineOpDir);

    private sealed record CrashedBackupFixture(
        string OperationUuid,
        string LiveDbPath,
        string DestArchivePath,
        string? OwnedPartPath,
        string? StagingSentinelPath,
        string QuarantineOpDir);

    /// <summary>
    /// Exercises all seven Revision 4 <c>SC-21</c> <c>recoveryAttempts</c> variant categories for the given Restore state:
    /// (a) missing property, (b) explicit JSON <c>null</c>, (c) negative integer (<c>-1</c>),
    /// (d) non-integer types (string <c>"1"</c>, boolean <c>true</c>, floating-point <c>1.5</c>),
    /// (e) Int32 overflow (<c>2147483648</c> and <c>9999999999999999999</c>),
    /// (f) valid zero (<c>0</c>), and (g) valid positive integer (<c>3</c>).
    /// Total: 8 invalid sub-cases across categories (a)-(e) plus 2 valid cases (f)-(g) per state.
    /// </summary>
    private static async Task VerifyRestoreRecoveryAttemptsAllSevenVariantsAsync(WorkspaceOperationState state)
    {
        bool isPreSwap = state is WorkspaceOperationState.Staged or WorkspaceOperationState.Quiesced;
        bool isRegistryCommitted = state == WorkspaceOperationState.RegistryCommitted;
        string hadLiveToken = isPreSwap ? "null" : "true";

        // Categories (a)-(e): 8 explicit invalid sub-cases covering missing, explicit null, negative,
        // non-integer (string, boolean, float), and Int32 overflow (int.MaxValue + 1, 64-bit overflow).
        (string Category, string? RecoveryAttemptsFragment, string ExpectedErrorCode)[] invalidVariants =
        [
            ("a_missing", null, "RECOVERY_DETAILS_MISSING_RECOVERY_ATTEMPTS"),
            ("b_explicit_null", "null", "RECOVERY_DETAILS_NULL_RECOVERY_ATTEMPTS"),
            ("c_negative", "-1", "RECOVERY_DETAILS_INVALID_RECOVERY_ATTEMPTS"),
            ("d_non_integer_string", "\"1\"", "RECOVERY_DETAILS_INVALID_PROPERTY_TYPE"),
            ("d_non_integer_boolean", "true", "RECOVERY_DETAILS_INVALID_PROPERTY_TYPE"),
            ("d_non_integer_float", "1.5", "RECOVERY_DETAILS_INVALID_PROPERTY_TYPE"),
            ("e_overflow_int32_plus_one", "2147483648", "RECOVERY_DETAILS_INVALID_PROPERTY_TYPE"),
            ("e_overflow_large", "9999999999999999999", "RECOVERY_DETAILS_INVALID_PROPERTY_TYPE")
        ];

        foreach ((string _, string? fragment, string expectedCode) in invalidVariants)
        {
            using BackupRestoreTestHarness harness = new();
            CrashedRestoreFixture fixture = await SetupCrashedRestoreAtStateAsync(harness, state, useV1Archive: isRegistryCommitted);
            string json = BuildRestoreDetailsJson(hadLiveToken, fragment);
            await OverwriteOperationDetailsJsonAsync(harness, fixture.OperationUuid, json);

            PreservedFilesSnapshot before = await CaptureRestoreFixtureSnapshotAsync(harness, fixture);

            if (isPreSwap)
            {
                using Mutex keeper = AbandonWorkspaceMutexDeterministically(harness.WorkspaceLock.MutexName);
                await using IWorkspaceLockHandle abandonedHandle = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
                GC.KeepAlive(keeper);

                WorkspaceRecoveryException ex = await Assert.ThrowsAsync<WorkspaceRecoveryException>(
                    () => harness.RecoveryService.RecoverWorkspaceAsync(abandonedHandle));
                Assert.Equal(expectedCode, ex.FailureCode);
                Assert.False(abandonedHandle.IsAbandonedRecoveryCompleted);

                await AssertPreservedAfterFailureAsync(harness, fixture.OperationUuid, state, json, fixture.QuarantineOpDir, before);
            }
            else
            {
                WorkspaceRecoverySummary summary = await harness.RecoveryService.RecoverWorkspaceAsync();
                WorkspaceRecoveryItemResult item = Assert.Single(summary.Items);
                Assert.Equal(state, item.InitialState);
                Assert.Equal(WorkspaceOperationState.ManualRecoveryRequired, item.FinalState);
                Assert.Equal(WorkspaceRecoveryOutcome.ManualRecoveryRequired, item.Outcome);
                Assert.Equal(expectedCode, item.DiagnosticCode);

                if (isRegistryCommitted)
                {
                    Assert.Equal(1, (await harness.MigrationRunner.InspectCompanySchemaAsync(CompanyIdAlpha)).CurrentVersion);
                }

                await AssertPreservedAfterFailureAsync(
                    harness,
                    fixture.OperationUuid,
                    WorkspaceOperationState.ManualRecoveryRequired,
                    json,
                    fixture.QuarantineOpDir,
                    before);
            }
        }

        // Categories (f)-(g): valid recoveryAttempts = 0 and valid positive integer = 3 must succeed identically.
        foreach (int validAttempts in new[] { 0, 3 })
        {
            using BackupRestoreTestHarness harness = new();
            CrashedRestoreFixture fixture = await SetupCrashedRestoreAtStateAsync(harness, state, useV1Archive: isRegistryCommitted);
            string validJson = BuildRestoreDetailsJson(hadLiveToken, validAttempts.ToString(CultureInfo.InvariantCulture));
            await OverwriteOperationDetailsJsonAsync(harness, fixture.OperationUuid, validJson);

            WorkspaceRecoverySummary summary = await harness.RecoveryService.RecoverWorkspaceAsync();
            WorkspaceRecoveryItemResult item = Assert.Single(summary.Items);
            WorkspaceOperationState expectedTerminal = isRegistryCommitted
                ? WorkspaceOperationState.Completed
                : WorkspaceOperationState.RolledBack;
            Assert.Equal(expectedTerminal, item.FinalState);

            if (isRegistryCommitted)
            {
                int latestVer = MigrationScriptDefinition.LoadBuiltInManifest(DatabaseKind.Company).Count;
                Assert.Equal(latestVer, (await harness.MigrationRunner.InspectCompanySchemaAsync(CompanyIdAlpha)).CurrentVersion);
            }
            else
            {
                Assert.Equal("Current Live Co", await harness.ReadCompanyLegalNameAsync(CompanyIdAlpha));
            }
        }
    }

    /// <summary>
    /// Exercises all seven Revision 4 <c>SC-21</c> <c>recoveryAttempts</c> variant categories for the given Backup state:
    /// (a) missing property, (b) explicit JSON <c>null</c>, (c) negative integer (<c>-1</c>),
    /// (d) non-integer types (string <c>"1"</c>, boolean <c>true</c>, floating-point <c>1.5</c>),
    /// (e) Int32 overflow (<c>2147483648</c> and <c>9999999999999999999</c>),
    /// (f) valid zero (<c>0</c>), and (g) valid positive integer (<c>3</c>).
    /// Total: 8 invalid sub-cases across categories (a)-(e) plus 2 valid cases (f)-(g) per state.
    /// </summary>
    private static async Task VerifyBackupRecoveryAttemptsAllSevenVariantsAsync(
        WorkspaceOperationState state,
        bool isCrossVolume)
    {
        // Categories (a)-(e): 8 explicit invalid sub-cases covering missing, explicit null, negative,
        // non-integer (string, boolean, float), and Int32 overflow (int.MaxValue + 1, 64-bit overflow).
        (string Category, string? RecoveryAttemptsFragment, string ExpectedErrorCode)[] invalidVariants =
        [
            ("a_missing", null, "RECOVERY_DETAILS_MISSING_RECOVERY_ATTEMPTS"),
            ("b_explicit_null", "null", "RECOVERY_DETAILS_NULL_RECOVERY_ATTEMPTS"),
            ("c_negative", "-1", "RECOVERY_DETAILS_INVALID_RECOVERY_ATTEMPTS"),
            ("d_non_integer_string", "\"1\"", "RECOVERY_DETAILS_INVALID_PROPERTY_TYPE"),
            ("d_non_integer_boolean", "true", "RECOVERY_DETAILS_INVALID_PROPERTY_TYPE"),
            ("d_non_integer_float", "1.5", "RECOVERY_DETAILS_INVALID_PROPERTY_TYPE"),
            ("e_overflow_int32_plus_one", "2147483648", "RECOVERY_DETAILS_INVALID_PROPERTY_TYPE"),
            ("e_overflow_large", "9999999999999999999", "RECOVERY_DETAILS_INVALID_PROPERTY_TYPE")
        ];

        foreach ((string _, string? fragment, string expectedCode) in invalidVariants)
        {
            using BackupRestoreTestHarness harness = new();
            CrashedBackupFixture fixture = await SetupCrashedBackupAtStateAsync(harness, state, isCrossVolume);
            string json = BuildBackupDetailsJsonWithAttempts(harness, isCrossVolume, fixture.OwnedPartPath, fragment);
            await OverwriteOperationDetailsJsonAsync(harness, fixture.OperationUuid, json);

            PreservedFilesSnapshot before = await CaptureBackupFixtureSnapshotAsync(harness, fixture);

            using Mutex keeper = AbandonWorkspaceMutexDeterministically(harness.WorkspaceLock.MutexName);
            await using IWorkspaceLockHandle abandonedHandle = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
            GC.KeepAlive(keeper);

            WorkspaceRecoveryException ex = await Assert.ThrowsAsync<WorkspaceRecoveryException>(
                () => harness.RecoveryService.RecoverWorkspaceAsync(abandonedHandle));
            Assert.Equal(expectedCode, ex.FailureCode);
            Assert.False(abandonedHandle.IsAbandonedRecoveryCompleted);

            await AssertPreservedAfterFailureAsync(harness, fixture.OperationUuid, state, json, fixture.QuarantineOpDir, before);
        }

        // Categories (f)-(g): valid recoveryAttempts = 0 and valid positive integer = 3 must recover cleanly.
        foreach (int validAttempts in new[] { 0, 3 })
        {
            using BackupRestoreTestHarness harness = new();
            CrashedBackupFixture fixture = await SetupCrashedBackupAtStateAsync(harness, state, isCrossVolume);
            string validJson = BuildBackupDetailsJsonWithAttempts(
                harness,
                isCrossVolume,
                fixture.OwnedPartPath,
                validAttempts.ToString(CultureInfo.InvariantCulture));
            await OverwriteOperationDetailsJsonAsync(harness, fixture.OperationUuid, validJson);

            WorkspaceRecoverySummary summary = await harness.RecoveryService.RecoverWorkspaceAsync();
            WorkspaceRecoveryItemResult item = Assert.Single(summary.Items);
            WorkspaceOperationState expectedTerminal = state == WorkspaceOperationState.Staged
                ? WorkspaceOperationState.Failed
                : WorkspaceOperationState.Completed;
            Assert.Equal(expectedTerminal, item.FinalState);
        }
    }

    private static async Task<CrashedRestoreFixture> SetupCrashedRestoreAtStateAsync(
        BackupRestoreTestHarness harness,
        WorkspaceOperationState targetState,
        bool useV1Archive = false)
    {
        await harness.MigrationRunner.MigrateRegistryAsync();
        if (useV1Archive)
        {
            IReadOnlyList<MigrationScriptDefinition> fullManifest = MigrationScriptDefinition.LoadBuiltInManifest(DatabaseKind.Company);
            SqliteMigrationRunner v1Runner = new(
                harness.Options,
                harness.ConnectionFactory,
                harness.WorkspaceLock,
                registryManifest: null,
                companyManifest: [fullManifest[0]],
                faultHook: null);
            await v1Runner.MigrateCompanyAsync(CompanyIdAlpha);
            await harness.InsertRegistryCompanyRowAsync(CompanyIdAlpha, "Archived Snapshot Co");
            await harness.SeedCompanyDomainDataAsync(CompanyIdAlpha, "Archived Snapshot Co", "ACC-ARC", "Party Arc");
        }
        else
        {
            await harness.MigrationRunner.MigrateCompanyAsync(CompanyIdAlpha);
            await harness.InsertRegistryCompanyRowAsync(CompanyIdAlpha, "Archived Snapshot Co");
            await harness.SeedCompanyDomainDataAsync(CompanyIdAlpha, "Archived Snapshot Co", "ACC-ARC", "Party Arc");
        }

        string archivePath = Path.Combine(harness.ExternalRoot, $"restore_src_{Guid.NewGuid():N}.abak");
        await harness.BackupService.CreateBackupAsync(CompanyIdAlpha, archivePath);

        if (useV1Archive)
        {
            await harness.MigrationRunner.MigrateCompanyAsync(CompanyIdAlpha);
        }

        await harness.UpdateCompanyDisplayNameInLiveAndRegistryAsync(CompanyIdAlpha, "Current Live Co", "Party Current");

        RestoreFaultStage crashStage = targetState switch
        {
            WorkspaceOperationState.Staged => RestoreFaultStage.AfterStaged,
            WorkspaceOperationState.Quiesced => RestoreFaultStage.AfterQuiescedBeforeHandleProbe,
            WorkspaceOperationState.LiveBackedUp => RestoreFaultStage.AfterLiveBackedUp,
            WorkspaceOperationState.TargetReplaced or WorkspaceOperationState.RollbackInProgress => RestoreFaultStage.AfterTargetReplaced,
            WorkspaceOperationState.RegistryCommitted => RestoreFaultStage.AfterRegistryCommittedBeforePostChecks,
            _ => throw new ArgumentOutOfRangeException(nameof(targetState))
        };

        string? crashedOpUuid = null;
        WorkspaceRestoreService crashingRestore = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            harness.MigrationRunner,
            archiveLimits: null,
            faultHook: (stage, opUuid, _, _, _) =>
            {
                if (stage == crashStage)
                {
                    crashedOpUuid = opUuid;
                    throw new BackupSimulatedCrashException(stage.ToString());
                }
            });

        await Assert.ThrowsAsync<BackupSimulatedCrashException>(
            () => crashingRestore.RestoreBackupAsync(archivePath, CompanyIdAlpha));
        Assert.NotNull(crashedOpUuid);

        if (targetState == WorkspaceOperationState.RollbackInProgress)
        {
            WorkspaceRecoveryService crashMidRollback = new(
                harness.Options,
                harness.ConnectionFactory,
                harness.WorkspaceLock,
                harness.MigrationRunner,
                archiveLimits: null,
                faultHook: (stage, _, _) =>
                {
                    if (stage == RecoveryFaultStage.DuringRestoreRollbackBeforeComplete)
                    {
                        throw new BackupSimulatedCrashException(stage.ToString());
                    }
                });
            await Assert.ThrowsAsync<BackupSimulatedCrashException>(
                () => crashMidRollback.RecoverWorkspaceAsync());
        }

        string liveDbPath = harness.Options.PathGuard.GetCompanyDatabasePath(CompanyIdAlpha);
        string preRestoreDbPath = Path.Combine(
            harness.Options.PathGuard.GetPreRestoreOperationDirectory(crashedOpUuid!),
            WorkspacePathGuard.CompanyDatabaseFileName);
        string stagingDbPath = Path.Combine(
            harness.Options.PathGuard.GetStagingOperationDirectory(crashedOpUuid!),
            WorkspacePathGuard.CompanyDatabaseFileName);
        string quarantineOpDir = harness.Options.PathGuard.GetQuarantineOperationDirectory(crashedOpUuid!);

        return new CrashedRestoreFixture(crashedOpUuid!, liveDbPath, preRestoreDbPath, stagingDbPath, quarantineOpDir);
    }

    private static async Task<CrashedBackupFixture> SetupCrashedBackupAtStateAsync(
        BackupRestoreTestHarness harness,
        WorkspaceOperationState targetState,
        bool isCrossVolume)
    {
        await harness.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "Backup Crash Co");
        await harness.SeedCompanyDomainDataAsync(CompanyIdAlpha, "Backup Crash Co", "ACC-BKP", "Party Bkp");

        string destDir = Path.Combine(harness.ExternalRoot, $"bkp_dest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(destDir);
        string destArchivePath = Path.Combine(destDir, "company_backup.abak");

        BackupFaultStage crashStage = targetState == WorkspaceOperationState.Staged
            ? BackupFaultStage.AfterStagedBeforeSnapshot
            : isCrossVolume
                ? BackupFaultStage.AfterCrossVolumePartFlushBeforeRename
                : BackupFaultStage.AfterFinalArchivePublishedBeforeCompleted;

        string? opUuid = null;
        string? partPath = null;
        WorkspaceBackupService crashingBackup = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            archiveLimits: null,
            isCrossVolumeProvider: _ => isCrossVolume,
            faultHook: (stage, id, _, p) =>
            {
                if (stage == crashStage)
                {
                    opUuid = id;
                    partPath = p;
                    throw new BackupSimulatedCrashException(stage.ToString());
                }
            });

        await Assert.ThrowsAsync<BackupSimulatedCrashException>(
            () => crashingBackup.CreateBackupAsync(CompanyIdAlpha, destArchivePath));
        Assert.NotNull(opUuid);

        // Ensure a sentinel file exists in .staging/<op_uuid>/ when staging dir is present (or create it for Staged/ArchiveStaged checks).
        string stagingDir = harness.Options.PathGuard.GetStagingOperationDirectory(opUuid!);
        Directory.CreateDirectory(stagingDir);
        string sentinelPath = Path.Combine(stagingDir, "staging_sentinel.tmp");
        if (!File.Exists(sentinelPath))
        {
            await File.WriteAllBytesAsync(sentinelPath, Encoding.UTF8.GetBytes("STAGING-SENTINEL"));
        }

        string liveDbPath = harness.Options.PathGuard.GetCompanyDatabasePath(CompanyIdAlpha);
        string quarantineOpDir = harness.Options.PathGuard.GetQuarantineOperationDirectory(opUuid!);
        return new CrashedBackupFixture(opUuid!, liveDbPath, destArchivePath, partPath, sentinelPath, quarantineOpDir);
    }

    private static string BuildRestoreDetailsJson(string hadLiveToken, string? recoveryAttemptsFragment)
    {
        string attemptsPart = recoveryAttemptsFragment is null
            ? string.Empty
            : $",\"recoveryAttempts\":{recoveryAttemptsFragment}";
        return $"{{\"isSameVolume\":true,\"destinationTempPartPath\":null,\"destinationVolumeGuid\":null,\"destinationVolumeSerial\":null,\"hadLiveDatabase\":{hadLiveToken}{attemptsPart},\"diagnosticCode\":null,\"quarantinePath\":null,\"checkpointWarning\":null}}";
    }

    private static string BuildCrossVolumeBackupDetailsJson(
        BackupRestoreTestHarness harness,
        string tempPartPath,
        int recoveryAttempts) =>
        BuildBackupDetailsJsonWithAttempts(
            harness,
            isCrossVolume: true,
            tempPartPath: tempPartPath,
            recoveryAttemptsFragment: recoveryAttempts.ToString(CultureInfo.InvariantCulture));

    private static string BuildBackupDetailsJsonWithAttempts(
        BackupRestoreTestHarness harness,
        bool isCrossVolume,
        string? tempPartPath,
        string? recoveryAttemptsFragment)
    {
        WorkspaceVolumeIdentity vol = harness.Options.PathGuard.WorkspaceVolume;
        string escapedGuid = System.Text.Json.JsonSerializer.Serialize(vol.VolumeGuidPath);
        string partJson = isCrossVolume && tempPartPath is not null
            ? System.Text.Json.JsonSerializer.Serialize(tempPartPath)
            : "null";
        string attemptsPart = recoveryAttemptsFragment is null
            ? string.Empty
            : $",\"recoveryAttempts\":{recoveryAttemptsFragment}";
        string sameVolLiteral = isCrossVolume ? "false" : "true";

        return $"{{\"isSameVolume\":{sameVolLiteral},\"destinationTempPartPath\":{partJson},\"destinationVolumeGuid\":{escapedGuid},\"destinationVolumeSerial\":{vol.VolumeSerialNumber},\"hadLiveDatabase\":null{attemptsPart},\"diagnosticCode\":null,\"quarantinePath\":null,\"checkpointWarning\":null}}";
    }

    /// <summary>
    /// Test-only corruption injection helper: temporarily suspends <c>trg_workspace_ops_transition_guard</c>
    /// on the isolated temp <c>registry.db</c>, updates ONLY <c>details_json</c>, and restores the exact original
    /// trigger DDL from <c>sqlite_master</c> before recovery executes.
    /// </summary>
    private static async Task OverwriteOperationDetailsJsonAsync(
        BackupRestoreTestHarness harness,
        string operationUuid,
        string rawDetailsJson)
    {
        SqliteConnection.ClearAllPools();
        await using SqliteConnection reg = await harness.ConnectionFactory.OpenExistingRegistryWriteConnectionAsync();
        string? triggerSql;
        await using (SqliteCommand readTrig = reg.CreateCommand())
        {
            readTrig.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'trigger' AND name = 'trg_workspace_ops_transition_guard';";
            triggerSql = Convert.ToString(await readTrig.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
        }

        Assert.False(string.IsNullOrWhiteSpace(triggerSql));

        await using (SqliteCommand drop = reg.CreateCommand())
        {
            drop.CommandText = "DROP TRIGGER trg_workspace_ops_transition_guard;";
            await drop.ExecuteNonQueryAsync();
        }

        try
        {
            await using SqliteCommand upd = reg.CreateCommand();
            upd.CommandText = "UPDATE workspace_operations_log SET details_json = @Details WHERE operation_uuid = @Id;";
            upd.Parameters.AddWithValue("@Details", rawDetailsJson);
            upd.Parameters.AddWithValue("@Id", operationUuid);
            Assert.Equal(1, await upd.ExecuteNonQueryAsync());
        }
        finally
        {
            await using SqliteCommand restore = reg.CreateCommand();
            restore.CommandText = triggerSql!;
            await restore.ExecuteNonQueryAsync();
        }
    }

    private static Task<PreservedFilesSnapshot> CaptureRestoreFixtureSnapshotAsync(
        BackupRestoreTestHarness harness,
        CrashedRestoreFixture fixture) =>
        CaptureFileSnapshotAsync(
            trackedFiles: [fixture.LiveDbPath, fixture.PreRestoreDbPath, fixture.StagingDbPath],
            trackedDirectories:
            [
                harness.Options.PathGuard.GetCompanyDirectoryPath(CompanyIdAlpha),
                harness.Options.PathGuard.GetPreRestoreOperationDirectory(fixture.OperationUuid),
                harness.Options.PathGuard.GetStagingOperationDirectory(fixture.OperationUuid),
                Path.Combine(harness.WorkspaceRoot, WorkspacePathGuard.QuarantineFolderName)
            ]);

    private static Task<PreservedFilesSnapshot> CaptureBackupFixtureSnapshotAsync(
        BackupRestoreTestHarness harness,
        CrashedBackupFixture fixture,
        IReadOnlyList<string?>? extraTrackedFiles = null,
        IReadOnlyList<string?>? extraTrackedDirectories = null)
    {
        List<string?> files = [fixture.LiveDbPath, fixture.DestArchivePath, fixture.OwnedPartPath, fixture.StagingSentinelPath];
        if (extraTrackedFiles is not null)
        {
            files.AddRange(extraTrackedFiles);
        }

        List<string?> dirs =
        [
            harness.Options.PathGuard.GetCompanyDirectoryPath(CompanyIdAlpha),
            harness.Options.PathGuard.GetStagingOperationDirectory(fixture.OperationUuid),
            Path.GetDirectoryName(fixture.DestArchivePath),
            Path.Combine(harness.WorkspaceRoot, WorkspacePathGuard.QuarantineFolderName)
        ];
        if (extraTrackedDirectories is not null)
        {
            dirs.AddRange(extraTrackedDirectories);
        }

        return CaptureFileSnapshotAsync(files, dirs);
    }

    private static async Task<PreservedFilesSnapshot> CaptureFileSnapshotAsync(
        IReadOnlyList<string?>? trackedFiles = null,
        IReadOnlyList<string?>? trackedDirectories = null)
    {
        SqliteConnection.ClearAllPools();

        Dictionary<string, string?> fileHashes = new(StringComparer.OrdinalIgnoreCase);
        if (trackedFiles is not null)
        {
            foreach (string? path in trackedFiles)
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    continue;
                }

                fileHashes[path] = File.Exists(path)
                    ? await BackupArchivePackage.ComputeFileSha256Async(path, CancellationToken.None)
                    : null;
            }
        }

        List<DirectoryTreeSnapshot> trees = [];
        HashSet<string> seenDirs = new(StringComparer.OrdinalIgnoreCase);
        if (trackedDirectories is not null)
        {
            foreach (string? dirPath in trackedDirectories)
            {
                if (string.IsNullOrWhiteSpace(dirPath) || !seenDirs.Add(dirPath))
                {
                    continue;
                }

                trees.Add(await CaptureDirectoryTreeSnapshotAsync(dirPath));
            }
        }

        return new PreservedFilesSnapshot(fileHashes, trees);
    }

    private static async Task<DirectoryTreeSnapshot> CaptureDirectoryTreeSnapshotAsync(string rootPath)
    {
        if (!Directory.Exists(rootPath))
        {
            return new DirectoryTreeSnapshot(rootPath, RootExists: false, new Dictionary<string, SnapshotEntry>(StringComparer.OrdinalIgnoreCase));
        }

        Dictionary<string, SnapshotEntry> entries = new(StringComparer.OrdinalIgnoreCase);
        await WalkDirectoryTreeAsync(rootPath, rootPath, entries);
        return new DirectoryTreeSnapshot(rootPath, RootExists: true, entries);
    }

    private static async Task WalkDirectoryTreeAsync(
        string rootPath,
        string currentDir,
        Dictionary<string, SnapshotEntry> entries)
    {
        foreach (string entryPath in Directory.EnumerateFileSystemEntries(currentDir))
        {
            string relPath = Path.GetRelativePath(rootPath, entryPath).Replace('\\', '/');
            FileAttributes attrs = File.GetAttributes(entryPath);

            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                entries[relPath] = new SnapshotEntry(relPath, SnapshotEntryKind.ReparsePoint, Sha256: null);
                continue;
            }

            if ((attrs & FileAttributes.Directory) != 0)
            {
                entries[relPath] = new SnapshotEntry(relPath, SnapshotEntryKind.Directory, Sha256: null);
                await WalkDirectoryTreeAsync(rootPath, entryPath, entries);
            }
            else
            {
                string sha = await BackupArchivePackage.ComputeFileSha256Async(entryPath, CancellationToken.None);
                entries[relPath] = new SnapshotEntry(relPath, SnapshotEntryKind.File, sha);
            }
        }
    }

    private static async Task AssertPreservedAfterFailureAsync(
        BackupRestoreTestHarness harness,
        string operationUuid,
        WorkspaceOperationState expectedJournalState,
        string expectedExactDetailsJson,
        string quarantineOpDir,
        PreservedFilesSnapshot before)
    {
        SqliteConnection.ClearAllPools();

        WorkspaceOperationRecord? row = await harness.ReadOperationAsync(operationUuid);
        Assert.NotNull(row);
        Assert.Equal(expectedJournalState, row!.State);
        Assert.Equal(expectedExactDetailsJson, row.DetailsJson);

        Assert.False(Directory.Exists(quarantineOpDir), $"Unexpected quarantine directory created: {quarantineOpDir}");
        await AssertDirectoryTreesAndFilesUnchangedAsync(before);
    }

    private static async Task AssertDirectoryTreesAndFilesUnchangedAsync(PreservedFilesSnapshot before)
    {
        SqliteConnection.ClearAllPools();

        foreach ((string path, string? expectedSha) in before.TrackedFileSha256)
        {
            if (expectedSha is null)
            {
                Assert.False(File.Exists(path), $"Unexpected file appeared during fail-closed recovery: {path}");
            }
            else
            {
                Assert.True(File.Exists(path), $"Protected file was deleted or moved: {path}");
                string actualSha = await BackupArchivePackage.ComputeFileSha256Async(path, CancellationToken.None);
                Assert.Equal(expectedSha, actualSha);
            }
        }

        foreach (DirectoryTreeSnapshot expectedTree in before.TrackedDirectoryTrees)
        {
            DirectoryTreeSnapshot actualTree = await CaptureDirectoryTreeSnapshotAsync(expectedTree.RootPath);
            Assert.Equal(expectedTree.RootExists, actualTree.RootExists);

            if (!expectedTree.RootExists)
            {
                continue;
            }

            // Detect any unexpected files or directories created during fail-closed recovery.
            foreach (string actualRel in actualTree.Entries.Keys)
            {
                Assert.True(
                    expectedTree.Entries.ContainsKey(actualRel),
                    $"Unexpected filesystem entry created under '{expectedTree.RootPath}': '{actualRel}'.");
            }

            // Detect any missing entries, type changes (file <-> directory <-> reparse), or file content changes.
            Assert.Equal(expectedTree.Entries.Count, actualTree.Entries.Count);
            foreach ((string relPath, SnapshotEntry expectedEntry) in expectedTree.Entries)
            {
                Assert.True(
                    actualTree.Entries.TryGetValue(relPath, out SnapshotEntry? actualEntry),
                    $"Protected filesystem entry removed under '{expectedTree.RootPath}': '{relPath}'.");
                Assert.Equal(expectedEntry.Kind, actualEntry!.Kind);
                Assert.Equal(expectedEntry.Sha256, actualEntry.Sha256);
            }
        }
    }

    private static void CreateNtfsDirectoryJunction(string junctionPath, string targetDirectory)
    {
        ProcessStartInfo psi = new()
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{junctionPath}\" \"{targetDirectory}\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using Process process = Process.Start(psi)!;
        process.WaitForExit(10_000);
        Assert.Equal(0, process.ExitCode);
    }

    private static IOException CreateDiskFullException() =>
        new("Simulated disk full error.", HrErrorDiskFull);

    /// <summary>
    /// Deterministically abandons the named OS mutex while holding a rooted second handle (<c>keeper</c>)
    /// on the calling thread so the kernel mutex object can NEVER be garbage-collected before
    /// <see cref="WorkspaceMutexLock.AcquireAsync"/> observes <see cref="AbandonedMutexException"/>.
    /// </summary>
    private static Mutex AbandonWorkspaceMutexDeterministically(string mutexName)
    {
        Mutex keeper = new(initiallyOwned: false, name: mutexName);
        Exception? threadError = null;
        using ManualResetEventSlim acquired = new(false);

        Thread abandoner = new(() =>
        {
            Mutex? owned = null;
            try
            {
                owned = new Mutex(initiallyOwned: false, name: mutexName);
                try
                {
                    owned.WaitOne();
                }
                catch (AbandonedMutexException)
                {
                    // Now owned by this thread; exit without releasing to abandon cleanly.
                }

                acquired.Set();
                // Keep 'owned' referenced until thread termination without calling ReleaseMutex or Dispose.
                GC.KeepAlive(owned);
            }
            catch (Exception ex)
            {
                threadError = ex;
                acquired.Set();
            }
        })
        {
            IsBackground = true,
            Name = "LedgerDesk-P94-TestMutexAbandoner"
        };

        abandoner.Start();
        Assert.True(acquired.Wait(TimeSpan.FromSeconds(10)));
        abandoner.Join(TimeSpan.FromSeconds(10));
        Assert.Null(threadError);
        return keeper;
    }
}

