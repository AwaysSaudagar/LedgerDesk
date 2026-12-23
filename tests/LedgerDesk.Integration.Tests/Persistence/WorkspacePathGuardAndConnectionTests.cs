using System.Diagnostics;
using System.Globalization;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.DataAccess.Repositories;
using LedgerDesk.Persistence.Concurrency;
using LedgerDesk.Persistence.Configuration;
using LedgerDesk.Persistence.Connections;
using LedgerDesk.Persistence.Security;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LedgerDesk.Integration.Tests.Persistence;

public sealed class WorkspacePathGuardAndConnectionTests
{
    private const string ValidCompanyId = "3fa85f64-5717-4562-b3fc-2c963f66afa6";
    private const string ValidOperationId = "9b1deb4d-3b7d-4bad-9bdd-2b0d7b3dcb6d";

    [Fact]
    public void WorkspacePathGuard_ValidatesUuidV4_AndDerivesCanonicalPaths()
    {
        using TempWorkspaceScope scope = new();
        WorkspacePathGuard guard = new(scope.Root);

        string registryPath = guard.GetRegistryDatabasePath();
        string companyDir = guard.GetCompanyDirectoryPath(ValidCompanyId);
        string companyDb = guard.GetCompanyDatabasePath(ValidCompanyId);
        string stagingDir = guard.GetStagingOperationDirectory(ValidOperationId);
        string preRestoreDir = guard.GetPreRestoreOperationDirectory(ValidOperationId);
        string quarantineDir = guard.GetQuarantineOperationDirectory(ValidOperationId);

        Assert.Equal(Path.Combine(scope.Root, "registry.db"), registryPath);
        Assert.Equal(Path.Combine(scope.Root, "Companies", ValidCompanyId), companyDir);
        Assert.Equal(Path.Combine(scope.Root, "Companies", ValidCompanyId, "company.db"), companyDb);
        Assert.Equal(Path.Combine(scope.Root, ".staging", ValidOperationId), stagingDir);
        Assert.Equal(Path.Combine(scope.Root, ".pre-restore", ValidOperationId), preRestoreDir);
        Assert.Equal(Path.Combine(scope.Root, ".quarantine", ValidOperationId), quarantineDir);

        Assert.Equal(registryPath, guard.ValidateCanonicalDatabasePath(registryPath));
        Assert.Equal(companyDb, guard.ValidateCanonicalDatabasePath(companyDb));

        string stagedDb = Path.Combine(stagingDir, "pre-migrate-v1.db");
        Assert.Equal(stagedDb, guard.ValidateCanonicalDatabasePath(stagedDb));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("3FA85F64-5717-4562-B3FC-2C963F66AFA6")] // Uppercase rejected (DB-01)
    [InlineData("00000000-0000-0000-0000-000000000000")] // Not UUID v4
    [InlineData("3fa85f64-5717-1562-b3fc-2c963f66afa6")] // Version 1, not v4
    [InlineData("3fa85f64-5717-4562-03fc-2c963f66afa6")] // Invalid RFC 4122 variant
    [InlineData("../escape")]
    [InlineData("..\\escape")]
    [InlineData("3fa85f64-5717-4562-b3fc-2c963f66afa6/extra")]
    [InlineData("{3fa85f64-5717-4562-b3fc-2c963f66afa6}")]
    public void WorkspacePathGuard_RejectsInvalidCompanyIds(string invalidCompanyId)
    {
        using TempWorkspaceScope scope = new();
        WorkspacePathGuard guard = new(scope.Root);

        UnsafeWorkspacePathException ex = Assert.Throws<UnsafeWorkspacePathException>(
            () => guard.GetCompanyDatabasePath(invalidCompanyId));

        Assert.Equal("PATH_INVALID_UUID", ex.FailureCode);
    }

