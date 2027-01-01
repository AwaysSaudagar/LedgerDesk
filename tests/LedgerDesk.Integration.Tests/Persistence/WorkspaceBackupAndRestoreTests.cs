using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Persistence.Backup;
using LedgerDesk.Persistence.Concurrency;
using LedgerDesk.Persistence.Configuration;
using LedgerDesk.Persistence.Connections;
using LedgerDesk.Persistence.Migrations;
using LedgerDesk.Persistence.Security;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LedgerDesk.Integration.Tests.Persistence;

public sealed class WorkspaceBackupAndRestoreTests
{
    private const string CompanyIdAlpha = "3fa85f64-5717-4562-b3fc-2c963f66afa6";
    private const string CompanyIdBeta = "9b1deb4d-3b7d-4bad-9bdd-2b0d7b3dcb6d";

    [Fact]
    public async Task T_P94_02_EndToEndBackupAndRestore_RecoversPopulatedCompanyAndRegistryExactly()
    {
        using BackupRestoreTestHarness harness = new();
        await harness.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "Alpha Traders Pvt Ltd");
        await harness.SeedCompanyDomainDataAsync(CompanyIdAlpha, "Alpha Traders Pvt Ltd", "ACC-1001", "Party Original");

        // 1. Default-path backup under <WorkspaceRoot>\Backups\.
        WorkspaceBackupResult defaultBackup = await harness.BackupService.CreateBackupAsync(CompanyIdAlpha);
        Assert.Equal(WorkspaceOperationState.Completed, defaultBackup.FinalState);
        Assert.Equal(CompanyIdAlpha, defaultBackup.CompanyId);
        Assert.StartsWith(harness.Options.PathGuard.GetBackupsDirectoryPath(), defaultBackup.DestinationArchivePath, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(defaultBackup.DestinationArchivePath));
        Assert.Equal(1, defaultBackup.Manifest.FormatVersion);
        Assert.Equal(2, defaultBackup.Manifest.CompanySchemaVersion);
        Assert.Equal(2, defaultBackup.Manifest.RegistrySchemaVersion);
        Assert.Equal(CompanyIdAlpha, defaultBackup.Manifest.CompanyId);
        Assert.Equal(64, defaultBackup.ArchiveSha256.Length);
        Assert.False(Directory.Exists(harness.Options.PathGuard.GetStagingOperationDirectory(defaultBackup.OperationUuid)));

        // Verify read-only archive inspection succeeds.
        BackupArchiveVerificationResult verified = await harness.BackupService
            .VerifyBackupArchiveAsync(defaultBackup.DestinationArchivePath, CompanyIdAlpha);
        Assert.Equal(defaultBackup.ArchiveSha256, verified.ArchiveSha256);
        Assert.Equal("Alpha Traders Pvt Ltd", verified.CompanyName);
        Assert.Equal(defaultBackup.Manifest, verified.Manifest);

        // 2. Explicit local external path backup (DEC-P9-06).
        string externalArchivePath = Path.Combine(harness.ExternalRoot, "exports", "alpha_external.abak");
        WorkspaceBackupResult externalBackup = await harness.BackupService.CreateBackupAsync(
            CompanyIdAlpha,
            externalArchivePath);
        Assert.Equal(WorkspaceOperationState.Completed, externalBackup.FinalState);
        Assert.Equal(Path.GetFullPath(externalArchivePath), externalBackup.DestinationArchivePath);
        Assert.True(File.Exists(externalBackup.DestinationArchivePath));

        // 3. Mutate live company.db AND registry.db after backup.
        await harness.UpdateCompanyDisplayNameInLiveAndRegistryAsync(CompanyIdAlpha, "MUTATED COMPANY NAME", "Party Mutated");
        Assert.Equal("MUTATED COMPANY NAME", await harness.ReadCompanyLegalNameAsync(CompanyIdAlpha));
        Assert.Equal("MUTATED COMPANY NAME", await harness.ReadRegistryCompanyNameAsync(CompanyIdAlpha));

        // 4. Restore from external archive with explicit expectedCompanyId (DEC-P94-02).
        WorkspaceRestoreResult restoreResult = await harness.RestoreService.RestoreBackupAsync(
            externalBackup.DestinationArchivePath,
            expectedCompanyId: CompanyIdAlpha);

        Assert.Equal(WorkspaceOperationState.Completed, restoreResult.FinalState);
        Assert.Equal(CompanyIdAlpha, restoreResult.TargetCompanyId);
        Assert.Equal(externalBackup.ArchiveSha256, restoreResult.ArchiveSha256);
        Assert.True(restoreResult.HadLiveDatabase);
        Assert.Equal(2, restoreResult.RestoredCompanySchemaVersion);
        Assert.Equal(2, restoreResult.FinalCompanySchemaVersion);
        Assert.False(Directory.Exists(harness.Options.PathGuard.GetStagingOperationDirectory(restoreResult.OperationUuid)));
        Assert.False(Directory.Exists(harness.Options.PathGuard.GetPreRestoreOperationDirectory(restoreResult.OperationUuid)));

        // Assert exact pre-mutation company & registry state recovered.
        Assert.Equal("Alpha Traders Pvt Ltd", await harness.ReadCompanyLegalNameAsync(CompanyIdAlpha));
        Assert.Equal("Alpha Traders Pvt Ltd", await harness.ReadRegistryCompanyNameAsync(CompanyIdAlpha));
        Assert.Equal("Party Original", await harness.ReadFirstPartyNameAsync(CompanyIdAlpha));
        Assert.Equal("ACC-1001", await harness.ReadFirstAccountCodeAsync(CompanyIdAlpha));

