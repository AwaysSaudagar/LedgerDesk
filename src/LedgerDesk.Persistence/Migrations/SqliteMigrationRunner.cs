using System.Globalization;
using System.Security.Cryptography;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Configuration;
using LedgerDesk.Persistence.Connections;
using Microsoft.Data.Sqlite;

namespace LedgerDesk.Persistence.Migrations;

/// <summary>
/// Internal verification stages exposed strictly to <c>LedgerDesk.Integration.Tests</c> for
/// deterministic failure-injection testing without weakening production verification behavior.
/// </summary>
internal enum MigrationVerificationStage
{
    PreMigrationSnapshotVerification = 0,
    PreCommitVerification = 1,
    PostCommitLiveVerification = 2,
    BeforeSnapshotRestoreMove = 3,
    PostRecoveryRestoredVerification = 4
}

internal delegate void MigrationVerificationFaultHook(
    MigrationVerificationStage stage,
    int targetVersion,
    string databasePath);

/// <summary>
/// Controlled, fail-closed SQLite schema migration runner implementing <see cref="ISchemaMigrationRunner"/>.
/// Applies strictly one migration version per atomic <c>BEGIN IMMEDIATE</c> step with full pre-flight
/// history verification, fresh verified standalone <c>DELETE</c>-mode snapshots via SQLite Online Backup,
/// pre-commit and independent read-only post-commit verification, and quarantine-and-restore recovery.
/// </summary>
public sealed class SqliteMigrationRunner : ISchemaMigrationRunner
{
    private static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(30);

    private readonly SqliteWorkspaceOptions _options;
    private readonly ISqliteConnectionFactory _connectionFactory;
    private readonly IWorkspaceLock _workspaceLock;
    private readonly IReadOnlyList<MigrationScriptDefinition> _registryManifest;
    private readonly IReadOnlyList<MigrationScriptDefinition> _companyManifest;
    private readonly MigrationVerificationFaultHook? _faultHook;
    private readonly string _appVersion;

    public SqliteMigrationRunner(
        SqliteWorkspaceOptions options,
        ISqliteConnectionFactory connectionFactory,
        IWorkspaceLock workspaceLock,
        string? appVersion = null)
        : this(
            options,
            connectionFactory,
            workspaceLock,
            MigrationScriptDefinition.LoadBuiltInManifest(DatabaseKind.Registry),
            MigrationScriptDefinition.LoadBuiltInManifest(DatabaseKind.Company),
            faultHook: null,
            appVersion)
    {
    }

    internal SqliteMigrationRunner(
        SqliteWorkspaceOptions options,
        ISqliteConnectionFactory connectionFactory,
        IWorkspaceLock workspaceLock,
        IReadOnlyList<MigrationScriptDefinition>? registryManifest,
        IReadOnlyList<MigrationScriptDefinition>? companyManifest,
        MigrationVerificationFaultHook? faultHook,
        string? appVersion = null)
    {
        _options = Guard.NotNull(options);
        _connectionFactory = Guard.NotNull(connectionFactory);
        _workspaceLock = Guard.NotNull(workspaceLock);

        _registryManifest = registryManifest ?? MigrationScriptDefinition.LoadBuiltInManifest(DatabaseKind.Registry);
        _companyManifest = companyManifest ?? MigrationScriptDefinition.LoadBuiltInManifest(DatabaseKind.Company);

        MigrationScriptDefinition.ValidateManifestContiguity(DatabaseKind.Registry, _registryManifest);
        MigrationScriptDefinition.ValidateManifestContiguity(DatabaseKind.Company, _companyManifest);

        _faultHook = faultHook;
        _appVersion = string.IsNullOrWhiteSpace(appVersion)
            ? typeof(SqliteMigrationRunner).Assembly.GetName().Version?.ToString() ?? "0.1.0"
            : appVersion.Trim();
    }

    public Task<SchemaMigrationStatus> InspectRegistrySchemaAsync(CancellationToken cancellationToken = default)
    {
        string registryPath = _options.PathGuard.GetRegistryDatabasePath();
        return InspectDatabaseHistoryReadOnlyAsync(DatabaseKind.Registry, registryPath, _registryManifest, cancellationToken);
    }

    public Task<SchemaMigrationStatus> InspectCompanySchemaAsync(
        string companyId,
        CancellationToken cancellationToken = default)
    {
        string companyPath = _options.PathGuard.GetCompanyDatabasePath(companyId);
        return InspectDatabaseHistoryReadOnlyAsync(DatabaseKind.Company, companyPath, _companyManifest, cancellationToken);
    }

    public async Task<SchemaMigrationResult> MigrateRegistryAsync(CancellationToken cancellationToken = default)
    {
        await using IWorkspaceLockHandle lockHandle = await _workspaceLock
            .AcquireAsync(DefaultLockTimeout, cancellationToken)
            .ConfigureAwait(false);

        return await MigrateRegistryAsync(lockHandle, cancellationToken).ConfigureAwait(false);
    }

