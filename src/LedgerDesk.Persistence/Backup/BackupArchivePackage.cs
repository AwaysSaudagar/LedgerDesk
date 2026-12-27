using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Connections;
using LedgerDesk.Persistence.Execution;
using LedgerDesk.Persistence.Migrations;
using LedgerDesk.Persistence.Security;
using Microsoft.Data.Sqlite;

namespace LedgerDesk.Persistence.Backup;

internal delegate long AvailableFreeSpaceProvider(string canonicalPath);

internal delegate bool CrossVolumeOverrideProvider(ValidatedExternalArchivePath destination);

internal delegate ExternalArchiveAvailabilityProbeResult AvailabilityProbeProvider(
    string archivePath,
    WorkspaceVolumeIdentity? expectedVolume);

internal sealed record ExtractedVerifiedArchive(
    string ArchivePath,
    string ArchiveSha256,
    long CompressedBytes,
    long ExtractedTotalBytes,
    BackupArchiveManifest Manifest,
    RegistryCompanyEntry RegistryEntry,
    string StagedCompanyDatabasePath);

internal sealed record BuiltStagedArchive(
    string StagedArchivePath,
    string ArchiveSha256,
    long CompressedBytes,
    BackupArchiveManifest Manifest);

/// <summary>
/// Internal <c>.abak</c> archive builder, bounded streaming extractor, SHA-256 verifier,
/// per-volume peak disk-space guard, standalone <c>DELETE</c>-mode SQLite Online Backup snapshotter,
/// and read-only SQLite integrity/FK verifier (<c>BKP-SPEC-7.5.3</c>, <c>DEC-P94-06</c>,
/// <c>DEC-P94-07</c>, Revision 3 Safeguards B &amp; C).
/// </summary>
internal static class BackupArchivePackage
{
    public const int CurrentFormatVersion = 1;
    public const string ManifestEntryName = "manifest.json";
    public const string CompanyDbEntryName = "company.db";
    public const string RegistryEntryFileName = "registry_entry.json";

