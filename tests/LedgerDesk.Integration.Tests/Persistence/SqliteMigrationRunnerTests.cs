using System.Globalization;
using System.Text;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Persistence.Concurrency;
using LedgerDesk.Persistence.Configuration;
using LedgerDesk.Persistence.Connections;
using LedgerDesk.Persistence.Migrations;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LedgerDesk.Integration.Tests.Persistence;

public sealed class SqliteMigrationRunnerTests
{
    private const string ValidCompanyId = "3fa85f64-5717-4562-b3fc-2c963f66afa6";
    private const string FrozenRegistry0001Sha256 = "946d80ce9ea9de2c8d4ec3718a6633eae14b25151a885e888eac434c38d78084";
    private const string FrozenCompany0001Sha256 = "9d3d62ac33ed5306a09394a1aaaec1be9baa24cb68d7cf97dbcb880fbf5203a6";

    [Fact]
    public void DEC_P9_02_EmbeddedMigrations_PreserveFrozen0001Checksums_AndRegisterContiguousRegistryAndCompanyManifests()
    {
        IReadOnlyList<MigrationScriptDefinition> registryManifest = MigrationScriptDefinition.LoadBuiltInManifest(DatabaseKind.Registry);
        IReadOnlyList<MigrationScriptDefinition> companyManifest = MigrationScriptDefinition.LoadBuiltInManifest(DatabaseKind.Company);

        Assert.Equal(2, registryManifest.Count);
        Assert.Equal(2, companyManifest.Count);

        // Historical 0001_InitialRegistrySchema.sql MUST remain bit-for-bit immutable (DEC-P9-02, DEC-P10-07).
        Assert.Equal(1, registryManifest[0].Version);
        Assert.Equal("0001_InitialRegistrySchema", registryManifest[0].Name);
        Assert.Equal(FrozenRegistry0001Sha256, registryManifest[0].Sha256Checksum);
        Assert.Equal(64, registryManifest[0].Sha256Checksum.Length);

        // Additive 0002_CompanyProvisioningState registered contiguously (DEC-P10-07 Option A).
        Assert.Equal(2, registryManifest[1].Version);
        Assert.Equal("0002_CompanyProvisioningState", registryManifest[1].Name);
        Assert.Equal(64, registryManifest[1].Sha256Checksum.Length);
        Assert.Equal(
            MigrationScriptDefinition.ComputeSha256Checksum(registryManifest[1].NormalizedSql),
            registryManifest[1].Sha256Checksum);

        // Historical 0001_InitialCompanySchema.sql MUST remain bit-for-bit immutable (DEC-P9-02, DEC-P93B3-06).
        Assert.Equal(1, companyManifest[0].Version);
        Assert.Equal("0001_InitialCompanySchema", companyManifest[0].Name);
        Assert.Equal(FrozenCompany0001Sha256, companyManifest[0].Sha256Checksum);
        Assert.Equal(64, companyManifest[0].Sha256Checksum.Length);

        // Additive 0002_DocumentSeriesLifecycle registered contiguously via MigrationScriptDefinition (DEC-P93B3-07).
        Assert.Equal(2, companyManifest[1].Version);
        Assert.Equal("0002_DocumentSeriesLifecycle", companyManifest[1].Name);
        Assert.Equal(64, companyManifest[1].Sha256Checksum.Length);
        Assert.Equal(
            MigrationScriptDefinition.ComputeSha256Checksum(companyManifest[1].NormalizedSql),
            companyManifest[1].Sha256Checksum);
    }

    [Fact]
    public async Task MigrateRegistryAsync_CreatesExactSchemaInventory_AndIsIdempotent()
    {
        using MigrationTestHarness harness = new();

        SchemaMigrationStatus preStatus = await harness.Runner.InspectRegistrySchemaAsync();
        Assert.Equal(DatabaseKind.Registry, preStatus.DatabaseKind);
        Assert.Equal(0, preStatus.CurrentVersion);
        Assert.Equal(2, preStatus.LatestAvailableVersion);
        Assert.True(preStatus.HasPendingMigrations);
        Assert.Empty(preStatus.AppliedMigrations);
        Assert.False(harness.Factory.RegistryDatabaseExists());

        SchemaMigrationResult first = await harness.Runner.MigrateRegistryAsync();
        Assert.Equal(DatabaseKind.Registry, first.DatabaseKind);
        Assert.Equal(0, first.InitialVersion);
        Assert.Equal(2, first.FinalVersion);
        Assert.Equal(2, first.NewlyAppliedMigrations.Count);
        Assert.Equal("0001_InitialRegistrySchema", first.NewlyAppliedMigrations[0].Name);
        Assert.Equal("0002_CompanyProvisioningState", first.NewlyAppliedMigrations[1].Name);

        // Verify exact Registry v2 schema inventory: 3 tables, 9 triggers, 2 explicit indexes.
        await using (SqliteConnection ro = await harness.Factory.OpenReadOnlyVerificationConnectionAsync(harness.Factory.RegistryDatabasePath))
        {
            Assert.Equal(3L, await CountSchemaObjectsAsync(ro, "table"));
            Assert.Equal(9L, await CountSchemaObjectsAsync(ro, "trigger"));
            Assert.Equal(2L, await CountExplicitIndexesAsync(ro));
            Assert.Equal("ok", await ExecuteScalarStringAsync(ro, "PRAGMA integrity_check;"));
            Assert.Equal(0L, await CountRowsAsync(ro, "PRAGMA foreign_key_check;"));
        }

        // Second run must be a pure idempotent no-op.
        SchemaMigrationResult second = await harness.Runner.MigrateRegistryAsync();
        Assert.Equal(2, second.InitialVersion);
        Assert.Equal(2, second.FinalVersion);
        Assert.Empty(second.NewlyAppliedMigrations);
    }

    [Fact]
    public async Task MigrateCompanyAsync_CreatesExactSchemaInventory_ZeroStatutorySeedRows_AndIsIdempotent()
    {
        using MigrationTestHarness harness = new();

        SchemaMigrationResult first = await harness.Runner.MigrateCompanyAsync(ValidCompanyId);
        Assert.Equal(DatabaseKind.Company, first.DatabaseKind);
        Assert.Equal(0, first.InitialVersion);
        Assert.Equal(2, first.FinalVersion);
        Assert.Equal(2, first.NewlyAppliedMigrations.Count);
        Assert.Equal("0001_InitialCompanySchema", first.NewlyAppliedMigrations[0].Name);
        Assert.Equal("0002_DocumentSeriesLifecycle", first.NewlyAppliedMigrations[1].Name);

        string companyDbPath = harness.Factory.GetCompanyDatabasePath(ValidCompanyId);

        // Verify exact Company schema inventory: 30 tables, 54 triggers, 25 explicit indexes, 0 WHT seed rows (TAX-GATE-01).
        await using (SqliteConnection ro = await harness.Factory.OpenReadOnlyVerificationConnectionAsync(companyDbPath))
        {
            Assert.Equal(30L, await CountSchemaObjectsAsync(ro, "table"));
            Assert.Equal(54L, await CountSchemaObjectsAsync(ro, "trigger"));
            Assert.Equal(25L, await CountExplicitIndexesAsync(ro));
            Assert.Equal(0L, await ExecuteScalarInt64Async(ro, "SELECT COUNT(1) FROM withholding_tax_rules;"));
            Assert.Equal("ok", await ExecuteScalarStringAsync(ro, "PRAGMA integrity_check;"));
            Assert.Equal(0L, await CountRowsAsync(ro, "PRAGMA foreign_key_check;"));
        }

        // Running under caller-held lock succeeds cleanly without deadlock and is idempotent.
        await using IWorkspaceLockHandle heldLock = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
        Assert.True(heldLock.IsHeld);
        Assert.True(harness.WorkspaceLock.OwnsActiveHandle(heldLock));

        SchemaMigrationResult second = await harness.Runner.MigrateCompanyAsync(ValidCompanyId, heldLock);
        Assert.Equal(2, second.InitialVersion);
        Assert.Equal(2, second.FinalVersion);
        Assert.Empty(second.NewlyAppliedMigrations);
    }