    public Task<SchemaMigrationResult> MigrateRegistryAsync(
        IWorkspaceLockHandle heldWorkspaceLock,
        CancellationToken cancellationToken = default)
    {
        ValidateHeldWorkspaceLock(heldWorkspaceLock);
        string registryPath = _options.PathGuard.GetRegistryDatabasePath();
        return MigrateDatabaseAsync(
            DatabaseKind.Registry,
            registryPath,
            _registryManifest,
            heldWorkspaceLock,
            cancellationToken);
    }

    public async Task<SchemaMigrationResult> MigrateCompanyAsync(
        string companyId,
        CancellationToken cancellationToken = default)
    {
        await using IWorkspaceLockHandle lockHandle = await _workspaceLock
            .AcquireAsync(DefaultLockTimeout, cancellationToken)
            .ConfigureAwait(false);

        return await MigrateCompanyAsync(companyId, lockHandle, cancellationToken).ConfigureAwait(false);
    }

    public Task<SchemaMigrationResult> MigrateCompanyAsync(
        string companyId,
        IWorkspaceLockHandle heldWorkspaceLock,
        CancellationToken cancellationToken = default)
    {
        ValidateHeldWorkspaceLock(heldWorkspaceLock);
        string companyPath = _options.PathGuard.GetCompanyDatabasePath(companyId);
        return MigrateDatabaseAsync(
            DatabaseKind.Company,
            companyPath,
            _companyManifest,
            heldWorkspaceLock,
            cancellationToken);
    }

