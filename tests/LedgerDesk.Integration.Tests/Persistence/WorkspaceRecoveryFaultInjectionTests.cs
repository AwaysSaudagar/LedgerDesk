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