    private const int StreamBufferSize = 81_920; // 80 KiB bounded chunk size
    private const int HrErrorDiskFull = unchecked((int)0x80070070);
    private const int HrErrorHandleDiskFull = unchecked((int)0x80070027);
    private const int SqliteFullErrorCode = 13;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = false,
        WriteIndented = false
    };

    public static long DefaultAvailableFreeSpaceProvider(string canonicalPath)
    {
        string? root = Path.GetPathRoot(canonicalPath);
        if (string.IsNullOrEmpty(root))
        {
            throw new UnsafeWorkspacePathException(
                "PATH_INVALID_ROOT",
                $"Unable to determine volume root for '{canonicalPath}'.",
                canonicalPath);
        }

        DriveInfo drive = new(root);
        return drive.AvailableFreeSpace;
    }

    public static bool IsDiskFullException(Exception exception)
    {
        Exception? current = exception;
        while (current is not null)
        {
            if (current is IOException ioEx
                && (ioEx.HResult == HrErrorDiskFull || ioEx.HResult == HrErrorHandleDiskFull))
            {
                return true;
            }

            if (current is SqliteException sqliteEx && sqliteEx.SqliteErrorCode == SqliteFullErrorCode)
            {
                return true;
            }

            current = current.InnerException;
        }

        return false;
    }

    public static long ComputeLiveBundleSizeBytes(string liveCompanyDbPath)
    {
        long total = 0L;
        foreach (string candidate in GetSqliteBundlePaths(liveCompanyDbPath))
        {
            if (File.Exists(candidate))
            {
                total = checked(total + new FileInfo(candidate).Length);
            }
        }

        return total;
    }

    public static long ComputeLiveWalSizeBytes(string liveCompanyDbPath)
    {
        string walPath = liveCompanyDbPath + "-wal";
        return File.Exists(walPath) ? new FileInfo(walPath).Length : 0L;
    }

    public static string[] GetSqliteBundlePaths(string dbPath) =>
        [dbPath, dbPath + "-wal", dbPath + "-shm"];

    /// <summary>
    /// Conservative peak workspace-volume storage required during backup:
    /// holds staged <c>company.db</c> snapshot AND <c>backup.abak.tmp</c> simultaneously
    /// before final publication (Safeguard B / <c>DEC-P94-07</c>).
    /// </summary>
    public static long ComputeBackupWorkspacePeakBytes(long liveBundleBytes, BackupArchiveLimits limits)
    {
        decimal metadataOverhead = 2m * limits.MaxMetadataEntryUncompressedBytes;
        decimal peak = (2m * Math.Max(0L, liveBundleBytes)) + metadataOverhead;
        return peak >= long.MaxValue ? long.MaxValue : (long)peak;
    }

    /// <summary>
    /// Conservative upfront peak destination-volume storage required for cross-volume backup
    /// prior to archive compression (Safeguard B / <c>DEC-P94-07</c>).
    /// </summary>
    public static long ComputeBackupDestinationUpfrontPeakBytes(long liveBundleBytes, BackupArchiveLimits limits)
    {
        decimal metadataOverhead = 2m * limits.MaxMetadataEntryUncompressedBytes;
        decimal peak = Math.Max(0L, liveBundleBytes) + metadataOverhead;
        return peak >= long.MaxValue ? long.MaxValue : (long)peak;
    }

    /// <summary>
    /// Conservative peak additional workspace-volume storage required during restore:
    /// staged extraction + live WAL checkpoint growth + optional post-restore forward-migration snapshot
    /// (same-volume <c>.pre-restore</c> rename adds 0 additional data bytes; Safeguard B / <c>DEC-P94-07</c>).
    /// </summary>
    public static long ComputeRestoreWorkspacePeakBytes(
        long declaredExtractBytes,
        long liveWalBytes,
        bool requiresForwardMigration)
    {
        decimal extract = Math.Max(0L, declaredExtractBytes);
        decimal wal = Math.Max(0L, liveWalBytes);
        decimal migrationSnapshot = requiresForwardMigration ? extract : 0m;
        decimal total = extract + wal + migrationSnapshot;
        return total >= long.MaxValue ? long.MaxValue : (long)total;
    }

    public static void EnsureSufficientDiskSpace(
        string volumeTargetPath,
        long peakRequiredBytes,
        WorkspaceDiskSpacePolicy policy,
        AvailableFreeSpaceProvider freeSpaceProvider,
        bool throwBackupException)
    {
        Guard.NotNull(policy);
        Guard.NotNull(freeSpaceProvider);

        decimal requiredTotal = Math.Max(0L, peakRequiredBytes) + (decimal)policy.SafetyHeadroomBytes;
        long availableBytes;
        try
        {
            availableBytes = freeSpaceProvider(volumeTargetPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DriveNotFoundException)
        {
            if (throwBackupException)
            {
                throw new WorkspaceBackupException(
                    "INSUFFICIENT_DISK_SPACE_PROBE_FAILED",
                    "Failed to query available free disk space on target volume.",
                    ex);
            }

            throw new WorkspaceRestoreException(
                "INSUFFICIENT_DISK_SPACE_PROBE_FAILED",
                "Failed to query available free disk space on target volume.",
                ex);
        }

        if ((decimal)availableBytes < requiredTotal)
        {
            string message =
                $"Insufficient free disk space on volume: required {(long)Math.Min(requiredTotal, long.MaxValue)} bytes " +
                $"(including {policy.SafetyHeadroomBytes} bytes safety headroom), available {availableBytes} bytes.";

            if (throwBackupException)
            {
                throw new WorkspaceBackupException("INSUFFICIENT_DISK_SPACE", message);
            }

            throw new WorkspaceRestoreException("INSUFFICIENT_DISK_SPACE", message);
        }
    }

    public static async Task CreateVerifiedDeleteModeSnapshotAsync(
        ISqliteConnectionFactory connectionFactory,
        string sourceCompanyDbPath,
        string destSnapshotDbPath,
        CancellationToken cancellationToken)
    {
        string validatedSource = connectionFactory.PathGuard.ValidateCanonicalDatabasePath(sourceCompanyDbPath);
        string validatedDest = connectionFactory.PathGuard.ValidateCanonicalDatabasePath(destSnapshotDbPath);

        if (connectionFactory.PathGuard.SafeFileExists(validatedDest))
        {
            throw new WorkspaceBackupException(
                "STAGING_SNAPSHOT_EXISTS",
                $"Staged snapshot path '{validatedDest}' already exists; failing closed.");
        }

        SqliteConnectionStringBuilder destBuilder = new()
        {
            DataSource = validatedDest,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            ForeignKeys = true
        };

        await using (SqliteConnection destConn = new(destBuilder.ToString()))
        {
            await destConn.OpenAsync(cancellationToken).ConfigureAwait(false);

            string? beforeMode = await ExecuteScalarStringAsync(destConn, "PRAGMA journal_mode = DELETE;", cancellationToken)
                .ConfigureAwait(false);
            if (!string.Equals(beforeMode, "delete", StringComparison.OrdinalIgnoreCase))
            {
                throw new WorkspaceBackupException(
                    "SNAPSHOT_JOURNAL_MODE_FAILED",
                    $"Failed to configure DELETE journal mode on backup snapshot. Active mode: '{beforeMode}'.");
            }

            await ExecuteNonQueryAsync(destConn, "PRAGMA synchronous = FULL; PRAGMA foreign_keys = ON;", cancellationToken)
                .ConfigureAwait(false);

            await using (SqliteConnection sourceConn = await connectionFactory
                .OpenConnectionAsync(validatedSource, cancellationToken)
                .ConfigureAwait(false))
            {
                sourceConn.BackupDatabase(destConn);
            }

            // SQLite Online Backup copies Page 1 verbatim from WAL source (bytes 18-19 = WAL=2).
            // Restore DELETE mode explicitly so the packaged company.db is self-contained with zero sidecars.
            string? restoredMode = await ExecuteScalarStringAsync(destConn, "PRAGMA journal_mode = DELETE;", cancellationToken)
                .ConfigureAwait(false);
            string? confirmedMode = await ExecuteScalarStringAsync(destConn, "PRAGMA journal_mode;", cancellationToken)
                .ConfigureAwait(false);

            if (!string.Equals(restoredMode, "delete", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(confirmedMode, "delete", StringComparison.OrdinalIgnoreCase))
            {
                throw new WorkspaceBackupException(
                    "SNAPSHOT_JOURNAL_MODE_FAILED",
                    $"Backup snapshot did not remain in DELETE journal mode after online backup. Active mode: '{confirmedMode}'.");
            }
        }

        connectionFactory.ClearPool(validatedSource);

        if (File.Exists(validatedDest + "-wal") || File.Exists(validatedDest + "-shm"))
        {
            throw new WorkspaceBackupException(
                "SNAPSHOT_SIDECAR_PRESENT",
                "Unexpected WAL or SHM sidecar detected on standalone DELETE-mode backup snapshot.");
        }

        await VerifySqliteIntegrityAndForeignKeysAsync(
                connectionFactory,
                validatedDest,
                isBackupContext: true,
                cancellationToken)
            .ConfigureAwait(false);
    }

    public static async Task VerifySqliteIntegrityAndForeignKeysAsync(
        ISqliteConnectionFactory connectionFactory,
        string canonicalDbPath,
        bool isBackupContext,
        CancellationToken cancellationToken)
    {
        await using SqliteConnection roConn = await connectionFactory
            .OpenReadOnlyVerificationConnectionAsync(canonicalDbPath, cancellationToken)
            .ConfigureAwait(false);

        List<string> integrityResults = [];
        await using (SqliteCommand integrityCmd = roConn.CreateCommand())
        {
            integrityCmd.CommandText = "PRAGMA integrity_check;";
            await using SqliteDataReader reader = await integrityCmd
                .ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                integrityResults.Add(reader.IsDBNull(0) ? string.Empty : reader.GetString(0));
            }
        }

        if (integrityResults.Count != 1
            || !string.Equals(integrityResults[0], "ok", StringComparison.OrdinalIgnoreCase))
        {
            string msg = "SQLite PRAGMA integrity_check failed.";
            throw isBackupContext
                ? new WorkspaceBackupException("SNAPSHOT_INTEGRITY_FAILED", msg)
                : new WorkspaceRestoreException("ARCHIVE_SQLITE_INTEGRITY_FAILED", msg);
        }

        int fkViolations = 0;
        await using (SqliteCommand fkCmd = roConn.CreateCommand())
        {
            fkCmd.CommandText = "PRAGMA foreign_key_check;";
            await using SqliteDataReader reader = await fkCmd
                .ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                fkViolations++;
            }
        }

        if (fkViolations > 0)
        {
            string msg = $"SQLite PRAGMA foreign_key_check reported {fkViolations} violation(s).";
            throw isBackupContext
                ? new WorkspaceBackupException("SNAPSHOT_FOREIGN_KEY_FAILED", msg)
                : new WorkspaceRestoreException("ARCHIVE_SQLITE_FK_FAILED", msg);
        }
    }

    public static async Task<int> ReadMaxSchemaVersionAsync(
        ISqliteConnectionFactory connectionFactory,
        string canonicalDbPath,
        CancellationToken cancellationToken)
    {
        await using SqliteConnection roConn = await connectionFactory
            .OpenReadOnlyVerificationConnectionAsync(canonicalDbPath, cancellationToken)
            .ConfigureAwait(false);

        await using SqliteCommand cmd = roConn.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(MAX(version), 0) FROM schema_migrations;";
        object? scalar = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(scalar, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Builds <c>.staging/&lt;op_uuid&gt;/backup.abak.tmp</c>, enforcing the exact shared
    /// <see cref="BackupArchiveLimits"/> contract on backup creation (Safeguard C / <c>DEC-P94-06</c>),
    /// flushing to disk with <c>Flush(flushToDisk: true)</c>, and computing <c>archive_sha256</c>.
    /// </summary>
    public static async Task<BuiltStagedArchive> BuildStagedArchiveAsync(
        string stagedCompanyDbPath,
        RegistryCompanyEntry registryEntry,
        int companySchemaVersion,
        int registrySchemaVersion,
        string appVersion,
        DateTimeOffset createdAtUtc,
        string stagedArchiveTempPath,
        BackupArchiveLimits limits,
        CancellationToken cancellationToken)
    {
        Guard.NotNull(registryEntry);
        Guard.NotNull(limits);

        long companyDbBytes = new FileInfo(stagedCompanyDbPath).Length;
        if (companyDbBytes <= 0L || companyDbBytes > limits.MaxDatabaseUncompressedBytes)
        {
            throw new WorkspaceBackupException(
                "ARCHIVE_DATABASE_SIZE_EXCEEDED",
                $"Staged company.db size ({companyDbBytes} bytes) exceeds BackupArchiveLimits.MaxDatabaseUncompressedBytes ({limits.MaxDatabaseUncompressedBytes} bytes).");
        }

        byte[] registryEntryBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(registryEntry, JsonOptions));
        if (registryEntryBytes.Length > limits.MaxMetadataEntryUncompressedBytes)
        {
            throw new WorkspaceBackupException(
                "ARCHIVE_METADATA_SIZE_EXCEEDED",
                $"Serialized registry_entry.json ({registryEntryBytes.Length} bytes) exceeds MaxMetadataEntryUncompressedBytes ({limits.MaxMetadataEntryUncompressedBytes} bytes).");
        }

        string companyDbSha256 = await ComputeFileSha256Async(stagedCompanyDbPath, cancellationToken)
            .ConfigureAwait(false);
        string registryEntrySha256 = Convert.ToHexStringLower(SHA256.HashData(registryEntryBytes));

        BackupArchiveManifest manifest = new(
            FormatVersion: CurrentFormatVersion,
            AppVersion: appVersion,
            CompanySchemaVersion: companySchemaVersion,
            RegistrySchemaVersion: registrySchemaVersion,
            CompanyId: registryEntry.CompanyId,
            CreatedAtUtc: createdAtUtc.ToUniversalTime(),
            CompanyDbSha256: companyDbSha256,
            RegistryEntrySha256: registryEntrySha256);

        ManifestJsonModel manifestModel = ManifestJsonModel.FromManifest(manifest);
        byte[] manifestBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifestModel, JsonOptions));
        if (manifestBytes.Length > limits.MaxMetadataEntryUncompressedBytes)
        {
            throw new WorkspaceBackupException(
                "ARCHIVE_METADATA_SIZE_EXCEEDED",
                $"Serialized manifest.json ({manifestBytes.Length} bytes) exceeds MaxMetadataEntryUncompressedBytes ({limits.MaxMetadataEntryUncompressedBytes} bytes).");
        }

        decimal totalUncompressed = (decimal)companyDbBytes + registryEntryBytes.Length + manifestBytes.Length;
        if (totalUncompressed > limits.MaxTotalUncompressedBytes)
        {
            throw new WorkspaceBackupException(
                "ARCHIVE_TOTAL_SIZE_EXCEEDED",
                $"Total uncompressed archive size exceeds MaxTotalUncompressedBytes ({limits.MaxTotalUncompressedBytes} bytes).");
        }

        await using (FileStream archiveStream = new(
            stagedArchiveTempPath,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None,
            StreamBufferSize,
            useAsync: true))
        {
            using (ZipArchive zip = new(archiveStream, ZipArchiveMode.Create, leaveOpen: true))
            {
                await WriteBytesEntryAsync(zip, ManifestEntryName, manifestBytes, cancellationToken)
                    .ConfigureAwait(false);
                await WriteFileEntryAsync(zip, CompanyDbEntryName, stagedCompanyDbPath, cancellationToken)
                    .ConfigureAwait(false);
                await WriteBytesEntryAsync(zip, RegistryEntryFileName, registryEntryBytes, cancellationToken)
                    .ConfigureAwait(false);
            }

            archiveStream.Flush(flushToDisk: true);
        }

        long compressedBytes = new FileInfo(stagedArchiveTempPath).Length;
        if (compressedBytes <= 0L || compressedBytes > limits.MaxArchiveCompressedBytes)
        {
            throw new WorkspaceBackupException(
                "ARCHIVE_COMPRESSED_SIZE_EXCEEDED",
                $"Built archive size ({compressedBytes} bytes) exceeds MaxArchiveCompressedBytes ({limits.MaxArchiveCompressedBytes} bytes).");
        }

        string archiveSha256 = await ComputeFileSha256Async(stagedArchiveTempPath, cancellationToken)
            .ConfigureAwait(false);

        return new BuiltStagedArchive(stagedArchiveTempPath, archiveSha256, compressedBytes, manifest);
    }

    /// <summary>
    /// Validates and extracts a <c>.abak</c> archive into <paramref name="stagingDirectory"/>,
    /// enforcing: exact 3-entry allowlist, duplicate rejection, Zip-Slip rejection, metadata pre-checks,
    /// per-volume free disk-space pre-checks, authoritative actual streamed-byte &amp; live ratio caps
    /// (defeating forged ZIP headers), SHA-256 verification, manifest/registry-entry identity,
    /// schema version compatibility, and read-only SQLite integrity + foreign-key checks.
    /// </summary>
    public static async Task<ExtractedVerifiedArchive> ExtractAndVerifyArchiveAsync(
        ISqliteConnectionFactory connectionFactory,
        string archivePath,
        string stagingDirectory,
        BackupArchiveLimits limits,
        WorkspaceDiskSpacePolicy diskSpacePolicy,
        AvailableFreeSpaceProvider freeSpaceProvider,
        string? expectedCompanyId = null,
        string? expectedArchiveSha256 = null,
        long liveWalBytesForRestoreEstimate = 0L,
        bool includeRestoreMigrationOverhead = true,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(connectionFactory);
        Guard.NotNull(limits);
        Guard.NotNull(diskSpacePolicy);
        Guard.NotNull(freeSpaceProvider);

        ValidatedExternalArchivePath validatedArchive = connectionFactory.PathGuard.ValidateExternalArchivePath(archivePath);
        if (!File.Exists(validatedArchive.CanonicalPath))
        {
            throw new WorkspaceRestoreException(
                "ARCHIVE_NOT_FOUND",
                $"Backup archive does not exist at '{validatedArchive.CanonicalPath}'.");
        }

        long compressedArchiveBytes = new FileInfo(validatedArchive.CanonicalPath).Length;
        if (compressedArchiveBytes <= 0L)
        {
            throw new WorkspaceRestoreException("ARCHIVE_EMPTY", "Backup archive file is empty.");
        }

        if (compressedArchiveBytes > limits.MaxArchiveCompressedBytes)
        {
            throw new WorkspaceRestoreException(
                "ARCHIVE_COMPRESSED_SIZE_EXCEEDED",
                $"Archive file size ({compressedArchiveBytes} bytes) exceeds MaxArchiveCompressedBytes ({limits.MaxArchiveCompressedBytes} bytes).");
        }

        string actualArchiveSha256 = await ComputeFileSha256Async(validatedArchive.CanonicalPath, cancellationToken)
            .ConfigureAwait(false);

        if (expectedArchiveSha256 is not null
            && !string.Equals(actualArchiveSha256, expectedArchiveSha256, StringComparison.Ordinal))
        {
            throw new WorkspaceRestoreException(
                "ARCHIVE_CHECKSUM_MISMATCH",
                "Backup archive SHA-256 digest does not match expected archive_sha256.");
        }

        string validatedStagingDir = connectionFactory.PathGuard.EnsureDirectoryWithinWorkspace(stagingDirectory);
        string stagedDbPath = connectionFactory.PathGuard.ValidateCanonicalDatabasePath(
            Path.Combine(validatedStagingDir, CompanyDbEntryName));

        int maxSupportedCompanyVersion = MigrationScriptDefinition.LoadBuiltInManifest(DatabaseKind.Company).Count;
        int maxSupportedRegistryVersion = MigrationScriptDefinition.LoadBuiltInManifest(DatabaseKind.Registry).Count;

        if (expectedCompanyId is not null)
        {
            expectedCompanyId = WorkspacePathGuard.ValidateCompanyId(expectedCompanyId);
        }

        try
        {
            await using FileStream zipFileStream = new(
                validatedArchive.CanonicalPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                StreamBufferSize,
                useAsync: true);

            using ZipArchive archive = new(zipFileStream, ZipArchiveMode.Read, leaveOpen: false);

            // 1. Strict 3-entry allowlist, zero duplicates, Zip-Slip rejection.
            Dictionary<string, ZipArchiveEntry> entriesByName = new(StringComparer.Ordinal);
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                string safeName = WorkspacePathGuard.ValidateBackupArchiveEntryName(entry.FullName);
                if (!entriesByName.TryAdd(safeName, entry))
                {
                    throw new WorkspaceRestoreException(
                        "ARCHIVE_DUPLICATE_ENTRY",
                        $"Backup archive contains duplicate entry '{safeName}'.");
                }
            }

            if (entriesByName.Count != 3
                || !entriesByName.TryGetValue(ManifestEntryName, out ZipArchiveEntry? manifestEntry)
                || !entriesByName.TryGetValue(CompanyDbEntryName, out ZipArchiveEntry? dbEntry)
                || !entriesByName.TryGetValue(RegistryEntryFileName, out ZipArchiveEntry? regEntry))
            {
                throw new WorkspaceRestoreException(
                    "ARCHIVE_INVALID_ENTRY_SET",
                    "Backup archive must contain strictly manifest.json, company.db, and registry_entry.json.");
            }

            // 2. Declared ZIP metadata pre-check (defense-in-depth ONLY; actual streamed bytes enforced below).
            ValidateDeclaredEntryMetadata(manifestEntry, limits.MaxMetadataEntryUncompressedBytes, limits, "ARCHIVE_METADATA_SIZE_EXCEEDED");
            ValidateDeclaredEntryMetadata(regEntry, limits.MaxMetadataEntryUncompressedBytes, limits, "ARCHIVE_METADATA_SIZE_EXCEEDED");
            ValidateDeclaredEntryMetadata(dbEntry, limits.MaxDatabaseUncompressedBytes, limits, "ARCHIVE_DATABASE_SIZE_EXCEEDED");

            decimal declaredTotal = (decimal)manifestEntry.Length + regEntry.Length + dbEntry.Length;
            if (declaredTotal > limits.MaxTotalUncompressedBytes)
            {
                throw new WorkspaceRestoreException(
                    "ARCHIVE_TOTAL_SIZE_EXCEEDED",
                    $"Declared total uncompressed archive size exceeds MaxTotalUncompressedBytes ({limits.MaxTotalUncompressedBytes} bytes).");
            }

            // 3. Bounded streaming read of manifest.json and registry_entry.json (never unbounded ReadToEnd).
            long cumulativeActualBytes = 0L;

            (byte[] manifestBytes, string _, long manifestActual) = await ReadBoundedEntryBytesAsync(
                    manifestEntry,
                    limits.MaxMetadataEntryUncompressedBytes,
                    limits,
                    cumulativeActualBytes,
                    "ARCHIVE_METADATA_SIZE_EXCEEDED",
                    cancellationToken)
                .ConfigureAwait(false);
            cumulativeActualBytes = checked(cumulativeActualBytes + manifestActual);

            (byte[] regEntryBytes, string actualRegSha256, long regActual) = await ReadBoundedEntryBytesAsync(
                    regEntry,
                    limits.MaxMetadataEntryUncompressedBytes,
                    limits,
                    cumulativeActualBytes,
                    "ARCHIVE_METADATA_SIZE_EXCEEDED",
                    cancellationToken)
                .ConfigureAwait(false);
            cumulativeActualBytes = checked(cumulativeActualBytes + regActual);

            BackupArchiveManifest manifest = ParseAndValidateManifest(
                manifestBytes,
                maxSupportedCompanyVersion,
                maxSupportedRegistryVersion);

            RegistryCompanyEntry registryEntry = ParseAndValidateRegistryEntry(
                regEntryBytes,
                actualRegSha256,
                manifest);

            if (expectedCompanyId is not null
                && !string.Equals(manifest.CompanyId, expectedCompanyId, StringComparison.Ordinal))
            {
                throw new WorkspaceRestoreException(
                    "ARCHIVE_EXPECTED_COMPANY_MISMATCH",
                    $"Archive companyId '{manifest.CompanyId}' does not match expected target company '{expectedCompanyId}'.");
            }

            // 4. Per-volume free disk-space pre-check BEFORE writing company.db to disk (Safeguard B).
            bool requiresForwardMigration = includeRestoreMigrationOverhead
                && manifest.CompanySchemaVersion < maxSupportedCompanyVersion;
            long peakWorkspaceBytes = ComputeRestoreWorkspacePeakBytes(
                declaredExtractBytes: (long)Math.Min(declaredTotal, long.MaxValue),
                liveWalBytes: liveWalBytesForRestoreEstimate,
                requiresForwardMigration: requiresForwardMigration);

            EnsureSufficientDiskSpace(
                connectionFactory.WorkspaceRootDirectory,
                peakWorkspaceBytes,
                diskSpacePolicy,
                freeSpaceProvider,
                throwBackupException: false);

            // 5. Bounded streaming extraction of company.db enforcing ACTUAL streamed bytes & live ratio.
            (string actualDbSha256, long dbActualBytes) = await ExtractBoundedEntryToFileAsync(
                    dbEntry,
                    stagedDbPath,
                    limits.MaxDatabaseUncompressedBytes,
                    limits,
                    cumulativeActualBytes,
                    cancellationToken)
                .ConfigureAwait(false);
            cumulativeActualBytes = checked(cumulativeActualBytes + dbActualBytes);

            if (!string.Equals(actualDbSha256, manifest.CompanyDbSha256, StringComparison.Ordinal))
            {
                throw new WorkspaceRestoreException(
                    "ARCHIVE_CHECKSUM_MISMATCH",
                    "Extracted company.db SHA-256 digest does not match manifest.companyDbSha256.");
            }

            // 6. Verify isolated staged company.db via read-only SQLite integrity_check, foreign_key_check,
            //    and schema_migrations consistency against manifest.companySchemaVersion.
            await VerifySqliteIntegrityAndForeignKeysAsync(
                    connectionFactory,
                    stagedDbPath,
                    isBackupContext: false,
                    cancellationToken)
                .ConfigureAwait(false);

            int actualCompanySchemaVersion = await ReadMaxSchemaVersionAsync(
                    connectionFactory,
                    stagedDbPath,
                    cancellationToken)
                .ConfigureAwait(false);

            if (actualCompanySchemaVersion <= 0 || actualCompanySchemaVersion > maxSupportedCompanyVersion)
            {
                throw new WorkspaceRestoreException(
                    "ARCHIVE_SCHEMA_VERSION_UNSUPPORTED",
                    $"Extracted company.db schema version {actualCompanySchemaVersion} is unsupported (max {maxSupportedCompanyVersion}).");
            }

            if (actualCompanySchemaVersion != manifest.CompanySchemaVersion)
            {
                throw new WorkspaceRestoreException(
                    "ARCHIVE_SCHEMA_VERSION_MISMATCH",
                    $"Extracted company.db schema version {actualCompanySchemaVersion} does not match manifest.companySchemaVersion {manifest.CompanySchemaVersion}.");
            }

            return new ExtractedVerifiedArchive(
                validatedArchive.CanonicalPath,
                actualArchiveSha256,
                compressedArchiveBytes,
                cumulativeActualBytes,
                manifest,
                registryEntry,
                stagedDbPath);
        }
        catch (InvalidDataException ex)
        {
            throw new WorkspaceRestoreException(
                "ARCHIVE_MALFORMED_ZIP",
                "Backup archive is not a valid or complete ZIP package.",
                ex);
        }
        catch (JsonException ex)
        {
            throw new WorkspaceRestoreException(
                "ARCHIVE_MALFORMED_JSON",
                "Backup archive contains malformed JSON metadata.",
                ex);
        }
        catch (SqliteException ex)
        {
            throw new WorkspaceRestoreException(
                "ARCHIVE_SQLITE_UNREADABLE",
                "Extracted company.db could not be opened or verified by SQLite.",
                SqliteExceptionTranslator.Translate(ex, DatabaseKind.Company, "VerifyArchiveDatabase"));
        }
    }

    public static async Task<string> ComputeFileSha256Async(string filePath, CancellationToken cancellationToken)
    {
        await using FileStream stream = new(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            StreamBufferSize,
            useAsync: true);

        byte[] hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    public static async Task<string> CopyFileFlushedWithSha256Async(
        string sourcePath,
        string destinationPath,
        FileMode destinationMode,
        CancellationToken cancellationToken)
    {
        using IncrementalHash sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[StreamBufferSize];

        await using FileStream source = new(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            StreamBufferSize,
            useAsync: true);

        await using FileStream dest = new(
            destinationPath,
            destinationMode,
            FileAccess.Write,
            FileShare.None,
            StreamBufferSize,
            useAsync: true);

        int bytesRead;
        while ((bytesRead = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false)) > 0)
        {
            sha.AppendData(buffer, 0, bytesRead);
            await dest.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
        }

        dest.Flush(flushToDisk: true);
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    public static void TryDeleteDirectoryBestEffort(string directoryPath)
    {
        try
        {
            if (Directory.Exists(directoryPath))
            {
                Directory.Delete(directoryPath, recursive: true);
            }
        }
        catch
        {
            // Best-effort staging/temp cleanup; caller handles mandatory cleanup failures explicitly.
        }
    }

    public static void TryDeleteFileBestEffort(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
        catch
        {
            // Best-effort cleanup of temp/partial files.
        }
    }

    private static void ValidateDeclaredEntryMetadata(
        ZipArchiveEntry entry,
        long perEntryLimitBytes,
        BackupArchiveLimits limits,
        string sizeExceededCode)
    {
        if (entry.Length < 0L || entry.CompressedLength < 0L)
        {
            throw new WorkspaceRestoreException(
                "ARCHIVE_MALFORMED_ZIP",
                $"ZIP entry '{entry.FullName}' declares negative length metadata.");
        }

        if (entry.Length > perEntryLimitBytes)
        {
            throw new WorkspaceRestoreException(
                sizeExceededCode,
                $"ZIP entry '{entry.FullName}' declares uncompressed size {entry.Length} exceeding limit {perEntryLimitBytes} bytes.");
        }

        EnforceExpansionRatio(entry.FullName, entry.Length, entry.CompressedLength, limits);
    }

    private static void EnforceExpansionRatio(
        string entryName,
        long uncompressedBytes,
        long compressedBytes,
        BackupArchiveLimits limits)
    {
        if (uncompressedBytes < limits.RatioCheckFloorBytes)
        {
            return;
        }

        decimal denominator = Math.Max(1L, compressedBytes);
        decimal maxAllowed = denominator * limits.MaxExpansionRatio;
        if ((decimal)uncompressedBytes > maxAllowed)
        {
            throw new WorkspaceRestoreException(
                "ARCHIVE_RATIO_EXCEEDED",
                $"ZIP entry '{entryName}' exceeds maximum permitted expansion ratio of {limits.MaxExpansionRatio}:1.");
        }
    }

    private static async Task<(byte[] Bytes, string Sha256, long ActualBytes)> ReadBoundedEntryBytesAsync(
        ZipArchiveEntry entry,
        long perEntryLimitBytes,
        BackupArchiveLimits limits,
        long cumulativePriorBytes,
        string sizeExceededCode,
        CancellationToken cancellationToken)
    {
        using MemoryStream ms = new();
        using IncrementalHash sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[StreamBufferSize];
        long entryActual = 0L;

        await using Stream entryStream = entry.Open();
        int read;
        while ((read = await entryStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false)) > 0)
        {
            entryActual = checked(entryActual + read);
            if (entryActual > perEntryLimitBytes)
            {
                throw new WorkspaceRestoreException(
                    sizeExceededCode,
                    $"Actual streamed size of '{entry.FullName}' exceeded {perEntryLimitBytes} bytes.");
            }

            long cumulative = checked(cumulativePriorBytes + entryActual);
            if (cumulative > limits.MaxTotalUncompressedBytes)
            {
                throw new WorkspaceRestoreException(
                    "ARCHIVE_TOTAL_SIZE_EXCEEDED",
                    $"Actual cumulative uncompressed archive size exceeded {limits.MaxTotalUncompressedBytes} bytes.");
            }

            EnforceExpansionRatio(entry.FullName, entryActual, entry.CompressedLength, limits);

            sha.AppendData(buffer, 0, read);
            ms.Write(buffer, 0, read);
        }

        return (ms.ToArray(), Convert.ToHexStringLower(sha.GetHashAndReset()), entryActual);
    }

    private static async Task<(string Sha256, long ActualBytes)> ExtractBoundedEntryToFileAsync(
        ZipArchiveEntry entry,
        string destinationFilePath,
        long perEntryLimitBytes,
        BackupArchiveLimits limits,
        long cumulativePriorBytes,
        CancellationToken cancellationToken)
    {
        using IncrementalHash sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[StreamBufferSize];
        long entryActual = 0L;

        try
        {
            await using Stream entryStream = entry.Open();
            await using FileStream dest = new(
                destinationFilePath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                StreamBufferSize,
                useAsync: true);

            int read;
            while ((read = await entryStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false)) > 0)
            {
                entryActual = checked(entryActual + read);
                if (entryActual > perEntryLimitBytes)
                {
                    throw new WorkspaceRestoreException(
                        "ARCHIVE_DATABASE_SIZE_EXCEEDED",
                        $"Actual streamed size of '{entry.FullName}' exceeded {perEntryLimitBytes} bytes.");
                }

                long cumulative = checked(cumulativePriorBytes + entryActual);
                if (cumulative > limits.MaxTotalUncompressedBytes)
                {
                    throw new WorkspaceRestoreException(
                        "ARCHIVE_TOTAL_SIZE_EXCEEDED",
                        $"Actual cumulative uncompressed archive size exceeded {limits.MaxTotalUncompressedBytes} bytes.");
                }

                EnforceExpansionRatio(entry.FullName, entryActual, entry.CompressedLength, limits);

                sha.AppendData(buffer, 0, read);
                await dest.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }

            dest.Flush(flushToDisk: true);
        }
        catch
        {
            TryDeleteFileBestEffort(destinationFilePath);
            throw;
        }

        if (entryActual <= 0L)
        {
            TryDeleteFileBestEffort(destinationFilePath);
            throw new WorkspaceRestoreException("ARCHIVE_DATABASE_EMPTY", "Extracted company.db is empty.");
        }

        return (Convert.ToHexStringLower(sha.GetHashAndReset()), entryActual);
    }

    private static BackupArchiveManifest ParseAndValidateManifest(
        byte[] manifestBytes,
        int maxSupportedCompanyVersion,
        int maxSupportedRegistryVersion)
    {
        ManifestJsonModel? model = JsonSerializer.Deserialize<ManifestJsonModel>(manifestBytes, JsonOptions);
        if (model is null)
        {
            throw new WorkspaceRestoreException("ARCHIVE_MALFORMED_MANIFEST", "Archive manifest.json could not be parsed.");
        }

        if (model.FormatVersion != CurrentFormatVersion)
        {
            throw new WorkspaceRestoreException(
                "ARCHIVE_FORMAT_UNSUPPORTED",
                $"Unsupported archive formatVersion '{model.FormatVersion}'. Expected {CurrentFormatVersion}.");
        }

        if (string.IsNullOrWhiteSpace(model.AppVersion))
        {
            throw new WorkspaceRestoreException("ARCHIVE_MALFORMED_MANIFEST", "Manifest appVersion is required.");
        }

        if (model.CompanySchemaVersion <= 0 || model.CompanySchemaVersion > maxSupportedCompanyVersion)
        {
            throw new WorkspaceRestoreException(
                "ARCHIVE_SCHEMA_VERSION_UNSUPPORTED",
                $"Archive companySchemaVersion {model.CompanySchemaVersion} is unsupported (max {maxSupportedCompanyVersion}).");
        }

        if (model.RegistrySchemaVersion <= 0 || model.RegistrySchemaVersion > maxSupportedRegistryVersion)
        {
            throw new WorkspaceRestoreException(
                "ARCHIVE_REGISTRY_VERSION_UNSUPPORTED",
                $"Archive registrySchemaVersion {model.RegistrySchemaVersion} is unsupported (max {maxSupportedRegistryVersion}).");
        }

        string validatedCompanyId = WorkspacePathGuard.ValidateCompanyId(model.CompanyId ?? string.Empty);
        DateTimeOffset createdAtUtc;
        try
        {
            createdAtUtc = WorkspaceOperationsJournal.ParseUtcTimestamp(model.CreatedAtUtc ?? string.Empty);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            throw new WorkspaceRestoreException("ARCHIVE_MALFORMED_MANIFEST", "Manifest createdAtUtc must be a valid ISO-8601 UTC timestamp.", ex);
        }

        if (!IsLowercaseSha256Hex(model.CompanyDbSha256) || !IsLowercaseSha256Hex(model.RegistryEntrySha256))
        {
            throw new WorkspaceRestoreException("ARCHIVE_MALFORMED_MANIFEST", "Manifest SHA-256 checksums must be 64-character lowercase hex.");
        }

        return new BackupArchiveManifest(
            model.FormatVersion,
            model.AppVersion.Trim(),
            model.CompanySchemaVersion,
            model.RegistrySchemaVersion,
            validatedCompanyId,
            createdAtUtc,
            model.CompanyDbSha256!,
            model.RegistryEntrySha256!);
    }

    private static RegistryCompanyEntry ParseAndValidateRegistryEntry(
        byte[] regEntryBytes,
        string actualRegistryEntrySha256,
        BackupArchiveManifest manifest)
    {
        if (!string.Equals(actualRegistryEntrySha256, manifest.RegistryEntrySha256, StringComparison.Ordinal))
        {
            throw new WorkspaceRestoreException(
                "ARCHIVE_CHECKSUM_MISMATCH",
                "Archive registry_entry.json SHA-256 digest does not match manifest.registryEntrySha256.");
        }

        RegistryCompanyEntry? entry = JsonSerializer.Deserialize<RegistryCompanyEntry>(regEntryBytes, JsonOptions);
        if (entry is null)
        {
            throw new WorkspaceRestoreException("ARCHIVE_MALFORMED_REGISTRY_ENTRY", "Archive registry_entry.json could not be parsed.");
        }

        string entryCompanyId = WorkspacePathGuard.ValidateCompanyId(entry.CompanyId);
        if (!string.Equals(entryCompanyId, manifest.CompanyId, StringComparison.Ordinal))
        {
            throw new WorkspaceRestoreException(
                "ARCHIVE_COMPANY_ID_MISMATCH",
                $"Archive manifest.companyId '{manifest.CompanyId}' disagrees with registry_entry.company_id '{entryCompanyId}'.");
        }

        string expectedDbPath = $"Companies/{entryCompanyId}/company.db";
        if (!string.Equals(entry.DatabasePath, expectedDbPath, StringComparison.Ordinal))
        {
            throw new WorkspaceRestoreException(
                "ARCHIVE_DATABASE_PATH_INVALID",
                $"Archive registry_entry.database_path '{entry.DatabasePath}' does not match canonical derived path '{expectedDbPath}'.");
        }

        if (string.IsNullOrWhiteSpace(entry.CompanyName))
        {
            throw new WorkspaceRestoreException("ARCHIVE_MALFORMED_REGISTRY_ENTRY", "Archive registry_entry.company_name cannot be empty.");
        }

        return entry;
    }

    private static async Task WriteBytesEntryAsync(
        ZipArchive zip,
        string entryName,
        byte[] content,
        CancellationToken cancellationToken)
    {
        ZipArchiveEntry entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        await using Stream entryStream = entry.Open();
        await entryStream.WriteAsync(content.AsMemory(0, content.Length), cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteFileEntryAsync(
        ZipArchive zip,
        string entryName,
        string sourceFilePath,
        CancellationToken cancellationToken)
    {
        ZipArchiveEntry entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        await using FileStream source = new(
            sourceFilePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            StreamBufferSize,
            useAsync: true);
        await using Stream entryStream = entry.Open();
        await source.CopyToAsync(entryStream, StreamBufferSize, cancellationToken).ConfigureAwait(false);
    }

    private static bool IsLowercaseSha256Hex(string? value)
    {
        if (value is null || value.Length != 64)
        {
            return false;
        }

        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
            {
                return false;
            }
        }

        return true;
    }

    private static async Task<string?> ExecuteScalarStringAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        object? result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToString(result, CultureInfo.InvariantCulture);
    }

    private static async Task ExecuteNonQueryAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private sealed class ManifestJsonModel
    {
        [JsonPropertyName("formatVersion")]
        public int FormatVersion { get; init; }

        [JsonPropertyName("appVersion")]
        public string? AppVersion { get; init; }

        [JsonPropertyName("companySchemaVersion")]
        public int CompanySchemaVersion { get; init; }

        [JsonPropertyName("registrySchemaVersion")]
        public int RegistrySchemaVersion { get; init; }

        [JsonPropertyName("companyId")]
        public string? CompanyId { get; init; }

        [JsonPropertyName("createdAtUtc")]
        public string? CreatedAtUtc { get; init; }

        [JsonPropertyName("companyDbSha256")]
        public string? CompanyDbSha256 { get; init; }

        [JsonPropertyName("registryEntrySha256")]
        public string? RegistryEntrySha256 { get; init; }

        public static ManifestJsonModel FromManifest(BackupArchiveManifest manifest) => new()
        {
            FormatVersion = manifest.FormatVersion,
            AppVersion = manifest.AppVersion,
            CompanySchemaVersion = manifest.CompanySchemaVersion,
            RegistrySchemaVersion = manifest.RegistrySchemaVersion,
            CompanyId = manifest.CompanyId,
            CreatedAtUtc = WorkspaceOperationsJournal.FormatUtcTimestamp(manifest.CreatedAtUtc),
            CompanyDbSha256 = manifest.CompanyDbSha256,
            RegistryEntrySha256 = manifest.RegistryEntrySha256
        };
    }
}