    private void ValidateHeldWorkspaceLock(IWorkspaceLockHandle heldWorkspaceLock)
    {
        Guard.NotNull(heldWorkspaceLock);

        if (!heldWorkspaceLock.IsHeld)
        {
            throw new WorkspaceLockUnavailableException(
                "Workspace lock handle is disposed or no longer held; migration cannot proceed.");
        }

        if (!string.Equals(
                heldWorkspaceLock.WorkspaceRootDirectory,
                _options.WorkspaceRootDirectory,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new WorkspaceLockUnavailableException(
                $"Workspace lock handle targets '{heldWorkspaceLock.WorkspaceRootDirectory}', which does not match migration workspace '{_options.WorkspaceRootDirectory}'.");
        }

        if (!_workspaceLock.OwnsActiveHandle(heldWorkspaceLock))
        {
            throw new WorkspaceLockUnavailableException(
                $"Supplied workspace lock handle does not represent active ownership of workspace '{_options.WorkspaceRootDirectory}'.");
        }

        if (heldWorkspaceLock.WasAbandoned && !heldWorkspaceLock.IsAbandonedRecoveryCompleted)
        {
            throw new WorkspaceLockUnavailableException(
                $"Workspace lock for '{_options.WorkspaceRootDirectory}' was acquired from an abandoned OS mutex. " +
                "Crash recovery must complete and acknowledge recovery before schema migration can run.");
        }
    }

    private async Task<SchemaMigrationResult> MigrateDatabaseAsync(
        DatabaseKind databaseKind,
        string databasePath,
        IReadOnlyList<MigrationScriptDefinition> manifest,
        IWorkspaceLockHandle heldWorkspaceLock,
        CancellationToken cancellationToken)
    {
        ValidateHeldWorkspaceLock(heldWorkspaceLock);

        SchemaMigrationStatus initialStatus = await InspectDatabaseHistoryReadOnlyAsync(
                databaseKind,
                databasePath,
                manifest,
                cancellationToken)
            .ConfigureAwait(false);

        if (!initialStatus.HasPendingMigrations)
        {
            return new SchemaMigrationResult(
                databaseKind,
                initialStatus.CurrentVersion,
                initialStatus.CurrentVersion,
                []);
        }

        List<AppliedSchemaMigration> newlyApplied = [];
        int currentVersion = initialStatus.CurrentVersion;

        for (int targetVersion = currentVersion + 1; targetVersion <= manifest.Count; targetVersion++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateHeldWorkspaceLock(heldWorkspaceLock);

            // Re-validate full migration history before every individual version step.
            SchemaMigrationStatus stepStatus = await InspectDatabaseHistoryReadOnlyAsync(
                    databaseKind,
                    databasePath,
                    manifest,
                    cancellationToken)
                .ConfigureAwait(false);

            if (stepStatus.CurrentVersion != targetVersion - 1)
            {
                throw new MigrationHistoryInvalidException(
                    $"Expected {databaseKind} database at version {targetVersion - 1} before applying version {targetVersion}, found version {stepStatus.CurrentVersion}.");
            }

            MigrationScriptDefinition migration = manifest[targetVersion - 1];
            VerifiedPreMigrationSnapshot? snapshot = null;

            bool targetExistsBeforeStep = _options.PathGuard.SafeFileExists(databasePath);
            if (targetVersion > 1)
            {
                snapshot = await CreateVerifiedPreMigrationSnapshotAsync(
                        databasePath,
                        previousVersion: targetVersion - 1,
                        targetVersion,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            AppliedSchemaMigration appliedRecord = await ExecuteSingleMigrationStepAsync(
                    databasePath,
                    migration,
                    targetExistsBeforeStep,
                    snapshot,
                    heldWorkspaceLock,
                    cancellationToken)
                .ConfigureAwait(false);

            await VerifyPostCommitOrRecoverAsync(
                    databaseKind,
                    databasePath,
                    manifest,
                    previousVersion: targetVersion - 1,
                    targetVersion,
                    migration,
                    snapshot,
                    cancellationToken)
                .ConfigureAwait(false);

            // Only delete this step's verified snapshot AFTER independent post-commit verification passes.
            if (snapshot is not null)
            {
                DeleteDirectoryBestEffort(snapshot.StagingDirectory);
            }

            newlyApplied.Add(appliedRecord);
            currentVersion = targetVersion;
        }

        return new SchemaMigrationResult(
            databaseKind,
            initialStatus.CurrentVersion,
            currentVersion,
            newlyApplied);
    }

    private async Task<SchemaMigrationStatus> InspectDatabaseHistoryReadOnlyAsync(
        DatabaseKind databaseKind,
        string databasePath,
        IReadOnlyList<MigrationScriptDefinition> manifest,
        CancellationToken cancellationToken)
    {
        string validatedPath = _options.PathGuard.ValidateCanonicalDatabasePath(databasePath);
        if (!_options.PathGuard.SafeFileExists(validatedPath))
        {
            return new SchemaMigrationStatus(
                databaseKind,
                CurrentVersion: 0,
                LatestAvailableVersion: manifest.Count,
                AppliedMigrations: []);
        }

        await using SqliteConnection roConnection = await _connectionFactory
            .OpenReadOnlyVerificationConnectionAsync(validatedPath, cancellationToken)
            .ConfigureAwait(false);

        bool hasMigrationsTable = false;
        int userObjectCount = 0;

        await using (SqliteCommand masterCmd = roConnection.CreateCommand())
        {
            masterCmd.CommandText =
                "SELECT type, name FROM sqlite_master WHERE name NOT LIKE 'sqlite_%';";

            await using SqliteDataReader reader = await masterCmd
                .ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                string objType = reader.GetString(0);
                string objName = reader.GetString(1);
                userObjectCount++;

                if (string.Equals(objType, "table", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(objName, "schema_migrations", StringComparison.Ordinal))
                {
                    hasMigrationsTable = true;
                }
            }
        }

        if (!hasMigrationsTable)
        {
            if (userObjectCount == 0)
            {
                return new SchemaMigrationStatus(
                    databaseKind,
                    CurrentVersion: 0,
                    LatestAvailableVersion: manifest.Count,
                    AppliedMigrations: []);
            }

            throw new MigrationHistoryInvalidException(
                $"Existing {databaseKind} database '{validatedPath}' contains {userObjectCount} user object(s) without a schema_migrations table. " +
                "Refusing to treat an unversioned database as version 0.");
        }

        List<AppliedSchemaMigration> applied = [];
        await using (SqliteCommand historyCmd = roConnection.CreateCommand())
        {
            historyCmd.CommandText =
                "SELECT version, name, sha256_checksum, app_version, applied_at " +
                "FROM schema_migrations ORDER BY version ASC;";

            await using SqliteDataReader reader = await historyCmd
                .ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                int version = reader.GetInt32(0);
                string name = reader.GetString(1);
                string checksum = reader.GetString(2);
                string appVersion = reader.GetString(3);
                string appliedAtText = reader.GetString(4);

                if (version <= 0)
                {
                    throw new MigrationHistoryInvalidException(
                        $"Invalid non-positive migration version {version} found in {databaseKind} schema_migrations.");
                }

                if (!DateTimeOffset.TryParse(
                        appliedAtText,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind,
                        out DateTimeOffset appliedAt))
                {
                    throw new MigrationHistoryInvalidException(
                        $"Invalid applied_at timestamp '{appliedAtText}' for migration version {version} in {databaseKind} schema_migrations.");
                }

                applied.Add(new AppliedSchemaMigration(version, name, checksum, appVersion, appliedAt));
            }
        }

        if (applied.Count == 0)
        {
            throw new MigrationHistoryInvalidException(
                $"Existing {databaseKind} database '{validatedPath}' contains an empty schema_migrations table; refusing to proceed with corrupt history.");
        }

        int maxSupportedVersion = manifest.Count;

        // First detect any future/newer version before contiguity diagnostics.
        foreach (AppliedSchemaMigration row in applied)
        {
            if (row.Version > maxSupportedVersion)
            {
                throw new IncompatibleSchemaVersionException(
                    databaseKind,
                    row.Version,
                    maxSupportedVersion,
                    $"{databaseKind} database records schema version {row.Version}, which is newer than the maximum supported version {maxSupportedVersion}.");
            }
        }

        // Enforce strict contiguity 1..N plus exact name and SHA-256 verification against manifest.
        for (int i = 0; i < applied.Count; i++)
        {
            AppliedSchemaMigration row = applied[i];
            int expectedVersion = i + 1;

            if (row.Version != expectedVersion)
            {
                throw new MigrationHistoryInvalidException(
                    $"Non-contiguous {databaseKind} migration history: expected version {expectedVersion} at position {i + 1}, but found version {row.Version}.");
            }

            MigrationScriptDefinition registered = manifest[expectedVersion - 1];

            if (!string.Equals(row.Name, registered.Name, StringComparison.Ordinal))
            {
                throw new MigrationHistoryInvalidException(
                    $"Migration name mismatch for {databaseKind} version {row.Version}: expected '{registered.Name}', found '{row.Name}'.");
            }

            if (!string.Equals(row.Sha256Checksum, registered.Sha256Checksum, StringComparison.Ordinal))
            {
                throw new MigrationChecksumMismatchException(
                    row.Version,
                    registered.Sha256Checksum,
                    row.Sha256Checksum,
                    $"Migration SHA-256 checksum mismatch for {databaseKind} version {row.Version} ('{row.Name}').");
            }
        }

        return new SchemaMigrationStatus(
            databaseKind,
            CurrentVersion: applied.Count,
            LatestAvailableVersion: maxSupportedVersion,
            AppliedMigrations: applied);
    }

    private async Task<VerifiedPreMigrationSnapshot> CreateVerifiedPreMigrationSnapshotAsync(
        string liveDatabasePath,
        int previousVersion,
        int targetVersion,
        CancellationToken cancellationToken)
    {
        string stepOpId = Guid.NewGuid().ToString("D").ToLowerInvariant();
        string stagingDir = _options.PathGuard.GetStagingOperationDirectory(stepOpId);

        // Exclusive create-new semantics: fail closed if the operation directory unexpectedly exists.
        if (Directory.Exists(stagingDir) || File.Exists(stagingDir))
        {
            throw new SchemaMigrationException(
                $"Pre-migration staging directory '{stagingDir}' already exists; failing closed rather than reusing it.");
        }

        _options.PathGuard.EnsureDirectoryWithinWorkspace(stagingDir);

        string snapshotPath = _options.PathGuard.ValidateCanonicalDatabasePath(
            Path.Combine(stagingDir, $"pre-migrate-v{previousVersion}.db"));

        if (_options.PathGuard.SafeFileExists(snapshotPath))
        {
            throw new SchemaMigrationException(
                $"Pre-migration snapshot file '{snapshotPath}' already exists; failing closed.");
        }

        try
        {
            // Steps 1-4: Configure DELETE-mode destination, run SQLite Online Backup from live source
            // (preserving committed source WAL consistency without checkpointing via destination), verify
            // destination reports journal_mode = delete, then dispose both connections.
            SqliteConnectionStringBuilder destBuilder = new()
            {
                DataSource = snapshotPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false,
                ForeignKeys = true
            };

            await using (SqliteConnection destConn = new(destBuilder.ToString()))
            {
                await destConn.OpenAsync(cancellationToken).ConfigureAwait(false);

                string? modeBeforeBackup = await ExecuteScalarStringAsync(
                        destConn,
                        "PRAGMA journal_mode = DELETE;",
                        cancellationToken)
                    .ConfigureAwait(false);

                if (!string.Equals(modeBeforeBackup, "delete", StringComparison.OrdinalIgnoreCase))
                {
                    throw new MigrationVerificationException(
                        $"Failed to configure DELETE journal mode on snapshot '{snapshotPath}'. Active mode: '{modeBeforeBackup}'.");
                }

                await ExecuteNonQueryAsync(
                        destConn,
                        "PRAGMA synchronous = FULL; PRAGMA foreign_keys = ON;",
                        cancellationToken)
                    .ConfigureAwait(false);

                await using (SqliteConnection sourceConn = await _connectionFactory
                    .OpenConnectionAsync(liveDatabasePath, cancellationToken)
                    .ConfigureAwait(false))
                {
                    sourceConn.BackupDatabase(destConn);
                }

                // SQLite Online Backup copies Page 1 verbatim from the live WAL source (setting header
                // bytes 18-19 to WAL=2). Explicitly restore DELETE mode on the standalone destination
                // connection (no wal_checkpoint) so the snapshot file header is cleanly DELETE=1 with
                // zero -wal/-shm sidecars.
                string? modeRestored = await ExecuteScalarStringAsync(
                        destConn,
                        "PRAGMA journal_mode = DELETE;",
                        cancellationToken)
                    .ConfigureAwait(false);

                string? modeAfterBackup = await ExecuteScalarStringAsync(
                        destConn,
                        "PRAGMA journal_mode;",
                        cancellationToken)
                    .ConfigureAwait(false);

                if (!string.Equals(modeRestored, "delete", StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(modeAfterBackup, "delete", StringComparison.OrdinalIgnoreCase))
                {
                    throw new MigrationVerificationException(
                        $"Snapshot '{snapshotPath}' did not remain in DELETE journal mode after online backup. Active mode: '{modeAfterBackup}'.");
                }
            }

            _connectionFactory.ClearPool(liveDatabasePath);

            // Step 5: Verify zero snapshot sidecars before hashing.
            AssertNoSidecarsPresent(snapshotPath, "pre-migration snapshot (pre-verification)");

            // Step 6: Compute standalone snapshot SHA-256 digest.
            string snapshotSha256 = await ComputeFileSha256Async(snapshotPath, cancellationToken)
                .ConfigureAwait(false);

            // Step 7: Open independently in read-only mode and verify integrity + foreign keys.
            await using (SqliteConnection roSnapshot = await _connectionFactory
                .OpenReadOnlyVerificationConnectionAsync(snapshotPath, cancellationToken)
                .ConfigureAwait(false))
            {
                _faultHook?.Invoke(
                    MigrationVerificationStage.PreMigrationSnapshotVerification,
                    targetVersion,
                    snapshotPath);

                await VerifyIntegrityAndForeignKeysAsync(
                        roSnapshot,
                        $"pre-migration snapshot v{previousVersion}",
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            // Step 8: Verify zero snapshot sidecars again after closing read-only verification.
            AssertNoSidecarsPresent(snapshotPath, "pre-migration snapshot (post-verification)");

            return new VerifiedPreMigrationSnapshot(stepOpId, stagingDir, snapshotPath, snapshotSha256, previousVersion);
        }
        catch
        {
            DeleteDirectoryBestEffort(stagingDir);
            throw;
        }
    }

    private async Task<AppliedSchemaMigration> ExecuteSingleMigrationStepAsync(
        string databasePath,
        MigrationScriptDefinition migration,
        bool targetExistedBeforeStep,
        VerifiedPreMigrationSnapshot? snapshot,
        IWorkspaceLockHandle heldWorkspaceLock,
        CancellationToken cancellationToken)
    {
        ValidateHeldWorkspaceLock(heldWorkspaceLock);

        await using SqliteConnection rwConn = await _connectionFactory
            .OpenConnectionAsync(databasePath, cancellationToken)
            .ConfigureAwait(false);

        bool transactionActive = false;
        try
        {
            await ExecuteNonQueryAsync(rwConn, "BEGIN IMMEDIATE;", cancellationToken).ConfigureAwait(false);
            transactionActive = true;

            await ExecuteNonQueryAsync(rwConn, migration.NormalizedSql, cancellationToken).ConfigureAwait(false);

            DateTimeOffset appliedAtUtc = DateTimeOffset.UtcNow;
            string appliedAtIso = appliedAtUtc.ToString("O", CultureInfo.InvariantCulture);

            await using (SqliteCommand insertCmd = rwConn.CreateCommand())
            {
                insertCmd.CommandText =
                    "INSERT INTO schema_migrations (version, name, sha256_checksum, app_version, applied_at) " +
                    "VALUES ($version, $name, $checksum, $appVersion, $appliedAt);";
                insertCmd.Parameters.AddWithValue("$version", migration.Version);
                insertCmd.Parameters.AddWithValue("$name", migration.Name);
                insertCmd.Parameters.AddWithValue("$checksum", migration.Sha256Checksum);
                insertCmd.Parameters.AddWithValue("$appVersion", _appVersion);
                insertCmd.Parameters.AddWithValue("$appliedAt", appliedAtIso);

                await insertCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            // Pre-commit verification INSIDE open BEGIN IMMEDIATE transaction BEFORE COMMIT.
            _faultHook?.Invoke(MigrationVerificationStage.PreCommitVerification, migration.Version, databasePath);

            await VerifyIntegrityAndForeignKeysAsync(
                    rwConn,
                    $"pre-commit migration v{migration.Version} ('{migration.Name}')",
                    cancellationToken)
                .ConfigureAwait(false);

            await VerifyPersistedMigrationRowAsync(rwConn, migration, cancellationToken).ConfigureAwait(false);

            // Honor caller cancellation strictly BEFORE commit; once COMMIT is initiated, let it
            // complete atomically so pre-commit rollback vs. post-commit recovery are cleanly separated.
            cancellationToken.ThrowIfCancellationRequested();

            await ExecuteNonQueryAsync(rwConn, "COMMIT;", CancellationToken.None).ConfigureAwait(false);
            transactionActive = false;

            return new AppliedSchemaMigration(
                migration.Version,
                migration.Name,
                migration.Sha256Checksum,
                _appVersion,
                appliedAtUtc);
        }
        catch (Exception ex)
        {
            if (transactionActive)
            {
                try
                {
                    await ExecuteNonQueryAsync(rwConn, "ROLLBACK;", CancellationToken.None).ConfigureAwait(false);
                }
                catch (SqliteException)
                {
                    // Transaction may already have been rolled back by SQLite on statement failure.
                }
            }

            await rwConn.DisposeAsync().ConfigureAwait(false);
            _connectionFactory.ClearPool(databasePath);

            if (snapshot is not null)
            {
                DeleteDirectoryBestEffort(snapshot.StagingDirectory);
            }

            if (!targetExistedBeforeStep)
            {
                DeleteDatabaseBundleBestEffort(databasePath);
            }

            if (ex is SchemaMigrationException or WorkspaceLockUnavailableException or OperationCanceledException)
            {
                throw;
            }

            throw new SchemaMigrationException(
                $"Failed applying {migration.DatabaseKind} migration v{migration.Version} ('{migration.Name}'); transaction rolled back.",
                ex);
        }
        finally
        {
            await rwConn.DisposeAsync().ConfigureAwait(false);
            _connectionFactory.ClearPool(databasePath);
        }
    }

    private async Task VerifyPostCommitOrRecoverAsync(
        DatabaseKind databaseKind,
        string databasePath,
        IReadOnlyList<MigrationScriptDefinition> manifest,
        int previousVersion,
        int targetVersion,
        MigrationScriptDefinition migration,
        VerifiedPreMigrationSnapshot? snapshot,
        CancellationToken cancellationToken)
    {
        try
        {
            await using (SqliteConnection roConn = await _connectionFactory
                .OpenReadOnlyVerificationConnectionAsync(databasePath, cancellationToken)
                .ConfigureAwait(false))
            {
                _faultHook?.Invoke(
                    MigrationVerificationStage.PostCommitLiveVerification,
                    targetVersion,
                    databasePath);

                await VerifyIntegrityAndForeignKeysAsync(
                        roConn,
                        $"post-commit migration v{targetVersion} ('{migration.Name}')",
                        cancellationToken)
                    .ConfigureAwait(false);

                await VerifyPersistedMigrationRowAsync(roConn, migration, cancellationToken).ConfigureAwait(false);
            }

            SchemaMigrationStatus postStatus = await InspectDatabaseHistoryReadOnlyAsync(
                    databaseKind,
                    databasePath,
                    manifest,
                    cancellationToken)
                .ConfigureAwait(false);

            if (postStatus.CurrentVersion != targetVersion)
            {
                throw new MigrationVerificationException(
                    $"Post-commit history verification expected version {targetVersion} but found {postStatus.CurrentVersion}.");
            }
        }
        catch (Exception verificationFailure)
        {
            // Once COMMIT has succeeded, caller cancellation MUST NOT interrupt quarantine and
            // verified snapshot restoration. Run recovery independently of caller cancellation.
            await RecoverFromPostCommitFailureAsync(
                    databaseKind,
                    databasePath,
                    manifest,
                    previousVersion,
                    targetVersion,
                    snapshot,
                    verificationFailure)
                .ConfigureAwait(false);
        }
    }

    private async Task RecoverFromPostCommitFailureAsync(
        DatabaseKind databaseKind,
        string databasePath,
        IReadOnlyList<MigrationScriptDefinition> manifest,
        int previousVersion,
        int targetVersion,
        VerifiedPreMigrationSnapshot? snapshot,
        Exception verificationFailure)
    {
        // Independent non-cancelable recovery token: post-commit recovery must finish cleanly even
        // when the caller canceled the original migration token during/before post-commit verification.
        CancellationToken recoveryToken = CancellationToken.None;
        bool wasCanceled = verificationFailure is OperationCanceledException;
        string failureKind = wasCanceled
            ? "Post-commit verification was canceled by the caller"
            : "Post-commit verification failed";

        _connectionFactory.ClearPool(databasePath);
        SqliteConnection.ClearAllPools();

        string quarantineOpId = Guid.NewGuid().ToString("D").ToLowerInvariant();
        string quarantineDir = _options.PathGuard.GetQuarantineOperationDirectory(quarantineOpId);

        try
        {
            if (Directory.Exists(quarantineDir) || File.Exists(quarantineDir))
            {
                throw new SchemaMigrationException(
                    $"Quarantine directory '{quarantineDir}' already exists; cannot safely quarantine suspect database.");
            }

            _options.PathGuard.EnsureDirectoryWithinWorkspace(quarantineDir);

            // Quarantine the entire live bundle (.db, -wal, -shm) together so zero stale sidecars remain.
            QuarantineLiveDatabaseBundle(databasePath, quarantineDir);

            // Assert the live slot is completely clear before any restoration.
            AssertLiveSlotIsClear(databasePath);
        }
        catch (Exception quarantineFailure)
        {
            throw new MigrationPostCommitVerificationException(
                failedTargetVersion: targetVersion,
                expectedRestoredVersion: previousVersion,
                recoverySucceeded: false,
                manualRecoveryRequired: true,
                quarantineDirectory: Directory.Exists(quarantineDir) ? quarantineDir : null,
                stagingDirectory: snapshot?.StagingDirectory,
                message: $"{failureKind} for {databaseKind} v{targetVersion}, and quarantining the suspect live bundle also failed. Manual recovery required.",
                innerException: new AggregateException(verificationFailure, quarantineFailure));
        }

        // Fresh database (0 -> 1) failed post-commit: suspect bundle quarantined and live slot is empty.
        if (previousVersion == 0)
        {
            throw new MigrationPostCommitVerificationException(
                failedTargetVersion: targetVersion,
                expectedRestoredVersion: 0,
                recoverySucceeded: true,
                manualRecoveryRequired: false,
                quarantineDirectory: quarantineDir,
                stagingDirectory: null,
                message: $"{failureKind} for new {databaseKind} database v{targetVersion}. Suspect files were quarantined to '{quarantineDir}'.",
                innerException: verificationFailure);
        }

        // Upgrade (v{k} -> v{k+1}) failed post-commit: restore verified pre-migration snapshot v{k}.
        if (snapshot is null)
        {
            throw new MigrationPostCommitVerificationException(
                failedTargetVersion: targetVersion,
                expectedRestoredVersion: previousVersion,
                recoverySucceeded: false,
                manualRecoveryRequired: true,
                quarantineDirectory: quarantineDir,
                stagingDirectory: null,
                message: $"{failureKind} for {databaseKind} v{targetVersion}, and no verified pre-migration snapshot was available. Manual recovery required.",
                innerException: verificationFailure);
        }

        string tempRestorePath = databasePath + ".restoring";
        try
        {
            if (!_options.PathGuard.SafeFileExists(snapshot.SnapshotPath))
            {
                throw new FileNotFoundException(
                    $"Verified pre-migration snapshot '{snapshot.SnapshotPath}' is missing.",
                    snapshot.SnapshotPath);
            }

            AssertNoSidecarsPresent(snapshot.SnapshotPath, "pre-migration snapshot (pre-restore)");

            string currentSnapshotHash = await ComputeFileSha256Async(snapshot.SnapshotPath, recoveryToken)
                .ConfigureAwait(false);

            if (!string.Equals(currentSnapshotHash, snapshot.Sha256Checksum, StringComparison.Ordinal))
            {
                throw new MigrationVerificationException(
                    $"Pre-migration snapshot SHA-256 mismatch before restore: expected '{snapshot.Sha256Checksum}', actual '{currentSnapshotHash}'.");
            }

            _faultHook?.Invoke(
                MigrationVerificationStage.BeforeSnapshotRestoreMove,
                targetVersion,
                snapshot.SnapshotPath);

            // Copy to same-volume temp file, flush, verify hash, then atomic same-volume move into live slot.
            // Keeps snapshot.SnapshotPath intact inside .staging until restored verification succeeds!
            CopyFileExclusiveAndFlush(snapshot.SnapshotPath, tempRestorePath);
            File.Move(tempRestorePath, databasePath, overwrite: false);

            AssertNoSidecarsPresent(databasePath, "restored live database (pre-verification)");

            string restoredHash = await ComputeFileSha256Async(databasePath, recoveryToken).ConfigureAwait(false);
            if (!string.Equals(restoredHash, snapshot.Sha256Checksum, StringComparison.Ordinal))
            {
                throw new MigrationVerificationException(
                    $"Restored database SHA-256 mismatch: expected '{snapshot.Sha256Checksum}', actual '{restoredHash}'.");
            }

            // Independent read-only verification on restored database using non-cancelable recoveryToken.
            await using (SqliteConnection roRestored = await _connectionFactory
                .OpenReadOnlyVerificationConnectionAsync(databasePath, recoveryToken)
                .ConfigureAwait(false))
            {
                _faultHook?.Invoke(
                    MigrationVerificationStage.PostRecoveryRestoredVerification,
                    targetVersion,
                    databasePath);

                await VerifyIntegrityAndForeignKeysAsync(
                        roRestored,
                        $"restored database v{previousVersion}",
                        recoveryToken)
                    .ConfigureAwait(false);
            }

            SchemaMigrationStatus restoredStatus = await InspectDatabaseHistoryReadOnlyAsync(
                    databaseKind,
                    databasePath,
                    manifest,
                    recoveryToken)
                .ConfigureAwait(false);

            if (restoredStatus.CurrentVersion != previousVersion)
            {
                throw new MigrationVerificationException(
                    $"Restored database reported version {restoredStatus.CurrentVersion}, expected {previousVersion}.");
            }

            // Restoration succeeded cleanly: remove staging snapshot while keeping quarantine for diagnostics.
            DeleteDirectoryBestEffort(snapshot.StagingDirectory);

            throw new MigrationPostCommitVerificationException(
                failedTargetVersion: targetVersion,
                expectedRestoredVersion: previousVersion,
                recoverySucceeded: true,
                manualRecoveryRequired: false,
                quarantineDirectory: quarantineDir,
                stagingDirectory: null,
                message: $"{failureKind} for {databaseKind} v{targetVersion}. Suspect bundle quarantined to '{quarantineDir}' and verified v{previousVersion} snapshot restored.",
                innerException: verificationFailure);
        }
        catch (MigrationPostCommitVerificationException)
        {
            throw;
        }
        catch (Exception recoveryFailure)
        {
            if (File.Exists(tempRestorePath))
            {
                try
                {
                    File.Delete(tempRestorePath);
                }
                catch
                {
                    // Best-effort cleanup of incomplete temp copy; preserve staging & quarantine untouched.
                }
            }

            // Preserve BOTH staging and quarantine artifacts untouched when restoration fails.
            throw new MigrationPostCommitVerificationException(
                failedTargetVersion: targetVersion,
                expectedRestoredVersion: previousVersion,
                recoverySucceeded: false,
                manualRecoveryRequired: true,
                quarantineDirectory: quarantineDir,
                stagingDirectory: snapshot.StagingDirectory,
                message: $"{failureKind} for {databaseKind} v{targetVersion}, and restoring verified v{previousVersion} snapshot also failed. " +
                         $"Staging ('{snapshot.StagingDirectory}') and quarantine ('{quarantineDir}') artifacts have been preserved for manual recovery.",
                innerException: new AggregateException(verificationFailure, recoveryFailure));
        }
    }

    private void QuarantineLiveDatabaseBundle(string liveDatabasePath, string quarantineDirectory)
    {
        MoveIfExists(liveDatabasePath, Path.Combine(quarantineDirectory, "suspect.db"));
        MoveIfExists(liveDatabasePath + "-wal", Path.Combine(quarantineDirectory, "suspect.db-wal"));
        MoveIfExists(liveDatabasePath + "-shm", Path.Combine(quarantineDirectory, "suspect.db-shm"));
    }

    private void AssertLiveSlotIsClear(string liveDatabasePath)
    {
        if (_options.PathGuard.SafeFileExists(liveDatabasePath)
            || _options.PathGuard.SafeFileExists(liveDatabasePath + "-wal")
            || _options.PathGuard.SafeFileExists(liveDatabasePath + "-shm"))
        {
            throw new MigrationVerificationException(
                $"Live database slot '{liveDatabasePath}' still contains residual .db, -wal, or -shm files after quarantine.");
        }
    }

    private void AssertNoSidecarsPresent(string databasePath, string contextLabel)
    {
        string walPath = databasePath + "-wal";
        string shmPath = databasePath + "-shm";

        if (_options.PathGuard.SafeFileExists(walPath) || _options.PathGuard.SafeFileExists(shmPath))
        {
            throw new MigrationVerificationException(
                $"Unexpected SQLite sidecar (-wal or -shm) detected for {contextLabel} at '{databasePath}'.");
        }
    }

    private static async Task VerifyIntegrityAndForeignKeysAsync(
        SqliteConnection connection,
        string contextLabel,
        CancellationToken cancellationToken)
    {
        List<string> fkViolations = [];
        await using (SqliteCommand fkCmd = connection.CreateCommand())
        {
            fkCmd.CommandText = "PRAGMA foreign_key_check;";
            await using SqliteDataReader reader = await fkCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                string table = reader.IsDBNull(0) ? "?" : reader.GetString(0);
                string rowId = reader.IsDBNull(1) ? "?" : Convert.ToString(reader.GetValue(1), CultureInfo.InvariantCulture) ?? "?";
                string parent = reader.IsDBNull(2) ? "?" : reader.GetString(2);
                fkViolations.Add($"{table}[rowid={rowId}]->{parent}");
            }
        }

        if (fkViolations.Count > 0)
        {
            throw new MigrationVerificationException(
                $"PRAGMA foreign_key_check failed during {contextLabel}: {string.Join(", ", fkViolations)}.");
        }

        List<string> integrityRows = [];
        await using (SqliteCommand integrityCmd = connection.CreateCommand())
        {
            integrityCmd.CommandText = "PRAGMA integrity_check;";
            await using SqliteDataReader reader = await integrityCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                integrityRows.Add(reader.IsDBNull(0) ? string.Empty : reader.GetString(0));
            }
        }

        if (integrityRows.Count != 1 || !string.Equals(integrityRows[0], "ok", StringComparison.OrdinalIgnoreCase))
        {
            throw new MigrationVerificationException(
                $"PRAGMA integrity_check failed during {contextLabel}: {string.Join("; ", integrityRows)}.");
        }
    }

    private static async Task VerifyPersistedMigrationRowAsync(
        SqliteConnection connection,
        MigrationScriptDefinition migration,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText =
            "SELECT name, sha256_checksum FROM schema_migrations WHERE version = $version;";
        cmd.Parameters.AddWithValue("$version", migration.Version);

        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new MigrationVerificationException(
                $"Expected schema_migrations row for version {migration.Version} was not found.");
        }

        string storedName = reader.GetString(0);
        string storedChecksum = reader.GetString(1);

        if (!string.Equals(storedName, migration.Name, StringComparison.Ordinal)
            || !string.Equals(storedChecksum, migration.Sha256Checksum, StringComparison.Ordinal))
        {
            throw new MigrationVerificationException(
                $"Stored schema_migrations metadata for version {migration.Version} does not match expected manifest entry '{migration.Name}'.");
        }
    }

    private void MoveIfExists(string sourcePath, string destinationPath)
    {
        if (_options.PathGuard.SafeFileExists(sourcePath))
        {
            File.Move(sourcePath, destinationPath, overwrite: false);
        }
    }

    private static void CopyFileExclusiveAndFlush(string sourcePath, string destinationPath)
    {
        using FileStream source = new(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using FileStream destination = new(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        source.CopyTo(destination);
        destination.Flush(flushToDisk: true);
    }

    private static async Task<string> ComputeFileSha256Async(string filePath, CancellationToken cancellationToken)
    {
        await using FileStream stream = new(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            useAsync: true);

        byte[] hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    private static async Task ExecuteNonQueryAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string?> ExecuteScalarStringAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        object? value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToString(value, CultureInfo.InvariantCulture);
    }

    private static void DeleteDatabaseBundleBestEffort(string databasePath)
    {
        foreach (string file in new[] { databasePath, databasePath + "-wal", databasePath + "-shm" })
        {
            try
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
            catch
            {
                // Best-effort cleanup after failed fresh database creation.
            }
        }
    }

    private static void DeleteDirectoryBestEffort(string directoryPath)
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
            // Best-effort cleanup of staging directory.
        }
    }

    private sealed record VerifiedPreMigrationSnapshot(
        string OperationId,
        string StagingDirectory,
        string SnapshotPath,
        string Sha256Checksum,
        int PreviousVersion);
}