    [Fact]
    public async Task MigrateCompanyAsync_0001To0002Upgrade_PreservesRows_BackfillsConservativeUsageMarker_AndMatchesCumulativeSchemaDoc()
    {
        using MigrationTestHarness harness = new();
        IReadOnlyList<MigrationScriptDefinition> builtInCompany = MigrationScriptDefinition.LoadBuiltInManifest(DatabaseKind.Company);
        Assert.Equal(2, builtInCompany.Count);

        // Step 1: Initialize a genuine v1 company database using only 0001_InitialCompanySchema.
        SqliteMigrationRunner v1Runner = harness.CreateRunner(companyManifest: [builtInCompany[0]]);
        SchemaMigrationResult v1Result = await v1Runner.MigrateCompanyAsync(ValidCompanyId);
        Assert.Equal(1, v1Result.FinalVersion);

        // Seed pre-0002 financial_year and document_series rows (one at next_number = 1, one at next_number = 7).
        await using (SqliteConnection rw = await harness.Factory.OpenCompanyConnectionAsync(ValidCompanyId))
        {
            await ExecuteNonQueryAsync(rw, """
                INSERT INTO financial_years (label, start_date, end_date, status, is_default, created_at, updated_at)
                VALUES ('FY 2025-26', '2025-04-01', '2026-03-31', 'Open', 1, '2025-04-01T00:00:00Z', '2025-04-01T00:00:00Z');
                INSERT INTO document_series (financial_year_id, document_type, prefix, next_number, padding_length, reset_policy, is_default, created_at, updated_at)
                VALUES (1, 'Sale', 'INV-', 7, 4, 'Never', 1, '2025-04-01T00:00:00Z', '2025-04-01T00:00:00Z');
                INSERT INTO document_series (financial_year_id, document_type, prefix, next_number, padding_length, reset_policy, is_default, created_at, updated_at)
                VALUES (1, 'Purchase', 'PUR-', 1, 4, 'PerFinancialYear', 1, '2025-04-01T00:00:00Z', '2025-04-01T00:00:00Z');
                """);
        }

        // Step 2: Upgrade live v1 DB to v2 using the full built-in manifest (triggers snapshot + atomic v2 + post-commit check).
        SchemaMigrationResult upgrade = await harness.Runner.MigrateCompanyAsync(ValidCompanyId);
        Assert.Equal(1, upgrade.InitialVersion);
        Assert.Equal(2, upgrade.FinalVersion);
        Assert.Single(upgrade.NewlyAppliedMigrations);
        Assert.Equal("0002_DocumentSeriesLifecycle", upgrade.NewlyAppliedMigrations[0].Name);

        // Repeat upgrade must be an idempotent no-op.
        SchemaMigrationResult repeat = await harness.Runner.MigrateCompanyAsync(ValidCompanyId);
        Assert.Equal(2, repeat.InitialVersion);
        Assert.Equal(2, repeat.FinalVersion);
        Assert.Empty(repeat.NewlyAppliedMigrations);

        // Verify conservative historical usage marker backfill and row preservation.
        string companyDbPath = harness.Factory.GetCompanyDatabasePath(ValidCompanyId);
        await using SqliteConnection upgradedRo = await harness.Factory.OpenReadOnlyVerificationConnectionAsync(companyDbPath);

        Assert.Equal(1L, await ExecuteScalarInt64Async(upgradedRo, "SELECT is_active FROM document_series WHERE prefix = 'INV-';"));
        Assert.Equal(6L, await ExecuteScalarInt64Async(upgradedRo, "SELECT allocated_count FROM document_series WHERE prefix = 'INV-';"));
        Assert.Equal(7L, await ExecuteScalarInt64Async(upgradedRo, "SELECT next_number FROM document_series WHERE prefix = 'INV-';"));

        Assert.Equal(1L, await ExecuteScalarInt64Async(upgradedRo, "SELECT is_active FROM document_series WHERE prefix = 'PUR-';"));
        Assert.Equal(0L, await ExecuteScalarInt64Async(upgradedRo, "SELECT allocated_count FROM document_series WHERE prefix = 'PUR-';"));
        Assert.Equal(1L, await ExecuteScalarInt64Async(upgradedRo, "SELECT next_number FROM document_series WHERE prefix = 'PUR-';"));

        // Verify structural equivalence between 0001->0002 upgraded DB and cumulative docs/database/company-schema.sql.
        string repoRoot = LocateRepositoryRoot();
        string cumulativeDocSql = MigrationScriptDefinition.TransformAuthoritativeSchemaDocument(
            File.ReadAllText(Path.Combine(repoRoot, "docs", "database", "company-schema.sql"), Encoding.UTF8));

        await using SqliteConnection referenceConn = new("Data Source=:memory:");
        await referenceConn.OpenAsync();
        await ExecuteNonQueryAsync(referenceConn, "PRAGMA foreign_keys = ON;");
        await ExecuteNonQueryAsync(referenceConn, cumulativeDocSql);

        Assert.Equal(await CountSchemaObjectsAsync(referenceConn, "table"), await CountSchemaObjectsAsync(upgradedRo, "table"));
        Assert.Equal(await CountSchemaObjectsAsync(referenceConn, "trigger"), await CountSchemaObjectsAsync(upgradedRo, "trigger"));
        Assert.Equal(await CountExplicitIndexesAsync(referenceConn), await CountExplicitIndexesAsync(upgradedRo));

        HashSet<string> expectedDocSeriesCols = await ReadTableColumnsAsync(referenceConn, "document_series");
        HashSet<string> upgradedDocSeriesCols = await ReadTableColumnsAsync(upgradedRo, "document_series");
        Assert.True(expectedDocSeriesCols.SetEquals(upgradedDocSeriesCols));
        Assert.Contains("is_active|INTEGER|1|1", upgradedDocSeriesCols);
        Assert.Contains("allocated_count|INTEGER|1|0", upgradedDocSeriesCols);
    }