    [Fact]
    public void WorkspacePathGuard_RejectsTraversalUncDeviceReservedAndNonCanonicalPaths()
    {
        using TempWorkspaceScope scope = new();
        WorkspacePathGuard guard = new(scope.Root);

        // UNC, device, relative, traversal, reserved DOS names
        Assert.Throws<UnsafeWorkspacePathException>(() => new WorkspacePathGuard(@"\\server\share\LedgerDesk"));
        Assert.Throws<UnsafeWorkspacePathException>(() => new WorkspacePathGuard(@"\\?\C:\LedgerDesk"));
        Assert.Throws<UnsafeWorkspacePathException>(() => new WorkspacePathGuard(@"\\.\C:\LedgerDesk"));
        Assert.Throws<UnsafeWorkspacePathException>(() => new WorkspacePathGuard(@"relative\workspace"));
        Assert.Throws<UnsafeWorkspacePathException>(() => new WorkspacePathGuard(Path.Combine(scope.Root, "..", "escape")));
        Assert.Throws<UnsafeWorkspacePathException>(() => new WorkspacePathGuard(Path.Combine(scope.Root, "CON")));
        Assert.Throws<UnsafeWorkspacePathException>(() => new WorkspacePathGuard(Path.Combine(scope.Root, "NUL.dir")));

        // Outside workspace root (including prefix-collision sibling directory)
        string siblingCollision = scope.Root + "2";
        Assert.Throws<UnsafeWorkspacePathException>(
            () => guard.ValidateCanonicalDatabasePath(Path.Combine(siblingCollision, "registry.db")));

        // Arbitrary non-canonical DB names inside workspace root
        Assert.Throws<UnsafeWorkspacePathException>(
            () => guard.ValidateCanonicalDatabasePath(Path.Combine(scope.Root, "probe.db")));
        Assert.Throws<UnsafeWorkspacePathException>(
            () => guard.ValidateCanonicalDatabasePath(Path.Combine(scope.Root, "Companies", ValidCompanyId, "other.db")));
        Assert.Throws<UnsafeWorkspacePathException>(
            () => guard.ValidateCanonicalDatabasePath(Path.Combine(scope.Root, "Companies", "not-a-uuid", "company.db")));
    }

    [Theory]
    [InlineData("manifest.json", true)]
    [InlineData("company.db", true)]
    [InlineData("registry_entry.json", true)]
    [InlineData("../manifest.json", false)]
    [InlineData("..\\company.db", false)]
    [InlineData("sub/company.db", false)]
    [InlineData("sub\\company.db", false)]
    [InlineData("C:company.db", false)]
    [InlineData("MANIFEST.JSON", false)]
    [InlineData("extra.txt", false)]
    [InlineData("", false)]
    public void WorkspacePathGuard_EnforcesStrictBackupArchiveEntryAllowlist(string entryName, bool expectedAllowed)
    {
        if (expectedAllowed)
        {
            Assert.Equal(entryName, WorkspacePathGuard.ValidateBackupArchiveEntryName(entryName));
        }
        else
        {
            UnsafeWorkspacePathException ex = Assert.Throws<UnsafeWorkspacePathException>(
                () => WorkspacePathGuard.ValidateBackupArchiveEntryName(entryName));
            Assert.Equal("PATH_INVALID_ARCHIVE_ENTRY", ex.FailureCode);
        }
    }

    [Fact]
    public void WorkspacePathGuard_ResolvesWindowsVolumeIdentity_AndValidatesNonExistentAncestors()
    {
        using TempWorkspaceScope scope = new();
        WorkspacePathGuard guard = new(scope.Root);

        if (OperatingSystem.IsWindows())
        {
            Assert.NotEqual(0u, guard.WorkspaceVolume.VolumeSerialNumber);
            Assert.StartsWith(@"\\?\Volume{", guard.WorkspaceVolume.VolumeGuidPath, StringComparison.OrdinalIgnoreCase);
        }

        // Non-existent nested destination under workspace validates against deepest existing ancestor
        string nonExistentCompanyDb = Path.Combine(scope.Root, "Companies", ValidCompanyId, "company.db");
        Assert.True(WorkspacePathGuard.IsSameVolume(scope.Root, nonExistentCompanyDb));

        // Non-existent external archive path under existing temp parent succeeds
        string externalArchive = Path.Combine(scope.ExternalDirectory, "nested-new-folder", "backup-2026.abak");
        ValidatedExternalArchivePath validated = guard.ValidateExternalArchivePath(externalArchive);
        Assert.Equal(Path.GetFullPath(externalArchive), validated.CanonicalPath);
        Assert.True(validated.IsSameVolumeAsWorkspace);
    }

    [Fact]
    public async Task WorkspacePathGuard_AndConnectionFactory_RejectNtfsJunctionReparsePoints()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using TempWorkspaceScope scope = new();
        string companiesDir = Path.Combine(scope.Root, "Companies");
        Directory.CreateDirectory(companiesDir);

        string junctionCompanyDir = Path.Combine(companiesDir, ValidCompanyId);
        CreateWindowsDirectoryJunction(junctionCompanyDir, scope.ExternalDirectory);