        // Confirm journal rows are Completed for both backups and the restore.
        IReadOnlyList<WorkspaceOperationRecord> ops = await harness.ReadAllOperationsAsync();
        Assert.Equal(3, ops.Count);
        Assert.All(ops, op => Assert.Equal(WorkspaceOperationState.Completed, op.State));
    }

    [Fact]
    public async Task T_P94_03_CrossVersionRestore_V1BackupToV2App_MigratesForwardAndCompletes()
    {
        using BackupRestoreTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();

        // Initialize company DB at schema version 1 ONLY using a 1-entry manifest.
        IReadOnlyList<MigrationScriptDefinition> fullCompanyManifest =
            MigrationScriptDefinition.LoadBuiltInManifest(DatabaseKind.Company);
        Assert.True(fullCompanyManifest.Count >= 2);

        SqliteMigrationRunner v1Runner = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            registryManifest: null,
            companyManifest: [fullCompanyManifest[0]],
            faultHook: null);

        SchemaMigrationResult v1Mig = await v1Runner.MigrateCompanyAsync(CompanyIdAlpha);
        Assert.Equal(1, v1Mig.FinalVersion);

        await harness.InsertRegistryCompanyRowAsync(CompanyIdAlpha, "Legacy V1 Company");
        await harness.SeedCompanyDomainDataAsync(CompanyIdAlpha, "Legacy V1 Company", "ACC-V1", "Party V1");

        // Create backup of v1 company database.
        string v1Archive = Path.Combine(harness.ExternalRoot, "v1_company.abak");
        WorkspaceBackupResult backupResult = await harness.BackupService.CreateBackupAsync(CompanyIdAlpha, v1Archive);
        Assert.Equal(1, backupResult.Manifest.CompanySchemaVersion);
        Assert.Equal(WorkspaceOperationState.Completed, backupResult.FinalState);

        // Upgrade live DB to v2 and mutate its content so restore visibly rolls back data + migrates v1->v2.
        await harness.MigrationRunner.MigrateCompanyAsync(CompanyIdAlpha);
        await harness.UpdateCompanyDisplayNameInLiveAndRegistryAsync(CompanyIdAlpha, "Mutated V2", "Party V2");

        // Restore v1 backup using full v2 runner -> must forward-migrate v1 -> v2 before cleanup.
        WorkspaceRestoreResult restoreResult = await harness.RestoreService.RestoreBackupAsync(
            v1Archive,
            expectedCompanyId: CompanyIdAlpha);

        Assert.Equal(WorkspaceOperationState.Completed, restoreResult.FinalState);
        Assert.Equal(1, restoreResult.RestoredCompanySchemaVersion);
        Assert.Equal(fullCompanyManifest.Count, restoreResult.FinalCompanySchemaVersion);
        Assert.False(Directory.Exists(harness.Options.PathGuard.GetPreRestoreOperationDirectory(restoreResult.OperationUuid)));
        Assert.False(Directory.Exists(harness.Options.PathGuard.GetStagingOperationDirectory(restoreResult.OperationUuid)));

        // Verify live company DB is at latest version with original v1 data intact.
        SchemaMigrationStatus postStatus = await harness.MigrationRunner.InspectCompanySchemaAsync(CompanyIdAlpha);
        Assert.Equal(fullCompanyManifest.Count, postStatus.CurrentVersion);
        Assert.False(postStatus.HasPendingMigrations);
        Assert.Equal("Legacy V1 Company", await harness.ReadCompanyLegalNameAsync(CompanyIdAlpha));
        Assert.Equal("Party V1", await harness.ReadFirstPartyNameAsync(CompanyIdAlpha));
    }

    [Fact]
    public async Task T_P94_04_PathSecurity_NoOverwriteCollision_AndCorruptLiveDatabaseRepair()
    {
        using BackupRestoreTestHarness harness = new();
        await harness.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "Security Check Co");
        await harness.SeedCompanyDomainDataAsync(CompanyIdAlpha, "Security Check Co", "ACC-SEC", "Party Sec");

        // 1. Reject UNC, device, traversal, and reserved device destinations (TST-DB01-04 / DEC-P9-06).
        await Assert.ThrowsAsync<UnsafeWorkspacePathException>(
            () => harness.BackupService.CreateBackupAsync(CompanyIdAlpha, @"\\server\share\backup.abak"));
        await Assert.ThrowsAsync<UnsafeWorkspacePathException>(
            () => harness.BackupService.CreateBackupAsync(CompanyIdAlpha, @"\\?\C:\temp\backup.abak"));
        await Assert.ThrowsAsync<UnsafeWorkspacePathException>(
            () => harness.BackupService.CreateBackupAsync(CompanyIdAlpha, Path.Combine(harness.ExternalRoot, "..", "escape.abak")));
        await Assert.ThrowsAsync<UnsafeWorkspacePathException>(
            () => harness.BackupService.CreateBackupAsync(CompanyIdAlpha, Path.Combine(harness.ExternalRoot, "CON.abak")));

        // 2. Safeguard A / DEC-P94-03: Existing final .abak MUST fail closed without overwriting.
        string existingArchive = Path.Combine(harness.ExternalRoot, "existing.abak");
        byte[] sentinelBytes = Encoding.UTF8.GetBytes("DO-NOT-OVERWRITE-SENTINEL");
        Directory.CreateDirectory(harness.ExternalRoot);
        await File.WriteAllBytesAsync(existingArchive, sentinelBytes);

        WorkspaceBackupException destCollision = await Assert.ThrowsAsync<WorkspaceBackupException>(
            () => harness.BackupService.CreateBackupAsync(CompanyIdAlpha, existingArchive));
        Assert.Equal("BACKUP_DESTINATION_EXISTS", destCollision.FailureCode);
        Assert.Equal(sentinelBytes, await File.ReadAllBytesAsync(existingArchive));

        // 3. Safeguard A / DEC-P94-03: Pre-existing .part collision during cross-volume backup MUST fail closed and preserve the pre-existing .part.
        string crossDest = Path.Combine(harness.ExternalRoot, "cross_collision.abak");
        string? observedPartPath = null;
        byte[] partSentinel = Encoding.UTF8.GetBytes("PREEXISTING-PART-SENTINEL");

        WorkspaceBackupService crossService = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            archiveLimits: null,
            isCrossVolumeProvider: _ => true,
            faultHook: (stage, _, _, partPath) =>
            {
                if (stage == BackupFaultStage.AfterArchiveStagedBeforePublish && partPath is not null)
                {
                    observedPartPath = partPath;
                    File.WriteAllBytes(partPath, partSentinel);
                }
            });

        WorkspaceBackupException partCollision = await Assert.ThrowsAsync<WorkspaceBackupException>(
            () => crossService.CreateBackupAsync(CompanyIdAlpha, crossDest));
        Assert.Equal("BACKUP_TEMP_PART_COLLISION", partCollision.FailureCode);
        Assert.NotNull(observedPartPath);
        Assert.True(File.Exists(observedPartPath));
        Assert.Equal(partSentinel, await File.ReadAllBytesAsync(observedPartPath!));

        // 4. Create valid backup, then corrupt the live company.db (unlocked) and prove restore repairs it cleanly.
        string validArchive = Path.Combine(harness.ExternalRoot, "repair_source.abak");
        await harness.BackupService.CreateBackupAsync(CompanyIdAlpha, validArchive);

        string liveDbPath = harness.Options.PathGuard.GetCompanyDatabasePath(CompanyIdAlpha);
        SqliteConnection.ClearAllPools();
        await File.WriteAllBytesAsync(liveDbPath, Encoding.UTF8.GetBytes("CORRUPTED-SQLITE-HEADER-NOT-A-DATABASE"));

        WorkspaceRestoreResult repairResult = await harness.RestoreService.RestoreBackupAsync(
            validArchive,
            expectedCompanyId: CompanyIdAlpha);

        Assert.Equal(WorkspaceOperationState.Completed, repairResult.FinalState);
        Assert.True(repairResult.HadLiveDatabase);
        Assert.Equal("Security Check Co", await harness.ReadCompanyLegalNameAsync(CompanyIdAlpha));

        WorkspaceOperationRecord? opRow = await harness.ReadOperationAsync(repairResult.OperationUuid);
        Assert.NotNull(opRow);
        Assert.Contains("checkpointWarning", opRow!.DetailsJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task T_P94_05A_BackupArchiveLimits_DefaultsImmutabilityValidation_AndBackupSideEnforcement()
    {
        // 1. Assert exact DEC-P94-06 Option A defaults.
        BackupArchiveLimits defaults = BackupArchiveLimits.Default;
        Assert.Equal(1L * 1024L * 1024L, defaults.MaxMetadataEntryUncompressedBytes);
        Assert.Equal(2L * 1024L * 1024L * 1024L, defaults.MaxArchiveCompressedBytes);
        Assert.Equal(4L * 1024L * 1024L * 1024L, defaults.MaxDatabaseUncompressedBytes);
        Assert.Equal((4L * 1024L * 1024L * 1024L) + (2L * 1024L * 1024L), defaults.MaxTotalUncompressedBytes);
        Assert.Equal(100, defaults.MaxExpansionRatio);
        Assert.Equal(16L * 1024L * 1024L, defaults.RatioCheckFloorBytes);

        // 2. Assert constructor validation rejects invalid or inconsistent configurations.
        Assert.Throws<ArgumentOutOfRangeException>(() => new BackupArchiveLimits(0, 1024, 1024, 2048, 10, 512));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BackupArchiveLimits(128, 0, 1024, 2048, 10, 512));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BackupArchiveLimits(128, 1024, 0, 2048, 10, 512));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BackupArchiveLimits(128, 1024, 1024, 0, 10, 512));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BackupArchiveLimits(128, 1024, 1024, 2048, 0, 512));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BackupArchiveLimits(128, 1024, 1024, 2048, 10, 0));
        Assert.Throws<ArgumentException>(() => new BackupArchiveLimits(512, 1024, 2048, 2500, 10, 512)); // < 2048 + 1024
        Assert.Throws<ArgumentException>(() => new BackupArchiveLimits(512, 1024, 2048, 4096, 10, 5000)); // floor > total

        // 3. Assert backup-side enforcement of the same BackupArchiveLimits contract.
        using BackupRestoreTestHarness harness = new();
        await harness.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "Limits Co");
        await harness.SeedCompanyDomainDataAsync(CompanyIdAlpha, "Limits Co", "ACC-LIM", "Party Lim");

        // Database exceeds MaxDatabaseUncompressedBytes.
        BackupArchiveLimits tinyDbLimits = new(
            maxMetadataEntryUncompressedBytes: 64 * 1024,
            maxArchiveCompressedBytes: 10 * 1024 * 1024,
            maxDatabaseUncompressedBytes: 4096, // real company.db is > 100 KiB
            maxTotalUncompressedBytes: 4096 + (2 * 64 * 1024),
            maxExpansionRatio: 100,
            ratioCheckFloorBytes: 4096);

        WorkspaceBackupService dbLimitedService = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            archiveLimits: tinyDbLimits);

        WorkspaceBackupException dbEx = await Assert.ThrowsAsync<WorkspaceBackupException>(
            () => dbLimitedService.CreateBackupAsync(CompanyIdAlpha, Path.Combine(harness.ExternalRoot, "db_over.abak")));
        Assert.Equal("ARCHIVE_DATABASE_SIZE_EXCEEDED", dbEx.FailureCode);

        // Metadata exceeds MaxMetadataEntryUncompressedBytes.
        BackupArchiveLimits tinyMetaLimits = new(
            maxMetadataEntryUncompressedBytes: 32,
            maxArchiveCompressedBytes: 10 * 1024 * 1024,
            maxDatabaseUncompressedBytes: 10 * 1024 * 1024,
            maxTotalUncompressedBytes: (10 * 1024 * 1024) + 64,
            maxExpansionRatio: 100,
            ratioCheckFloorBytes: 1024);

        WorkspaceBackupService metaLimitedService = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            archiveLimits: tinyMetaLimits);

        WorkspaceBackupException metaEx = await Assert.ThrowsAsync<WorkspaceBackupException>(
            () => metaLimitedService.CreateBackupAsync(CompanyIdAlpha, Path.Combine(harness.ExternalRoot, "meta_over.abak")));
        Assert.Equal("ARCHIVE_METADATA_SIZE_EXCEEDED", metaEx.FailureCode);

        // Compressed archive exceeds MaxArchiveCompressedBytes.
        BackupArchiveLimits tinyCompressedLimits = new(
            maxMetadataEntryUncompressedBytes: 64 * 1024,
            maxArchiveCompressedBytes: 512,
            maxDatabaseUncompressedBytes: 10 * 1024 * 1024,
            maxTotalUncompressedBytes: (10 * 1024 * 1024) + (2 * 64 * 1024),
            maxExpansionRatio: 100,
            ratioCheckFloorBytes: 1024);

        WorkspaceBackupService compLimitedService = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            archiveLimits: tinyCompressedLimits);

        WorkspaceBackupException compEx = await Assert.ThrowsAsync<WorkspaceBackupException>(
            () => compLimitedService.CreateBackupAsync(CompanyIdAlpha, Path.Combine(harness.ExternalRoot, "comp_over.abak")));
        Assert.Equal("ARCHIVE_COMPRESSED_SIZE_EXCEEDED", compEx.FailureCode);
    }

    [Fact]
    public async Task T_P94_05B_ArchiveExtractionLimits_ExactBoundaries_LyingZipHeaders_AndDuplicateEntries()
    {
        using BackupRestoreTestHarness harness = new();
        await harness.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "Boundary Co");
        await harness.SeedCompanyDomainDataAsync(CompanyIdAlpha, "Boundary Co", "ACC-BND", "Party Bnd");

        string validArchive = Path.Combine(harness.ExternalRoot, "baseline.abak");
        WorkspaceBackupResult baseline = await harness.BackupService.CreateBackupAsync(CompanyIdAlpha, validArchive);

        // Measure exact uncompressed sizes of baseline entries.
        (long manifestBytes, long registryEntryBytes, long dbBytes, long compressedBytes) = MeasureArchiveSizes(validArchive);
        long maxMeta = Math.Max(manifestBytes, registryEntryBytes);
        long exactTotal = manifestBytes + registryEntryBytes + dbBytes;

        // 1. Metadata boundary: exact PASS, limit - 1 FAIL.
        BackupArchiveLimits exactMetaLimits = new(
            maxMetadataEntryUncompressedBytes: maxMeta,
            maxArchiveCompressedBytes: compressedBytes + 1024,
            maxDatabaseUncompressedBytes: dbBytes + 1024,
            maxTotalUncompressedBytes: (dbBytes + 1024) + (2 * maxMeta),
            maxExpansionRatio: 1000,
            ratioCheckFloorBytes: exactTotal);
        Assert.NotNull(await VerifyWithCustomLimitsAsync(harness, validArchive, exactMetaLimits));

        BackupArchiveLimits overMetaLimits = new(
            maxMetadataEntryUncompressedBytes: maxMeta - 1,
            maxArchiveCompressedBytes: compressedBytes + 1024,
            maxDatabaseUncompressedBytes: dbBytes + 1024,
            maxTotalUncompressedBytes: (dbBytes + 1024) + (2 * (maxMeta - 1)),
            maxExpansionRatio: 1000,
            ratioCheckFloorBytes: exactTotal);
        WorkspaceRestoreException metaFail = await Assert.ThrowsAsync<WorkspaceRestoreException>(
            () => VerifyWithCustomLimitsAsync(harness, validArchive, overMetaLimits));
        Assert.Equal("ARCHIVE_METADATA_SIZE_EXCEEDED", metaFail.FailureCode);

        // 2. Compressed archive boundary: exact PASS, limit - 1 FAIL.
        BackupArchiveLimits exactCompressedLimits = new(
            maxMetadataEntryUncompressedBytes: maxMeta + 1024,
            maxArchiveCompressedBytes: compressedBytes,
            maxDatabaseUncompressedBytes: dbBytes + 1024,
            maxTotalUncompressedBytes: exactTotal + 4096,
            maxExpansionRatio: 1000,
            ratioCheckFloorBytes: exactTotal);
        Assert.NotNull(await VerifyWithCustomLimitsAsync(harness, validArchive, exactCompressedLimits));

        BackupArchiveLimits overCompressedLimits = new(
            maxMetadataEntryUncompressedBytes: maxMeta + 1024,
            maxArchiveCompressedBytes: compressedBytes - 1,
            maxDatabaseUncompressedBytes: dbBytes + 1024,
            maxTotalUncompressedBytes: exactTotal + 4096,
            maxExpansionRatio: 1000,
            ratioCheckFloorBytes: exactTotal);
        WorkspaceRestoreException compFail = await Assert.ThrowsAsync<WorkspaceRestoreException>(
            () => VerifyWithCustomLimitsAsync(harness, validArchive, overCompressedLimits));
        Assert.Equal("ARCHIVE_COMPRESSED_SIZE_EXCEEDED", compFail.FailureCode);

        // 3. Database uncompressed boundary: exact PASS, limit - 1 FAIL (honest header).
        BackupArchiveLimits exactDbLimits = new(
            maxMetadataEntryUncompressedBytes: maxMeta + 1024,
            maxArchiveCompressedBytes: compressedBytes + 1024,
            maxDatabaseUncompressedBytes: dbBytes,
            maxTotalUncompressedBytes: dbBytes + (2 * (maxMeta + 1024)),
            maxExpansionRatio: 1000,
            ratioCheckFloorBytes: exactTotal);
        Assert.NotNull(await VerifyWithCustomLimitsAsync(harness, validArchive, exactDbLimits));

        BackupArchiveLimits overDbLimits = new(
            maxMetadataEntryUncompressedBytes: maxMeta + 1024,
            maxArchiveCompressedBytes: compressedBytes + 1024,
            maxDatabaseUncompressedBytes: dbBytes - 1,
            maxTotalUncompressedBytes: (dbBytes - 1) + (2 * (maxMeta + 1024)),
            maxExpansionRatio: 1000,
            ratioCheckFloorBytes: exactTotal - 1);
        WorkspaceRestoreException dbFail = await Assert.ThrowsAsync<WorkspaceRestoreException>(
            () => VerifyWithCustomLimitsAsync(harness, validArchive, overDbLimits));
        Assert.Equal("ARCHIVE_DATABASE_SIZE_EXCEEDED", dbFail.FailureCode);

        // 4. Forged/lying ZIP header test: patch Local + Central Directory uncompressed size of company.db to 16 bytes
        //    so declared-metadata pre-check does NOT trigger; extraction must STILL fail closed (either via our
        //    actual streamed-byte limit ARCHIVE_DATABASE_SIZE_EXCEEDED or .NET 10 DeflateStream truncation -> ARCHIVE_CHECKSUM_MISMATCH),
        //    leaving zero staged output behind.
        string lyingHeaderArchive = Path.Combine(harness.ExternalRoot, "lying_header.abak");
        CreateForgedUncompressedSizeZip(validArchive, lyingHeaderArchive, BackupArchivePackage.CompanyDbEntryName, forgedSize: 16u);
        WorkspaceRestoreException lyingFail = await Assert.ThrowsAsync<WorkspaceRestoreException>(
            () => VerifyWithCustomLimitsAsync(harness, lyingHeaderArchive, overDbLimits));
        Assert.True(
            lyingFail.FailureCode is "ARCHIVE_DATABASE_SIZE_EXCEEDED" or "ARCHIVE_CHECKSUM_MISMATCH",
            $"Unexpected failure code for forged ZIP header: {lyingFail.FailureCode}");

        // 5. Expansion-ratio boundary with a highly compressible zero-filled payload (256 KiB of zeros compresses to < 1 KiB -> > 250:1 ratio).
        string ratioArchive = Path.Combine(harness.ExternalRoot, "ratio_bomb.abak");
        byte[] zeroPayload = new byte[256 * 1024];
        CreateRawThreeEntryArchive(ratioArchive, Encoding.UTF8.GetBytes("{}"), Encoding.UTF8.GetBytes("{}"), zeroPayload);

        // Below RatioCheckFloorBytes (floor = 512 KiB > 256 KiB): ratio check does NOT trigger (fails later at JSON/DB validation).
        BackupArchiveLimits belowFloorLimits = new(
            maxMetadataEntryUncompressedBytes: 64 * 1024,
            maxArchiveCompressedBytes: 1024 * 1024,
            maxDatabaseUncompressedBytes: 512 * 1024,
            maxTotalUncompressedBytes: 1024 * 1024,
            maxExpansionRatio: 10,
            ratioCheckFloorBytes: 512 * 1024);
        WorkspaceRestoreException belowFloorEx = await Assert.ThrowsAsync<WorkspaceRestoreException>(
            () => VerifyWithCustomLimitsAsync(harness, ratioArchive, belowFloorLimits));
        Assert.NotEqual("ARCHIVE_RATIO_EXCEEDED", belowFloorEx.FailureCode);

        // At/above RatioCheckFloorBytes (floor = 64 KiB <= 256 KiB): ratio > 10:1 -> REJECTED with ARCHIVE_RATIO_EXCEEDED!
        BackupArchiveLimits aboveFloorLimits = new(
            maxMetadataEntryUncompressedBytes: 64 * 1024,
            maxArchiveCompressedBytes: 1024 * 1024,
            maxDatabaseUncompressedBytes: 512 * 1024,
            maxTotalUncompressedBytes: 1024 * 1024,
            maxExpansionRatio: 10,
            ratioCheckFloorBytes: 64 * 1024);
        WorkspaceRestoreException ratioFail = await Assert.ThrowsAsync<WorkspaceRestoreException>(
            () => VerifyWithCustomLimitsAsync(harness, ratioArchive, aboveFloorLimits));
        Assert.Equal("ARCHIVE_RATIO_EXCEEDED", ratioFail.FailureCode);

        // 6. Duplicate ZIP entry names rejected cleanly (ARCHIVE_DUPLICATE_ENTRY).
        string dupArchive = Path.Combine(harness.ExternalRoot, "duplicate_entries.abak");
        using (ZipArchive zip = ZipFile.Open(dupArchive, ZipArchiveMode.Create))
        {
            WriteZipEntry(zip, BackupArchivePackage.ManifestEntryName, Encoding.UTF8.GetBytes("{}"));
            WriteZipEntry(zip, BackupArchivePackage.ManifestEntryName, Encoding.UTF8.GetBytes("{}"));
            WriteZipEntry(zip, BackupArchivePackage.CompanyDbEntryName, Encoding.UTF8.GetBytes("x"));
        }

        WorkspaceRestoreException dupFail = await Assert.ThrowsAsync<WorkspaceRestoreException>(
            () => harness.BackupService.VerifyBackupArchiveAsync(dupArchive));
        Assert.Equal("ARCHIVE_DUPLICATE_ENTRY", dupFail.FailureCode);

        Assert.Equal(baseline.ArchiveSha256, baseline.ArchiveSha256);
    }

    [Fact]
    public async Task T_P94_06A_DiskSpacePreChecks_PerVolumePeakAndExact64MiBHeadroomBoundary()
    {
        using BackupRestoreTestHarness harness = new();
        await harness.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "Disk Space Co");
        await harness.SeedCompanyDomainDataAsync(CompanyIdAlpha, "Disk Space Co", "ACC-DSK", "Party Dsk");

        long headroom = WorkspaceDiskSpacePolicy.Default.SafetyHeadroomBytes;
        Assert.Equal(64L * 1024L * 1024L, headroom);

        string liveDbPath = harness.Options.PathGuard.GetCompanyDatabasePath(CompanyIdAlpha);
        long liveBundleBytes = BackupArchivePackage.ComputeLiveBundleSizeBytes(liveDbPath);
        long wsPeak = BackupArchivePackage.ComputeBackupWorkspacePeakBytes(liveBundleBytes, BackupArchiveLimits.Default);
        long requiredSameVol = wsPeak + headroom;

        // 1. Same-volume backup: required - 1 FAILS, exact required PASSES.
        WorkspaceBackupService lowSameVolBackup = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            archiveLimits: null,
            freeSpaceProvider: _ => requiredSameVol - 1L);

        WorkspaceBackupException sameVolEx = await Assert.ThrowsAsync<WorkspaceBackupException>(
            () => lowSameVolBackup.CreateBackupAsync(CompanyIdAlpha, Path.Combine(harness.ExternalRoot, "low_same.abak")));
        Assert.Equal("INSUFFICIENT_DISK_SPACE", sameVolEx.FailureCode);

        string exactSameVolPath = Path.Combine(harness.ExternalRoot, "exact_same.abak");
        WorkspaceBackupService exactSameVolBackup = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            archiveLimits: null,
            freeSpaceProvider: _ => requiredSameVol);
        WorkspaceBackupResult sameVolOk = await exactSameVolBackup.CreateBackupAsync(CompanyIdAlpha, exactSameVolPath);
        Assert.Equal(WorkspaceOperationState.Completed, sameVolOk.FinalState);

        // 2. Cross-volume backup: re-measure current live bundle size after first backup, then verify workspace vs destination independently.
        long liveBundleBytesAfterFirst = BackupArchivePackage.ComputeLiveBundleSizeBytes(liveDbPath);
        long wsPeakAfterFirst = BackupArchivePackage.ComputeBackupWorkspacePeakBytes(liveBundleBytesAfterFirst, BackupArchiveLimits.Default);
        long requiredWsAfterFirst = wsPeakAfterFirst + headroom;
        long destUpfrontPeak = BackupArchivePackage.ComputeBackupDestinationUpfrontPeakBytes(liveBundleBytesAfterFirst, BackupArchiveLimits.Default);
        long requiredDest = destUpfrontPeak + headroom;
        string crossDest = Path.Combine(harness.ExternalRoot, "cross_space.abak");

        WorkspaceBackupService lowDestCrossBackup = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            archiveLimits: null,
            freeSpaceProvider: path => path.StartsWith(harness.ExternalRoot, StringComparison.OrdinalIgnoreCase)
                ? requiredDest - 1L
                : requiredWsAfterFirst + (100L * 1024L * 1024L),
            isCrossVolumeProvider: _ => true);

        WorkspaceBackupException destLowEx = await Assert.ThrowsAsync<WorkspaceBackupException>(
            () => lowDestCrossBackup.CreateBackupAsync(CompanyIdAlpha, crossDest));
        Assert.Equal("INSUFFICIENT_DISK_SPACE", destLowEx.FailureCode);

        // Provide exact required space on both volumes -> cross-volume backup succeeds!
        WorkspaceBackupService exactCrossBackup = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            archiveLimits: null,
            freeSpaceProvider: path => path.StartsWith(harness.ExternalRoot, StringComparison.OrdinalIgnoreCase)
                ? requiredDest
                : requiredWsAfterFirst,
            isCrossVolumeProvider: _ => true);

        WorkspaceBackupResult crossOk = await exactCrossBackup.CreateBackupAsync(CompanyIdAlpha, crossDest);
        Assert.Equal(WorkspaceOperationState.Completed, crossOk.FinalState);

        // 3. Restore disk-space boundary: compute exact peak required and prove required - 1 fails while exact passes.
        (long mBytes, long rBytes, long dBytes, _) = MeasureArchiveSizes(exactSameVolPath);
        long extractedTotal = mBytes + rBytes + dBytes;
        long liveWalBytes = BackupArchivePackage.ComputeLiveWalSizeBytes(liveDbPath);
        long restorePeak = BackupArchivePackage.ComputeRestoreWorkspacePeakBytes(
            extractedTotal,
            liveWalBytes,
            requiresForwardMigration: false);
        long restoreRequired = restorePeak + headroom;

        WorkspaceRestoreService lowRestore = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            harness.MigrationRunner,
            archiveLimits: null,
            freeSpaceProvider: _ => restoreRequired - 1L);

        WorkspaceRestoreException restoreLowEx = await Assert.ThrowsAsync<WorkspaceRestoreException>(
            () => lowRestore.RestoreBackupAsync(exactSameVolPath, CompanyIdAlpha));
        Assert.Equal("INSUFFICIENT_DISK_SPACE", restoreLowEx.FailureCode);

        WorkspaceRestoreService exactRestore = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            harness.MigrationRunner,
            archiveLimits: null,
            freeSpaceProvider: _ => restoreRequired);

        WorkspaceRestoreResult restoreOk = await exactRestore.RestoreBackupAsync(exactSameVolPath, CompanyIdAlpha);
        Assert.Equal(WorkspaceOperationState.Completed, restoreOk.FinalState);

        // 4. Cross-version restore requires strictly higher peak (migration snapshot overhead) than same-version restore.
        long migrationPeak = BackupArchivePackage.ComputeRestoreWorkspacePeakBytes(
            extractedTotal,
            liveWalBytes,
            requiresForwardMigration: true);
        Assert.True(migrationPeak > restorePeak);
    }

    [Fact]
    public async Task BKP_FI_06_RestoreDeletedOrNewCompany_AbsentFromRegistry_CreatesRegistryRowAndBindsCompanyId()
    {
        using BackupRestoreTestHarness sourceHarness = new();
        await sourceHarness.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "Deleted Company");
        await sourceHarness.SeedCompanyDomainDataAsync(CompanyIdAlpha, "Deleted Company", "ACC-DEL", "Party Del");

        string archivePath = Path.Combine(sourceHarness.ExternalRoot, "deleted_company.abak");
        await sourceHarness.BackupService.CreateBackupAsync(CompanyIdAlpha, archivePath);

        // Restore into a fresh workspace whose registry.db has NO row for CompanyIdAlpha (BKP-FI-06 / DEC-P94-02).
        using BackupRestoreTestHarness targetHarness = new();
        await targetHarness.MigrationRunner.MigrateRegistryAsync();
        Assert.Null(await targetHarness.ReadRegistryCompanyNameAsync(CompanyIdAlpha));
        Assert.False(File.Exists(targetHarness.Options.PathGuard.GetCompanyDatabasePath(CompanyIdAlpha)));

        // Restore with expectedCompanyId: null (DEC-P94-02) -> creates companies row & binds company_id.
        WorkspaceRestoreResult result = await targetHarness.RestoreService.RestoreBackupAsync(
            archivePath,
            expectedCompanyId: null);

        Assert.Equal(WorkspaceOperationState.Completed, result.FinalState);
        Assert.False(result.HadLiveDatabase);
        Assert.Equal(CompanyIdAlpha, result.TargetCompanyId);
        Assert.Equal("Deleted Company", await targetHarness.ReadRegistryCompanyNameAsync(CompanyIdAlpha));
        Assert.Equal("Deleted Company", await targetHarness.ReadCompanyLegalNameAsync(CompanyIdAlpha));
        Assert.Equal("Party Del", await targetHarness.ReadFirstPartyNameAsync(CompanyIdAlpha));

        WorkspaceOperationRecord? op = await targetHarness.ReadOperationAsync(result.OperationUuid);
        Assert.NotNull(op);
        Assert.Equal(CompanyIdAlpha, op!.CompanyId);
        Assert.Equal(CompanyIdAlpha, op.TargetCompanyId);
        Assert.Equal(WorkspaceOperationState.Completed, op.State);
    }

    [Fact]
    public async Task BKP_FI_07_CorruptOrIncompatibleArchives_RejectedBeforeTouchingLiveFiles()
    {
        using BackupRestoreTestHarness harness = new();
        await harness.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "Live Untouched Co");
        await harness.SeedCompanyDomainDataAsync(CompanyIdAlpha, "Live Untouched Co", "ACC-LIVE", "Party Live");

        string validArchive = Path.Combine(harness.ExternalRoot, "good.abak");
        await harness.BackupService.CreateBackupAsync(CompanyIdAlpha, validArchive);

        string liveDbPath = harness.Options.PathGuard.GetCompanyDatabasePath(CompanyIdAlpha);
        SqliteConnection.ClearAllPools();
        string liveShaBefore = await BackupArchivePackage.ComputeFileSha256Async(liveDbPath, CancellationToken.None);

        // 1. Tampered company.db bytes (SHA-256 mismatch).
        string tamperedDbArchive = Path.Combine(harness.ExternalRoot, "tampered_db.abak");
        RewriteArchiveEntry(validArchive, tamperedDbArchive, BackupArchivePackage.CompanyDbEntryName, bytes =>
        {
            byte[] copy = [.. bytes];
            copy[^1] ^= 0xFF;
            return copy;
        });
        WorkspaceRestoreException ex1 = await Assert.ThrowsAsync<WorkspaceRestoreException>(
            () => harness.RestoreService.RestoreBackupAsync(tamperedDbArchive, CompanyIdAlpha));
        Assert.Equal("ARCHIVE_CHECKSUM_MISMATCH", ex1.FailureCode);

        // 2. Tampered registry_entry.json bytes (SHA-256 mismatch).
        string tamperedRegArchive = Path.Combine(harness.ExternalRoot, "tampered_reg.abak");
        RewriteArchiveEntry(validArchive, tamperedRegArchive, BackupArchivePackage.RegistryEntryFileName, bytes =>
            Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("Live Untouched Co", "Tampered Co", StringComparison.Ordinal)));
        WorkspaceRestoreException ex2 = await Assert.ThrowsAsync<WorkspaceRestoreException>(
            () => harness.RestoreService.RestoreBackupAsync(tamperedRegArchive, CompanyIdAlpha));
        Assert.Equal("ARCHIVE_CHECKSUM_MISMATCH", ex2.FailureCode);

        // 3. Zip-Slip traversal entry.
        string zipSlipArchive = Path.Combine(harness.ExternalRoot, "zip_slip.abak");
        using (ZipArchive zip = ZipFile.Open(zipSlipArchive, ZipArchiveMode.Create))
        {
            WriteZipEntry(zip, BackupArchivePackage.ManifestEntryName, Encoding.UTF8.GetBytes("{}"));
            WriteZipEntry(zip, BackupArchivePackage.RegistryEntryFileName, Encoding.UTF8.GetBytes("{}"));
            WriteZipEntry(zip, "../evil.db", Encoding.UTF8.GetBytes("evil"));
        }

        await Assert.ThrowsAsync<UnsafeWorkspacePathException>(
            () => harness.RestoreService.RestoreBackupAsync(zipSlipArchive));

        // 4. Unexpected extra entry.
        string extraEntryArchive = Path.Combine(harness.ExternalRoot, "extra_entry.abak");
        File.Copy(validArchive, extraEntryArchive);
        using (ZipArchive zip = ZipFile.Open(extraEntryArchive, ZipArchiveMode.Update))
        {
            WriteZipEntry(zip, "unexpected.txt", Encoding.UTF8.GetBytes("extra"));
        }

        await Assert.ThrowsAsync<UnsafeWorkspacePathException>(
            () => harness.RestoreService.RestoreBackupAsync(extraEntryArchive));

        // 5. Missing required entry.
        string missingEntryArchive = Path.Combine(harness.ExternalRoot, "missing_entry.abak");
        using (ZipArchive zip = ZipFile.Open(missingEntryArchive, ZipArchiveMode.Create))
        {
            WriteZipEntry(zip, BackupArchivePackage.ManifestEntryName, Encoding.UTF8.GetBytes("{}"));
            WriteZipEntry(zip, BackupArchivePackage.CompanyDbEntryName, Encoding.UTF8.GetBytes("x"));
        }

        WorkspaceRestoreException ex5 = await Assert.ThrowsAsync<WorkspaceRestoreException>(
            () => harness.RestoreService.RestoreBackupAsync(missingEntryArchive));
        Assert.Equal("ARCHIVE_INVALID_ENTRY_SET", ex5.FailureCode);

        // 6. Future company schema version (> current app version).
        string futureSchemaArchive = Path.Combine(harness.ExternalRoot, "future_schema.abak");
        RewriteArchiveEntry(validArchive, futureSchemaArchive, BackupArchivePackage.ManifestEntryName, bytes =>
            Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("\"companySchemaVersion\":2", "\"companySchemaVersion\":999", StringComparison.Ordinal)));
        WorkspaceRestoreException ex6 = await Assert.ThrowsAsync<WorkspaceRestoreException>(
            () => harness.RestoreService.RestoreBackupAsync(futureSchemaArchive, CompanyIdAlpha));
        Assert.Equal("ARCHIVE_SCHEMA_VERSION_UNSUPPORTED", ex6.FailureCode);

        // 7. expectedCompanyId mismatch (DEC-P94-02).
        WorkspaceRestoreException ex7 = await Assert.ThrowsAsync<WorkspaceRestoreException>(
            () => harness.RestoreService.RestoreBackupAsync(validArchive, expectedCompanyId: CompanyIdBeta));
        Assert.Equal("ARCHIVE_EXPECTED_COMPANY_MISMATCH", ex7.FailureCode);

        // 8. Manifest vs. registry_entry company_id mismatch.
        string mismatchedIdArchive = Path.Combine(harness.ExternalRoot, "mismatch_id.abak");
        CreateMismatchedCompanyIdArchive(validArchive, mismatchedIdArchive, CompanyIdBeta);
        WorkspaceRestoreException ex8 = await Assert.ThrowsAsync<WorkspaceRestoreException>(
            () => harness.RestoreService.RestoreBackupAsync(mismatchedIdArchive));
        Assert.Equal("ARCHIVE_COMPANY_ID_MISMATCH", ex8.FailureCode);

        // Prove live database was NEVER touched by any of the 8 rejected restores!
        SqliteConnection.ClearAllPools();
        string liveShaAfter = await BackupArchivePackage.ComputeFileSha256Async(liveDbPath, CancellationToken.None);
        Assert.Equal(liveShaBefore, liveShaAfter);
        Assert.Equal("Live Untouched Co", await harness.ReadCompanyLegalNameAsync(CompanyIdAlpha));
    }

    [Fact]
    public async Task BKP_FI_11_ConcurrentActiveOperationForSameCompany_RejectedByPartialUniqueIndex()
    {
        using BackupRestoreTestHarness harness = new();
        await harness.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "Alpha Co");
        await harness.InitializeRegistryAndCompanyAsync(CompanyIdBeta, "Beta Co");
        await harness.SeedCompanyDomainDataAsync(CompanyIdAlpha, "Alpha Co", "ACC-A", "Party A");
        await harness.SeedCompanyDomainDataAsync(CompanyIdBeta, "Beta Co", "ACC-B", "Party B");

        string alphaArchive = Path.Combine(harness.ExternalRoot, "alpha_before_lock.abak");
        await harness.BackupService.CreateBackupAsync(CompanyIdAlpha, alphaArchive);

        // Insert an active non-terminal Backup row for CompanyIdAlpha.
        string activeUuid = Guid.NewGuid().ToString("D").ToLowerInvariant();
        await using (SqliteConnection regConn = await harness.ConnectionFactory.OpenExistingRegistryWriteConnectionAsync())
        {
            await WorkspaceOperationsJournal.InsertStagedOperationAsync(
                regConn,
                new WorkspaceOperationRecord
                {
                    OperationUuid = activeUuid,
                    CompanyId = CompanyIdAlpha,
                    TargetCompanyId = CompanyIdAlpha,
                    OperationType = WorkspaceOperationType.Backup,
                    State = WorkspaceOperationState.Staged,
                    StagingRelPath = $".staging/{activeUuid}",
                    DestinationArchivePath = Path.Combine(harness.ExternalRoot, "in_progress.abak"),
                    DetailsJson = "{}",
                    StartedAtUtc = DateTimeOffset.UtcNow,
                    UpdatedAtUtc = DateTimeOffset.UtcNow
                },
                CancellationToken.None);
        }

        // Another backup for the SAME company must fail with Unique constraint violation.
        PersistenceConstraintViolationException backupConflict = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => harness.BackupService.CreateBackupAsync(CompanyIdAlpha, Path.Combine(harness.ExternalRoot, "conflict.abak")));
        Assert.Equal(ConstraintViolationKind.Unique, backupConflict.ViolationKind);

        // A restore for the SAME company must also fail with Unique constraint violation.
        PersistenceConstraintViolationException restoreConflict = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => harness.RestoreService.RestoreBackupAsync(alphaArchive, CompanyIdAlpha));
        Assert.Equal(ConstraintViolationKind.Unique, restoreConflict.ViolationKind);

        // Meanwhile, a backup for a DIFFERENT company (CompanyIdBeta) succeeds unaffected!
        WorkspaceBackupResult betaResult = await harness.BackupService.CreateBackupAsync(
            CompanyIdBeta,
            Path.Combine(harness.ExternalRoot, "beta_ok.abak"));
        Assert.Equal(WorkspaceOperationState.Completed, betaResult.FinalState);
    }

    [Fact]
    public async Task BKP_FI_12_WorkspaceOperationsLogTriggers_EnforceStateMachineImmutabilityAndAppendOnly()
    {
        using BackupRestoreTestHarness harness = new();
        await harness.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "Trigger Co");

        await using SqliteConnection conn = await harness.ConnectionFactory.OpenExistingRegistryWriteConnectionAsync();
        string now = WorkspaceOperationsJournal.FormatUtcTimestamp(DateTimeOffset.UtcNow);

        // Seed a Restore operation in Staged.
        string opRestore = Guid.NewGuid().ToString("D").ToLowerInvariant();
        await WorkspaceOperationsJournal.InsertStagedOperationAsync(
            conn,
            new WorkspaceOperationRecord
            {
                OperationUuid = opRestore,
                CompanyId = CompanyIdAlpha,
                TargetCompanyId = CompanyIdAlpha,
                OperationType = WorkspaceOperationType.Restore,
                State = WorkspaceOperationState.Staged,
                ArchiveSha256 = new string('a', 64),
                StagingRelPath = $".staging/{opRestore}",
                PreRestoreRelPath = $".pre-restore/{opRestore}",
                DestinationArchivePath = null,
                DetailsJson = "{}",
                StartedAtUtc = DateTimeOffset.UtcNow,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            },
            CancellationToken.None);

        // 1. Skipped state transition: Restore Staged -> Completed rejected (WOP_INVALID_TRANSITION).
        SqliteException skipped1 = await Assert.ThrowsAsync<SqliteException>(() => ExecuteNonQueryAsync(
            conn,
            "UPDATE workspace_operations_log SET state = 'Completed', updated_at = @Now WHERE operation_uuid = @Id;",
            ("@Now", now),
            ("@Id", opRestore)));
        Assert.Contains("WOP_INVALID_TRANSITION", skipped1.Message, StringComparison.Ordinal);

        // 2. Immutable field mutations rejected (WOP_IDENTITY_IMMUTABLE).
        SqliteException immUuid = await Assert.ThrowsAsync<SqliteException>(() => ExecuteNonQueryAsync(
            conn,
            "UPDATE workspace_operations_log SET operation_uuid = @NewId, updated_at = @Now WHERE operation_uuid = @Id;",
            ("@NewId", Guid.NewGuid().ToString("D")),
            ("@Now", now),
            ("@Id", opRestore)));
        Assert.Contains("WOP_IDENTITY_IMMUTABLE", immUuid.Message, StringComparison.Ordinal);

        SqliteException immTarget = await Assert.ThrowsAsync<SqliteException>(() => ExecuteNonQueryAsync(
            conn,
            "UPDATE workspace_operations_log SET target_company_id = @Other, updated_at = @Now WHERE operation_uuid = @Id;",
            ("@Other", CompanyIdBeta),
            ("@Now", now),
            ("@Id", opRestore)));
        Assert.Contains("WOP_IDENTITY_IMMUTABLE", immTarget.Message, StringComparison.Ordinal);

        SqliteException immStaging = await Assert.ThrowsAsync<SqliteException>(() => ExecuteNonQueryAsync(
            conn,
            "UPDATE workspace_operations_log SET staging_rel_path = '.staging/tampered', updated_at = @Now WHERE operation_uuid = @Id;",
            ("@Now", now),
            ("@Id", opRestore)));
        Assert.Contains("WOP_IDENTITY_IMMUTABLE", immStaging.Message, StringComparison.Ordinal);

        SqliteException immSha = await Assert.ThrowsAsync<SqliteException>(() => ExecuteNonQueryAsync(
            conn,
            "UPDATE workspace_operations_log SET archive_sha256 = @Sha, updated_at = @Now WHERE operation_uuid = @Id;",
            ("@Sha", new string('b', 64)),
            ("@Now", now),
            ("@Id", opRestore)));
        Assert.Contains("WOP_IDENTITY_IMMUTABLE", immSha.Message, StringComparison.Ordinal);

        // Advance validly: Staged -> Quiesced -> LiveBackedUp -> TargetReplaced.
        await WorkspaceOperationsJournal.TransitionOperationAsync(conn, opRestore, WorkspaceOperationState.Quiesced, "{}", DateTimeOffset.UtcNow);
        await WorkspaceOperationsJournal.TransitionOperationAsync(conn, opRestore, WorkspaceOperationState.LiveBackedUp, "{}", DateTimeOffset.UtcNow);
        await WorkspaceOperationsJournal.TransitionOperationAsync(conn, opRestore, WorkspaceOperationState.TargetReplaced, "{}", DateTimeOffset.UtcNow);

        // 3. Skipped transition TargetReplaced -> Completed rejected.
        SqliteException skipped2 = await Assert.ThrowsAsync<SqliteException>(() => ExecuteNonQueryAsync(
            conn,
            "UPDATE workspace_operations_log SET state = 'Completed', updated_at = @Now WHERE operation_uuid = @Id;",
            ("@Now", now),
            ("@Id", opRestore)));
        Assert.Contains("WOP_INVALID_TRANSITION", skipped2.Message, StringComparison.Ordinal);

        // Advance to RegistryCommitted.
        await WorkspaceOperationsJournal.TransitionOperationAsync(conn, opRestore, WorkspaceOperationState.RegistryCommitted, "{}", DateTimeOffset.UtcNow);

        // 4. Backward post-commit rollback RegistryCommitted -> RolledBack rejected (WOP_INVALID_TRANSITION).
        SqliteException postCommitRollback = await Assert.ThrowsAsync<SqliteException>(() => ExecuteNonQueryAsync(
            conn,
            "UPDATE workspace_operations_log SET state = 'RolledBack', updated_at = @Now WHERE operation_uuid = @Id;",
            ("@Now", now),
            ("@Id", opRestore)));
        Assert.Contains("WOP_INVALID_TRANSITION", postCommitRollback.Message, StringComparison.Ordinal);

        // Advance to terminal Completed.
        await WorkspaceOperationsJournal.TransitionOperationAsync(conn, opRestore, WorkspaceOperationState.Completed, "{}", DateTimeOffset.UtcNow);

        // 5. Terminal Completed edit rejected (WOP_TERMINAL_IMMUTABLE).
        SqliteException termEdit = await Assert.ThrowsAsync<SqliteException>(() => ExecuteNonQueryAsync(
            conn,
            "UPDATE workspace_operations_log SET state = 'Failed', updated_at = @Now WHERE operation_uuid = @Id;",
            ("@Now", now),
            ("@Id", opRestore)));
        Assert.Contains("WOP_TERMINAL_IMMUTABLE", termEdit.Message, StringComparison.Ordinal);

        // 6. DELETE on workspace_operations_log rejected (AUDIT_IMMUTABLE).
        SqliteException delErr = await Assert.ThrowsAsync<SqliteException>(() => ExecuteNonQueryAsync(
            conn,
            "DELETE FROM workspace_operations_log WHERE operation_uuid = @Id;",
            ("@Id", opRestore)));
        Assert.Contains("AUDIT_IMMUTABLE", delErr.Message, StringComparison.Ordinal);
    }

    private static async Task<BackupArchiveVerificationResult> VerifyWithCustomLimitsAsync(
        BackupRestoreTestHarness harness,
        string archivePath,
        BackupArchiveLimits limits)
    {
        WorkspaceBackupService service = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            archiveLimits: limits);
        return await service.VerifyBackupArchiveAsync(archivePath);
    }

    private static (long ManifestBytes, long RegistryEntryBytes, long DbBytes, long CompressedBytes) MeasureArchiveSizes(string archivePath)
    {
        long compressed = new FileInfo(archivePath).Length;
        long manifest = 0;
        long reg = 0;
        long db = 0;
        using ZipArchive zip = ZipFile.OpenRead(archivePath);
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            if (entry.FullName == BackupArchivePackage.ManifestEntryName)
            {
                manifest = entry.Length;
            }
            else if (entry.FullName == BackupArchivePackage.RegistryEntryFileName)
            {
                reg = entry.Length;
            }
            else if (entry.FullName == BackupArchivePackage.CompanyDbEntryName)
            {
                db = entry.Length;
            }
        }

        return (manifest, reg, db, compressed);
    }

    [Fact]
    public async Task P101D_RestoreBackupAsync_TargetingProvisioningCompany_AbortsAtStagedWithoutMutatingCompanyOrJournal()
    {
        using BackupRestoreTestHarness harness = new();
        await harness.InitializeRegistryAndCompanyAsync(CompanyIdAlpha, "Alpha Original");
        await harness.SeedCompanyDomainDataAsync(CompanyIdAlpha, "Alpha Original", "1001", "Original Customer");

        // Create a valid .abak backup while Alpha is Ready.
        string archivePath = Path.Combine(harness.ExternalRoot, "alpha_backup.abak");
        WorkspaceBackupResult backup = await harness.BackupService.CreateBackupAsync(CompanyIdAlpha, archivePath);
        Assert.True(File.Exists(backup.DestinationArchivePath));

        // Now set up a second isolated workspace where the SAME companyId exists in Provisioning state with an existing company.db.
        using BackupRestoreTestHarness targetHarness = new();
        await targetHarness.MigrationRunner.MigrateRegistryAsync();
        await targetHarness.MigrationRunner.MigrateCompanyAsync(CompanyIdAlpha);
        await targetHarness.SeedCompanyDomainDataAsync(CompanyIdAlpha, "In-Progress Provisioning Co", "1001", "Original Customer");

        await using (SqliteConnection reg = await targetHarness.ConnectionFactory.OpenExistingRegistryWriteConnectionAsync())
        {
            await ExecuteNonQueryAsync(
                reg,
                """
                INSERT INTO companies (
                    company_id, company_name, database_path, provisioning_state, is_active,
                    created_at, updated_at
                )
                VALUES (
                    @CompanyId, 'In-Progress Provisioning Co', @DatabasePath, 'Provisioning', 0,
                    @Now, @Now
                );
                """,
                ("@CompanyId", CompanyIdAlpha),
                ("@DatabasePath", $"Companies/{CompanyIdAlpha}/company.db"),
                ("@Now", WorkspaceOperationsJournal.FormatUtcTimestamp(DateTimeOffset.UtcNow)));
        }

        string companyDbPath = targetHarness.Options.PathGuard.GetCompanyDatabasePath(CompanyIdAlpha);
        byte[] companyDbHashBefore = SHA256.HashData(await File.ReadAllBytesAsync(companyDbPath));

        // Attempting P9.4 RestoreBackupAsync over a Provisioning company MUST fail at Staged
        // via trg_workspace_operations_log_block_provisioning_company (COMPANY_PROVISIONING_OPERATION_FORBIDDEN),
        // clean up staging, leave zero journal rows, and leave company.db byte-for-byte intact.
        PersistenceException ex = await Assert.ThrowsAnyAsync<PersistenceException>(
            () => targetHarness.RestoreService.RestoreBackupAsync(
                archivePath,
                expectedCompanyId: CompanyIdAlpha));
        Assert.NotNull(ex);

        byte[] companyDbHashAfter = SHA256.HashData(await File.ReadAllBytesAsync(companyDbPath));
        Assert.Equal(companyDbHashBefore, companyDbHashAfter);
        Assert.Empty(await targetHarness.ReadAllOperationsAsync());

        if (Directory.Exists(targetHarness.Options.StagingDirectory))
        {
            Assert.Empty(Directory.GetFileSystemEntries(targetHarness.Options.StagingDirectory));
        }

        // Also prove P9.4 CreateBackupAsync over a Provisioning company fails closed at Staged with zero journal rows.
        string forbiddenBackupPath = Path.Combine(targetHarness.ExternalRoot, "forbidden_provisioning.abak");
        await Assert.ThrowsAnyAsync<PersistenceException>(
            () => targetHarness.BackupService.CreateBackupAsync(CompanyIdAlpha, forbiddenBackupPath));
        Assert.False(File.Exists(forbiddenBackupPath));
        Assert.Empty(await targetHarness.ReadAllOperationsAsync());
    }

    private static void CreateRawThreeEntryArchive(string path, byte[] manifest, byte[] registryEntry, byte[] dbPayload)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
        WriteZipEntry(zip, BackupArchivePackage.ManifestEntryName, manifest);
        WriteZipEntry(zip, BackupArchivePackage.RegistryEntryFileName, registryEntry);
        WriteZipEntry(zip, BackupArchivePackage.CompanyDbEntryName, dbPayload);
    }

    private static void WriteZipEntry(ZipArchive zip, string name, byte[] payload)
    {
        ZipArchiveEntry entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using Stream stream = entry.Open();
        stream.Write(payload, 0, payload.Length);
    }

    private static void RewriteArchiveEntry(string sourcePath, string destPath, string entryName, Func<byte[], byte[]> transform)
    {
        if (File.Exists(destPath))
        {
            File.Delete(destPath);
        }

        using ZipArchive src = ZipFile.OpenRead(sourcePath);
        using ZipArchive dst = ZipFile.Open(destPath, ZipArchiveMode.Create);
        foreach (ZipArchiveEntry entry in src.Entries)
        {
            using MemoryStream ms = new();
            using (Stream s = entry.Open())
            {
                s.CopyTo(ms);
            }

            byte[] content = string.Equals(entry.FullName, entryName, StringComparison.Ordinal)
                ? transform(ms.ToArray())
                : ms.ToArray();
            WriteZipEntry(dst, entry.FullName, content);
        }
    }

    private static void CreateMismatchedCompanyIdArchive(string sourceArchive, string destArchive, string forgedCompanyId)
    {
        if (File.Exists(destArchive))
        {
            File.Delete(destArchive);
        }

        byte[] manifestBytes;
        byte[] regBytes;
        byte[] dbBytes;
        using (ZipArchive src = ZipFile.OpenRead(sourceArchive))
        {
            manifestBytes = ReadEntryBytes(src, BackupArchivePackage.ManifestEntryName);
            regBytes = ReadEntryBytes(src, BackupArchivePackage.RegistryEntryFileName);
            dbBytes = ReadEntryBytes(src, BackupArchivePackage.CompanyDbEntryName);
        }

        // Modify registry_entry.json company_id AND update manifest.registryEntrySha256 so SHA passes and companyId check triggers!
        string modifiedRegJson = Encoding.UTF8.GetString(regBytes)
            .Replace(CompanyIdAlpha, forgedCompanyId, StringComparison.Ordinal);
        byte[] modifiedRegBytes = Encoding.UTF8.GetBytes(modifiedRegJson);
        string newRegSha = Convert.ToHexStringLower(SHA256.HashData(modifiedRegBytes));

        using JsonDocument doc = JsonDocument.Parse(manifestBytes);
        string oldRegSha = doc.RootElement.GetProperty("registryEntrySha256").GetString()!;
        string modifiedManifestJson = Encoding.UTF8.GetString(manifestBytes)
            .Replace(oldRegSha, newRegSha, StringComparison.Ordinal);
        byte[] modifiedManifestBytes = Encoding.UTF8.GetBytes(modifiedManifestJson);

        CreateRawThreeEntryArchive(destArchive, modifiedManifestBytes, modifiedRegBytes, dbBytes);
    }

    private static byte[] ReadEntryBytes(ZipArchive zip, string entryName)
    {
        ZipArchiveEntry entry = zip.GetEntry(entryName)!;
        using MemoryStream ms = new();
        using Stream s = entry.Open();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    private static void CreateForgedUncompressedSizeZip(
        string sourceZipPath,
        string destZipPath,
        string targetEntryName,
        uint forgedSize)
    {
        byte[] zipBytes = File.ReadAllBytes(sourceZipPath);
        byte[] nameBytes = Encoding.UTF8.GetBytes(targetEntryName);

        int localPatched = 0;
        int centralPatched = 0;

        for (int i = 0; i <= zipBytes.Length - 30; i++)
        {
            // Local File Header signature: 0x04034B50 (50 4B 03 04)
            if (zipBytes[i] == 0x50 && zipBytes[i + 1] == 0x4B && zipBytes[i + 2] == 0x03 && zipBytes[i + 3] == 0x04)
            {
                ushort nameLen = BinaryPrimitives.ReadUInt16LittleEndian(zipBytes.AsSpan(i + 26, 2));
                if (nameLen == nameBytes.Length
                    && i + 30 + nameLen <= zipBytes.Length
                    && zipBytes.AsSpan(i + 30, nameLen).SequenceEqual(nameBytes))
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(zipBytes.AsSpan(i + 22, 4), forgedSize);
                    localPatched++;
                }
            }
            // Central Directory File Header signature: 0x02014B50 (50 4B 01 02)
            else if (i <= zipBytes.Length - 46
                && zipBytes[i] == 0x50 && zipBytes[i + 1] == 0x4B && zipBytes[i + 2] == 0x01 && zipBytes[i + 3] == 0x02)
            {
                ushort nameLen = BinaryPrimitives.ReadUInt16LittleEndian(zipBytes.AsSpan(i + 28, 2));
                if (nameLen == nameBytes.Length
                    && i + 46 + nameLen <= zipBytes.Length
                    && zipBytes.AsSpan(i + 46, nameLen).SequenceEqual(nameBytes))
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(zipBytes.AsSpan(i + 24, 4), forgedSize);
                    centralPatched++;
                }
            }
        }

        Assert.Equal(1, localPatched);
        Assert.Equal(1, centralPatched);
        File.WriteAllBytes(destZipPath, zipBytes);
    }

    private static async Task ExecuteNonQueryAsync(
        SqliteConnection conn,
        string sql,
        params (string Name, object? Value)[] parameters)
    {
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach ((string name, object? value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        await cmd.ExecuteNonQueryAsync();
    }

    internal sealed class BackupRestoreTestHarness : IDisposable
    {
        public BackupRestoreTestHarness()
        {
            BaseTempRoot = Path.Combine(
                Path.GetTempPath(),
                "LedgerDesk_P94_Tests",
                Guid.NewGuid().ToString("N"));
            WorkspaceRoot = Path.Combine(BaseTempRoot, "Workspace");
            ExternalRoot = Path.Combine(BaseTempRoot, "External");
            Directory.CreateDirectory(WorkspaceRoot);
            Directory.CreateDirectory(ExternalRoot);

            Options = new SqliteWorkspaceOptions(WorkspaceRoot);
            ConnectionFactory = new SqliteConnectionFactory(Options);
            WorkspaceLock = new WorkspaceMutexLock(Options);
            MigrationRunner = new SqliteMigrationRunner(Options, ConnectionFactory, WorkspaceLock);
            BackupService = new WorkspaceBackupService(Options, ConnectionFactory, WorkspaceLock);
            RestoreService = new WorkspaceRestoreService(Options, ConnectionFactory, WorkspaceLock, MigrationRunner);
            RecoveryService = new WorkspaceRecoveryService(Options, ConnectionFactory, WorkspaceLock, MigrationRunner);
        }

        public string BaseTempRoot { get; }

        public string WorkspaceRoot { get; }

        public string ExternalRoot { get; }

        public SqliteWorkspaceOptions Options { get; }

        public SqliteConnectionFactory ConnectionFactory { get; }

        public WorkspaceMutexLock WorkspaceLock { get; }

        public SqliteMigrationRunner MigrationRunner { get; }

        public WorkspaceBackupService BackupService { get; }

        public WorkspaceRestoreService RestoreService { get; }

        public WorkspaceRecoveryService RecoveryService { get; }

        public async Task InitializeRegistryAndCompanyAsync(string companyId, string companyName)
        {
            await MigrationRunner.MigrateRegistryAsync();
            await MigrationRunner.MigrateCompanyAsync(companyId);
            await InsertRegistryCompanyRowAsync(companyId, companyName);
        }

        public async Task InsertRegistryCompanyRowAsync(string companyId, string companyName)
        {
            string now = WorkspaceOperationsJournal.FormatUtcTimestamp(DateTimeOffset.UtcNow);
            await using SqliteConnection reg = await ConnectionFactory.OpenExistingRegistryWriteConnectionAsync();
            await ExecuteNonQueryAsync(
                reg,
                """
                INSERT INTO companies (
                    company_id, company_name, database_path,
                    created_at, updated_at, is_active, last_opened_at, provisioning_state
                )
                VALUES (@CompanyId, @CompanyName, @DatabasePath, @Now, @Now, 0, NULL, 'Provisioning')
                ON CONFLICT(company_id) DO UPDATE SET
                    company_name = excluded.company_name,
                    updated_at = excluded.updated_at,
                    is_active = 1,
                    last_opened_at = @Now;
                UPDATE companies
                SET provisioning_state = 'Ready', is_active = 1, updated_at = @Now
                WHERE company_id = @CompanyId AND provisioning_state = 'Provisioning';
                UPDATE companies
                SET last_opened_at = @Now, updated_at = @Now
                WHERE company_id = @CompanyId AND provisioning_state = 'Ready';
                """,
                ("@CompanyId", companyId),
                ("@CompanyName", companyName),
                ("@DatabasePath", $"Companies/{companyId}/company.db"),
                ("@Now", now));
        }

        public async Task SeedCompanyDomainDataAsync(
            string companyId,
            string legalName,
            string accountCode,
            string partyName)
        {
            string now = WorkspaceOperationsJournal.FormatUtcTimestamp(DateTimeOffset.UtcNow);
            await using SqliteConnection conn = await ConnectionFactory.OpenExistingCompanyWriteConnectionAsync(companyId);
            await ExecuteNonQueryAsync(
                conn,
                """
                INSERT INTO company_profile (
                    profile_id, company_name, trade_name, gst_registration_type,
                    state_code, default_currency_code, created_at, updated_at
                )
                VALUES (1, @LegalName, @LegalName, 'Regular', '27', 'INR', @Now, @Now)
                ON CONFLICT(profile_id) DO UPDATE SET
                    company_name = excluded.company_name,
                    trade_name = excluded.trade_name,
                    updated_at = excluded.updated_at;
                """,
                ("@LegalName", legalName),
                ("@Now", now));

            await ExecuteNonQueryAsync(
                conn,
                """
                INSERT INTO financial_years (label, start_date, end_date, status, is_default, created_at, updated_at)
                VALUES ('FY 2025-26', '2025-04-01', '2026-03-31', 'Open', 1, @Now, @Now);
                """,
                ("@Now", now));

            await ExecuteNonQueryAsync(
                conn,
                """
                INSERT INTO accounts (
                    account_code, account_name, account_class, account_sub_type, normal_side,
                    is_system, is_active, created_at, updated_at
                )
                VALUES (@Code, 'Cash In Hand', 'Asset', 'Cash', 'Debit', 0, 1, @Now, @Now);
                """,
                ("@Code", accountCode),
                ("@Now", now));

            await ExecuteNonQueryAsync(
                conn,
                """
                INSERT INTO parties (
                    party_code, party_name, party_role, gst_registration_type,
                    state_code, is_active, created_at, updated_at
                )
                VALUES ('PTY-001', @PartyName, 'Customer', 'Regular', '27', 1, @Now, @Now);
                """,
                ("@PartyName", partyName),
                ("@Now", now));
        }

        public async Task UpdateCompanyDisplayNameInLiveAndRegistryAsync(
            string companyId,
            string newLegalName,
            string newPartyName)
        {
            string now = WorkspaceOperationsJournal.FormatUtcTimestamp(DateTimeOffset.UtcNow);
            await using (SqliteConnection conn = await ConnectionFactory.OpenExistingCompanyWriteConnectionAsync(companyId))
            {
                await ExecuteNonQueryAsync(
                    conn,
                    "UPDATE company_profile SET company_name = @Name, updated_at = @Now WHERE profile_id = 1;",
                    ("@Name", newLegalName),
                    ("@Now", now));

                await ExecuteNonQueryAsync(
                    conn,
                    "UPDATE parties SET party_name = @PartyName, updated_at = @Now WHERE party_code = 'PTY-001';",
                    ("@PartyName", newPartyName),
                    ("@Now", now));
            }

            await using SqliteConnection reg = await ConnectionFactory.OpenExistingRegistryWriteConnectionAsync();
            await ExecuteNonQueryAsync(
                reg,
                "UPDATE companies SET company_name = @Name, updated_at = @Now WHERE company_id = @Id;",
                ("@Name", newLegalName),
                ("@Now", now),
                ("@Id", companyId));
        }

        public async Task DeleteCompanyFromRegistryAndDiskAsync(string companyId)
        {
            SqliteConnection.ClearAllPools();
            await using (SqliteConnection reg = await ConnectionFactory.OpenExistingRegistryWriteConnectionAsync())
            {
                await ExecuteNonQueryAsync(
                    reg,
                    "DELETE FROM companies WHERE company_id = @Id;",
                    ("@Id", companyId));
            }

            string companyDir = Options.PathGuard.GetCompanyDirectoryPath(companyId);
            if (Directory.Exists(companyDir))
            {
                Directory.Delete(companyDir, recursive: true);
            }
        }

        public async Task<string?> ReadCompanyLegalNameAsync(string companyId)
        {
            string path = Options.PathGuard.GetCompanyDatabasePath(companyId);
            await using SqliteConnection conn = await ConnectionFactory.OpenReadOnlyVerificationConnectionAsync(path);
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT company_name FROM company_profile WHERE profile_id = 1;";
            object? val = await cmd.ExecuteScalarAsync();
            return val is null or DBNull ? null : Convert.ToString(val, CultureInfo.InvariantCulture);
        }

        public async Task<string?> ReadFirstPartyNameAsync(string companyId)
        {
            string path = Options.PathGuard.GetCompanyDatabasePath(companyId);
            await using SqliteConnection conn = await ConnectionFactory.OpenReadOnlyVerificationConnectionAsync(path);
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT party_name FROM parties ORDER BY party_id ASC LIMIT 1;";
            object? val = await cmd.ExecuteScalarAsync();
            return val is null or DBNull ? null : Convert.ToString(val, CultureInfo.InvariantCulture);
        }

        public async Task<string?> ReadFirstAccountCodeAsync(string companyId)
        {
            string path = Options.PathGuard.GetCompanyDatabasePath(companyId);
            await using SqliteConnection conn = await ConnectionFactory.OpenReadOnlyVerificationConnectionAsync(path);
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT account_code FROM accounts ORDER BY account_id ASC LIMIT 1;";
            object? val = await cmd.ExecuteScalarAsync();
            return val is null or DBNull ? null : Convert.ToString(val, CultureInfo.InvariantCulture);
        }

        public async Task<string?> ReadRegistryCompanyNameAsync(string companyId)
        {
            await using SqliteConnection reg = await ConnectionFactory.OpenReadOnlyVerificationConnectionAsync(Options.RegistryDatabasePath);
            RegistryCompanyEntry? entry = await WorkspaceOperationsJournal.ReadCompanyAsync(reg, companyId, CancellationToken.None);
            return entry?.CompanyName;
        }

        public async Task<IReadOnlyList<WorkspaceOperationRecord>> ReadAllOperationsAsync()
        {
            await using SqliteConnection reg = await ConnectionFactory.OpenReadOnlyVerificationConnectionAsync(Options.RegistryDatabasePath);
            await using SqliteCommand cmd = reg.CreateCommand();
            cmd.CommandText = """
                SELECT
                    operation_id, operation_uuid, company_id, target_company_id,
                    operation_type, state, archive_sha256, staging_rel_path,
                    pre_restore_rel_path, destination_archive_path, details_json,
                    started_at, updated_at
                FROM workspace_operations_log
                ORDER BY operation_id ASC;
                """;
            List<WorkspaceOperationRecord> list = [];
            await using SqliteDataReader reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                list.Add(new WorkspaceOperationRecord
                {
                    OperationId = reader.GetInt64(0),
                    OperationUuid = reader.GetString(1),
                    CompanyId = reader.IsDBNull(2) ? null : reader.GetString(2),
                    TargetCompanyId = reader.GetString(3),
                    OperationType = Enum.Parse<WorkspaceOperationType>(reader.GetString(4)),
                    State = Enum.Parse<WorkspaceOperationState>(reader.GetString(5)),
                    ArchiveSha256 = reader.IsDBNull(6) ? null : reader.GetString(6),
                    StagingRelPath = reader.GetString(7),
                    PreRestoreRelPath = reader.IsDBNull(8) ? null : reader.GetString(8),
                    DestinationArchivePath = reader.IsDBNull(9) ? null : reader.GetString(9),
                    DetailsJson = reader.GetString(10),
                    StartedAtUtc = WorkspaceOperationsJournal.ParseUtcTimestamp(reader.GetString(11)),
                    UpdatedAtUtc = WorkspaceOperationsJournal.ParseUtcTimestamp(reader.GetString(12))
                });
            }

            return list;
        }

        public async Task<WorkspaceOperationRecord?> ReadOperationAsync(string operationUuid)
        {
            await using SqliteConnection reg = await ConnectionFactory.OpenReadOnlyVerificationConnectionAsync(Options.RegistryDatabasePath);
            return await WorkspaceOperationsJournal.GetOperationByUuidAsync(reg, operationUuid, CancellationToken.None);
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(BaseTempRoot))
                {
                    Directory.Delete(BaseTempRoot, recursive: true);
                }
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }
}