    [Fact]
    public async Task MigrateRegistryAsync_0001To0002Upgrade_BackfillsExistingRowsAsReady_EnforcesLifecycleTriggers_AndMatchesCumulativeSchemaDoc()
    {
        using MigrationTestHarness harness = new();
        IReadOnlyList<MigrationScriptDefinition> builtInRegistry = MigrationScriptDefinition.LoadBuiltInManifest(DatabaseKind.Registry);
        Assert.Equal(2, builtInRegistry.Count);

        // Step 1: Initialize a genuine v1 registry database using only frozen 0001_InitialRegistrySchema.
        SqliteMigrationRunner v1Runner = harness.CreateRunner(registryManifest: [builtInRegistry[0]]);
        SchemaMigrationResult v1Result = await v1Runner.MigrateRegistryAsync();
        Assert.Equal(1, v1Result.FinalVersion);

        // Seed pre-0002 companies: one active and one inactive.
        const string activeCompanyId = "11111111-1111-4111-8111-111111111111";
        const string inactiveCompanyId = "22222222-2222-4222-8222-222222222222";
        await using (SqliteConnection rw = await harness.Factory.OpenRegistryConnectionAsync())
        {
            await ExecuteNonQueryAsync(rw, $"""
                INSERT INTO companies (company_id, company_name, database_path, is_active, created_at, updated_at)
                VALUES ('{activeCompanyId}', 'Legacy Active Co', 'Companies/{activeCompanyId}/company.db', 1, '2025-04-01T00:00:00Z', '2025-04-01T00:00:00Z');
                INSERT INTO companies (company_id, company_name, database_path, is_active, created_at, updated_at)
                VALUES ('{inactiveCompanyId}', 'Legacy Inactive Co', 'Companies/{inactiveCompanyId}/company.db', 0, '2025-04-01T00:00:00Z', '2025-04-01T00:00:00Z');
                """);
        }

        // Step 2: Upgrade live v1 registry to v2 using the full built-in manifest.
        SchemaMigrationResult upgrade = await harness.Runner.MigrateRegistryAsync();
        Assert.Equal(1, upgrade.InitialVersion);
        Assert.Equal(2, upgrade.FinalVersion);
        Assert.Single(upgrade.NewlyAppliedMigrations);
        Assert.Equal("0002_CompanyProvisioningState", upgrade.NewlyAppliedMigrations[0].Name);

        // Repeat upgrade must be an idempotent no-op.
        SchemaMigrationResult repeat = await harness.Runner.MigrateRegistryAsync();
        Assert.Equal(2, repeat.InitialVersion);
        Assert.Equal(2, repeat.FinalVersion);
        Assert.Empty(repeat.NewlyAppliedMigrations);

        // Verify both pre-existing rows backfilled to Ready while preserving original is_active values.
        await using SqliteConnection upgradedRo = await harness.Factory.OpenReadOnlyVerificationConnectionAsync(harness.Factory.RegistryDatabasePath);
        Assert.Equal("Ready", await ExecuteScalarStringAsync(upgradedRo, $"SELECT provisioning_state FROM companies WHERE company_id = '{activeCompanyId}';"));
        Assert.Equal(1L, await ExecuteScalarInt64Async(upgradedRo, $"SELECT is_active FROM companies WHERE company_id = '{activeCompanyId}';"));
        Assert.Equal("Ready", await ExecuteScalarStringAsync(upgradedRo, $"SELECT provisioning_state FROM companies WHERE company_id = '{inactiveCompanyId}';"));
        Assert.Equal(0L, await ExecuteScalarInt64Async(upgradedRo, $"SELECT is_active FROM companies WHERE company_id = '{inactiveCompanyId}';"));

        // Verify structural equivalence between 0001->0002 upgraded DB and cumulative docs/database/registry-schema.sql.
        string repoRoot = LocateRepositoryRoot();
        string cumulativeDocSql = MigrationScriptDefinition.TransformAuthoritativeSchemaDocument(
            File.ReadAllText(Path.Combine(repoRoot, "docs", "database", "registry-schema.sql"), Encoding.UTF8));

        await using SqliteConnection referenceConn = new("Data Source=:memory:");
        await referenceConn.OpenAsync();
        await ExecuteNonQueryAsync(referenceConn, "PRAGMA foreign_keys = ON;");
        await ExecuteNonQueryAsync(referenceConn, cumulativeDocSql);

        Assert.Equal(await CountSchemaObjectsAsync(referenceConn, "table"), await CountSchemaObjectsAsync(upgradedRo, "table"));
        Assert.Equal(await CountSchemaObjectsAsync(referenceConn, "trigger"), await CountSchemaObjectsAsync(upgradedRo, "trigger"));
        Assert.Equal(await CountExplicitIndexesAsync(referenceConn), await CountExplicitIndexesAsync(upgradedRo));

        HashSet<string> expectedCompaniesCols = await ReadTableColumnsAsync(referenceConn, "companies");
        HashSet<string> upgradedCompaniesCols = await ReadTableColumnsAsync(upgradedRo, "companies");
        Assert.True(expectedCompaniesCols.SetEquals(upgradedCompaniesCols));
        Assert.Contains("provisioning_state|TEXT|1|'Ready'", upgradedCompaniesCols);
    }

    private static async Task<HashSet<string>> ReadTableColumnsAsync(SqliteConnection conn, string tableName)
    {
        HashSet<string> columns = new(StringComparer.Ordinal);
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({tableName});";
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            string name = reader.GetString(1);
            string type = reader.GetString(2);
            int notNull = reader.GetInt32(3);
            string defaultVal = reader.IsDBNull(4) ? "NULL" : reader.GetString(4);
            columns.Add($"{name}|{type}|{notNull}|{defaultVal}");
        }