        try
        {
            SqliteWorkspaceOptions options = new(scope.Root);
            SqliteConnectionFactory factory = new(options);

            // Guard, SafeFileExists, and OpenCompanyConnectionAsync must all reject the junction.
            UnsafeWorkspacePathException guardEx = Assert.Throws<UnsafeWorkspacePathException>(
                () => options.PathGuard.GetCompanyDatabasePath(ValidCompanyId));
            Assert.Equal("PATH_REPARSE_POINT", guardEx.FailureCode);

            UnsafeWorkspacePathException existsEx = Assert.Throws<UnsafeWorkspacePathException>(
                () => factory.CompanyDatabaseExists(ValidCompanyId));
            Assert.Equal("PATH_REPARSE_POINT", existsEx.FailureCode);

            UnsafeWorkspacePathException openEx = await Assert.ThrowsAsync<UnsafeWorkspacePathException>(
                () => factory.OpenCompanyConnectionAsync(ValidCompanyId));
            Assert.Equal("PATH_REPARSE_POINT", openEx.FailureCode);

            // External non-existent archive whose parent is a junction must also be rejected.
            string archiveUnderJunction = Path.Combine(junctionCompanyDir, "nonexistent", "export.abak");
            UnsafeWorkspacePathException archiveEx = Assert.Throws<UnsafeWorkspacePathException>(
                () => options.PathGuard.ValidateExternalArchivePath(archiveUnderJunction));
            Assert.Equal("PATH_REPARSE_POINT", archiveEx.FailureCode);

            // A workspace root itself behind a junction must be rejected at options construction.
            string junctionRoot = Path.Combine(scope.ExternalDirectory, "junction-root");
            CreateWindowsDirectoryJunction(junctionRoot, scope.Root);
            try
            {
                UnsafeWorkspacePathException rootEx = Assert.Throws<UnsafeWorkspacePathException>(
                    () => new SqliteWorkspaceOptions(junctionRoot));
                Assert.Equal("PATH_REPARSE_POINT", rootEx.FailureCode);
            }
            finally
            {
                DeleteDirectoryJunctionIfExists(junctionRoot);
            }
        }
        finally
        {
            DeleteDirectoryJunctionIfExists(junctionCompanyDir);
        }
    }

    [Fact]
    public async Task WorkspacePathGuard_RejectsDanglingNtfsJunctionInWorkspaceAncestor()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using TempWorkspaceScope scope = new();
        string companiesDir = Path.Combine(scope.Root, "Companies");
        Directory.CreateDirectory(companiesDir);

        string ephemeralTarget = Path.Combine(scope.ExternalDirectory, "deleted-junction-target");
        Directory.CreateDirectory(ephemeralTarget);

        string danglingJunctionDir = Path.Combine(companiesDir, ValidCompanyId);
        CreateWindowsDirectoryJunction(danglingJunctionDir, ephemeralTarget);

        // Delete the target so the NTFS junction becomes genuinely dangling.
        Directory.Delete(ephemeralTarget, recursive: true);

        try
        {
            SqliteWorkspaceOptions options = new(scope.Root);
            SqliteConnectionFactory factory = new(options);
            string companyDbPath = Path.Combine(danglingJunctionDir, "company.db");

            UnsafeWorkspacePathException dirEx = Assert.Throws<UnsafeWorkspacePathException>(
                () => options.PathGuard.GetCompanyDirectoryPath(ValidCompanyId));
            Assert.Equal("PATH_REPARSE_POINT", dirEx.FailureCode);

            UnsafeWorkspacePathException dbEx = Assert.Throws<UnsafeWorkspacePathException>(
                () => options.PathGuard.GetCompanyDatabasePath(ValidCompanyId));
            Assert.Equal("PATH_REPARSE_POINT", dbEx.FailureCode);

            UnsafeWorkspacePathException canonicalEx = Assert.Throws<UnsafeWorkspacePathException>(
                () => options.PathGuard.ValidateCanonicalDatabasePath(companyDbPath));
            Assert.Equal("PATH_REPARSE_POINT", canonicalEx.FailureCode);

            UnsafeWorkspacePathException ensureEx = Assert.Throws<UnsafeWorkspacePathException>(
                () => options.PathGuard.EnsureDirectoryWithinWorkspace(danglingJunctionDir));
            Assert.Equal("PATH_REPARSE_POINT", ensureEx.FailureCode);

            UnsafeWorkspacePathException existsEx = Assert.Throws<UnsafeWorkspacePathException>(
                () => factory.CompanyDatabaseExists(ValidCompanyId));
            Assert.Equal("PATH_REPARSE_POINT", existsEx.FailureCode);

            UnsafeWorkspacePathException openEx = await Assert.ThrowsAsync<UnsafeWorkspacePathException>(
                () => factory.OpenCompanyConnectionAsync(ValidCompanyId));
            Assert.Equal("PATH_REPARSE_POINT", openEx.FailureCode);
        }
        finally
        {
            DeleteDirectoryJunctionIfExists(danglingJunctionDir);
        }
    }

    [SymlinkRequiredFact]
    public async Task WorkspacePathGuard_RejectsDanglingDirectorySymbolicLinkInAncestor()
    {
        using TempWorkspaceScope scope = new();
        string companiesDir = Path.Combine(scope.Root, "Companies");
        Directory.CreateDirectory(companiesDir);

        string missingTargetDir = Path.Combine(scope.ExternalDirectory, "non-existent-symlink-dir-target");
        string danglingDirSymlink = Path.Combine(companiesDir, ValidCompanyId);
        Directory.CreateSymbolicLink(danglingDirSymlink, missingTargetDir);

        try
        {
            SqliteWorkspaceOptions options = new(scope.Root);
            SqliteConnectionFactory factory = new(options);
            string companyDbPath = Path.Combine(danglingDirSymlink, "company.db");

            UnsafeWorkspacePathException dirEx = Assert.Throws<UnsafeWorkspacePathException>(
                () => options.PathGuard.GetCompanyDirectoryPath(ValidCompanyId));
            Assert.Equal("PATH_REPARSE_POINT", dirEx.FailureCode);

            UnsafeWorkspacePathException dbEx = Assert.Throws<UnsafeWorkspacePathException>(
                () => options.PathGuard.GetCompanyDatabasePath(ValidCompanyId));
            Assert.Equal("PATH_REPARSE_POINT", dbEx.FailureCode);

            UnsafeWorkspacePathException canonicalEx = Assert.Throws<UnsafeWorkspacePathException>(
                () => options.PathGuard.ValidateCanonicalDatabasePath(companyDbPath));
            Assert.Equal("PATH_REPARSE_POINT", canonicalEx.FailureCode);

            UnsafeWorkspacePathException ensureEx = Assert.Throws<UnsafeWorkspacePathException>(
                () => options.PathGuard.EnsureDirectoryWithinWorkspace(danglingDirSymlink));
            Assert.Equal("PATH_REPARSE_POINT", ensureEx.FailureCode);

            UnsafeWorkspacePathException existsEx = Assert.Throws<UnsafeWorkspacePathException>(
                () => factory.CompanyDatabaseExists(ValidCompanyId));
            Assert.Equal("PATH_REPARSE_POINT", existsEx.FailureCode);

            UnsafeWorkspacePathException openEx = await Assert.ThrowsAsync<UnsafeWorkspacePathException>(
                () => factory.OpenCompanyConnectionAsync(ValidCompanyId));
            Assert.Equal("PATH_REPARSE_POINT", openEx.FailureCode);
        }
        finally
        {
            DeleteDirectoryJunctionIfExists(danglingDirSymlink);
        }
    }

    [SymlinkRequiredFact]
    public async Task WorkspacePathGuard_RejectsDanglingFileSymbolicLinkAtDatabasePath()
    {
        using TempWorkspaceScope scope = new();
        string companyDir = Path.Combine(scope.Root, "Companies", ValidCompanyId);
        Directory.CreateDirectory(companyDir);

        string missingTargetFile = Path.Combine(scope.ExternalDirectory, "non-existent-target.db");
        string danglingFileSymlink = Path.Combine(companyDir, "company.db");
        File.CreateSymbolicLink(danglingFileSymlink, missingTargetFile);

        try
        {
            SqliteWorkspaceOptions options = new(scope.Root);
            SqliteConnectionFactory factory = new(options);

            UnsafeWorkspacePathException dbEx = Assert.Throws<UnsafeWorkspacePathException>(
                () => options.PathGuard.GetCompanyDatabasePath(ValidCompanyId));
            Assert.Equal("PATH_REPARSE_POINT", dbEx.FailureCode);

            UnsafeWorkspacePathException canonicalEx = Assert.Throws<UnsafeWorkspacePathException>(
                () => options.PathGuard.ValidateCanonicalDatabasePath(danglingFileSymlink));
            Assert.Equal("PATH_REPARSE_POINT", canonicalEx.FailureCode);

            UnsafeWorkspacePathException safeExistsEx = Assert.Throws<UnsafeWorkspacePathException>(
                () => options.PathGuard.SafeFileExists(danglingFileSymlink));
            Assert.Equal("PATH_REPARSE_POINT", safeExistsEx.FailureCode);

            UnsafeWorkspacePathException companyExistsEx = Assert.Throws<UnsafeWorkspacePathException>(
                () => factory.CompanyDatabaseExists(ValidCompanyId));
            Assert.Equal("PATH_REPARSE_POINT", companyExistsEx.FailureCode);

            UnsafeWorkspacePathException rwOpenEx = await Assert.ThrowsAsync<UnsafeWorkspacePathException>(
                () => factory.OpenCompanyConnectionAsync(ValidCompanyId));
            Assert.Equal("PATH_REPARSE_POINT", rwOpenEx.FailureCode);

            UnsafeWorkspacePathException roOpenEx = await Assert.ThrowsAsync<UnsafeWorkspacePathException>(
                () => factory.OpenReadOnlyVerificationConnectionAsync(danglingFileSymlink));
            Assert.Equal("PATH_REPARSE_POINT", roOpenEx.FailureCode);
        }
        finally
        {
            DeleteFileEntryIfExists(danglingFileSymlink);
        }
    }

    [Fact]
    public void WorkspacePathGuard_AcceptsNormalMissingDirectoryForFutureCreation()
    {
        using TempWorkspaceScope scope = new();
        SqliteWorkspaceOptions options = new(scope.Root);
        SqliteConnectionFactory factory = new(options);

        string expectedCompanyDir = Path.Combine(scope.Root, "Companies", ValidCompanyId);
        string expectedCompanyDb = Path.Combine(expectedCompanyDir, "company.db");

        Assert.False(Directory.Exists(expectedCompanyDir));
        Assert.Equal(expectedCompanyDir, options.PathGuard.GetCompanyDirectoryPath(ValidCompanyId));
        Assert.Equal(expectedCompanyDb, options.PathGuard.GetCompanyDatabasePath(ValidCompanyId));
        Assert.Equal(expectedCompanyDb, options.PathGuard.ValidateCanonicalDatabasePath(expectedCompanyDb));
        Assert.False(options.PathGuard.SafeFileExists(expectedCompanyDb));
        Assert.False(factory.CompanyDatabaseExists(ValidCompanyId));

        string createdDir = options.PathGuard.EnsureDirectoryWithinWorkspace(expectedCompanyDir);
        Assert.Equal(expectedCompanyDir, createdDir);
        Assert.True(Directory.Exists(createdDir));
    }

    [Fact]
    public async Task WorkspacePathGuard_AcceptsNormalExistingDirectoryAndFile()
    {
        using TempWorkspaceScope scope = new();
        SqliteWorkspaceOptions options = new(scope.Root);
        SqliteConnectionFactory factory = new(options);

        await using (SqliteConnection rwConn = await factory.OpenCompanyConnectionAsync(ValidCompanyId))
        {
            await ExecuteNonQueryAsync(rwConn, "CREATE TABLE ok_probe (id INTEGER PRIMARY KEY);");
        }

        string companyDir = options.PathGuard.GetCompanyDirectoryPath(ValidCompanyId);
        string companyDb = options.PathGuard.GetCompanyDatabasePath(ValidCompanyId);

        Assert.True(Directory.Exists(companyDir));
        Assert.Equal(companyDir, options.PathGuard.EnsureDirectoryWithinWorkspace(companyDir));
        Assert.Equal(companyDb, options.PathGuard.ValidateCanonicalDatabasePath(companyDb));
        Assert.True(options.PathGuard.SafeFileExists(companyDb));
        Assert.True(factory.CompanyDatabaseExists(ValidCompanyId));

        await using SqliteConnection roConn = await factory.OpenReadOnlyVerificationConnectionAsync(companyDb);
        Assert.Equal("ok", await ExecuteScalarStringAsync(roConn, "PRAGMA integrity_check;"));
    }

    [Fact]
    public async Task SqliteConnectionFactory_SeparatesReadWriteAndReadOnlyPragmas_AndReadsUncheckpointedWal()
    {
        using TempWorkspaceScope scope = new();
        SqliteWorkspaceOptions options = new(scope.Root);
        SqliteConnectionFactory factory = new(options);

        // Read-only verification fails cleanly if database does not exist (never creates file).
        await Assert.ThrowsAsync<FileNotFoundException>(
            () => factory.OpenReadOnlyVerificationConnectionAsync(factory.RegistryDatabasePath));
        Assert.False(factory.RegistryDatabaseExists());

        await using SqliteConnection rwConn = await factory.OpenCompanyConnectionAsync(ValidCompanyId);
        string companyDbPath = factory.GetCompanyDatabasePath(ValidCompanyId);

        // Verify all 5 mandatory RW PRAGMAs.
        Assert.Equal("wal", await ExecuteScalarStringAsync(rwConn, "PRAGMA journal_mode;"), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(1L, await ExecuteScalarInt64Async(rwConn, "PRAGMA foreign_keys;"));
        Assert.Equal(2L, await ExecuteScalarInt64Async(rwConn, "PRAGMA synchronous;"));
        Assert.Equal(5000L, await ExecuteScalarInt64Async(rwConn, "PRAGMA busy_timeout;"));
        Assert.Equal(2L, await ExecuteScalarInt64Async(rwConn, "PRAGMA temp_store;"));

        // Disable auto-checkpoint so committed frames stay in -wal.
        await ExecuteNonQueryAsync(rwConn, "PRAGMA wal_autocheckpoint = 0;");
        await ExecuteNonQueryAsync(rwConn, "CREATE TABLE probe_wal (id INTEGER PRIMARY KEY, note TEXT NOT NULL);");
        await ExecuteNonQueryAsync(rwConn, "INSERT INTO probe_wal (id, note) VALUES (1, 'committed-uncheckpointed-wal');");

        string walPath = companyDbPath + "-wal";
        Assert.True(File.Exists(walPath), "Expected -wal file to exist while auto-checkpoint is disabled.");
        Assert.True(new FileInfo(walPath).Length > 0, "Expected non-empty uncheckpointed -wal frames.");

        // Read-only verification connection must:
        // 1. Open without changing journal_mode,
        // 2. Enforce query_only = 1, foreign_keys = 1, busy_timeout = 5000, temp_store = 2,
        // 3. Reject write attempts with SQLITE_READONLY,
        // 4. Observe uncheckpointed WAL rows accurately.
        await using SqliteConnection roConn = await factory.OpenReadOnlyVerificationConnectionAsync(companyDbPath);

        Assert.Equal(1L, await ExecuteScalarInt64Async(roConn, "PRAGMA query_only;"));
        Assert.Equal(1L, await ExecuteScalarInt64Async(roConn, "PRAGMA foreign_keys;"));
        Assert.Equal(5000L, await ExecuteScalarInt64Async(roConn, "PRAGMA busy_timeout;"));
        Assert.Equal(2L, await ExecuteScalarInt64Async(roConn, "PRAGMA temp_store;"));

        string? observedNote = await ExecuteScalarStringAsync(roConn, "SELECT note FROM probe_wal WHERE id = 1;");
        Assert.Equal("committed-uncheckpointed-wal", observedNote);
        Assert.Equal("ok", await ExecuteScalarStringAsync(roConn, "PRAGMA integrity_check;"));

        await Assert.ThrowsAsync<SqliteException>(
            () => ExecuteNonQueryAsync(roConn, "INSERT INTO probe_wal (id, note) VALUES (2, 'must-fail');"));
    }

    [Fact]
    public async Task SqliteConnectionFactory_ReadOnlyWalVerification_HandlesAbsentAndInaccessibleShm()
    {
        using TempWorkspaceScope scope = new();
        SqliteWorkspaceOptions options = new(scope.Root);
        SqliteConnectionFactory factory = new(options);

        string stagingDir = options.PathGuard.EnsureDirectoryWithinWorkspace(
            options.PathGuard.GetStagingOperationDirectory(ValidOperationId));
        string stagedDbPath = Path.Combine(stagingDir, "wal-shm-probe.db");

        // Create a WAL database with uncheckpointed data in -wal.
        await using (SqliteConnection rwConn = await factory.OpenCompanyConnectionAsync(ValidCompanyId))
        {
            await ExecuteNonQueryAsync(rwConn, "PRAGMA wal_autocheckpoint = 0;");
            await ExecuteNonQueryAsync(rwConn, "CREATE TABLE shm_probe (id INTEGER PRIMARY KEY, payload TEXT NOT NULL);");
            await ExecuteNonQueryAsync(rwConn, "INSERT INTO shm_probe (id, payload) VALUES (1, 'from-wal-frame');");

            string liveDbPath = factory.GetCompanyDatabasePath(ValidCompanyId);
            string liveWalPath = liveDbPath + "-wal";
            Assert.True(File.Exists(liveWalPath));
            Assert.True(new FileInfo(liveWalPath).Length > 0);

            // Copy ONLY .db and -wal (intentionally omitting -shm) into writable staging directory.
            CopyFileAllowingSharedWrite(liveDbPath, stagedDbPath);
            CopyFileAllowingSharedWrite(liveWalPath, stagedDbPath + "-wal");
        }

        Assert.False(File.Exists(stagedDbPath + "-shm"));

        // Case A: Writable directory with missing -shm and intact -wal -> SQLite recovers -shm and reads WAL data.
        await using (SqliteConnection roRecovered = await factory.OpenReadOnlyVerificationConnectionAsync(stagedDbPath))
        {
            string? payload = await ExecuteScalarStringAsync(roRecovered, "SELECT payload FROM shm_probe WHERE id = 1;");
            Assert.Equal("from-wal-frame", payload);
            Assert.Equal("ok", await ExecuteScalarStringAsync(roRecovered, "PRAGMA integrity_check;"));
        }

        // Case B: Inaccessible -shm (exclusive OS lock preventing SQLite from mapping/opening -shm)
        // with active uncheckpointed -wal -> MUST fail closed (never silently fall back to immutable=1).
        if (File.Exists(stagedDbPath + "-shm"))
        {
            File.Delete(stagedDbPath + "-shm");
        }

        Assert.True(File.Exists(stagedDbPath + "-wal"));
        Assert.True(new FileInfo(stagedDbPath + "-wal").Length > 0);

        await using FileStream lockedShm = new(
            stagedDbPath + "-shm",
            FileMode.Create,
            FileAccess.ReadWrite,
            FileShare.None);

        await Assert.ThrowsAsync<SqliteException>(async () =>
        {
            await using SqliteConnection roBlocked = await factory.OpenReadOnlyVerificationConnectionAsync(stagedDbPath);
            _ = await ExecuteScalarStringAsync(roBlocked, "SELECT payload FROM shm_probe WHERE id = 1;");
        });
    }

    [Fact]
    public async Task CompanyRegistryRepository_UsesGuardedReadOnlyProbes_WithoutCreatingRegistryDb()
    {
        using TempWorkspaceScope scope = new();
        SqliteWorkspaceOptions options = new(scope.Root);
        SqliteConnectionFactory factory = new(options);
        CompanyRegistryRepository repository = new(factory);

        // Before initialization: probe must return false / 0 and MUST NOT create registry.db.
        Assert.False(await repository.IsRegistryInitializedAsync());
        Assert.Equal(0, await repository.GetRegisteredCompanyCountAsync());
        Assert.False(File.Exists(factory.RegistryDatabasePath));

        // Seed minimal companies table via guarded RW connection.
        await using (SqliteConnection rwConn = await factory.OpenRegistryConnectionAsync())
        {
            await ExecuteNonQueryAsync(rwConn, """
                CREATE TABLE companies (
                    company_id TEXT PRIMARY KEY,
                    is_active INTEGER NOT NULL
                );
                INSERT INTO companies (company_id, is_active) VALUES ('3fa85f64-5717-4562-b3fc-2c963f66afa6', 1);
                INSERT INTO companies (company_id, is_active) VALUES ('9b1deb4d-3b7d-4bad-9bdd-2b0d7b3dcb6d', 1);
                INSERT INTO companies (company_id, is_active) VALUES ('11111111-1111-4111-8111-111111111111', 0);
                """);
        }

        Assert.True(await repository.IsRegistryInitializedAsync());
        Assert.Equal(2, await repository.GetRegisteredCompanyCountAsync());
    }

    [Fact]
    public async Task WorkspaceMutexLock_DedicatedOwnerThread_SupportsCrossThreadDisposal_Exclusion_AndCancellation()
    {
        using TempWorkspaceScope scope = new();
        SqliteWorkspaceOptions options = new(scope.Root);
        WorkspaceMutexLock workspaceLock = new(options);

        Assert.StartsWith(@"Local\LedgerDesk_Workspace_", workspaceLock.MutexName, StringComparison.Ordinal);

        // 1. Acquire on caller thread, dispose explicitly from a DIFFERENT OS/managed thread.
        int acquireCallerThreadId = Environment.CurrentManagedThreadId;
        IWorkspaceLockHandle handle1 = await workspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
        Assert.False(handle1.WasAbandoned);
        Assert.Equal(options.WorkspaceRootDirectory, handle1.WorkspaceRootDirectory);

        // 2. While held, a second concurrent acquisition times out cleanly with WorkspaceLockUnavailableException.
        await Assert.ThrowsAsync<WorkspaceLockUnavailableException>(
            () => workspaceLock.AcquireAsync(TimeSpan.FromMilliseconds(120)));

        // 3. While held, a canceled waiter throws OperationCanceledException without leaking gate.
        using (CancellationTokenSource cts = new(TimeSpan.FromMilliseconds(120)))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => workspaceLock.AcquireAsync(TimeSpan.FromSeconds(10), cts.Token));
        }

        // 4. Dispose from a provably different OS/managed thread (verifies dedicated mutex-owner thread affinity).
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

        // Double-dispose must be idempotent.
        handle1.Dispose();
        await handle1.DisposeAsync();

        // 5. Immediate re-acquisition succeeds cleanly on WorkspaceMutexLock.
        await using IWorkspaceLockHandle handle2 = await workspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
        Assert.False(handle2.WasAbandoned);
    }

    [Fact]
    public async Task WorkspaceMutexLock_CapturesAbandonedOsMutex_AndReleasesCleanly()
    {
        using TempWorkspaceScope scope = new();
        SqliteWorkspaceOptions options = new(scope.Root);
        WorkspaceMutexLock workspaceLock = new(options);

        // Simulate a crashed process: acquire the exact OS named mutex on a thread that exits without releasing.
        ManualResetEventSlim acquiredByCrashThread = new(initialState: false);
        Thread crashThread = new(() =>
        {
            Mutex abandonedMutex = new(initiallyOwned: false, name: workspaceLock.MutexName);
            bool acquired = abandonedMutex.WaitOne(TimeSpan.FromSeconds(5));
            if (!acquired)
            {
                throw new InvalidOperationException("Failed to acquire mutex on simulated crash thread.");
            }

            acquiredByCrashThread.Set();
            // Intentionally exit thread WITHOUT calling ReleaseMutex() or Dispose() -> OS marks mutex abandoned.
        })
        {
            IsBackground = true
        };

        crashThread.Start();
        Assert.True(acquiredByCrashThread.Wait(TimeSpan.FromSeconds(5)));
        Assert.True(crashThread.Join(TimeSpan.FromSeconds(5)));
        acquiredByCrashThread.Dispose();

        // Next acquisition MUST catch AbandonedMutexException, grant ownership, and report WasAbandoned = true.
        await using (IWorkspaceLockHandle recoveredHandle = await workspaceLock.AcquireAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.True(recoveredHandle.WasAbandoned);
        }

        // Subsequent acquisition after clean release MUST report WasAbandoned = false.
        await using (IWorkspaceLockHandle cleanHandle = await workspaceLock.AcquireAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.False(cleanHandle.WasAbandoned);
        }
    }

    private static async Task ExecuteNonQueryAsync(SqliteConnection connection, string sql)
    {
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<long> ExecuteScalarInt64Async(SqliteConnection connection, string sql)
    {
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        object? value = await cmd.ExecuteScalarAsync();
        return Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private static async Task<string?> ExecuteScalarStringAsync(SqliteConnection connection, string sql)
    {
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        object? value = await cmd.ExecuteScalarAsync();
        return Convert.ToString(value, CultureInfo.InvariantCulture);
    }

    private static void CopyFileAllowingSharedWrite(string sourcePath, string destinationPath)
    {
        using FileStream source = new(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using FileStream destination = new(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
        source.CopyTo(destination);
        destination.Flush(flushToDisk: true);
    }

    private static void CreateWindowsDirectoryJunction(string junctionPath, string targetDirectory)
    {
        ProcessStartInfo psi = new()
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{junctionPath}\" \"{targetDirectory}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using Process? process = Process.Start(psi);
        Assert.NotNull(process);
        process.WaitForExit(10_000);
        Assert.Equal(0, process.ExitCode);
    }

    private static void DeleteDirectoryJunctionIfExists(string junctionPath)
    {
        try
        {
            Directory.Delete(junctionPath, recursive: false);
        }
        catch (DirectoryNotFoundException)
        {
            // Already absent.
        }
        catch (FileNotFoundException)
        {
            // Already absent.
        }
    }

    private static void DeleteFileEntryIfExists(string filePath)
    {
        try
        {
            File.Delete(filePath);
        }
        catch (FileNotFoundException)
        {
            // Already absent.
        }
        catch (DirectoryNotFoundException)
        {
            // Already absent.
        }
    }

    private sealed class TempWorkspaceScope : IDisposable
    {
        public TempWorkspaceScope()
        {
            string baseTemp = Path.Combine(Path.GetTempPath(), $"ld_p91_it_{Guid.NewGuid():N}");
            Root = Path.Combine(baseTemp, "Workspace");
            ExternalDirectory = Path.Combine(baseTemp, "External");
            _container = baseTemp;

            Directory.CreateDirectory(Root);
            Directory.CreateDirectory(ExternalDirectory);
        }

        private readonly string _container;

        public string Root { get; }

        public string ExternalDirectory { get; }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();

            if (Directory.Exists(_container))
            {
                Directory.Delete(_container, recursive: true);
            }
        }
    }
}

/// <summary>
/// Executes live symbolic-link tests when the current OS process can create symbolic links,
/// and explicitly marks them as skipped (never silently passed) when Windows lacks
/// <c>SeCreateSymbolicLinkPrivilege</c> / Developer Mode.
/// </summary>
public sealed class SymlinkRequiredFactAttribute : FactAttribute
{
    private static readonly Lazy<string?> SkipReasonCache = new(ProbeSymbolicLinkSupport);

    public SymlinkRequiredFactAttribute()
    {
        string? skipReason = SkipReasonCache.Value;
        if (skipReason is not null)
        {
            Skip = skipReason;
        }
    }

    private static string? ProbeSymbolicLinkSupport()
    {
        string probeDir = Path.Combine(Path.GetTempPath(), $"ld_symlink_probe_{Guid.NewGuid():N}");
        Directory.CreateDirectory(probeDir);

        string probeLink = Path.Combine(probeDir, "probe-link.txt");
        string probeMissingTarget = Path.Combine(probeDir, "missing-target.txt");

        try
        {
            File.CreateSymbolicLink(probeLink, probeMissingTarget);
            return null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return $"Symbolic link creation is not permitted in this Windows environment " +
                   $"(requires SeCreateSymbolicLinkPrivilege or Windows Developer Mode): {ex.Message}";
        }
        finally
        {
            try
            {
                File.Delete(probeLink);
            }
            catch
            {
                // Best-effort cleanup of probe symlink.
            }

            try
            {
                if (Directory.Exists(probeDir))
                {
                    Directory.Delete(probeDir, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup of probe directory.
            }
        }
    }
}