        return columns;
    }

    [Fact]
    public async Task MigrateRegistryAsync_RejectsDisposedForeignDifferentWorkspaceAndUnrecoveredAbandonedLocks()
    {
        using MigrationTestHarness harness = new();
        using MigrationTestHarness otherHarness = new();

        // 1. Disposed lock handle rejected.
        IWorkspaceLockHandle disposedHandle = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
        Assert.True(disposedHandle.IsHeld);
        Assert.True(harness.WorkspaceLock.OwnsActiveHandle(disposedHandle));
        disposedHandle.Dispose();
        Assert.False(disposedHandle.IsHeld);
        Assert.False(harness.WorkspaceLock.OwnsActiveHandle(disposedHandle));

        await Assert.ThrowsAsync<WorkspaceLockUnavailableException>(
            () => harness.Runner.MigrateRegistryAsync(disposedHandle));

        // 2. Forged/unowned handle targeting the same workspace root rejected.
        FakeLockHandle forgedHandle = new(harness.Options.WorkspaceRootDirectory, isHeld: true, wasAbandoned: false);
        Assert.False(harness.WorkspaceLock.OwnsActiveHandle(forgedHandle));
        await Assert.ThrowsAsync<WorkspaceLockUnavailableException>(
            () => harness.Runner.MigrateRegistryAsync(forgedHandle));

        // 3. Real held handle from a DIFFERENT workspace root rejected.
        await using (IWorkspaceLockHandle otherWorkspaceHandle = await otherHarness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5)))
        {
            await Assert.ThrowsAsync<WorkspaceLockUnavailableException>(
                () => harness.Runner.MigrateRegistryAsync(otherWorkspaceHandle));
        }

        // 4. Abandoned OS mutex handle MUST be rejected until internal Persistence recovery acknowledges completion.
        AbandonOsMutex(harness.WorkspaceLock.MutexName);

        // 4a. Self-acquiring overload must also fail closed and NEVER self-acknowledge recovery.
        await Assert.ThrowsAsync<WorkspaceLockUnavailableException>(
            () => harness.Runner.MigrateRegistryAsync());

        // 4b. Explicit abandoned handle rejected before acknowledgement, accepted ONLY after internal acknowledgement.
        AbandonOsMutex(harness.WorkspaceLock.MutexName);
        await using IWorkspaceLockHandle abandonedHandle = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
        Assert.True(abandonedHandle.WasAbandoned);
        Assert.True(abandonedHandle.IsHeld);
        Assert.False(abandonedHandle.IsAbandonedRecoveryCompleted);

        await Assert.ThrowsAsync<WorkspaceLockUnavailableException>(
            () => harness.Runner.MigrateRegistryAsync(abandonedHandle));

        // Runner must NOT have acknowledged recovery on failure.
        Assert.False(abandonedHandle.IsAbandonedRecoveryCompleted);

        // Internal Persistence recovery acknowledgement unblocks migration on the exact active handle.
        harness.WorkspaceLock.AcknowledgeAbandonedRecovery(abandonedHandle);
        Assert.True(abandonedHandle.IsAbandonedRecoveryCompleted);

        SchemaMigrationResult migrated = await harness.Runner.MigrateRegistryAsync(abandonedHandle);
        Assert.Equal(2, migrated.FinalVersion);
    }

    [Fact]
    public async Task TST_MIG_HIST_01_MissingVersion1WithVersion2Present_FailsClosedPreFlight()
    {
        using MigrationTestHarness harness = new();
        IReadOnlyList<MigrationScriptDefinition> manifest = MigrationScriptDefinition.LoadBuiltInManifest(DatabaseKind.Registry);
        SqliteMigrationRunner runner = harness.CreateRunner(registryManifest: manifest);

        await SeedRawSchemaMigrationsAsync(
            harness.Factory,
            harness.Factory.RegistryDatabasePath,
            [(2, manifest[1].Name, manifest[1].Sha256Checksum)]);

        await Assert.ThrowsAsync<MigrationHistoryInvalidException>(() => runner.InspectRegistrySchemaAsync());
        await Assert.ThrowsAsync<MigrationHistoryInvalidException>(() => runner.MigrateRegistryAsync());
    }

    [Fact]
    public async Task TST_MIG_HIST_02_GapBetweenAppliedVersions_FailsClosedPreFlight()
    {
        using MigrationTestHarness harness = new();
        IReadOnlyList<MigrationScriptDefinition> manifest = BuildBuiltInPlusOneRegistryManifest();
        SqliteMigrationRunner runner = harness.CreateRunner(registryManifest: manifest);

        await SeedRawSchemaMigrationsAsync(
            harness.Factory,
            harness.Factory.RegistryDatabasePath,
            [
                (1, manifest[0].Name, manifest[0].Sha256Checksum),
                (3, manifest[2].Name, manifest[2].Sha256Checksum)
            ]);

        await Assert.ThrowsAsync<MigrationHistoryInvalidException>(() => runner.InspectRegistrySchemaAsync());
        await Assert.ThrowsAsync<MigrationHistoryInvalidException>(() => runner.MigrateRegistryAsync());
    }

    [Fact]
    public async Task TST_MIG_HIST_03_MismatchedMigrationNameOrChecksum_FailsClosedPreFlight()
    {
        using MigrationTestHarness harness = new();
        IReadOnlyList<MigrationScriptDefinition> manifest = MigrationScriptDefinition.LoadBuiltInManifest(DatabaseKind.Registry);
        SqliteMigrationRunner runner = harness.CreateRunner(registryManifest: manifest);

        // Case A: Valid checksum, mismatched name -> MigrationHistoryInvalidException.
        await SeedRawSchemaMigrationsAsync(
            harness.Factory,
            harness.Factory.RegistryDatabasePath,
            [(1, "0001_WrongName", manifest[0].Sha256Checksum)]);

        await Assert.ThrowsAsync<MigrationHistoryInvalidException>(() => runner.InspectRegistrySchemaAsync());
        await Assert.ThrowsAsync<MigrationHistoryInvalidException>(() => runner.MigrateRegistryAsync());

        // Case B: Matching name, mismatched checksum -> MigrationChecksumMismatchException (also TST-MIG-FI-06).
        using MigrationTestHarness harness2 = new();
        SqliteMigrationRunner runner2 = harness2.CreateRunner(registryManifest: manifest);
        string wrongChecksum = new('a', 64);

        await SeedRawSchemaMigrationsAsync(
            harness2.Factory,
            harness2.Factory.RegistryDatabasePath,
            [(1, manifest[0].Name, wrongChecksum)]);

        await Assert.ThrowsAsync<MigrationChecksumMismatchException>(() => runner2.InspectRegistrySchemaAsync());
        await Assert.ThrowsAsync<MigrationChecksumMismatchException>(() => runner2.MigrateRegistryAsync());
    }

    [Fact]
    public async Task TST_MIG_HIST_04_ExistingUnversionedDatabaseWithUserObjectsOrEmptyHistory_FailsClosedPreFlight()
    {
        using MigrationTestHarness harness = new();

        // Case A: Existing database containing a user application table without schema_migrations.
        await using (SqliteConnection conn = await harness.Factory.OpenRegistryConnectionAsync())
        {
            await ExecuteNonQueryAsync(conn, "CREATE TABLE stray_app_table (id INTEGER PRIMARY KEY);");
        }

        harness.Factory.ClearPool(harness.Factory.RegistryDatabasePath);

        await Assert.ThrowsAsync<MigrationHistoryInvalidException>(() => harness.Runner.InspectRegistrySchemaAsync());
        await Assert.ThrowsAsync<MigrationHistoryInvalidException>(() => harness.Runner.MigrateRegistryAsync());

        // Verify stray table remained untouched (never treated as version 0).
        await using (SqliteConnection ro = await harness.Factory.OpenReadOnlyVerificationConnectionAsync(harness.Factory.RegistryDatabasePath))
        {
            Assert.Equal(1L, await CountSchemaObjectsAsync(ro, "table"));
        }

        // Case B: schema_migrations table exists with 0 rows -> fails closed.
        using MigrationTestHarness harness2 = new();
        await SeedRawSchemaMigrationsAsync(harness2.Factory, harness2.Factory.RegistryDatabasePath, []);

        await Assert.ThrowsAsync<MigrationHistoryInvalidException>(() => harness2.Runner.InspectRegistrySchemaAsync());
        await Assert.ThrowsAsync<MigrationHistoryInvalidException>(() => harness2.Runner.MigrateRegistryAsync());
    }

    [Fact]
    public async Task TST_MIG_HIST_05_GenuinelyNewAndEmptyDatabases_AcceptedAsVersion0AndMigratedCleanly()
    {
        // Case A: Non-existent database file.
        using MigrationTestHarness harness = new();
        SchemaMigrationStatus absentStatus = await harness.Runner.InspectRegistrySchemaAsync();
        Assert.Equal(0, absentStatus.CurrentVersion);
        SchemaMigrationResult result1 = await harness.Runner.MigrateRegistryAsync();
        Assert.Equal(0, result1.InitialVersion);
        Assert.Equal(2, result1.FinalVersion);

        // Case B: Existing empty database file with 0 user objects.
        using MigrationTestHarness harness2 = new();
        await using (SqliteConnection conn = await harness2.Factory.OpenRegistryConnectionAsync())
        {
            _ = conn;
        }

        harness2.Factory.ClearPool(harness2.Factory.RegistryDatabasePath);

        SchemaMigrationStatus emptyStatus = await harness2.Runner.InspectRegistrySchemaAsync();
        Assert.Equal(0, emptyStatus.CurrentVersion);
        SchemaMigrationResult result2 = await harness2.Runner.MigrateRegistryAsync();
        Assert.Equal(0, result2.InitialVersion);
        Assert.Equal(2, result2.FinalVersion);
    }

    [Fact]
    public async Task TST_MIG_FI_01_MidMigrationSqlError_RollsBackCompletelyAndLeavesV1Intact()
    {
        using MigrationTestHarness harness = new();
        await harness.Runner.MigrateRegistryAsync();

        List<MigrationScriptDefinition> manifest =
        [
            .. MigrationScriptDefinition.LoadBuiltInManifest(DatabaseKind.Registry),
            new MigrationScriptDefinition(
                DatabaseKind.Registry,
                3,
                "0003_BrokenSql",
                """
                CREATE TABLE v3_partial_table (id INTEGER PRIMARY KEY);
                INSERT INTO non_existent_table (id) VALUES (1);
                """)
        ];

        SqliteMigrationRunner runner = harness.CreateRunner(registryManifest: manifest);
        await Assert.ThrowsAsync<SchemaMigrationException>(() => runner.MigrateRegistryAsync());

        SchemaMigrationStatus afterStatus = await harness.Runner.InspectRegistrySchemaAsync();
        Assert.Equal(2, afterStatus.CurrentVersion);

        await using SqliteConnection ro = await harness.Factory.OpenReadOnlyVerificationConnectionAsync(harness.Factory.RegistryDatabasePath);
        Assert.Equal(0L, await ExecuteScalarInt64Async(ro, "SELECT COUNT(1) FROM sqlite_master WHERE name = 'v3_partial_table';"));
        Assert.Equal("ok", await ExecuteScalarStringAsync(ro, "PRAGMA integrity_check;"));
    }

    [Fact]
    public async Task TST_MIG_FI_02_PreCommitForeignKeyCheckFailure_RollsBackBeforeCommit()
    {
        using MigrationTestHarness harness = new();
        await harness.Runner.MigrateRegistryAsync();

        // DEFERRABLE INITIALLY DEFERRED allows the orphan INSERT inside BEGIN IMMEDIATE with foreign_keys=ON,
        // proving that pre-commit PRAGMA foreign_key_check catches the violation BEFORE COMMIT and rolls back.
        List<MigrationScriptDefinition> manifest =
        [
            .. MigrationScriptDefinition.LoadBuiltInManifest(DatabaseKind.Registry),
            new MigrationScriptDefinition(
                DatabaseKind.Registry,
                3,
                "0003_DeferredFkViolation",
                """
                CREATE TABLE fk_parent (id INTEGER PRIMARY KEY);
                CREATE TABLE fk_child (
                    id INTEGER PRIMARY KEY,
                    parent_id INTEGER NOT NULL REFERENCES fk_parent(id) DEFERRABLE INITIALLY DEFERRED
                );
                INSERT INTO fk_child (id, parent_id) VALUES (1, 999);
                """)
        ];

        SqliteMigrationRunner runner = harness.CreateRunner(registryManifest: manifest);
        await Assert.ThrowsAsync<MigrationVerificationException>(() => runner.MigrateRegistryAsync());

        SchemaMigrationStatus afterStatus = await harness.Runner.InspectRegistrySchemaAsync();
        Assert.Equal(2, afterStatus.CurrentVersion);

        await using SqliteConnection ro = await harness.Factory.OpenReadOnlyVerificationConnectionAsync(harness.Factory.RegistryDatabasePath);
        Assert.Equal(0L, await ExecuteScalarInt64Async(ro, "SELECT COUNT(1) FROM sqlite_master WHERE name = 'fk_child';"));
    }

    [Fact]
    public async Task TST_MIG_FI_03_PreCommitVerificationHookFault_RollsBackBeforeCommit()
    {
        using MigrationTestHarness harness = new();
        await harness.Runner.MigrateRegistryAsync();

        IReadOnlyList<MigrationScriptDefinition> manifest = BuildBuiltInPlusOneRegistryManifest();
        SqliteMigrationRunner runner = harness.CreateRunner(
            registryManifest: manifest,
            faultHook: static (stage, version, _) =>
            {
                if (stage == MigrationVerificationStage.PreCommitVerification && version == 3)
                {
                    throw new MigrationVerificationException("Injected pre-commit integrity failure.");
                }
            });

        await Assert.ThrowsAsync<MigrationVerificationException>(() => runner.MigrateRegistryAsync());

        SchemaMigrationStatus afterStatus = await harness.Runner.InspectRegistrySchemaAsync();
        Assert.Equal(2, afterStatus.CurrentVersion);

        await using SqliteConnection ro = await harness.Factory.OpenReadOnlyVerificationConnectionAsync(harness.Factory.RegistryDatabasePath);
        Assert.Equal(0L, await ExecuteScalarInt64Async(ro, "SELECT COUNT(1) FROM sqlite_master WHERE name = 'v3_notes';"));
    }

    [Fact]
    public async Task TST_MIG_FI_04_PostCommitVerificationFailureOnFreshDatabase_QuarantinesSuspectBundle()
    {
        using MigrationTestHarness harness = new();
        SqliteMigrationRunner runner = harness.CreateRunner(
            faultHook: static (stage, version, _) =>
            {
                if (stage == MigrationVerificationStage.PostCommitLiveVerification && version == 1)
                {
                    throw new MigrationVerificationException("Injected fresh-DB post-commit verification failure.");
                }
            });

        MigrationPostCommitVerificationException ex = await Assert.ThrowsAsync<MigrationPostCommitVerificationException>(
            () => runner.MigrateRegistryAsync());

        Assert.Equal(1, ex.FailedTargetVersion);
        Assert.Equal(0, ex.ExpectedRestoredVersion);
        Assert.True(ex.RecoverySucceeded);
        Assert.False(ex.ManualRecoveryRequired);
        Assert.False(string.IsNullOrWhiteSpace(ex.QuarantineDirectory));
        Assert.True(File.Exists(Path.Combine(ex.QuarantineDirectory!, "suspect.db")));

        // Live slot must be completely clear (no .db, -wal, -shm).
        Assert.False(File.Exists(harness.Factory.RegistryDatabasePath));
        Assert.False(File.Exists(harness.Factory.RegistryDatabasePath + "-wal"));
        Assert.False(File.Exists(harness.Factory.RegistryDatabasePath + "-shm"));
    }

    [Fact]
    public async Task TST_MIG_FI_05_OneTimePostCommitFailureOnV1ToV2_QuarantinesV2AndRestoresVerifiedV1()
    {
        using MigrationTestHarness harness = new();
        await harness.Runner.MigrateRegistryAsync();

        int postCommitFaultCount = 0;
        int restoredVerificationCount = 0;

        IReadOnlyList<MigrationScriptDefinition> manifest = BuildBuiltInPlusOneRegistryManifest();
        SqliteMigrationRunner runner = harness.CreateRunner(
            registryManifest: manifest,
            faultHook: (stage, version, _) =>
            {
                if (stage == MigrationVerificationStage.PostCommitLiveVerification && version == 3)
                {
                    postCommitFaultCount++;
                    throw new MigrationVerificationException("Injected one-time v3 post-commit verification fault.");
                }

                if (stage == MigrationVerificationStage.PostRecoveryRestoredVerification && version == 3)
                {
                    restoredVerificationCount++;
                }
            });

        MigrationPostCommitVerificationException ex = await Assert.ThrowsAsync<MigrationPostCommitVerificationException>(
            () => runner.MigrateRegistryAsync());

        Assert.Equal(1, postCommitFaultCount);
        Assert.Equal(1, restoredVerificationCount); // Proves normal restored verification executed un-faulted!
        Assert.Equal(3, ex.FailedTargetVersion);
        Assert.Equal(2, ex.ExpectedRestoredVersion);
        Assert.True(ex.RecoverySucceeded);
        Assert.False(ex.ManualRecoveryRequired);
        Assert.True(File.Exists(Path.Combine(ex.QuarantineDirectory!, "suspect.db")));
        Assert.False(File.Exists(harness.Factory.RegistryDatabasePath + "-wal"));
        Assert.False(File.Exists(harness.Factory.RegistryDatabasePath + "-shm"));

        // Live database is cleanly restored to v2 with zero v3 objects and full integrity.
        SchemaMigrationStatus restored = await harness.Runner.InspectRegistrySchemaAsync();
        Assert.Equal(2, restored.CurrentVersion);

        await using SqliteConnection ro = await harness.Factory.OpenReadOnlyVerificationConnectionAsync(harness.Factory.RegistryDatabasePath);
        Assert.Equal(0L, await ExecuteScalarInt64Async(ro, "SELECT COUNT(1) FROM sqlite_master WHERE name = 'v3_notes';"));
        Assert.Equal("ok", await ExecuteScalarStringAsync(ro, "PRAGMA integrity_check;"));
        Assert.Equal(0L, await CountRowsAsync(ro, "PRAGMA foreign_key_check;"));
    }

    [Fact]
    public async Task TST_MIG_FI_07_DatabaseNewerThanApplicationManifest_FailsClosedPreFlight()
    {
        using MigrationTestHarness harness = new();
        IReadOnlyList<MigrationScriptDefinition> newerManifest = BuildBuiltInPlusOneRegistryManifest();
        SqliteMigrationRunner newerRunner = harness.CreateRunner(registryManifest: newerManifest);

        // Migrate DB to v3 using a 3-version runner.
        SchemaMigrationResult upgraded = await newerRunner.MigrateRegistryAsync();
        Assert.Equal(3, upgraded.FinalVersion);

        // Built-in 2-version runner must reject v3 with IncompatibleSchemaVersionException.
        IncompatibleSchemaVersionException ex = await Assert.ThrowsAsync<IncompatibleSchemaVersionException>(
            () => harness.Runner.MigrateRegistryAsync());

        Assert.Equal(DatabaseKind.Registry, ex.DatabaseKind);
        Assert.Equal(3, ex.DatabaseVersion);
        Assert.Equal(2, ex.MaxSupportedVersion);
    }

    [Fact]
    public async Task TST_MIG_FI_08a_MultiVersionV1ToV2ToV3_V3PreCommitFailurePreservesCommittedV2()
    {
        using MigrationTestHarness harness = new();
        await harness.Runner.MigrateRegistryAsync();

        IReadOnlyList<MigrationScriptDefinition> manifest = BuildBuiltInPlusTwoRegistryManifest();
        SqliteMigrationRunner runner = harness.CreateRunner(
            registryManifest: manifest,
            faultHook: static (stage, version, _) =>
            {
                if (stage == MigrationVerificationStage.PreCommitVerification && version == 4)
                {
                    throw new MigrationVerificationException("Injected v4 pre-commit failure.");
                }
            });

        await Assert.ThrowsAsync<MigrationVerificationException>(() => runner.MigrateRegistryAsync());

        // Must preserve committed v3 (NOT rewind to v2) with zero v4 objects.
        SchemaMigrationStatus status = await runner.InspectRegistrySchemaAsync();
        Assert.Equal(3, status.CurrentVersion);

        await using SqliteConnection ro = await harness.Factory.OpenReadOnlyVerificationConnectionAsync(harness.Factory.RegistryDatabasePath);
        Assert.Equal("committed-in-v3", await ExecuteScalarStringAsync(ro, "SELECT label FROM v3_notes WHERE id = 1;"));
        Assert.Equal(0L, await ExecuteScalarInt64Async(ro, "SELECT COUNT(1) FROM sqlite_master WHERE name = 'v4_tags';"));
        Assert.Equal("ok", await ExecuteScalarStringAsync(ro, "PRAGMA integrity_check;"));
    }

    [Fact]
    public async Task TST_MIG_FI_08b_MultiVersionV1ToV2ToV3_V3PostCommitFailureRestoresVerifiedV2Snapshot()
    {
        using MigrationTestHarness harness = new();
        await harness.Runner.MigrateRegistryAsync();

        int v4RestoredVerificationCount = 0;
        IReadOnlyList<MigrationScriptDefinition> manifest = BuildBuiltInPlusTwoRegistryManifest();
        SqliteMigrationRunner runner = harness.CreateRunner(
            registryManifest: manifest,
            faultHook: (stage, version, _) =>
            {
                if (stage == MigrationVerificationStage.PostCommitLiveVerification && version == 4)
                {
                    throw new MigrationVerificationException("Injected one-time v4 post-commit verification failure.");
                }

                if (stage == MigrationVerificationStage.PostRecoveryRestoredVerification && version == 4)
                {
                    v4RestoredVerificationCount++;
                }
            });

        MigrationPostCommitVerificationException ex = await Assert.ThrowsAsync<MigrationPostCommitVerificationException>(
            () => runner.MigrateRegistryAsync());

        Assert.Equal(4, ex.FailedTargetVersion);
        Assert.Equal(3, ex.ExpectedRestoredVersion);
        Assert.True(ex.RecoverySucceeded);
        Assert.False(ex.ManualRecoveryRequired);
        Assert.Equal(1, v4RestoredVerificationCount);
        Assert.True(File.Exists(Path.Combine(ex.QuarantineDirectory!, "suspect.db")));
        Assert.False(File.Exists(harness.Factory.RegistryDatabasePath + "-wal"));
        Assert.False(File.Exists(harness.Factory.RegistryDatabasePath + "-shm"));

        // Must restore verified v3 snapshot (preserving committed v3 data; never rewinding to v2).
        SchemaMigrationStatus status = await runner.InspectRegistrySchemaAsync();
        Assert.Equal(3, status.CurrentVersion);

        await using SqliteConnection ro = await harness.Factory.OpenReadOnlyVerificationConnectionAsync(harness.Factory.RegistryDatabasePath);
        Assert.Equal("committed-in-v3", await ExecuteScalarStringAsync(ro, "SELECT label FROM v3_notes WHERE id = 1;"));
        Assert.Equal(0L, await ExecuteScalarInt64Async(ro, "SELECT COUNT(1) FROM sqlite_master WHERE name = 'v4_tags';"));
        Assert.Equal("ok", await ExecuteScalarStringAsync(ro, "PRAGMA integrity_check;"));
        Assert.Equal(0L, await CountRowsAsync(ro, "PRAGMA foreign_key_check;"));
    }

    [Fact]
    public async Task TST_MIG_FI_09_RestorationFailure_PreservesBothStagingAndQuarantineArtifacts()
    {
        using MigrationTestHarness harness = new();
        await harness.Runner.MigrateRegistryAsync();

        IReadOnlyList<MigrationScriptDefinition> manifest = BuildBuiltInPlusOneRegistryManifest();
        SqliteMigrationRunner runner = harness.CreateRunner(
            registryManifest: manifest,
            faultHook: static (stage, version, _) =>
            {
                if (stage == MigrationVerificationStage.PostCommitLiveVerification && version == 3)
                {
                    throw new MigrationVerificationException("Injected v3 post-commit fault.");
                }

                if (stage == MigrationVerificationStage.BeforeSnapshotRestoreMove && version == 3)
                {
                    throw new IOException("Simulated disk/I/O failure during snapshot restore move.");
                }
            });

        MigrationPostCommitVerificationException ex = await Assert.ThrowsAsync<MigrationPostCommitVerificationException>(
            () => runner.MigrateRegistryAsync());

        Assert.Equal(3, ex.FailedTargetVersion);
        Assert.Equal(2, ex.ExpectedRestoredVersion);
        Assert.False(ex.RecoverySucceeded);
        Assert.True(ex.ManualRecoveryRequired);
        Assert.False(string.IsNullOrWhiteSpace(ex.QuarantineDirectory));
        Assert.False(string.IsNullOrWhiteSpace(ex.StagingDirectory));

        // Both recovery artifacts MUST remain preserved intact on disk!
        Assert.True(File.Exists(Path.Combine(ex.QuarantineDirectory!, "suspect.db")));
        Assert.True(File.Exists(Path.Combine(ex.StagingDirectory!, "pre-migrate-v2.db")));
    }

    [Fact]
    public async Task PostCommitCallerCancellation_CompletesIndependentRecovery_RestoresPriorVersion_AndReportsCancellation()
    {
        using MigrationTestHarness harness = new();
        await harness.Runner.MigrateRegistryAsync();

        // 1. Pre-commit cancellation rolls back cleanly without invoking post-commit quarantine/recovery.
        IReadOnlyList<MigrationScriptDefinition> manifest = BuildBuiltInPlusOneRegistryManifest();
        using (CancellationTokenSource preCommitCts = new())
        {
            SqliteMigrationRunner preCommitRunner = harness.CreateRunner(
                registryManifest: manifest,
                faultHook: (stage, version, _) =>
                {
                    if (stage == MigrationVerificationStage.PreCommitVerification && version == 3)
                    {
                        preCommitCts.Cancel();
                    }
                });

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => preCommitRunner.MigrateRegistryAsync(preCommitCts.Token));
        }

        Assert.Equal(2, (await harness.Runner.InspectRegistrySchemaAsync()).CurrentVersion);
        Assert.False(Directory.Exists(harness.Options.QuarantineDirectory));

        // 2. Post-commit cancellation: COMMIT succeeds, then caller cancels during PostCommitLiveVerification.
        //    Recovery MUST NOT be interrupted by the canceled caller token, MUST restore v2 independently,
        //    verify integrity/FKs/history, and report the original cancellation as InnerException.
        bool cancellationTriggeredAfterCommit = false;
        bool restoredVerificationRanWhileCallerTokenCanceled = false;

        using CancellationTokenSource postCommitCts = new();
        SqliteMigrationRunner postCommitRunner = harness.CreateRunner(
            registryManifest: manifest,
            faultHook: (stage, version, _) =>
            {
                if (stage == MigrationVerificationStage.PostCommitLiveVerification && version == 3)
                {
                    cancellationTriggeredAfterCommit = true;
                    // Cancel caller token; the subsequent post-commit SQLite verification step observes
                    // the canceled caller token and throws OperationCanceledException.
                    postCommitCts.Cancel();
                }

                if (stage == MigrationVerificationStage.PostRecoveryRestoredVerification && version == 3)
                {
                    // Proves independent recovery ran to completion even though caller's token is canceled.
                    restoredVerificationRanWhileCallerTokenCanceled = postCommitCts.IsCancellationRequested;
                }
            });

        MigrationPostCommitVerificationException ex = await Assert.ThrowsAsync<MigrationPostCommitVerificationException>(
            () => postCommitRunner.MigrateRegistryAsync(postCommitCts.Token));

        Assert.True(cancellationTriggeredAfterCommit);
        Assert.True(postCommitCts.IsCancellationRequested);
        Assert.True(restoredVerificationRanWhileCallerTokenCanceled);

        // Recovery completed cleanly and original cancellation is preserved in diagnostic context.
        Assert.Equal(3, ex.FailedTargetVersion);
        Assert.Equal(2, ex.ExpectedRestoredVersion);
        Assert.True(ex.RecoverySucceeded);
        Assert.False(ex.ManualRecoveryRequired);
        Assert.IsAssignableFrom<OperationCanceledException>(ex.InnerException);
        Assert.False(string.IsNullOrWhiteSpace(ex.QuarantineDirectory));
        Assert.True(File.Exists(Path.Combine(ex.QuarantineDirectory!, "suspect.db")));

        // Live database is available, clean, and verified at restored version 2 with zero v3 objects.
        SchemaMigrationStatus restoredStatus = await harness.Runner.InspectRegistrySchemaAsync();
        Assert.Equal(2, restoredStatus.CurrentVersion);
        Assert.False(File.Exists(harness.Factory.RegistryDatabasePath + "-wal"));
        Assert.False(File.Exists(harness.Factory.RegistryDatabasePath + "-shm"));

        await using SqliteConnection ro = await harness.Factory.OpenReadOnlyVerificationConnectionAsync(harness.Factory.RegistryDatabasePath);
        Assert.Equal(0L, await ExecuteScalarInt64Async(ro, "SELECT COUNT(1) FROM sqlite_master WHERE name = 'v3_notes';"));
        Assert.Equal("ok", await ExecuteScalarStringAsync(ro, "PRAGMA integrity_check;"));
        Assert.Equal(0L, await CountRowsAsync(ro, "PRAGMA foreign_key_check;"));
    }

    [Fact]
    public async Task WorkspaceMutexLock_OwnershipStateLifecycle_ClearsOnlyAfterOsMutexRelease_AndAllowsReacquisition()
    {
        using MigrationTestHarness harness = new();

        // 1. Acquire lock: IsHeld and OwnsActiveHandle must both be true, and raw OS mutex must be busy.
        int acquireCallerThreadId = Environment.CurrentManagedThreadId;
        IWorkspaceLockHandle handle1 = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
        Assert.True(handle1.IsHeld);
        Assert.Equal(WorkspaceLockOwnershipState.Held, WorkspaceMutexLock.InspectOwnershipState(handle1));
        Assert.True(harness.WorkspaceLock.OwnsActiveHandle(handle1));
        Assert.False(CanAcquireOsMutexImmediatelyFromSeparateThread(harness.WorkspaceLock.MutexName));

        // 2. Dispose from a provably different OS thread: signals dedicated owner thread and waits for exit.
        int disposeCallerThreadId = -1;
        Exception? disposeError = null;
        Thread disposeThread = new(() =>
        {
            disposeCallerThreadId = Environment.CurrentManagedThreadId;
            try
            {
                handle1.Dispose();
            }
            catch (Exception ex)
            {
                disposeError = ex;
            }
        })
        {
            IsBackground = true
        };

        disposeThread.Start();
        Assert.True(disposeThread.Join(TimeSpan.FromSeconds(5)));
        Assert.Null(disposeError);
        Assert.NotEqual(acquireCallerThreadId, disposeCallerThreadId);

        // 3. Ownership state is Released AFTER OS mutex release; raw OS mutex is immediately available.
        Assert.False(handle1.IsHeld);
        Assert.Equal(WorkspaceLockOwnershipState.Released, WorkspaceMutexLock.InspectOwnershipState(handle1));
        Assert.False(harness.WorkspaceLock.OwnsActiveHandle(handle1));
        Assert.True(CanAcquireOsMutexImmediatelyFromSeparateThread(harness.WorkspaceLock.MutexName));

        // 4. Idempotent disposal does not throw or corrupt fairness gate.
        handle1.Dispose();
        await handle1.DisposeAsync();
        Assert.False(handle1.IsHeld);
        Assert.Equal(WorkspaceLockOwnershipState.Released, WorkspaceMutexLock.InspectOwnershipState(handle1));

        // 5. Disposed handle is rejected by migration lock validation.
        await Assert.ThrowsAsync<WorkspaceLockUnavailableException>(
            () => harness.Runner.MigrateRegistryAsync(handle1));

        // 6. Mutex can be freshly re-acquired and used for migration cleanly.
        await using IWorkspaceLockHandle handle2 = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
        Assert.True(handle2.IsHeld);
        Assert.Equal(WorkspaceLockOwnershipState.Held, WorkspaceMutexLock.InspectOwnershipState(handle2));
        Assert.False(handle2.WasAbandoned);
        Assert.True(harness.WorkspaceLock.OwnsActiveHandle(handle2));

        SchemaMigrationResult result = await harness.Runner.MigrateRegistryAsync(handle2);
        Assert.Equal(2, result.FinalVersion);
    }

    [Fact]
    public async Task WorkspaceMutexLock_ReleaseFailure_KeepsIsHeldTrueUntilOwnerThreadExits_TransitionsToAbandoned_AndPreservesFairnessGate()
    {
        using MigrationTestHarness harness = new();
        using ManualResetEventSlim releaseFailedOwnerStillAlive = new(initialState: false);
        using ManualResetEventSlim allowOwnerThreadToExit = new(initialState: false);

        InvalidOperationException simulatedReleaseFailure = new("Simulated OS ReleaseMutex failure.");

        WorkspaceMutexLock failingReleaseLock = new(
            harness.Options,
            releaseMutexAction: _ => throw simulatedReleaseFailure,
            onReleaseFailedBeforeOwnerExit: () =>
            {
                releaseFailedOwnerStillAlive.Set();
                allowOwnerThreadToExit.Wait(TimeSpan.FromSeconds(5));
            });

        // 1. Acquire lock cleanly.
        IWorkspaceLockHandle handle = await failingReleaseLock.AcquireAsync(TimeSpan.FromSeconds(5));
        Assert.True(handle.IsHeld);
        Assert.Equal(WorkspaceLockOwnershipState.Held, WorkspaceMutexLock.InspectOwnershipState(handle));
        Assert.True(failingReleaseLock.OwnsActiveHandle(handle));

        // 2. Start Dispose() on a background thread; owner thread will fail ReleaseMutex() and pause while still alive.
        Task disposeTask = Task.Run(() => handle.Dispose());

        Assert.True(
            releaseFailedOwnerStillAlive.Wait(TimeSpan.FromSeconds(5)),
            "Expected owner thread to reach ReleaseFailedOwnerAlive state.");

        // 3. CRITICAL: While owner thread is STILL ALIVE after failed ReleaseMutex(),
        //    IsHeld MUST remain true, state MUST be ReleaseFailedOwnerAlive, and the OS mutex MUST still be held!
        Assert.True(handle.IsHeld);
        Assert.Equal(WorkspaceLockOwnershipState.ReleaseFailedOwnerAlive, WorkspaceMutexLock.InspectOwnershipState(handle));
        Assert.True(failingReleaseLock.OwnsActiveHandle(handle));
        Assert.False(CanAcquireOsMutexImmediatelyFromSeparateThread(failingReleaseLock.MutexName));
        Assert.False(disposeTask.IsCompleted);

        // 4. Allow the owner thread to actually terminate; Dispose() joins it and MUST surface the release failure.
        allowOwnerThreadToExit.Set();

        WorkspaceLockUnavailableException disposeEx = await Assert.ThrowsAsync<WorkspaceLockUnavailableException>(
            () => disposeTask);
        Assert.Same(simulatedReleaseFailure, disposeEx.InnerException);

        // 5. After owner-thread termination: terminal AbandonedAfterReleaseFailure state (distinct from Released!),
        //    IsHeld is false, active handle is cleared, and double-dispose is idempotent (no double gate release).
        Assert.False(handle.IsHeld);
        Assert.Equal(WorkspaceLockOwnershipState.AbandonedAfterReleaseFailure, WorkspaceMutexLock.InspectOwnershipState(handle));
        Assert.False(failingReleaseLock.OwnsActiveHandle(handle));

        handle.Dispose();
        await handle.DisposeAsync();
        Assert.Equal(WorkspaceLockOwnershipState.AbandonedAfterReleaseFailure, WorkspaceMutexLock.InspectOwnershipState(handle));

        // 6. Subsequent acquisition on a normal WorkspaceMutexLock MUST detect the abandoned OS mutex
        //    (WasAbandoned == true) AND the in-process fairness gate must still enforce strict mutual exclusion
        //    (proving the gate was released exactly once, neither leaked nor double-released!).
        await using IWorkspaceLockHandle recoveredHandle = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
        Assert.True(recoveredHandle.WasAbandoned);
        Assert.True(recoveredHandle.IsHeld);
        Assert.Equal(WorkspaceLockOwnershipState.Held, WorkspaceMutexLock.InspectOwnershipState(recoveredHandle));
        Assert.True(harness.WorkspaceLock.OwnsActiveHandle(recoveredHandle));

        // Proves fairness gate has count 0 (not double-released to 2!): second concurrent acquire must time out.
        await Assert.ThrowsAsync<WorkspaceLockUnavailableException>(
            () => harness.WorkspaceLock.AcquireAsync(TimeSpan.FromMilliseconds(100)));

        // Normal disposal of recovered handle releases cleanly to Released state and allows clean re-acquisition.
        await recoveredHandle.DisposeAsync();
        Assert.False(recoveredHandle.IsHeld);
        Assert.Equal(WorkspaceLockOwnershipState.Released, WorkspaceMutexLock.InspectOwnershipState(recoveredHandle));

        await using IWorkspaceLockHandle cleanHandle = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
        Assert.False(cleanHandle.WasAbandoned);
        Assert.True(cleanHandle.IsHeld);
    }

    private static bool CanAcquireOsMutexImmediatelyFromSeparateThread(string mutexName)
    {
        bool acquired = false;
        Thread probeThread = new(() =>
        {
            using Mutex probeMutex = new(initiallyOwned: false, name: mutexName);
            if (probeMutex.WaitOne(0))
            {
                acquired = true;
                probeMutex.ReleaseMutex();
            }
        })
        {
            IsBackground = true
        };

        probeThread.Start();
        Assert.True(probeThread.Join(TimeSpan.FromSeconds(5)));
        return acquired;
    }

    private static IReadOnlyList<MigrationScriptDefinition> BuildBuiltInPlusOneRegistryManifest() =>
    [
        .. MigrationScriptDefinition.LoadBuiltInManifest(DatabaseKind.Registry),
        new MigrationScriptDefinition(
            DatabaseKind.Registry,
            3,
            "0003_AddV3Notes",
            """
            CREATE TABLE v3_notes (
                id INTEGER PRIMARY KEY,
                label TEXT NOT NULL
            );
            INSERT INTO v3_notes (id, label) VALUES (1, 'committed-in-v3');
            """)
    ];

    private static IReadOnlyList<MigrationScriptDefinition> BuildBuiltInPlusTwoRegistryManifest() =>
    [
        .. BuildBuiltInPlusOneRegistryManifest(),
        new MigrationScriptDefinition(
            DatabaseKind.Registry,
            4,
            "0004_AddV4Tags",
            """
            CREATE TABLE v4_tags (
                id INTEGER PRIMARY KEY,
                tag TEXT NOT NULL
            );
            INSERT INTO v4_tags (id, tag) VALUES (1, 'committed-in-v4');
            """)
    ];

    private static async Task SeedRawSchemaMigrationsAsync(
        SqliteConnectionFactory factory,
        string databasePath,
        IReadOnlyList<(int Version, string Name, string Checksum)> rows)
    {
        await using (SqliteConnection conn = await factory.OpenConnectionAsync(databasePath))
        {
            await ExecuteNonQueryAsync(conn, """
                CREATE TABLE schema_migrations (
                    version INTEGER PRIMARY KEY,
                    name TEXT NOT NULL,
                    sha256_checksum TEXT NOT NULL,
                    app_version TEXT NOT NULL,
                    applied_at TEXT NOT NULL
                );
                """);

            foreach ((int version, string name, string checksum) in rows)
            {
                await using SqliteCommand cmd = conn.CreateCommand();
                cmd.CommandText =
                    "INSERT INTO schema_migrations (version, name, sha256_checksum, app_version, applied_at) " +
                    "VALUES ($v, $n, $c, '0.1.0', '2026-04-01T00:00:00.0000000+00:00');";
                cmd.Parameters.AddWithValue("$v", version);
                cmd.Parameters.AddWithValue("$n", name);
                cmd.Parameters.AddWithValue("$c", checksum);
                await cmd.ExecuteNonQueryAsync();
            }
        }

        factory.ClearPool(databasePath);
    }

    private static void AbandonOsMutex(string mutexName)
    {
        using ManualResetEventSlim acquiredSignal = new(initialState: false);
        Thread crashThread = new(() =>
        {
            Mutex mutex = new(initiallyOwned: false, name: mutexName);
            if (!mutex.WaitOne(TimeSpan.FromSeconds(5)))
            {
                throw new InvalidOperationException("Unable to acquire OS mutex on simulated crash thread.");
            }

            acquiredSignal.Set();
            // Intentionally exit without ReleaseMutex() so OS marks mutex abandoned.
        })
        {
            IsBackground = true
        };

        crashThread.Start();
        Assert.True(acquiredSignal.Wait(TimeSpan.FromSeconds(5)));
        Assert.True(crashThread.Join(TimeSpan.FromSeconds(5)));
    }

    private static async Task<long> CountSchemaObjectsAsync(SqliteConnection conn, string type)
    {
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(1) FROM sqlite_master WHERE type = $t AND name NOT LIKE 'sqlite_%';";
        cmd.Parameters.AddWithValue("$t", type);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static async Task<long> CountExplicitIndexesAsync(SqliteConnection conn)
    {
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(1) FROM sqlite_master WHERE type = 'index' AND sql IS NOT NULL;";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static async Task<long> CountRowsAsync(SqliteConnection conn, string sql)
    {
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        long count = 0;
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            count++;
        }

        return count;
    }

    private static async Task ExecuteNonQueryAsync(SqliteConnection conn, string sql)
    {
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<long> ExecuteScalarInt64Async(SqliteConnection conn, string sql)
    {
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static async Task<string?> ExecuteScalarStringAsync(SqliteConnection conn, string sql)
    {
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static string LocateRepositoryRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "LedgerDesk.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Unable to locate LedgerDesk.sln from test base directory.");
    }

    private sealed class FakeLockHandle(string workspaceRootDirectory, bool isHeld, bool wasAbandoned) : IWorkspaceLockHandle
    {
        public string WorkspaceRootDirectory { get; } = workspaceRootDirectory;

        public bool WasAbandoned { get; } = wasAbandoned;

        public DateTimeOffset AcquiredAtUtc { get; } = DateTimeOffset.UtcNow;

        public bool IsHeld { get; } = isHeld;

        public bool IsAbandonedRecoveryCompleted => false;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class MigrationTestHarness : IDisposable
    {
        private readonly string _root;

        public MigrationTestHarness()
        {
            _root = Path.Combine(Path.GetTempPath(), $"ld_p92_mig_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_root);
            Options = new SqliteWorkspaceOptions(_root);
            Factory = new SqliteConnectionFactory(Options);
            WorkspaceLock = new WorkspaceMutexLock(Options);
            Runner = new SqliteMigrationRunner(Options, Factory, WorkspaceLock, appVersion: "1.0.0-test");
        }

        public SqliteWorkspaceOptions Options { get; }

        public SqliteConnectionFactory Factory { get; }

        public WorkspaceMutexLock WorkspaceLock { get; }

        public SqliteMigrationRunner Runner { get; }

        public SqliteMigrationRunner CreateRunner(
            IReadOnlyList<MigrationScriptDefinition>? registryManifest = null,
            IReadOnlyList<MigrationScriptDefinition>? companyManifest = null,
            MigrationVerificationFaultHook? faultHook = null) =>
            new(Options, Factory, WorkspaceLock, registryManifest, companyManifest, faultHook, appVersion: "1.0.0-test");

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
    }
}

