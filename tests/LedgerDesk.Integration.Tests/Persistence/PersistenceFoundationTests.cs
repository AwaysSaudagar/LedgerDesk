using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Domain.Numeric;
using LedgerDesk.Persistence.Concurrency;
using LedgerDesk.Persistence.Configuration;
using LedgerDesk.Persistence.Connections;
using LedgerDesk.Persistence.Execution;
using LedgerDesk.Persistence.Migrations;
using LedgerDesk.Persistence.Security;
using LedgerDesk.Persistence.Transactions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LedgerDesk.Integration.Tests.Persistence;

public sealed partial class PersistenceFoundationTests
{
    private const string CompanyId = "3fa85f64-5717-4562-b3fc-2c963f66afa6";
    private const string CompanyId2 = "1b9d6bcd-bbfd-4b2d-9b5d-ab8dfbbd4bed";
    private const string OperationUuid1 = "9b1deb4d-3b7d-4bad-9bdd-2b0d7b3dcb6d";

    [Fact]
    public async Task OpenExistingWriteConnections_ThrowDatabaseNotReadyWithoutCreatingFiles_AndEnforcePragmasWhenMigrated()
    {
        using PersistenceTestHarness harness = new();

        DatabaseNotReadyException regMissing = await Assert.ThrowsAsync<DatabaseNotReadyException>(
            () => harness.ConnectionFactory.OpenExistingRegistryWriteConnectionAsync());
        Assert.Equal(DatabaseKind.Registry, regMissing.DatabaseKind);
        Assert.Equal(0, regMissing.CurrentSchemaVersion);
        Assert.False(File.Exists(harness.ConnectionFactory.RegistryDatabasePath));

        DatabaseNotReadyException cmpMissing = await Assert.ThrowsAsync<DatabaseNotReadyException>(
            () => harness.ConnectionFactory.OpenExistingCompanyWriteConnectionAsync(CompanyId));
        Assert.Equal(DatabaseKind.Company, cmpMissing.DatabaseKind);
        Assert.Equal(0, cmpMissing.CurrentSchemaVersion);
        Assert.False(File.Exists(harness.ConnectionFactory.GetCompanyDatabasePath(CompanyId)));
        Assert.False(Directory.Exists(Path.GetDirectoryName(harness.ConnectionFactory.GetCompanyDatabasePath(CompanyId))));

        await harness.MigrationRunner.MigrateRegistryAsync();
        await harness.MigrationRunner.MigrateCompanyAsync(CompanyId);

        await using (SqliteConnection regConn = await harness.ConnectionFactory.OpenExistingRegistryWriteConnectionAsync())
        {
            await AssertReadWritePragmasAsync(regConn);
        }

        await using (SqliteConnection cmpConn = await harness.ConnectionFactory.OpenExistingCompanyWriteConnectionAsync(CompanyId))
        {
            await AssertReadWritePragmasAsync(cmpConn);
        }
    }

    [Fact]
    public async Task ReadOnlyConnections_EnforceQueryOnly_RejectWrites_SeeUncheckpointedWal_AndNeverMutateDeleteMode()
    {
        using PersistenceTestHarness harness = new();

        await Assert.ThrowsAsync<DatabaseNotReadyException>(
            () => harness.ConnectionFactory.OpenRegistryReadOnlyConnectionAsync());
        Assert.False(File.Exists(harness.ConnectionFactory.RegistryDatabasePath));

        await Assert.ThrowsAsync<DatabaseNotReadyException>(
            () => harness.ConnectionFactory.OpenCompanyReadOnlyConnectionAsync(CompanyId));
        Assert.False(File.Exists(harness.ConnectionFactory.GetCompanyDatabasePath(CompanyId)));

        await harness.MigrationRunner.MigrateRegistryAsync();

        // Write a committed row in WAL mode without running wal_checkpoint, then verify read-only visibility.
        await using (SqliteConnection rw = await harness.ConnectionFactory.OpenExistingRegistryWriteConnectionAsync())
        {
            await ExecuteRawNonQueryAsync(rw, $"""
                INSERT INTO companies (company_id, company_name, database_path, provisioning_state, is_active, created_at, updated_at)
                VALUES ('{CompanyId}', 'WAL Visible Co', 'Companies/{CompanyId}/company.db', 'Provisioning', 0, '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');
                """);

            await using SqliteConnection ro = await harness.ConnectionFactory.OpenRegistryReadOnlyConnectionAsync();
            Assert.Equal(1L, await ExecuteRawScalarInt64Async(ro, "PRAGMA query_only;"));
            Assert.Equal(1L, await ExecuteRawScalarInt64Async(ro, "PRAGMA foreign_keys;"));
            Assert.Equal(5000L, await ExecuteRawScalarInt64Async(ro, "PRAGMA busy_timeout;"));
            Assert.Equal(2L, await ExecuteRawScalarInt64Async(ro, "PRAGMA temp_store;"));

            long visibleCount = await ExecuteRawScalarInt64Async(
                ro,
                $"SELECT COUNT(*) FROM companies WHERE company_id = '{CompanyId}';");
            Assert.Equal(1L, visibleCount);

            SqliteException writeEx = await Assert.ThrowsAsync<SqliteException>(() => ExecuteRawNonQueryAsync(ro, $"""
                INSERT INTO companies (company_id, company_name, database_path, provisioning_state, is_active, created_at, updated_at)
                VALUES ('{CompanyId2}', 'Should Fail', 'Companies/{CompanyId2}/company.db', 'Provisioning', 0, '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');
                """));
            PersistenceException translated = SqliteExceptionTranslator.Translate(writeEx, DatabaseKind.Registry, "RoWriteProbe");
            Assert.IsType<PersistenceReadOnlyException>(translated);
        }

        // Verify a DELETE-mode database stays DELETE when opened read-only (never executes PRAGMA journal_mode=WAL).
        string companyPath = harness.ConnectionFactory.GetCompanyDatabasePath(CompanyId);
        Directory.CreateDirectory(Path.GetDirectoryName(companyPath)!);
        await using (SqliteConnection deleteInit = new(new SqliteConnectionStringBuilder
        {
            DataSource = companyPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString()))
        {
            await deleteInit.OpenAsync();
            await ExecuteRawNonQueryAsync(deleteInit, "PRAGMA journal_mode = DELETE; CREATE TABLE probe (id INTEGER PRIMARY KEY);");
        }

        await using (SqliteConnection roDelete = await harness.ConnectionFactory.OpenCompanyReadOnlyConnectionAsync(CompanyId))
        {
            string? mode = await ExecuteRawScalarStringAsync(roDelete, "PRAGMA journal_mode;");
            Assert.Equal("delete", mode, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(1L, await ExecuteRawScalarInt64Async(roDelete, "PRAGMA query_only;"));
        }

        Assert.False(File.Exists(companyPath + "-wal"));
        Assert.False(File.Exists(companyPath + "-shm"));
    }

    [Fact]
    public async Task UnitOfWork_BeginImmediate_UsesNativeSqliteTransaction_AndAcquiresReservedWriteLockBeforeDml()
    {
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();

        await using IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync();
        Assert.Equal(DatabaseKind.Registry, uow.DatabaseKind);
        Assert.Null(uow.CompanyId);
        Assert.False(uow.HasActiveTransaction);
        Assert.False(uow.IsCompleted);

        ISqliteTransactionContext ctx = SqliteTransactionContextAccessor.GetRequiredContext(uow);
        Assert.Throws<InvalidOperationException>(() => _ = ctx.Connection);

        await uow.BeginImmediateAsync();
        Assert.True(uow.HasActiveTransaction);
        Assert.False(uow.IsCompleted);
        Assert.NotNull(ctx.Transaction);
        Assert.NotNull(ctx.Connection);

        // Before executing ANY DML on uow, a second direct SQLite connection with a short busy_timeout
        // must hit SQLITE_BUSY on BEGIN IMMEDIATE, proving a RESERVED write lock is already held.
        await using (SqliteConnection contender = new(new SqliteConnectionStringBuilder
        {
            DataSource = harness.ConnectionFactory.RegistryDatabasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString()))
        {
            await contender.OpenAsync();
            await ExecuteRawNonQueryAsync(contender, "PRAGMA busy_timeout = 50;");

            await using SqliteCommand contenderBegin = contender.CreateCommand();
            contenderBegin.CommandText = "BEGIN IMMEDIATE;";
            contenderBegin.CommandTimeout = 1;
            SqliteException busyEx = await Assert.ThrowsAsync<SqliteException>(
                () => contenderBegin.ExecuteNonQueryAsync());
            Assert.Equal(5, busyEx.SqliteErrorCode);
            Assert.IsType<PersistenceBusyException>(SqliteExceptionTranslator.Translate(busyEx, DatabaseKind.Registry, "ContenderBegin"));
        }

        await uow.CommitAsync();
        Assert.False(uow.HasActiveTransaction);
        Assert.True(uow.IsCompleted);
        Assert.Null(ctx.Transaction);

        // After commit, the second connection acquires BEGIN IMMEDIATE cleanly.
        await using (SqliteConnection contenderAfter = new(new SqliteConnectionStringBuilder
        {
            DataSource = harness.ConnectionFactory.RegistryDatabasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString()))
        {
            await contenderAfter.OpenAsync();
            await ExecuteRawNonQueryAsync(contenderAfter, "PRAGMA busy_timeout = 50;");
            await ExecuteRawNonQueryAsync(contenderAfter, "BEGIN IMMEDIATE;");
            await ExecuteRawNonQueryAsync(contenderAfter, "ROLLBACK;");
        }
    }

    [Fact]
    public async Task UnitOfWork_CommitPersists_RollbackDiscards_DisposeAutoRollsBack_AndPreservesSequentialReuse()
    {
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();

        // 1. Sequential Begin -> Commit -> Begin -> Rollback on same UoW (M1 compatibility).
        IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync();
        ISqliteTransactionContext ctx = SqliteTransactionContextAccessor.GetRequiredContext(uow);

        await uow.BeginImmediateAsync();
        await harness.Executor.ExecuteNonQueryAsync(
            ctx,
            "InsertCommittedCompany",
            "INSERT INTO companies (company_id, company_name, database_path, provisioning_state, is_active, created_at, updated_at) " +
            "VALUES ($id, $name, $path, 'Provisioning', 0, $created, $updated);",
            new Dictionary<string, object?>
            {
                ["$id"] = CompanyId,
                ["$name"] = "Committed Co",
                ["$path"] = $"Companies/{CompanyId}/company.db",
                ["$created"] = new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero),
                ["$updated"] = new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero)
            });
        await uow.CommitAsync();
        Assert.True(uow.IsCompleted);
        Assert.False(uow.HasActiveTransaction);

        await uow.BeginImmediateAsync();
        Assert.False(uow.IsCompleted);
        Assert.True(uow.HasActiveTransaction);
        await harness.Executor.ExecuteNonQueryAsync(
            ctx,
            "InsertRolledBackCompany",
            "INSERT INTO companies (company_id, company_name, database_path, provisioning_state, is_active, created_at, updated_at) " +
            "VALUES ($id, $name, $path, 'Provisioning', 0, $created, $updated);",
            new Dictionary<string, object?>
            {
                ["$id"] = CompanyId2,
                ["$name"] = "RolledBack Co",
                ["$path"] = $"Companies/{CompanyId2}/company.db",
                ["$created"] = new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero),
                ["$updated"] = new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero)
            });
        await uow.RollbackAsync();
        Assert.True(uow.IsCompleted);
        Assert.False(uow.HasActiveTransaction);

        await uow.DisposeAsync();
        // Idempotent second disposal must not throw.
        await uow.DisposeAsync();
        Assert.True(uow.IsCompleted);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => uow.BeginImmediateAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => uow.CommitAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => uow.RollbackAsync());

        // 2. Uncommitted active transaction auto-rolls back on DisposeAsync.
        await using (IUnitOfWork autoRollbackUow = await harness.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync())
        {
            ISqliteTransactionContext autoCtx = SqliteTransactionContextAccessor.GetRequiredContext(autoRollbackUow);
            await autoRollbackUow.BeginImmediateAsync();
            await harness.Executor.ExecuteNonQueryAsync(
                autoCtx,
                "InsertUncommittedCompany",
                "INSERT INTO companies (company_id, company_name, database_path, provisioning_state, is_active, created_at, updated_at) " +
                "VALUES ($id, $name, $path, 'Provisioning', 0, $created, $updated);",
                new Dictionary<string, object?>
                {
                    ["$id"] = CompanyId2,
                    ["$name"] = "AutoRollback Co",
                    ["$path"] = $"Companies/{CompanyId2}/company.db",
                    ["$created"] = new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero),
                    ["$updated"] = new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero)
                });
        }

        // Verify only CompanyId persisted.
        await using SqliteLockedReadOnlySession ro = await harness.UnitOfWorkFactory.OpenRegistryReadOnlySessionAsync();
        long total = await harness.Executor.ExecuteScalarAsync<long>(
            ro,
            "CountCompanies",
            "SELECT COUNT(*) FROM companies;");
        Assert.Equal(1L, total);
    }

    [Fact]
    public async Task UnitOfWork_PreCommitCancellation_TransitionsToFaultedPendingRollback_AndRollsBackEvenWithCanceledToken()
    {
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();

        using CancellationTokenSource cts = new();
        await cts.CancelAsync();

        await using (IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync())
        {
            ISqliteTransactionContext ctx = SqliteTransactionContextAccessor.GetRequiredContext(uow);
            await uow.BeginImmediateAsync();

            await harness.Executor.ExecuteNonQueryAsync(
                ctx,
                "InsertBeforeCanceledCommit",
                "INSERT INTO companies (company_id, company_name, database_path, provisioning_state, is_active, created_at, updated_at) " +
                "VALUES ($id, $name, $path, 'Provisioning', 0, $created, $updated);",
                new Dictionary<string, object?>
                {
                    ["$id"] = CompanyId,
                    ["$name"] = "Canceled Commit Co",
                    ["$path"] = $"Companies/{CompanyId}/company.db",
                    ["$created"] = new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero),
                    ["$updated"] = new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero)
                });

            await Assert.ThrowsAsync<OperationCanceledException>(() => uow.CommitAsync(cts.Token));

            // Transaction remains open in FaultedPendingRollback.
            Assert.True(uow.HasActiveTransaction);
            Assert.False(uow.IsCompleted);

            // Retrying Commit or BeginImmediate must fail closed.
            await Assert.ThrowsAsync<InvalidOperationException>(() => uow.CommitAsync(CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() => uow.BeginImmediateAsync(CancellationToken.None));

            // RollbackAsync MUST succeed even when passed the already-canceled token.
            await uow.RollbackAsync(cts.Token);
            Assert.False(uow.HasActiveTransaction);
            Assert.True(uow.IsCompleted);
        }

        await using SqliteLockedReadOnlySession ro = await harness.UnitOfWorkFactory.OpenRegistryReadOnlySessionAsync();
        long persisted = await harness.Executor.ExecuteScalarAsync<long>(ro, "CountAfterCanceledCommit", "SELECT COUNT(*) FROM companies;");
        Assert.Equal(0L, persisted);
    }

    [Fact]
    public async Task UnitOfWork_CommitSqliteFailure_MarksConnectionTainted_AndRejectsReuse()
    {
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();

        await using IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync();
        ISqliteTransactionContext ctx = SqliteTransactionContextAccessor.GetRequiredContext(uow);

        await uow.BeginImmediateAsync();

        // Defer FK evaluation strictly inside this transaction so INSERT succeeds and COMMIT itself fails with SQLITE_CONSTRAINT_FOREIGNKEY.
        await ExecuteRawNonQueryAsync(ctx.Connection, "PRAGMA defer_foreign_keys = ON;", ctx.Transaction);
        await harness.Executor.ExecuteNonQueryAsync(
            ctx,
            "InsertDeferredFkViolation",
            "INSERT INTO workspace_operations_log " +
            "(operation_uuid, company_id, target_company_id, operation_type, state, staging_rel_path, destination_archive_path, started_at, updated_at) " +
            "VALUES ($op, $missingCompany, $missingCompany, 'Backup', 'Staged', $staging, 'C:\\backups\\test.abak', $ts, $ts);",
            new Dictionary<string, object?>
            {
                ["$op"] = OperationUuid1,
                ["$missingCompany"] = CompanyId,
                ["$staging"] = $".staging/{OperationUuid1}",
                ["$ts"] = new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero)
            });

        PersistenceConstraintViolationException commitEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => uow.CommitAsync());
        Assert.Equal(ConstraintViolationKind.ForeignKey, commitEx.ViolationKind);

        // DEC-P101A-06 Option B: failed COMMIT immediately transitions to CommitUncertain (tainted, non-reusable).
        Assert.False(uow.HasActiveTransaction);
        Assert.True(uow.IsCompleted);
        Assert.Equal(UnitOfWorkTransactionOutcome.CommitUncertain, uow.LastTransactionOutcome);

        // Because a SQLite commit failure tainted the unit of work, sequential reuse must fail closed.
        await Assert.ThrowsAsync<InvalidOperationException>(() => uow.BeginImmediateAsync());
    }

    [Fact]
    public async Task UnitOfWorkAndReadOnlySession_DisposeAsync_PropagateLockReleaseFailure_WithoutSwallowingOrDoubleRelease()
    {
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();

        // Construct a WorkspaceMutexLock whose ReleaseMutex fails deterministically.
        WorkspaceMutexLock failingLock = new(
            harness.Options,
            releaseMutexAction: static _ => throw new InvalidOperationException("Simulated OS ReleaseMutex failure."));
        SqliteMigrationRunner runner = new(harness.Options, harness.ConnectionFactory, failingLock);
        SqliteUnitOfWorkFactory failingFactory = new(
            harness.Options,
            harness.ConnectionFactory,
            failingLock,
            runner,
            TimeSpan.FromMilliseconds(250));

        // 1. Write UoW disposal propagates WorkspaceLockUnavailableException and second DisposeAsync is idempotent.
        IUnitOfWork uow = await failingFactory.CreateRegistryUnitOfWorkAsync();
        await uow.BeginImmediateAsync();
        await uow.CommitAsync();

        WorkspaceLockUnavailableException uowDisposeEx = await Assert.ThrowsAsync<WorkspaceLockUnavailableException>(
            () => uow.DisposeAsync().AsTask());
        Assert.IsType<InvalidOperationException>(uowDisposeEx.InnerException);

        // Second DisposeAsync must be an idempotent no-op (zero double-release).
        await uow.DisposeAsync();

        // Recover abandoned OS mutex left by the terminated faulty owner thread using a healthy lock instance.
        await using (IWorkspaceLockHandle recoveryHandle = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.True(recoveryHandle.WasAbandoned);
        }

        // 2. Read-only session disposal also propagates WorkspaceLockUnavailableException cleanly and is idempotent.
        SqliteLockedReadOnlySession roSession = await failingFactory.OpenRegistryReadOnlySessionAsync();
        WorkspaceLockUnavailableException roDisposeEx = await Assert.ThrowsAsync<WorkspaceLockUnavailableException>(
            () => roSession.DisposeAsync().AsTask());
        Assert.IsType<InvalidOperationException>(roDisposeEx.InnerException);

        await roSession.DisposeAsync();

        // Cleanly recover abandoned OS mutex so harness disposal leaves no lingering kernel state.
        await using (IWorkspaceLockHandle recoveryHandle2 = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.True(recoveryHandle2.WasAbandoned);
        }
    }

    [Fact]
    public async Task UnitOfWorkFactory_CoordinatesWriteAndReadOnlySessionsWithWorkspaceLock_AndClosesConnectionBeforeLockRelease()
    {
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();
        await harness.MigrationRunner.MigrateCompanyAsync(CompanyId);

        // 1. Write UoW retains IWorkspaceLock across full lifetime (before Begin, after Commit, until DisposeAsync).
        await using (IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync())
        {
            await Assert.ThrowsAsync<WorkspaceLockUnavailableException>(
                () => harness.WorkspaceLock.AcquireAsync(TimeSpan.FromMilliseconds(100)));

            await uow.BeginImmediateAsync();
            await uow.CommitAsync();

            // Still locked until DisposeAsync closes connection and releases lock.
            await Assert.ThrowsAsync<WorkspaceLockUnavailableException>(
                () => harness.WorkspaceLock.AcquireAsync(TimeSpan.FromMilliseconds(100)));
        }

        // Lock is now immediately available.
        await using (IWorkspaceLockHandle probe = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(2)))
        {
            Assert.True(probe.IsHeld);
        }

        // 2. Read-only session retains IWorkspaceLock across full lifetime and closes its non-pooled SQLite file handle BEFORE releasing lock.
        await using (SqliteLockedReadOnlySession roSession = await harness.UnitOfWorkFactory.OpenCompanyReadOnlySessionAsync(CompanyId))
        {
            Assert.Equal(DatabaseKind.Company, roSession.DatabaseKind);
            Assert.Equal(CompanyId, roSession.CompanyId);

            long expectedCompanyVersion = MigrationScriptDefinition.LoadBuiltInManifest(DatabaseKind.Company).Count;
            long version = await harness.Executor.ExecuteScalarAsync<long>(
                roSession,
                "ReadCompanySchemaVersion",
                "SELECT MAX(version) FROM schema_migrations;");
            Assert.Equal(expectedCompanyVersion, version);

            await Assert.ThrowsAsync<WorkspaceLockUnavailableException>(
                () => harness.WorkspaceLock.AcquireAsync(TimeSpan.FromMilliseconds(100)));
        }

        // Immediately after roSession.DisposeAsync(), acquire lock, clear prior migration RW pools, and verify
        // zero open file handles block an exclusive file move/replace (simulating P9.4 restore).
        await using (IWorkspaceLockHandle restoreLock = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(2)))
        {
            Assert.True(restoreLock.IsHeld);
            string companyDbPath = harness.ConnectionFactory.GetCompanyDatabasePath(CompanyId);
            harness.ConnectionFactory.ClearPool(companyDbPath);

            await using FileStream exclusiveProbe = new(
                companyDbPath,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None);
            Assert.True(exclusiveProbe.Length > 0);
        }
    }

    [Fact]
    public async Task UnitOfWorkFactory_HeldWorkspaceLockOverloads_ValidateOwnership_PreserveCallerLock_AndEnforceAbandonedRecoveryBoundary()
    {
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();
        await harness.MigrationRunner.MigrateCompanyAsync(CompanyId);

        // 1. Valid caller-held lock succeeds for UoW and ReadOnlySession and is NOT disposed by them.
        await using (IWorkspaceLockHandle heldLock = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5)))
        {
            await using (IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync(heldLock))
            {
                await uow.BeginImmediateAsync();
                await uow.CommitAsync();
            }

            Assert.True(heldLock.IsHeld);
            Assert.True(harness.WorkspaceLock.OwnsActiveHandle(heldLock));

            await using (SqliteLockedReadOnlySession ro = await harness.UnitOfWorkFactory.OpenCompanyReadOnlySessionAsync(CompanyId, heldLock))
            {
                long expectedCompanyMigrationCount = MigrationScriptDefinition.LoadBuiltInManifest(DatabaseKind.Company).Count;
                long count = await harness.Executor.ExecuteScalarAsync<long>(ro, "ProbeCompany", "SELECT COUNT(*) FROM schema_migrations;");
                Assert.Equal(expectedCompanyMigrationCount, count);
            }

            Assert.True(heldLock.IsHeld);
            Assert.True(harness.WorkspaceLock.OwnsActiveHandle(heldLock));
        }

        // 2. Disposed lock handle is rejected.
        IWorkspaceLockHandle disposedHandle = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
        await disposedHandle.DisposeAsync();
        await Assert.ThrowsAsync<WorkspaceLockUnavailableException>(
            () => harness.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync(disposedHandle));
        await Assert.ThrowsAsync<WorkspaceLockUnavailableException>(
            () => harness.UnitOfWorkFactory.OpenRegistryReadOnlySessionAsync(disposedHandle));

        // 3. Foreign workspace lock handle (different workspace root) is rejected.
        using PersistenceTestHarness otherHarness = new();
        await using (IWorkspaceLockHandle foreignHandle = await otherHarness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5)))
        {
            await Assert.ThrowsAsync<WorkspaceLockUnavailableException>(
                () => harness.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync(foreignHandle));
            await Assert.ThrowsAsync<WorkspaceLockUnavailableException>(
                () => harness.UnitOfWorkFactory.OpenCompanyReadOnlySessionAsync(CompanyId, foreignHandle));
        }

        // 4. Abandoned OS mutex boundary:
        //    a) Standalone factory call rejects abandoned OS mutex without acknowledging recovery and releases the lock.
        using (CreateAbandonedWorkspaceMutex(harness.WorkspaceLock.MutexName))
        {
            await Assert.ThrowsAsync<WorkspaceLockUnavailableException>(
                () => harness.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync());
        }

        //    b) Standalone read-only session also rejects abandoned OS mutex without acknowledging recovery.
        using (CreateAbandonedWorkspaceMutex(harness.WorkspaceLock.MutexName))
        {
            await Assert.ThrowsAsync<WorkspaceLockUnavailableException>(
                () => harness.UnitOfWorkFactory.OpenRegistryReadOnlySessionAsync());
        }

        //    c) Caller-held abandoned handle rejected BEFORE AcknowledgeAbandonedRecovery, accepted AFTER.
        using (CreateAbandonedWorkspaceMutex(harness.WorkspaceLock.MutexName))
        await using (IWorkspaceLockHandle abandonedHandle = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.True(abandonedHandle.WasAbandoned);
            Assert.False(abandonedHandle.IsAbandonedRecoveryCompleted);

            await Assert.ThrowsAsync<WorkspaceLockUnavailableException>(
                () => harness.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync(abandonedHandle));
            await Assert.ThrowsAsync<WorkspaceLockUnavailableException>(
                () => harness.UnitOfWorkFactory.OpenRegistryReadOnlySessionAsync(abandonedHandle));

            // Simulate P9.4 crash-recovery completion acknowledging the abandoned lock.
            harness.WorkspaceLock.AcknowledgeAbandonedRecovery(abandonedHandle);
            Assert.True(abandonedHandle.IsAbandonedRecoveryCompleted);

            await using (IUnitOfWork postRecoveryUow = await harness.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync(abandonedHandle))
            {
                await postRecoveryUow.BeginImmediateAsync();
                await postRecoveryUow.CommitAsync();
            }

            await using (SqliteLockedReadOnlySession postRecoveryRo = await harness.UnitOfWorkFactory.OpenRegistryReadOnlySessionAsync(abandonedHandle))
            {
                long v = await harness.Executor.ExecuteScalarAsync<long>(postRecoveryRo, "PostRecoveryProbe", "SELECT MAX(version) FROM schema_migrations;");
                Assert.Equal(2L, v);
            }
        }
    }

    [Fact]
    public async Task UnitOfWorkFactory_EnforcesAllSevenSchemaReadinessCases_WithoutMutatingDatabasesOrLeakingLock()
    {
        // Case 1: Missing DB -> DatabaseNotReadyException, file not created, lock released.
        using (PersistenceTestHarness h1 = new())
        {
            DatabaseNotReadyException ex1 = await Assert.ThrowsAsync<DatabaseNotReadyException>(
                () => h1.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync());
            Assert.Equal(0, ex1.CurrentSchemaVersion);
            Assert.Equal(2, ex1.ExpectedSchemaVersion);
            Assert.False(File.Exists(h1.ConnectionFactory.RegistryDatabasePath));
            await AssertLockImmediatelyAcquirableAsync(h1.WorkspaceLock);

            await Assert.ThrowsAsync<DatabaseNotReadyException>(
                () => h1.UnitOfWorkFactory.OpenCompanyReadOnlySessionAsync(CompanyId));
            Assert.False(File.Exists(h1.ConnectionFactory.GetCompanyDatabasePath(CompanyId)));
            await AssertLockImmediatelyAcquirableAsync(h1.WorkspaceLock);

            // Invalid companyId fails closed with UnsafeWorkspacePathException.
            await Assert.ThrowsAsync<UnsafeWorkspacePathException>(
                () => h1.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync("../escape"));
            await AssertLockImmediatelyAcquirableAsync(h1.WorkspaceLock);
        }

        // Case 2: Empty 0-object DB -> DatabaseNotReadyException, lock released.
        using (PersistenceTestHarness h2 = new())
        {
            await CreateEmptyDatabaseFileAsync(h2.ConnectionFactory.RegistryDatabasePath);

            DatabaseNotReadyException ex2 = await Assert.ThrowsAsync<DatabaseNotReadyException>(
                () => h2.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync());
            Assert.Equal(0, ex2.CurrentSchemaVersion);
            await AssertLockImmediatelyAcquirableAsync(h2.WorkspaceLock);
        }

        // Case 3: Unversioned DB containing application objects without schema_migrations -> MigrationHistoryInvalidException.
        using (PersistenceTestHarness h3 = new())
        {
            await CreateRawDatabaseAsync(
                h3.ConnectionFactory.RegistryDatabasePath,
                "CREATE TABLE orphan_ledger (id INTEGER PRIMARY KEY);");

            await Assert.ThrowsAsync<MigrationHistoryInvalidException>(
                () => h3.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync());
            await AssertLockImmediatelyAcquirableAsync(h3.WorkspaceLock);
        }

        // Case 4: Pending migrations (v2 DB opened against a 3-version manifest) -> DatabaseNotReadyException, NO auto-migration.
        using (PersistenceTestHarness h4 = new())
        {
            await h4.MigrationRunner.MigrateRegistryAsync();

            IReadOnlyList<MigrationScriptDefinition> builtIn = MigrationScriptDefinition.LoadBuiltInManifest(DatabaseKind.Registry);
            List<MigrationScriptDefinition> threeVersionManifest =
            [
                .. builtIn,
                new MigrationScriptDefinition(
                    DatabaseKind.Registry,
                    version: 3,
                    name: "0003_PendingRegistryMarker",
                    rawSql: "CREATE TABLE pending_v3_marker (id INTEGER PRIMARY KEY);")
            ];

            SqliteMigrationRunner v3Runner = new(
                h4.Options,
                h4.ConnectionFactory,
                h4.WorkspaceLock,
                registryManifest: threeVersionManifest,
                companyManifest: null,
                faultHook: null);
            SqliteUnitOfWorkFactory v3Factory = new(h4.Options, h4.ConnectionFactory, h4.WorkspaceLock, v3Runner);

            DatabaseNotReadyException ex4 = await Assert.ThrowsAsync<DatabaseNotReadyException>(
                () => v3Factory.CreateRegistryUnitOfWorkAsync());
            Assert.Equal(2, ex4.CurrentSchemaVersion);
            Assert.Equal(3, ex4.ExpectedSchemaVersion);
            await AssertLockImmediatelyAcquirableAsync(h4.WorkspaceLock);

            // Prove no auto-migration occurred: DB is still strictly at version 2.
            SchemaMigrationStatus status = await h4.MigrationRunner.InspectRegistrySchemaAsync();
            Assert.Equal(2, status.CurrentVersion);
        }

        // Case 5: Tampered migration history checksum -> MigrationChecksumMismatchException.
        using (PersistenceTestHarness h5 = new())
        {
            await h5.MigrationRunner.MigrateRegistryAsync();

            // Drop immutability trigger on a test-only DB to tamper checksum row directly.
            await using (SqliteConnection raw = new(new SqliteConnectionStringBuilder
            {
                DataSource = h5.ConnectionFactory.RegistryDatabasePath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false
            }.ToString()))
            {
                await raw.OpenAsync();
                await ExecuteRawNonQueryAsync(raw, "DROP TRIGGER trg_reg_schema_migrations_no_update;");
                await ExecuteRawNonQueryAsync(
                    raw,
                    "UPDATE schema_migrations SET sha256_checksum = 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa' WHERE version = 1;");
            }

            await Assert.ThrowsAsync<MigrationChecksumMismatchException>(
                () => h5.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync());
            await AssertLockImmediatelyAcquirableAsync(h5.WorkspaceLock);
        }

        // Case 6: Future schema version (v3 DB opened against 2-version manifest) -> IncompatibleSchemaVersionException.
        using (PersistenceTestHarness h6 = new())
        {
            IReadOnlyList<MigrationScriptDefinition> builtIn = MigrationScriptDefinition.LoadBuiltInManifest(DatabaseKind.Registry);
            List<MigrationScriptDefinition> threeVersionManifest =
            [
                .. builtIn,
                new MigrationScriptDefinition(
                    DatabaseKind.Registry,
                    version: 3,
                    name: "0003_FutureRegistryMarker",
                    rawSql: "CREATE TABLE future_v3_marker (id INTEGER PRIMARY KEY);")
            ];

            SqliteMigrationRunner v3Runner = new(
                h6.Options,
                h6.ConnectionFactory,
                h6.WorkspaceLock,
                registryManifest: threeVersionManifest,
                companyManifest: null,
                faultHook: null);
            await v3Runner.MigrateRegistryAsync();

            // Now inspect through the standard v2 factory -> IncompatibleSchemaVersionException.
            IncompatibleSchemaVersionException ex6 = await Assert.ThrowsAsync<IncompatibleSchemaVersionException>(
                () => h6.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync());
            Assert.Equal(3, ex6.DatabaseVersion);
            Assert.Equal(2, ex6.MaxSupportedVersion);
            await AssertLockImmediatelyAcquirableAsync(h6.WorkspaceLock);
        }

        // Case 7: Ready migrated DB -> succeeds for both UoW and ReadOnlySession.
        using (PersistenceTestHarness h7 = new())
        {
            await h7.MigrationRunner.MigrateCompanyAsync(CompanyId);

            await using (IUnitOfWork uow = await h7.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyId))
            {
                Assert.Equal(DatabaseKind.Company, uow.DatabaseKind);
                Assert.Equal(CompanyId, uow.CompanyId);
                await uow.BeginImmediateAsync();
                await uow.CommitAsync();
            }

            await using (SqliteLockedReadOnlySession ro = await h7.UnitOfWorkFactory.OpenCompanyReadOnlySessionAsync(CompanyId))
            {
                Assert.Equal(DatabaseKind.Company, ro.DatabaseKind);
                Assert.Equal(CompanyId, ro.CompanyId);
            }
        }
    }

    [Fact]
    public async Task SqliteCommandExecutor_RoundTripsDomainNumericAndTemporalTypes_AndRejectsProhibitedTypes()
    {
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateCompanyAsync(CompanyId);

        Money expectedMoney = Money.FromDecimal(99_999_999_999.9875m);
        Quantity expectedQty = Quantity.FromDecimal(12345.6789m);
        PercentageRate expectedRate = PercentageRate.FromPercent(18.2500m);
        DateOnly expectedDate = new(2026, 4, 15);
        DateTimeOffset expectedTimestamp = new(2026, 4, 15, 10, 30, 45, TimeSpan.FromHours(5.5));

        await using (IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyId))
        {
            ISqliteTransactionContext ctx = SqliteTransactionContextAccessor.GetRequiredContext(uow);

            // ExecuteNonQueryAsync requires active BEGIN IMMEDIATE transaction.
            await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Executor.ExecuteNonQueryAsync(
                ctx,
                "WriteWithoutTx",
                "INSERT INTO financial_years (label, start_date, end_date, status, is_default, created_at, updated_at) " +
                "VALUES ('FY', '2026-04-01', '2027-03-31', 'Open', 1, '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');"));

            await uow.BeginImmediateAsync();

            // Round-trip all canonical parameter types via SQLite SELECT echo & live company table writes.
            Money echoedMoney = await harness.Executor.ExecuteScalarAsync<Money>(
                ctx,
                "EchoMoney",
                "SELECT $m;",
                new Dictionary<string, object?> { ["$m"] = expectedMoney });
            Assert.Equal(expectedMoney, echoedMoney);

            Quantity echoedQty = await harness.Executor.ExecuteScalarAsync<Quantity>(
                ctx,
                "EchoQuantity",
                "SELECT $q;",
                new Dictionary<string, object?> { ["$q"] = expectedQty });
            Assert.Equal(expectedQty, echoedQty);

            PercentageRate echoedRate = await harness.Executor.ExecuteScalarAsync<PercentageRate>(
                ctx,
                "EchoRate",
                "SELECT $r;",
                new Dictionary<string, object?> { ["$r"] = expectedRate });
            Assert.Equal(expectedRate, echoedRate);

            DateOnly echoedDate = await harness.Executor.ExecuteScalarAsync<DateOnly>(
                ctx,
                "EchoDateOnly",
                "SELECT $d;",
                new Dictionary<string, object?> { ["$d"] = expectedDate });
            Assert.Equal(expectedDate, echoedDate);

            DateTimeOffset echoedTs = await harness.Executor.ExecuteScalarAsync<DateTimeOffset>(
                ctx,
                "EchoDateTimeOffset",
                "SELECT $ts;",
                new Dictionary<string, object?> { ["$ts"] = expectedTimestamp });
            Assert.Equal(expectedTimestamp.ToUniversalTime(), echoedTs);
            Assert.Equal(TimeSpan.Zero, echoedTs.Offset);

            bool echoedTrue = await harness.Executor.ExecuteScalarAsync<bool>(
                ctx,
                "EchoBoolTrue",
                "SELECT $b;",
                new Dictionary<string, object?> { ["$b"] = true });
            Assert.True(echoedTrue);

            string? echoedNull = await harness.Executor.ExecuteScalarAsync<string>(
                ctx,
                "EchoNull",
                "SELECT $n;",
                new Dictionary<string, object?> { ["$n"] = null });
            Assert.Null(echoedNull);

            // Insert a real financial_year row using typed DateOnly, bool, DateTimeOffset parameters.
            int affected = await harness.Executor.ExecuteNonQueryAsync(
                ctx,
                "InsertFinancialYear",
                "INSERT INTO financial_years (label, start_date, end_date, status, is_default, created_at, updated_at) " +
                "VALUES ($label, $start, $end, 'Open', $isDefault, $created, $updated);",
                new Dictionary<string, object?>
                {
                    ["$label"] = "FY 2026-27",
                    ["$start"] = new DateOnly(2026, 4, 1),
                    ["$end"] = new DateOnly(2027, 3, 31),
                    ["$isDefault"] = true,
                    ["$created"] = expectedTimestamp,
                    ["$updated"] = expectedTimestamp
                });
            Assert.Equal(1, affected);

            // Prohibited parameter types: float, double, raw decimal.
            await Assert.ThrowsAsync<ArgumentException>(() => harness.Executor.ExecuteScalarAsync<long>(
                ctx,
                "RejectFloat",
                "SELECT $v;",
                new Dictionary<string, object?> { ["$v"] = 12.5f }));

            await Assert.ThrowsAsync<ArgumentException>(() => harness.Executor.ExecuteScalarAsync<long>(
                ctx,
                "RejectDouble",
                "SELECT $v;",
                new Dictionary<string, object?> { ["$v"] = 12.5d }));

            await Assert.ThrowsAsync<ArgumentException>(() => harness.Executor.ExecuteScalarAsync<long>(
                ctx,
                "RejectRawDecimal",
                "SELECT $v;",
                new Dictionary<string, object?> { ["$v"] = 12.5m }));

            // Invalid parameter names rejected.
            await Assert.ThrowsAsync<ArgumentException>(() => harness.Executor.ExecuteScalarAsync<long>(
                ctx,
                "RejectInvalidParamName",
                "SELECT 1;",
                new Dictionary<string, object?> { ["missing_prefix"] = 1L }));

            await uow.CommitAsync();
        }

        // Verify ExecuteQueryAsync on SqliteLockedReadOnlySession.
        await using SqliteLockedReadOnlySession ro = await harness.UnitOfWorkFactory.OpenCompanyReadOnlySessionAsync(CompanyId);
        IReadOnlyList<(string Label, DateOnly Start, bool IsDefault)> years = await harness.Executor.ExecuteQueryAsync(
            ro,
            "SelectFinancialYears",
            "SELECT label, start_date, is_default FROM financial_years ORDER BY financial_year_id;",
            static reader => (
                reader.GetString(0),
                DateOnly.ParseExact(reader.GetString(1), "yyyy-MM-dd", CultureInfo.InvariantCulture),
                reader.GetInt64(2) != 0L));

        Assert.Single(years);
        Assert.Equal(("FY 2026-27", new DateOnly(2026, 4, 1), true), years[0]);
    }

    [Fact]
    public async Task SqliteExceptionTranslator_TranslatesLiveConstraintsAndCanonicalTriggers_AndSanitizesUnknownTriggersAndAbort()
    {
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();
        await harness.MigrationRunner.MigrateCompanyAsync(CompanyId);

        // 1. Live Registry constraints: CHECK, NOT NULL, UNIQUE, FOREIGN KEY, and canonical 1811 triggers.
        await using (IUnitOfWork regUow = await harness.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync())
        {
            ISqliteTransactionContext ctx = SqliteTransactionContextAccessor.GetRequiredContext(regUow);
            await regUow.BeginImmediateAsync();

            // NOT NULL violation
            PersistenceConstraintViolationException notNullEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => harness.Executor.ExecuteNonQueryAsync(
                    ctx,
                    "TriggerNotNull",
                    "INSERT INTO companies (company_id, company_name, database_path, provisioning_state, is_active, created_at, updated_at) " +
                    "VALUES ($id, NULL, $path, 'Provisioning', 0, $ts, $ts);",
                    new Dictionary<string, object?>
                    {
                        ["$id"] = CompanyId,
                        ["$path"] = $"Companies/{CompanyId}/company.db",
                        ["$ts"] = "2026-04-01T00:00:00Z"
                    }));
            Assert.Equal(ConstraintViolationKind.NotNull, notNullEx.ViolationKind);
            Assert.Null(notNullEx.TriggerCode);
            Assert.Null(notNullEx.InnerException);

            // CHECK violation (uppercase UUID violates DB-01 CHECK)
            PersistenceConstraintViolationException checkEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => harness.Executor.ExecuteNonQueryAsync(
                    ctx,
                    "TriggerCheck",
                    "INSERT INTO companies (company_id, company_name, database_path, provisioning_state, is_active, created_at, updated_at) " +
                    "VALUES ('3FA85F64-5717-4562-B3FC-2C963F66AFA6', 'Bad', 'Companies/3FA85F64-5717-4562-B3FC-2C963F66AFA6/company.db', 'Provisioning', 0, '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');"));
            Assert.Equal(ConstraintViolationKind.Check, checkEx.ViolationKind);
            Assert.Null(checkEx.TriggerCode);

            // Insert valid company via Path 2A (Provisioning -> Ready), then violate UNIQUE / PRIMARY KEY
            await harness.Executor.ExecuteNonQueryAsync(
                ctx,
                "InsertValidCompany",
                "INSERT INTO companies (company_id, company_name, database_path, provisioning_state, is_active, created_at, updated_at) " +
                "VALUES ($id, 'Valid Co', $path, 'Provisioning', 0, '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');",
                new Dictionary<string, object?>
                {
                    ["$id"] = CompanyId,
                    ["$path"] = $"Companies/{CompanyId}/company.db"
                });
            await harness.Executor.ExecuteNonQueryAsync(
                ctx,
                "ActivateValidCompany",
                "UPDATE companies SET provisioning_state = 'Ready', is_active = 1, updated_at = '2026-04-01T00:00:01Z' WHERE company_id = $id;",
                new Dictionary<string, object?>
                {
                    ["$id"] = CompanyId
                });

            PersistenceConstraintViolationException uniqueEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => harness.Executor.ExecuteNonQueryAsync(
                    ctx,
                    "TriggerUnique",
                    "INSERT INTO companies (company_id, company_name, database_path, provisioning_state, is_active, created_at, updated_at) " +
                    "VALUES ($id, 'Dup Co', $path, 'Provisioning', 0, '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');",
                    new Dictionary<string, object?>
                    {
                        ["$id"] = CompanyId,
                        ["$path"] = $"Companies/{CompanyId}/company.db"
                    }));
            Assert.Equal(ConstraintViolationKind.Unique, uniqueEx.ViolationKind);
            Assert.Null(uniqueEx.TriggerCode);

            // FOREIGN KEY violation
            PersistenceConstraintViolationException fkEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => harness.Executor.ExecuteNonQueryAsync(
                    ctx,
                    "TriggerForeignKey",
                    "INSERT INTO workspace_operations_log " +
                    "(operation_uuid, company_id, target_company_id, operation_type, state, staging_rel_path, destination_archive_path, started_at, updated_at) " +
                    "VALUES ($op, $missingCompany, $missingCompany, 'Backup', 'Staged', $staging, 'C:\\backups\\test.abak', '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');",
                    new Dictionary<string, object?>
                    {
                        ["$op"] = OperationUuid1,
                        ["$missingCompany"] = CompanyId2,
                        ["$staging"] = $".staging/{OperationUuid1}"
                    }));
            Assert.Equal(ConstraintViolationKind.ForeignKey, fkEx.ViolationKind);
            Assert.Null(fkEx.TriggerCode);

            // Canonical 1811 trigger: MIGRATION_IMMUTABLE
            PersistenceConstraintViolationException migTrigEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => harness.Executor.ExecuteNonQueryAsync(
                    ctx,
                    "TriggerMigrationImmutable",
                    "UPDATE schema_migrations SET name = 'tampered' WHERE version = 1;"));
            Assert.Equal(ConstraintViolationKind.TriggerAbort, migTrigEx.ViolationKind);
            Assert.Equal("MIGRATION_IMMUTABLE", migTrigEx.TriggerCode);
            Assert.Equal(1811, migTrigEx.SqliteExtendedErrorCode);

            // Canonical 1811 trigger: WOP_INSERT_STAGED_ONLY
            PersistenceConstraintViolationException wopTrigEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => harness.Executor.ExecuteNonQueryAsync(
                    ctx,
                    "TriggerWopStagedOnly",
                    "INSERT INTO workspace_operations_log " +
                    "(operation_uuid, company_id, target_company_id, operation_type, state, staging_rel_path, destination_archive_path, started_at, updated_at) " +
                    "VALUES ($op, $companyId, $companyId, 'Backup', 'Completed', $staging, 'C:\\backups\\test.abak', '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');",
                    new Dictionary<string, object?>
                    {
                        ["$op"] = OperationUuid1,
                        ["$companyId"] = CompanyId,
                        ["$staging"] = $".staging/{OperationUuid1}"
                    }));
            Assert.Equal(ConstraintViolationKind.TriggerAbort, wopTrigEx.ViolationKind);
            Assert.Equal("WOP_INSERT_STAGED_ONLY", wopTrigEx.TriggerCode);

            await regUow.CommitAsync();
        }

        // 2. Live Company canonical 1811 triggers: FY_LOCKED, AUDIT_IMMUTABLE, and unlisted trigger sanitization.
        await using (IUnitOfWork cmpUow = await harness.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyId))
        {
            ISqliteTransactionContext ctx = SqliteTransactionContextAccessor.GetRequiredContext(cmpUow);
            await cmpUow.BeginImmediateAsync();

            await harness.Executor.ExecuteNonQueryAsync(
                ctx,
                "SeedLockedFy",
                "INSERT INTO financial_years (financial_year_id, label, start_date, end_date, status, is_default, created_at, updated_at) " +
                "VALUES (1, 'FY 2026-27', '2026-04-01', '2027-03-31', 'Locked', 1, '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');");

            PersistenceConstraintViolationException fyLockedEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => harness.Executor.ExecuteNonQueryAsync(
                    ctx,
                    "TriggerFyLocked",
                    "INSERT INTO vouchers (financial_year_id, voucher_type, voucher_number, voucher_date, status, created_at, updated_at) " +
                    "VALUES (1, 'Sale', 'INV-001', '2026-04-10', 'Draft', '2026-04-10T00:00:00Z', '2026-04-10T00:00:00Z');"));
            Assert.Equal(ConstraintViolationKind.TriggerAbort, fyLockedEx.ViolationKind);
            Assert.Equal("FY_LOCKED", fyLockedEx.TriggerCode);

            // Unknown/unlisted 1811 trigger must return TriggerAbort with TriggerCode == null and zero raw text/PII leak.
            await ExecuteRawNonQueryAsync(
                ctx.Connection,
                "CREATE TEMP TRIGGER trg_test_unlisted_secret BEFORE INSERT ON audit_logs BEGIN " +
                "SELECT RAISE(ABORT, 'UNLISTED_SECRET: PAN=ABCDE1234F GSTIN=27ABCDE1234F1Z5'); END;",
                ctx.Transaction);

            PersistenceConstraintViolationException unknownTrigEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => harness.Executor.ExecuteNonQueryAsync(
                    ctx,
                    "TriggerUnlistedSecret",
                    "INSERT INTO audit_logs (entity_type, entity_id, operation, occurred_at) VALUES ('Test', '1', 'Create', '2026-04-01T00:00:00Z');"));
            Assert.Equal(ConstraintViolationKind.TriggerAbort, unknownTrigEx.ViolationKind);
            Assert.Null(unknownTrigEx.TriggerCode);
            Assert.Null(unknownTrigEx.InnerException);
            Assert.DoesNotContain("UNLISTED_SECRET", unknownTrigEx.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("ABCDE1234F", unknownTrigEx.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("ABCDE1234F", unknownTrigEx.ToString(), StringComparison.Ordinal);

            await cmpUow.RollbackAsync();
        }

        // 3. Generic SQLITE_ABORT (error code 4) must NOT be classified as TriggerAbort.
        SqliteException genericAbort = new("SQLite Error 4: 'FY_LOCKED: query aborted by user'.", errorCode: 4, extendedErrorCode: 4);
        PersistenceException translatedAbort = SqliteExceptionTranslator.Translate(genericAbort, DatabaseKind.Company, "AbortProbe");
        Assert.Equal(typeof(PersistenceException), translatedAbort.GetType());
        Assert.IsNotType<PersistenceConstraintViolationException>(translatedAbort);
        Assert.Equal(4, translatedAbort.SqliteErrorCode);
        Assert.Null(translatedAbort.InnerException);
        Assert.DoesNotContain("FY_LOCKED", translatedAbort.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SqliteExceptionTranslator_CanonicalTriggerCodes_MatchesAuthoritativeSchemaDocumentsExactly()
    {
        string repoRoot = LocateRepositoryRoot();
        string registrySql = File.ReadAllText(Path.Combine(repoRoot, "docs", "database", "registry-schema.sql"), Encoding.UTF8);
        string companySql = File.ReadAllText(Path.Combine(repoRoot, "docs", "database", "company-schema.sql"), Encoding.UTF8);

        HashSet<string> extractedCodes = new(StringComparer.Ordinal);
        foreach (Match match in RaiseAbortCodeRegex().Matches(registrySql))
        {
            extractedCodes.Add(match.Groups[1].Value);
        }

        foreach (Match match in RaiseAbortCodeRegex().Matches(companySql))
        {
            extractedCodes.Add(match.Groups[1].Value);
        }

        Assert.Equal(47, extractedCodes.Count);
        Assert.Equal(47, SqliteExceptionTranslator.CanonicalTriggerCodes.Count);
        Assert.True(
            SqliteExceptionTranslator.CanonicalTriggerCodes.SetEquals(extractedCodes),
            $"CanonicalTriggerCodes drifted from authoritative SQL schemas. " +
            $"Missing: [{string.Join(", ", extractedCodes.Except(SqliteExceptionTranslator.CanonicalTriggerCodes))}]; " +
            $"Extra: [{string.Join(", ", SqliteExceptionTranslator.CanonicalTriggerCodes.Except(extractedCodes))}].");

        // Also verify all 6 trigger codes declared in built-in Registry migration 0002_CompanyProvisioningState.sql
        // are represented in the canonical allowlist.
        MigrationScriptDefinition registryMigration0002 = Assert.Single(
            MigrationScriptDefinition.LoadBuiltInManifest(DatabaseKind.Registry),
            static m => m.Version == 2 && string.Equals(m.Name, "0002_CompanyProvisioningState", StringComparison.Ordinal));

        HashSet<string> migration0002Codes = new(StringComparer.Ordinal);
        foreach (Match match in RaiseAbortCodeRegex().Matches(registryMigration0002.NormalizedSql))
        {
            migration0002Codes.Add(match.Groups[1].Value);
        }

        Assert.Equal(6, migration0002Codes.Count);
        Assert.True(
            migration0002Codes.IsSubsetOf(SqliteExceptionTranslator.CanonicalTriggerCodes),
            $"Built-in Registry migration 0002 trigger codes missing from CanonicalTriggerCodes: " +
            $"[{string.Join(", ", migration0002Codes.Except(SqliteExceptionTranslator.CanonicalTriggerCodes))}].");
    }

    [Fact]
    public async Task SqliteExceptionTranslator_TranslatesAllSixRegistryV2ProvisioningTriggerCodes_WithSanitizedMetadata()
    {
        const string provCompanyId = "11111111-1111-4111-8111-111111111111";
        const string readyCompanyId = "22222222-2222-4222-8222-222222222222";
        const string directReadyCompanyId = "33333333-3333-4333-8333-333333333333";
        const string invalidProvCompanyId = "44444444-4444-4444-8444-444444444444";
        const string blockedBackupOpUuid = "55555555-5555-4555-8555-555555555555";
        const string sentinelPayload = "SENSITIVE_TRIGGER_PROBE_PAN_ABCDE1234F";

        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();

        await using IUnitOfWork regUow = await harness.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync();
        ISqliteTransactionContext ctx = SqliteTransactionContextAccessor.GetRequiredContext(regUow);
        await regUow.BeginImmediateAsync();

        // Seed two valid baseline rows via Path 2A so every probe passes CHECK/UNIQUE/FK and reaches its target trigger:
        // 1. provCompanyId remains in Provisioning (is_active = 0, last_opened_at IS NULL).
        await harness.Executor.ExecuteNonQueryAsync(
            ctx,
            "SeedBaselineProvisioningCompany",
            "INSERT INTO companies (company_id, company_name, database_path, provisioning_state, is_active, last_opened_at, created_at, updated_at) " +
            "VALUES ($id, 'Baseline Provisioning Co', $path, 'Provisioning', 0, NULL, '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');",
            new Dictionary<string, object?>
            {
                ["$id"] = provCompanyId,
                ["$path"] = $"Companies/{provCompanyId}/company.db"
            });

        // 2. readyCompanyId transitions cleanly Provisioning -> Ready (is_active = 1, last_opened_at IS NULL).
        await harness.Executor.ExecuteNonQueryAsync(
            ctx,
            "SeedBaselineReadyCompanyInsert",
            "INSERT INTO companies (company_id, company_name, database_path, provisioning_state, is_active, last_opened_at, created_at, updated_at) " +
            "VALUES ($id, 'Baseline Ready Co', $path, 'Provisioning', 0, NULL, '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');",
            new Dictionary<string, object?>
            {
                ["$id"] = readyCompanyId,
                ["$path"] = $"Companies/{readyCompanyId}/company.db"
            });
        await harness.Executor.ExecuteNonQueryAsync(
            ctx,
            "SeedBaselineReadyCompanyActivate",
            "UPDATE companies SET provisioning_state = 'Ready', is_active = 1, updated_at = '2026-04-01T00:00:01Z' WHERE company_id = $id;",
            new Dictionary<string, object?>
            {
                ["$id"] = readyCompanyId
            });

        static void AssertSanitizedRegistryV2TriggerException(
            PersistenceConstraintViolationException ex,
            string expectedTriggerCode,
            string forbiddenRawDetailFragment)
        {
            Assert.Equal(ConstraintViolationKind.TriggerAbort, ex.ViolationKind);
            Assert.Equal(19, ex.SqliteErrorCode);
            Assert.Equal(1811, ex.SqliteExtendedErrorCode);
            Assert.Equal(expectedTriggerCode, ex.TriggerCode);
            Assert.Null(ex.InnerException);
            Assert.Contains(expectedTriggerCode, ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(forbiddenRawDetailFragment, ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(sentinelPayload, ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(sentinelPayload, ex.ToString(), StringComparison.Ordinal);
        }

        // 1. COMPANY_PROVISIONING_INVALID_INSERT (Provisioning row with is_active = 1)
        PersistenceConstraintViolationException invalidInsertEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => harness.Executor.ExecuteNonQueryAsync(
                ctx,
                "TriggerCompanyProvisioningInvalidInsert",
                "INSERT INTO companies (company_id, company_name, database_path, provisioning_state, is_active, last_opened_at, created_at, updated_at) " +
                "VALUES ($id, $name, $path, 'Provisioning', 1, NULL, '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');",
                new Dictionary<string, object?>
                {
                    ["$id"] = invalidProvCompanyId,
                    ["$name"] = sentinelPayload,
                    ["$path"] = $"Companies/{invalidProvCompanyId}/company.db"
                }));
        AssertSanitizedRegistryV2TriggerException(
            invalidInsertEx,
            "COMPANY_PROVISIONING_INVALID_INSERT",
            "Provisioning company rows must have");

        // 2. COMPANY_DIRECT_READY_INSERT_FORBIDDEN (Ready row without active Restore in TargetReplaced)
        PersistenceConstraintViolationException directReadyEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => harness.Executor.ExecuteNonQueryAsync(
                ctx,
                "TriggerCompanyDirectReadyInsertForbidden",
                "INSERT INTO companies (company_id, company_name, database_path, provisioning_state, is_active, last_opened_at, created_at, updated_at) " +
                "VALUES ($id, $name, $path, 'Ready', 1, NULL, '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');",
                new Dictionary<string, object?>
                {
                    ["$id"] = directReadyCompanyId,
                    ["$name"] = sentinelPayload,
                    ["$path"] = $"Companies/{directReadyCompanyId}/company.db"
                }));
        AssertSanitizedRegistryV2TriggerException(
            directReadyEx,
            "COMPANY_DIRECT_READY_INSERT_FORBIDDEN",
            "Direct Ready company insert is permitted");

        // 3. COMPANY_PROVISIONING_STATE_IMMUTABLE (Ready -> Provisioning revert)
        PersistenceConstraintViolationException stateImmutableEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => harness.Executor.ExecuteNonQueryAsync(
                ctx,
                "TriggerCompanyProvisioningStateImmutable",
                "UPDATE companies SET provisioning_state = 'Provisioning', is_active = 0, updated_at = '2026-04-01T00:00:02Z' WHERE company_id = $id;",
                new Dictionary<string, object?>
                {
                    ["$id"] = readyCompanyId
                }));
        AssertSanitizedRegistryV2TriggerException(
            stateImmutableEx,
            "COMPANY_PROVISIONING_STATE_IMMUTABLE",
            "Ready companies cannot revert");

        // 4. COMPANY_PROVISIONING_INPLACE_UPDATE_FORBIDDEN (Provisioning -> Provisioning mutation)
        PersistenceConstraintViolationException inPlaceUpdateEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => harness.Executor.ExecuteNonQueryAsync(
                ctx,
                "TriggerCompanyProvisioningInPlaceUpdateForbidden",
                "UPDATE companies SET company_name = $name, updated_at = '2026-04-01T00:00:02Z' WHERE company_id = $id;",
                new Dictionary<string, object?>
                {
                    ["$id"] = provCompanyId,
                    ["$name"] = sentinelPayload
                }));
        AssertSanitizedRegistryV2TriggerException(
            inPlaceUpdateEx,
            "COMPANY_PROVISIONING_INPLACE_UPDATE_FORBIDDEN",
            "cannot be updated in place");

        // 5. COMPANY_PROVISIONING_INVALID_ACTIVATION (Provisioning -> Ready with is_active = 0)
        PersistenceConstraintViolationException invalidActivationEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => harness.Executor.ExecuteNonQueryAsync(
                ctx,
                "TriggerCompanyProvisioningInvalidActivation",
                "UPDATE companies SET provisioning_state = 'Ready', is_active = 0, updated_at = '2026-04-01T00:00:02Z' WHERE company_id = $id;",
                new Dictionary<string, object?>
                {
                    ["$id"] = provCompanyId
                }));
        AssertSanitizedRegistryV2TriggerException(
            invalidActivationEx,
            "COMPANY_PROVISIONING_INVALID_ACTIVATION",
            "Provisioning -> Ready requires");

        // 6. COMPANY_PROVISIONING_OPERATION_FORBIDDEN (valid Staged Backup targeting a Provisioning company)
        PersistenceConstraintViolationException opForbiddenEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => harness.Executor.ExecuteNonQueryAsync(
                ctx,
                "TriggerCompanyProvisioningOperationForbidden",
                "INSERT INTO workspace_operations_log " +
                "(operation_uuid, company_id, target_company_id, operation_type, state, archive_sha256, staging_rel_path, pre_restore_rel_path, destination_archive_path, started_at, updated_at) " +
                "VALUES ($op, $companyId, $companyId, 'Backup', 'Staged', NULL, $staging, NULL, 'C:\\backups\\prov-blocked.abak', '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');",
                new Dictionary<string, object?>
                {
                    ["$op"] = blockedBackupOpUuid,
                    ["$companyId"] = provCompanyId,
                    ["$staging"] = $".staging/{blockedBackupOpUuid}"
                }));
        AssertSanitizedRegistryV2TriggerException(
            opForbiddenEx,
            "COMPANY_PROVISIONING_OPERATION_FORBIDDEN",
            "Backup and Restore operations cannot target");

        await regUow.RollbackAsync();
    }

    [Fact]
    public async Task PersistenceTelemetry_LogsSanitizedMetadataOnly_AndNeverLeaksSensitivePayloadsOrRawSql()
    {
        const string sensitivePan = "SENSITIVE_PAN_ABCDE1234F";
        const string sensitiveCustomer = "SENSITIVE_CUSTOMER_PAYLOAD_999";

        using InMemoryLoggerFactory loggerFactory = new();
        using PersistenceTestHarness harness = new(loggerFactory);
        await harness.MigrationRunner.MigrateRegistryAsync();

        await using (IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync())
        {
            ISqliteTransactionContext ctx = SqliteTransactionContextAccessor.GetRequiredContext(uow);
            await uow.BeginImmediateAsync();

            await harness.Executor.ExecuteNonQueryAsync(
                ctx,
                "InsertSanitizedTelemetryCompany",
                "INSERT INTO companies (company_id, company_name, database_path, provisioning_state, is_active, created_at, updated_at) " +
                "VALUES ($id, $name, $path, 'Provisioning', 0, '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');",
                new Dictionary<string, object?>
                {
                    ["$id"] = CompanyId,
                    ["$name"] = sensitiveCustomer,
                    ["$path"] = $"Companies/{CompanyId}/company.db"
                });

            // Trigger a UNIQUE constraint failure with another sensitive payload.
            await Assert.ThrowsAsync<PersistenceConstraintViolationException>(() => harness.Executor.ExecuteNonQueryAsync(
                ctx,
                "DuplicateSanitizedTelemetryCompany",
                "INSERT INTO companies (company_id, company_name, database_path, provisioning_state, is_active, created_at, updated_at) " +
                "VALUES ($id, $name, $path, 'Provisioning', 0, '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');",
                new Dictionary<string, object?>
                {
                    ["$id"] = CompanyId,
                    ["$name"] = sensitivePan,
                    ["$path"] = $"Companies/{CompanyId}/company.db"
                }));

            await uow.CommitAsync();
        }

        IReadOnlyList<string> logs = loggerFactory.Entries;
        Assert.NotEmpty(logs);
        Assert.Contains(logs, static entry => entry.Contains("InsertSanitizedTelemetryCompany", StringComparison.Ordinal));
        Assert.Contains(logs, static entry => entry.Contains("DuplicateSanitizedTelemetryCompany", StringComparison.Ordinal));

        foreach (string log in logs)
        {
            Assert.DoesNotContain(sensitivePan, log, StringComparison.Ordinal);
            Assert.DoesNotContain(sensitiveCustomer, log, StringComparison.Ordinal);
            Assert.DoesNotContain("INSERT INTO", log, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("VALUES (", log, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task SqliteConnectionFactory_OpenAndPragmaFailures_SimultaneousConnectionDisposeFailure_PreservesPrimaryExceptionAndSanitizesSqliteCleanup()
    {
        const string sentinelPii = "SECRET_INIT_CLEANUP_PAN_ABCDE1234F";
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();

        // 1. Single open/PRAGMA failure with healthy disposal rethrows exact original exception.
        InvalidOperationException rwSinglePrimary = new("Simulated RW post-open PRAGMA failure.");
        SqliteConnectionFactory rwSingleFactory = new(
            harness.Options,
            onAfterOpenAsync: (_, _) => Task.FromException(rwSinglePrimary),
            disposeConnectionOnFailureAsync: null);
        InvalidOperationException rwSingleThrown = await Assert.ThrowsAsync<InvalidOperationException>(
            () => rwSingleFactory.OpenExistingRegistryWriteConnectionAsync());
        Assert.Same(rwSinglePrimary, rwSingleThrown);

        // 2. RW open/PRAGMA failure + non-SQLite disposal failure -> AggregateException([primary, disposeFailure]).
        InvalidOperationException rwDualPrimary = new("Simulated RW init primary failure.");
        IOException rwDisposeFailure = new("Simulated RW connection disposal failure.");
        int rwDisposeCalls = 0;
        SqliteConnectionFactory rwDualFactory = new(
            harness.Options,
            onAfterOpenAsync: (_, _) => Task.FromException(rwDualPrimary),
            disposeConnectionOnFailureAsync: async conn =>
            {
                rwDisposeCalls++;
                await conn.DisposeAsync();
                throw rwDisposeFailure;
            });

        AggregateException rwAgg = await Assert.ThrowsAsync<AggregateException>(
            () => rwDualFactory.OpenExistingRegistryWriteConnectionAsync());
        Assert.Equal(1, rwDisposeCalls);
        Assert.Equal(2, rwAgg.InnerExceptions.Count);
        Assert.Same(rwDualPrimary, rwAgg.InnerExceptions[0]);
        Assert.Same(rwDisposeFailure, rwAgg.InnerExceptions[1]);

        // 3. Read-only open/PRAGMA failure + SqliteException disposal failure -> sanitizes SQLite cleanup exception.
        InvalidOperationException roPrimary = new("Simulated RO init primary failure.");
        SqliteConnectionFactory roSqliteCleanupFactory = new(
            harness.Options,
            onAfterOpenAsync: (_, _) => Task.FromException(roPrimary),
            disposeConnectionOnFailureAsync: async conn =>
            {
                await conn.DisposeAsync();
                throw new SqliteException($"SQLite Error 10: '{sentinelPii}'.", errorCode: 10, extendedErrorCode: 10);
            });

        AggregateException roAgg = await Assert.ThrowsAsync<AggregateException>(
            () => roSqliteCleanupFactory.OpenRegistryReadOnlyConnectionAsync());
        Assert.Equal(2, roAgg.InnerExceptions.Count);
        Assert.Same(roPrimary, roAgg.InnerExceptions[0]);
        PersistenceCorruptionException sanitizedCleanup = Assert.IsType<PersistenceCorruptionException>(roAgg.InnerExceptions[1]);
        Assert.Null(sanitizedCleanup.InnerException);
        Assert.Equal(DatabaseKind.Registry, sanitizedCleanup.DatabaseKind);
        Assert.DoesNotContain(sentinelPii, sanitizedCleanup.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(sentinelPii, roAgg.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnitOfWork_DisposeAsync_UnexpectedRollbackAndTransactionDisposeFailures_StillCloseConnectionAndReleaseLockInOrder()
    {
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();

        List<string> steps = [];
        IOException rollbackFailure = new("Simulated unexpected rollback failure during DisposeAsync.");
        InvalidOperationException txDisposeFailure = new("Simulated unexpected transaction dispose failure during DisposeAsync.");

        IWorkspaceLockHandle ownedLock = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
        UnitOfWorkCleanupHooks hooks = new(
            RollbackTransactionAsync: async (tx, ct) =>
            {
                steps.Add("Rollback");
                await tx.RollbackAsync(ct);
                throw rollbackFailure;
            },
            DisposeTransactionAsync: async tx =>
            {
                steps.Add("TransactionDispose");
                await tx.DisposeAsync();
                throw txDisposeFailure;
            },
            DisposeConnectionAsync: async conn =>
            {
                steps.Add("ConnectionDispose");
                Assert.True(ownedLock.IsHeld);
                await conn.DisposeAsync();
            });

        SqliteUnitOfWork uow = new(
            harness.ConnectionFactory,
            DatabaseKind.Registry,
            companyId: null,
            harness.WorkspaceLock,
            ownedLock,
            ownsLockHandle: true,
            cleanupHooks: hooks);

        await uow.BeginImmediateAsync();

        AggregateException agg = await Assert.ThrowsAsync<AggregateException>(() => uow.DisposeAsync().AsTask());
        Assert.Equal(["Rollback", "TransactionDispose", "ConnectionDispose"], steps);
        Assert.False(ownedLock.IsHeld);
        Assert.True(uow.IsCompleted);
        Assert.False(uow.HasActiveTransaction);
        Assert.Equal(2, agg.InnerExceptions.Count);
        Assert.Same(rollbackFailure, agg.InnerExceptions[0]);
        Assert.Same(txDisposeFailure, agg.InnerExceptions[1]);

        // Owned lock was released cleanly and is immediately acquirable.
        await AssertLockImmediatelyAcquirableAsync(harness.WorkspaceLock);

        // Second DisposeAsync is strictly idempotent (zero re-execution, zero double-release).
        await uow.DisposeAsync();
        Assert.Equal(3, steps.Count);
    }

    [Fact]
    public async Task UnitOfWork_DisposeAsync_SimultaneousRollbackConnectionAndLockReleaseFailures_PreservesAllInOrderAndReleasesLockOnce()
    {
        const string sentinelPii = "SECRET_UOW_CONN_DISPOSE_PAN_999";
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();

        List<string> steps = [];
        IOException rollbackFailure = new("Simulated rollback I/O failure.");
        using Mutex mutexKeepAlive = new(initiallyOwned: false, name: harness.WorkspaceLock.MutexName);
        WorkspaceMutexLock failingLock = new(
            harness.Options,
            releaseMutexAction: _ =>
            {
                steps.Add("LockRelease");
                throw new InvalidOperationException("Simulated OS mutex release failure.");
            });

        IWorkspaceLockHandle ownedLock = await failingLock.AcquireAsync(TimeSpan.FromSeconds(5));
        UnitOfWorkCleanupHooks hooks = new(
            RollbackTransactionAsync: async (tx, ct) =>
            {
                steps.Add("Rollback");
                await tx.RollbackAsync(ct);
                throw rollbackFailure;
            },
            DisposeTransactionAsync: async tx =>
            {
                steps.Add("TransactionDispose");
                await tx.DisposeAsync();
            },
            DisposeConnectionAsync: async conn =>
            {
                steps.Add("ConnectionDispose");
                Assert.True(ownedLock.IsHeld);
                await conn.DisposeAsync();
                throw new SqliteException($"SQLite Error 10: '{sentinelPii}'.", errorCode: 10, extendedErrorCode: 10);
            });

        SqliteUnitOfWork uow = new(
            harness.ConnectionFactory,
            DatabaseKind.Registry,
            companyId: null,
            failingLock,
            ownedLock,
            ownsLockHandle: true,
            cleanupHooks: hooks);

        await uow.BeginImmediateAsync();

        AggregateException agg = await Assert.ThrowsAsync<AggregateException>(() => uow.DisposeAsync().AsTask());
        Assert.Equal(["Rollback", "TransactionDispose", "ConnectionDispose", "LockRelease"], steps);
        Assert.Equal(3, agg.InnerExceptions.Count);
        Assert.Same(rollbackFailure, agg.InnerExceptions[0]);

        PersistenceCorruptionException sanitizedConnEx = Assert.IsType<PersistenceCorruptionException>(agg.InnerExceptions[1]);
        Assert.Null(sanitizedConnEx.InnerException);
        Assert.DoesNotContain(sentinelPii, sanitizedConnEx.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(sentinelPii, agg.ToString(), StringComparison.Ordinal);

        Assert.IsType<WorkspaceLockUnavailableException>(agg.InnerExceptions[2]);

        // Second DisposeAsync must be an idempotent no-op (zero double-release).
        await uow.DisposeAsync();
        Assert.Equal(4, steps.Count);

        // Cleanly recover abandoned OS mutex left by simulated release failure.
        await using (IWorkspaceLockHandle recovery = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.True(recovery.WasAbandoned);
        }
    }

    [Fact]
    public async Task UnitOfWork_RollbackAsync_RollbackFailure_WithUnexpectedTransactionAndConnectionDisposeFailures_PreservesTranslatedRollbackException()
    {
        const string sentinelRollbackPii = "SECRET_ROLLBACK_PII_111";
        const string sentinelConnPii = "SECRET_CONN_CORRUPT_PII_222";
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();

        int txDisposeCount = 0;
        int connDisposeCount = 0;
        InvalidOperationException txDisposeFailure = new("Simulated unexpected transaction dispose failure.");

        IWorkspaceLockHandle ownedLock = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
        UnitOfWorkCleanupHooks hooks = new(
            RollbackTransactionAsync: async (tx, ct) =>
            {
                await tx.RollbackAsync(ct);
                throw new SqliteException($"SQLite Error 10: '{sentinelRollbackPii}'.", errorCode: 10, extendedErrorCode: 10);
            },
            DisposeTransactionAsync: async tx =>
            {
                txDisposeCount++;
                await tx.DisposeAsync();
                throw txDisposeFailure;
            },
            DisposeConnectionAsync: async conn =>
            {
                connDisposeCount++;
                await conn.DisposeAsync();
                throw new SqliteException($"SQLite Error 11: '{sentinelConnPii}'.", errorCode: 11, extendedErrorCode: 11);
            });

        await using (SqliteUnitOfWork uow = new(
            harness.ConnectionFactory,
            DatabaseKind.Registry,
            companyId: null,
            harness.WorkspaceLock,
            ownedLock,
            ownsLockHandle: true,
            cleanupHooks: hooks))
        {
            await uow.BeginImmediateAsync();

            AggregateException agg = await Assert.ThrowsAsync<AggregateException>(() => uow.RollbackAsync());
            Assert.Equal(1, txDisposeCount);
            Assert.Equal(1, connDisposeCount);
            Assert.False(uow.HasActiveTransaction);
            Assert.True(uow.IsCompleted);
            Assert.Equal(3, agg.InnerExceptions.Count);

            PersistenceCorruptionException primaryRollback = Assert.IsType<PersistenceCorruptionException>(agg.InnerExceptions[0]);
            Assert.Equal("Rollback", primaryRollback.OperationName);
            Assert.Null(primaryRollback.InnerException);
            Assert.DoesNotContain(sentinelRollbackPii, primaryRollback.Message, StringComparison.Ordinal);

            Assert.Same(txDisposeFailure, agg.InnerExceptions[1]);

            PersistenceCorruptionException sanitizedConnCleanup = Assert.IsType<PersistenceCorruptionException>(agg.InnerExceptions[2]);
            Assert.Null(sanitizedConnCleanup.InnerException);
            Assert.DoesNotContain(sentinelConnPii, sanitizedConnCleanup.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(sentinelRollbackPii, agg.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(sentinelConnPii, agg.ToString(), StringComparison.Ordinal);

            // Tainted UoW rejects reuse.
            await Assert.ThrowsAsync<InvalidOperationException>(() => uow.BeginImmediateAsync());
        }

        // Owned lock was still released cleanly on DisposeAsync.
        await AssertLockImmediatelyAcquirableAsync(harness.WorkspaceLock);
    }

    [Fact]
    public async Task UnitOfWork_RollbackAsync_RollbackSucceeds_TransactionDisposeFails_DoesNotDoubleDisposeTransaction_StillClosesConnection()
    {
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();

        // Subcase A: Rollback succeeds, transaction disposal fails, connection disposal succeeds.
        int txDisposeCountA = 0;
        int connDisposeCountA = 0;
        InvalidOperationException txDisposeFailureA = new("Simulated post-rollback tx dispose failure A.");

        IWorkspaceLockHandle lockA = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
        await using (SqliteUnitOfWork uowA = new(
            harness.ConnectionFactory,
            DatabaseKind.Registry,
            companyId: null,
            harness.WorkspaceLock,
            lockA,
            ownsLockHandle: true,
            cleanupHooks: new UnitOfWorkCleanupHooks(
                DisposeTransactionAsync: async tx =>
                {
                    txDisposeCountA++;
                    await tx.DisposeAsync();
                    throw txDisposeFailureA;
                },
                DisposeConnectionAsync: async conn =>
                {
                    connDisposeCountA++;
                    await conn.DisposeAsync();
                })))
        {
            await uowA.BeginImmediateAsync();
            InvalidOperationException thrownA = await Assert.ThrowsAsync<InvalidOperationException>(() => uowA.RollbackAsync());
            Assert.Same(txDisposeFailureA, thrownA);
            Assert.Equal(1, txDisposeCountA);
            Assert.Equal(1, connDisposeCountA);
            Assert.False(uowA.HasActiveTransaction);
            Assert.True(uowA.IsCompleted);
            await Assert.ThrowsAsync<InvalidOperationException>(() => uowA.BeginImmediateAsync());
        }

        await AssertLockImmediatelyAcquirableAsync(harness.WorkspaceLock);

        // Subcase B: Rollback succeeds, transaction disposal fails, connection disposal ALSO fails -> NO double tx dispose!
        int txDisposeCountB = 0;
        int connDisposeCountB = 0;
        InvalidOperationException txDisposeFailureB = new("Simulated post-rollback tx dispose failure B.");
        IOException connDisposeFailureB = new("Simulated post-rollback connection dispose failure B.");

        IWorkspaceLockHandle lockB = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
        await using (SqliteUnitOfWork uowB = new(
            harness.ConnectionFactory,
            DatabaseKind.Registry,
            companyId: null,
            harness.WorkspaceLock,
            lockB,
            ownsLockHandle: true,
            cleanupHooks: new UnitOfWorkCleanupHooks(
                DisposeTransactionAsync: async tx =>
                {
                    txDisposeCountB++;
                    await tx.DisposeAsync();
                    throw txDisposeFailureB;
                },
                DisposeConnectionAsync: async conn =>
                {
                    connDisposeCountB++;
                    await conn.DisposeAsync();
                    throw connDisposeFailureB;
                })))
        {
            await uowB.BeginImmediateAsync();
            AggregateException aggB = await Assert.ThrowsAsync<AggregateException>(() => uowB.RollbackAsync());
            Assert.Equal(1, txDisposeCountB);
            Assert.Equal(1, connDisposeCountB);
            Assert.Equal(2, aggB.InnerExceptions.Count);
            Assert.Same(txDisposeFailureB, aggB.InnerExceptions[0]);
            Assert.Same(connDisposeFailureB, aggB.InnerExceptions[1]);
            await Assert.ThrowsAsync<InvalidOperationException>(() => uowB.BeginImmediateAsync());
        }

        await AssertLockImmediatelyAcquirableAsync(harness.WorkspaceLock);
    }

    [Fact]
    public async Task UnitOfWorkFactory_WriteCreationFailure_SimultaneousLockReleaseFailure_PreservesPrimaryReadinessException()
    {
        using PersistenceTestHarness harness = new();

        using Mutex mutexKeepAlive = new(initiallyOwned: false, name: harness.WorkspaceLock.MutexName);
        int releaseAttempts = 0;
        WorkspaceMutexLock failingLock = new(
            harness.Options,
            releaseMutexAction: _ =>
            {
                Interlocked.Increment(ref releaseAttempts);
                throw new InvalidOperationException("Simulated OS lock release failure on write creation cleanup.");
            });
        SqliteMigrationRunner runner = new(harness.Options, harness.ConnectionFactory, failingLock);
        SqliteUnitOfWorkFactory failingFactory = new(
            harness.Options,
            harness.ConnectionFactory,
            failingLock,
            runner,
            TimeSpan.FromSeconds(2));

        // 1. Registry write UoW creation fails (missing DB) + lock release fails.
        AggregateException regAgg = await Assert.ThrowsAsync<AggregateException>(
            () => failingFactory.CreateRegistryUnitOfWorkAsync());
        Assert.Equal(1, Volatile.Read(ref releaseAttempts));
        Assert.Equal(2, regAgg.InnerExceptions.Count);
        DatabaseNotReadyException regPrimary = Assert.IsType<DatabaseNotReadyException>(regAgg.InnerExceptions[0]);
        Assert.Equal(DatabaseKind.Registry, regPrimary.DatabaseKind);
        Assert.IsType<WorkspaceLockUnavailableException>(regAgg.InnerExceptions[1]);

        await using (IWorkspaceLockHandle recover1 = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.True(recover1.WasAbandoned);
        }

        // 2. Company write UoW creation fails (missing DB) + lock release fails.
        AggregateException cmpAgg = await Assert.ThrowsAsync<AggregateException>(
            () => failingFactory.CreateCompanyUnitOfWorkAsync(CompanyId));
        Assert.Equal(2, Volatile.Read(ref releaseAttempts));
        Assert.Equal(2, cmpAgg.InnerExceptions.Count);
        DatabaseNotReadyException cmpPrimary = Assert.IsType<DatabaseNotReadyException>(cmpAgg.InnerExceptions[0]);
        Assert.Equal(DatabaseKind.Company, cmpPrimary.DatabaseKind);
        Assert.IsType<WorkspaceLockUnavailableException>(cmpAgg.InnerExceptions[1]);

        await using (IWorkspaceLockHandle recover2 = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.True(recover2.WasAbandoned);
        }
    }

    [Fact]
    public async Task UnitOfWorkFactory_ReadOnlyCreationFailure_ConnectionDisposeFailure_StillReleasesOwnedLock_AndPreservesPrimaryException()
    {
        const string sentinelConnPii = "SECRET_FACTORY_RO_CLEANUP_PAN_777";
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();
        await harness.MigrationRunner.MigrateCompanyAsync(CompanyId);

        // Subcase A: Healthy lock, post-open primary failure + connection disposal throws -> owned lock STILL released!
        InvalidOperationException primaryRegFailure = new("Simulated post-open Registry RO session failure.");
        using ThrowingOnEventLoggerFactory throwingLoggerA = new(targetEventId: 2052, primaryRegFailure);
        SqliteUnitOfWorkFactory roFactoryA = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            harness.MigrationRunner,
            TimeSpan.FromSeconds(5),
            throwingLoggerA,
            disposeConnectionOnFailureAsync: async conn =>
            {
                await conn.DisposeAsync();
                throw new SqliteException($"SQLite Error 10: '{sentinelConnPii}'.", errorCode: 10, extendedErrorCode: 10);
            });

        AggregateException aggA = await Assert.ThrowsAsync<AggregateException>(
            () => roFactoryA.OpenRegistryReadOnlySessionAsync());
        Assert.Equal(2, aggA.InnerExceptions.Count);
        Assert.Same(primaryRegFailure, aggA.InnerExceptions[0]);
        PersistenceCorruptionException sanitizedConnA = Assert.IsType<PersistenceCorruptionException>(aggA.InnerExceptions[1]);
        Assert.Null(sanitizedConnA.InnerException);
        Assert.DoesNotContain(sentinelConnPii, sanitizedConnA.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(sentinelConnPii, aggA.ToString(), StringComparison.Ordinal);

        // Owned lock MUST have been released despite connection disposal failure.
        await AssertLockImmediatelyAcquirableAsync(harness.WorkspaceLock);

        // Subcase B: Faulty lock release + connection disposal throws on Company RO session -> exact order & all 3 preserved!
        List<string> steps = [];
        InvalidOperationException primaryCmpFailure = new("Simulated post-open Company RO session failure.");
        using ThrowingOnEventLoggerFactory throwingLoggerB = new(targetEventId: 2052, primaryCmpFailure);
        using Mutex mutexKeepAlive = new(initiallyOwned: false, name: harness.WorkspaceLock.MutexName);
        WorkspaceMutexLock failingLock = new(
            harness.Options,
            releaseMutexAction: _ =>
            {
                steps.Add("LockRelease");
                throw new InvalidOperationException("Simulated OS lock release failure on RO creation cleanup.");
            });
        SqliteMigrationRunner runnerB = new(harness.Options, harness.ConnectionFactory, failingLock);
        SqliteUnitOfWorkFactory roFactoryB = new(
            harness.Options,
            harness.ConnectionFactory,
            failingLock,
            runnerB,
            TimeSpan.FromSeconds(5),
            throwingLoggerB,
            disposeConnectionOnFailureAsync: async conn =>
            {
                steps.Add("ConnectionDispose");
                await conn.DisposeAsync();
                throw new SqliteException($"SQLite Error 10: '{sentinelConnPii}'.", errorCode: 10, extendedErrorCode: 10);
            });

        AggregateException aggB = await Assert.ThrowsAsync<AggregateException>(
            () => roFactoryB.OpenCompanyReadOnlySessionAsync(CompanyId));
        Assert.Equal(["ConnectionDispose", "LockRelease"], steps);
        Assert.Equal(3, aggB.InnerExceptions.Count);
        Assert.Same(primaryCmpFailure, aggB.InnerExceptions[0]);
        Assert.IsType<PersistenceCorruptionException>(aggB.InnerExceptions[1]);
        Assert.IsType<WorkspaceLockUnavailableException>(aggB.InnerExceptions[2]);

        await using (IWorkspaceLockHandle recover = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.True(recover.WasAbandoned);
        }
    }

    [Fact]
    public async Task UnitOfWorkFactory_HeldLockReadOnlyAndAbandonedLockCleanupFailures_PreservePrimaryAndEmitSanitizedTelemetryOnly()
    {
        const string sentinelRawExceptionSecret = "SENTINEL_RAW_MSG_SECRET_XYZ_98765";
        const string sentinelSqlText = "SELECT secret_column FROM secret_table";

        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();

        // 1. Held-lock read-only overload: post-open failure disposes connection WITHOUT disposing caller's lock,
        //    and preserves [primaryFailure, connDisposeFailure] while emitting sanitized telemetry only.
        InvalidOperationException heldPrimary = new($"{sentinelRawExceptionSecret} | {sentinelSqlText} | {harness.WorkspaceRoot}");
        IOException heldConnFailure = new($"ConnCleanup {sentinelRawExceptionSecret} | {harness.WorkspaceRoot}");
        using ThrowingOnEventLoggerFactory telemetryLogger = new(targetEventId: 2052, heldPrimary);

        int heldConnDisposeCount = 0;
        SqliteUnitOfWorkFactory heldRoFactory = new(
            harness.Options,
            harness.ConnectionFactory,
            harness.WorkspaceLock,
            harness.MigrationRunner,
            TimeSpan.FromSeconds(5),
            telemetryLogger,
            disposeConnectionOnFailureAsync: async conn =>
            {
                heldConnDisposeCount++;
                await conn.DisposeAsync();
                throw heldConnFailure;
            });

        await using (IWorkspaceLockHandle heldLock = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5)))
        {
            AggregateException heldAgg = await Assert.ThrowsAsync<AggregateException>(
                () => heldRoFactory.OpenRegistryReadOnlySessionAsync(heldLock));
            Assert.Equal(1, heldConnDisposeCount);
            Assert.Equal(2, heldAgg.InnerExceptions.Count);
            Assert.Same(heldPrimary, heldAgg.InnerExceptions[0]);
            Assert.Same(heldConnFailure, heldAgg.InnerExceptions[1]);

            // Caller's held lock MUST remain untouched and actively owned.
            Assert.True(heldLock.IsHeld);
            Assert.True(harness.WorkspaceLock.OwnsActiveHandle(heldLock));
        }

        // 2. Abandoned OS mutex detected in AcquireNonAbandonedLockAsync + simultaneous lock-release failure.
        using (CreateAbandonedWorkspaceMutex(harness.WorkspaceLock.MutexName))
        {
            WorkspaceMutexLock failingAbandonedLock = new(
                harness.Options,
                releaseMutexAction: _ => throw new InvalidOperationException($"LockReleaseFail {sentinelRawExceptionSecret}"));
            SqliteMigrationRunner runnerAbandoned = new(harness.Options, harness.ConnectionFactory, failingAbandonedLock);
            SqliteUnitOfWorkFactory abandonedFactory = new(
                harness.Options,
                harness.ConnectionFactory,
                failingAbandonedLock,
                runnerAbandoned,
                TimeSpan.FromSeconds(5),
                telemetryLogger);

            AggregateException abandonedAgg = await Assert.ThrowsAsync<AggregateException>(
                () => abandonedFactory.CreateRegistryUnitOfWorkAsync());
            Assert.Equal(2, abandonedAgg.InnerExceptions.Count);
            WorkspaceLockUnavailableException abandonedPrimary = Assert.IsType<WorkspaceLockUnavailableException>(abandonedAgg.InnerExceptions[0]);
            Assert.Contains("abandoned OS mutex", abandonedPrimary.Message, StringComparison.OrdinalIgnoreCase);
            Assert.IsType<WorkspaceLockUnavailableException>(abandonedAgg.InnerExceptions[1]);

            await using IWorkspaceLockHandle recover = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
            Assert.True(recover.WasAbandoned);
        }

        // 3. Also trigger UoW EventId 2005 cleanup warning with sentinel secret inside raw exception messages.
        await using (IWorkspaceLockHandle uowLock = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5)))
        {
            SqliteUnitOfWork uow = new(
                harness.ConnectionFactory,
                DatabaseKind.Registry,
                companyId: null,
                harness.WorkspaceLock,
                uowLock,
                ownsLockHandle: false,
                telemetryLogger.CreateLogger<SqliteUnitOfWork>(),
                new UnitOfWorkCleanupHooks(
                    RollbackTransactionAsync: async (tx, ct) =>
                    {
                        await tx.RollbackAsync(ct);
                        throw new IOException($"RollbackErr {sentinelRawExceptionSecret}");
                    },
                    DisposeConnectionAsync: async conn =>
                    {
                        await conn.DisposeAsync();
                        throw new IOException($"ConnErr {sentinelRawExceptionSecret} {harness.WorkspaceRoot}");
                    }));

            await uow.BeginImmediateAsync();
            await Assert.ThrowsAsync<AggregateException>(() => uow.DisposeAsync().AsTask());
        }

        // Verify sanitized cleanup warning events (2054 and 2005) were logged with ZERO sensitive leaks.
        IReadOnlyList<string> logs = telemetryLogger.Entries;
        Assert.Contains(logs, static entry => entry.Contains("[2054]", StringComparison.Ordinal));
        Assert.Contains(logs, static entry => entry.Contains("[2005]", StringComparison.Ordinal));

        foreach (string entry in logs)
        {
            Assert.DoesNotContain(sentinelRawExceptionSecret, entry, StringComparison.Ordinal);
            Assert.DoesNotContain(sentinelSqlText, entry, StringComparison.Ordinal);
            Assert.DoesNotContain(harness.WorkspaceRoot, entry, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("AggregateException", entry, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task P101A_T22_UnitOfWork_CommitUncertain_DisposeAsync_SkipsMechanismB_DisposesTxConnAndReleasesLockOnce()
    {
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();

        int mechBRollbackCount = 0;
        int txDisposeCount = 0;
        int connDisposeCount = 0;
        int observedSqlRollbacks = 0;

        IWorkspaceLockHandle ownedLock = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
        SqliteUnitOfWork uow = new(
            harness.ConnectionFactory,
            DatabaseKind.Registry,
            companyId: null,
            harness.WorkspaceLock,
            ownedLock,
            ownsLockHandle: true,
            cleanupHooks: new UnitOfWorkCleanupHooks(
                RollbackTransactionAsync: async (tx, ct) =>
                {
                    mechBRollbackCount++;
                    await tx.RollbackAsync(ct);
                },
                DisposeTransactionAsync: async tx =>
                {
                    txDisposeCount++;
                    await tx.DisposeAsync();
                },
                DisposeConnectionAsync: async conn =>
                {
                    connDisposeCount++;
                    Assert.True(ownedLock.IsHeld);
                    await conn.DisposeAsync();
                }));

        await uow.BeginImmediateAsync();
        AttachTransactionAuthorizer(uow.Connection, action =>
        {
            if (string.Equals(action, "ROLLBACK", StringComparison.OrdinalIgnoreCase))
            {
                observedSqlRollbacks++;
            }

            return SQLitePCL.raw.SQLITE_OK;
        });

        await TriggerDeferredFkCommitFailureAsync(harness, uow);

        Assert.Equal(UnitOfWorkTransactionOutcome.CommitUncertain, uow.LastTransactionOutcome);
        Assert.False(uow.HasActiveTransaction);
        Assert.True(uow.IsCompleted);

        await uow.DisposeAsync();

        // Mechanism B = 0; Mechanism C observed separately (provider cleanup = 1); tx/conn/lock = 1 each.
        Assert.Equal(0, mechBRollbackCount);
        Assert.Equal(1, observedSqlRollbacks);
        Assert.Equal(1, txDisposeCount);
        Assert.Equal(1, connDisposeCount);
        Assert.False(ownedLock.IsHeld);
        Assert.Equal(UnitOfWorkTransactionOutcome.CommitUncertain, uow.LastTransactionOutcome);
        Assert.Equal(PoolClearOutcome.PoolClearNotRequired, uow.LastPoolClearOutcome);

        // Idempotent second DisposeAsync performs 0 additional cleanup actions.
        await uow.DisposeAsync();
        Assert.Equal(0, mechBRollbackCount);
        Assert.Equal(1, txDisposeCount);
        Assert.Equal(1, connDisposeCount);

        await AssertLockImmediatelyAcquirableAsync(harness.WorkspaceLock);
    }

    [Fact]
    public async Task P101A_T23_UnitOfWork_CommitSucceeds_TxDisposeThrows_PreservesCommitted_ExactOnceDisposal_AndNoDoubleDispose()
    {
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();

        int mechBRollbackCount = 0;
        int txDisposeCount = 0;
        int connDisposeCount = 0;
        int observedSqlRollbacks = 0;
        List<string> steps = [];
        InvalidOperationException injectedDisposeError = new("Simulated post-COMMIT transaction disposal failure.");

        IWorkspaceLockHandle ownedLock = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
        SqliteUnitOfWork uow = new(
            harness.ConnectionFactory,
            DatabaseKind.Registry,
            companyId: null,
            harness.WorkspaceLock,
            ownedLock,
            ownsLockHandle: true,
            cleanupHooks: new UnitOfWorkCleanupHooks(
                RollbackTransactionAsync: async (tx, ct) =>
                {
                    mechBRollbackCount++;
                    steps.Add("MechBRollback");
                    await tx.RollbackAsync(ct);
                },
                DisposeTransactionAsync: async tx =>
                {
                    txDisposeCount++;
                    steps.Add("TxDispose");
                    await tx.DisposeAsync();
                    throw injectedDisposeError;
                },
                DisposeConnectionAsync: async conn =>
                {
                    connDisposeCount++;
                    steps.Add("ConnDispose");
                    Assert.True(ownedLock.IsHeld);
                    await conn.DisposeAsync();
                }));

        await uow.BeginImmediateAsync();
        AttachTransactionAuthorizer(uow.Connection, action =>
        {
            if (string.Equals(action, "ROLLBACK", StringComparison.OrdinalIgnoreCase))
            {
                observedSqlRollbacks++;
            }

            return SQLitePCL.raw.SQLITE_OK;
        });

        await harness.Executor.ExecuteNonQueryAsync(
            uow,
            "InsertCommittedRowT23",
            "INSERT INTO companies (company_id, company_name, database_path, provisioning_state, is_active, created_at, updated_at) " +
            "VALUES ($id, 'Committed Co T23', $path, 'Provisioning', 0, '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');",
            new Dictionary<string, object?>
            {
                ["$id"] = CompanyId,
                ["$path"] = $"Companies/{CompanyId}/company.db"
            });

        InvalidOperationException thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => uow.CommitAsync());
        Assert.Same(injectedDisposeError, thrown);

        // Rev 9 assertions 1-4 & 6-7: COMMIT succeeded, Committed preserved, tx disposed ONCE, _transaction detached!
        Assert.Equal(UnitOfWorkTransactionOutcome.Committed, uow.LastTransactionOutcome);
        Assert.Equal(1, txDisposeCount);
        Assert.Null(uow.Transaction);
        Assert.Equal(1, connDisposeCount);
        Assert.Equal(0, mechBRollbackCount);
        Assert.Equal(0, observedSqlRollbacks);
        Assert.Equal(["TxDispose", "ConnDispose"], steps);
        Assert.Equal(PoolClearOutcome.PoolClearNotRequired, uow.LastPoolClearOutcome);

        // Tainted UoW rejects reuse.
        await Assert.ThrowsAsync<InvalidOperationException>(() => uow.BeginImmediateAsync());

        // Rev 9 assertions 5, 8, 9: Subsequent DisposeAsync performs 0 second tx/conn disposals, preserves Committed, releases lock once.
        await uow.DisposeAsync();
        Assert.Equal(1, txDisposeCount);
        Assert.Equal(1, connDisposeCount);
        Assert.Equal(0, mechBRollbackCount);
        Assert.Equal(0, observedSqlRollbacks);
        Assert.Equal(UnitOfWorkTransactionOutcome.Committed, uow.LastTransactionOutcome);
        Assert.False(ownedLock.IsHeld);

        await AssertLockImmediatelyAcquirableAsync(harness.WorkspaceLock);

        // Verify committed row persisted on disk.
        await using SqliteLockedReadOnlySession ro = await harness.UnitOfWorkFactory.OpenRegistryReadOnlySessionAsync();
        long count = await harness.Executor.ExecuteScalarAsync<long>(ro, "CountT23", "SELECT COUNT(*) FROM companies WHERE company_id = $id;",
            new Dictionary<string, object?> { ["$id"] = CompanyId });
        Assert.Equal(1L, count);
    }

    [Fact]
    public async Task P101A_T24_UnitOfWork_PreCommitExplicitRollback_ThenDispose_ZeroAutomaticRollback()
    {
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();

        int rollbackHookCalls = 0;
        int txDisposeCalls = 0;
        int connDisposeCalls = 0;

        IWorkspaceLockHandle ownedLock = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
        SqliteUnitOfWork uow = new(
            harness.ConnectionFactory,
            DatabaseKind.Registry,
            companyId: null,
            harness.WorkspaceLock,
            ownedLock,
            ownsLockHandle: true,
            cleanupHooks: new UnitOfWorkCleanupHooks(
                RollbackTransactionAsync: async (tx, ct) =>
                {
                    rollbackHookCalls++;
                    await tx.RollbackAsync(ct);
                },
                DisposeTransactionAsync: async tx =>
                {
                    txDisposeCalls++;
                    await tx.DisposeAsync();
                },
                DisposeConnectionAsync: async conn =>
                {
                    connDisposeCalls++;
                    await conn.DisposeAsync();
                }));

        await uow.BeginImmediateAsync();
        await harness.Executor.ExecuteNonQueryAsync(
            uow,
            "InsertRolledBackRowT24",
            "INSERT INTO companies (company_id, company_name, database_path, provisioning_state, is_active, created_at, updated_at) " +
            "VALUES ($id, 'RolledBack Co T24', $path, 'Provisioning', 0, '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');",
            new Dictionary<string, object?>
            {
                ["$id"] = CompanyId,
                ["$path"] = $"Companies/{CompanyId}/company.db"
            });

        await uow.RollbackAsync(CancellationToken.None);
        Assert.Equal(UnitOfWorkTransactionOutcome.RolledBack, uow.LastTransactionOutcome);
        Assert.Equal(1, rollbackHookCalls);
        Assert.Equal(1, txDisposeCalls);
        Assert.Equal(0, connDisposeCalls);

        await uow.DisposeAsync();

        // DisposeAsync performs 0 automatic rollbacks and 0 second tx disposals; closes conn and releases lock once.
        Assert.Equal(1, rollbackHookCalls);
        Assert.Equal(1, txDisposeCalls);
        Assert.Equal(1, connDisposeCalls);
        Assert.Equal(UnitOfWorkTransactionOutcome.RolledBack, uow.LastTransactionOutcome);
        Assert.False(ownedLock.IsHeld);

        await AssertLockImmediatelyAcquirableAsync(harness.WorkspaceLock);

        await using SqliteLockedReadOnlySession ro = await harness.UnitOfWorkFactory.OpenRegistryReadOnlySessionAsync();
        long count = await harness.Executor.ExecuteScalarAsync<long>(ro, "CountT24", "SELECT COUNT(*) FROM companies;");
        Assert.Equal(0L, count);
    }

    [Fact]
    public async Task P101A_T26_UnitOfWork_CommitUncertain_DisposeAsync_NeverClaimsRolledBack_AndPreservesOutcomeAfterDispose()
    {
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();

        using InMemoryLoggerFactory loggerFactory = new();
        int mechBRollbackCount = 0;
        int txDisposeCount = 0;
        int connDisposeCount = 0;
        int mechCObservedCount = 0;

        IWorkspaceLockHandle ownedLock = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
        SqliteUnitOfWork uow = new(
            harness.ConnectionFactory,
            DatabaseKind.Registry,
            companyId: null,
            harness.WorkspaceLock,
            ownedLock,
            ownsLockHandle: true,
            loggerFactory.CreateLogger<SqliteUnitOfWork>(),
            new UnitOfWorkCleanupHooks(
                RollbackTransactionAsync: async (tx, ct) =>
                {
                    mechBRollbackCount++;
                    await tx.RollbackAsync(ct);
                },
                DisposeTransactionAsync: async tx =>
                {
                    txDisposeCount++;
                    await tx.DisposeAsync();
                },
                DisposeConnectionAsync: async conn =>
                {
                    connDisposeCount++;
                    await conn.DisposeAsync();
                }));

        await uow.BeginImmediateAsync();
        AttachTransactionAuthorizer(uow.Connection, action =>
        {
            if (string.Equals(action, "ROLLBACK", StringComparison.OrdinalIgnoreCase))
            {
                mechCObservedCount++;
            }

            return SQLitePCL.raw.SQLITE_OK;
        });

        await TriggerDeferredFkCommitFailureAsync(harness, uow);
        Assert.Equal(UnitOfWorkTransactionOutcome.CommitUncertain, uow.LastTransactionOutcome);

        await uow.DisposeAsync();

        Assert.Equal(0, mechBRollbackCount);
        Assert.Equal(1, mechCObservedCount);
        Assert.Equal(1, txDisposeCount);
        Assert.Equal(1, connDisposeCount);
        Assert.Equal(UnitOfWorkTransactionOutcome.CommitUncertain, uow.LastTransactionOutcome);
        Assert.DoesNotContain(loggerFactory.Entries, static e => e.Contains("rolled back", StringComparison.OrdinalIgnoreCase));

        await AssertLockImmediatelyAcquirableAsync(harness.WorkspaceLock);
    }

    [Fact]
    public async Task P101A_T27_UnitOfWork_LastTransactionOutcome_MatchesInternalLifecycleAcrossAllTerminalAndActivePaths()
    {
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();

        // 1. NotStarted -> Active -> PreCommitCanceled -> RolledBack -> Disposed (preserved)
        await using (IUnitOfWork uow1 = await harness.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync())
        {
            Assert.Equal(UnitOfWorkTransactionOutcome.NotStarted, uow1.LastTransactionOutcome);

            await uow1.BeginImmediateAsync();
            Assert.Equal(UnitOfWorkTransactionOutcome.Active, uow1.LastTransactionOutcome);
            Assert.True(uow1.HasActiveTransaction);

            using CancellationTokenSource cts = new();
            cts.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => uow1.CommitAsync(cts.Token));
            Assert.Equal(UnitOfWorkTransactionOutcome.PreCommitCanceled, uow1.LastTransactionOutcome);
            Assert.True(uow1.HasActiveTransaction);

            await uow1.RollbackAsync(CancellationToken.None);
            Assert.Equal(UnitOfWorkTransactionOutcome.RolledBack, uow1.LastTransactionOutcome);
            Assert.False(uow1.HasActiveTransaction);
            Assert.True(uow1.IsCompleted);

            // Healthy sequential reuse resets to Active and then Committed.
            await uow1.BeginImmediateAsync();
            Assert.Equal(UnitOfWorkTransactionOutcome.Active, uow1.LastTransactionOutcome);
            await uow1.CommitAsync();
            Assert.Equal(UnitOfWorkTransactionOutcome.Committed, uow1.LastTransactionOutcome);

            await uow1.DisposeAsync();
            Assert.Equal(UnitOfWorkTransactionOutcome.Committed, uow1.LastTransactionOutcome);
        }

        // 2. Active -> RollbackFailed -> Disposed (preserved)
        IWorkspaceLockHandle lock2 = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
        SqliteUnitOfWork uow2 = new(
            harness.ConnectionFactory,
            DatabaseKind.Registry,
            companyId: null,
            harness.WorkspaceLock,
            lock2,
            ownsLockHandle: true,
            cleanupHooks: new UnitOfWorkCleanupHooks(
                RollbackTransactionAsync: async (tx, ct) =>
                {
                    await tx.RollbackAsync(ct);
                    throw new IOException("Simulated rollback failure.");
                }));
        await uow2.BeginImmediateAsync();
        await Assert.ThrowsAsync<IOException>(() => uow2.RollbackAsync());
        Assert.Equal(UnitOfWorkTransactionOutcome.RollbackFailed, uow2.LastTransactionOutcome);
        await uow2.DisposeAsync();
        Assert.Equal(UnitOfWorkTransactionOutcome.RollbackFailed, uow2.LastTransactionOutcome);

        // 3. Active -> CommitUncertain -> Disposed (preserved)
        IUnitOfWork uow3 = await harness.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync();
        await uow3.BeginImmediateAsync();
        await TriggerDeferredFkCommitFailureAsync(harness, (SqliteUnitOfWork)uow3);
        Assert.Equal(UnitOfWorkTransactionOutcome.CommitUncertain, uow3.LastTransactionOutcome);
        await uow3.DisposeAsync();
        Assert.Equal(UnitOfWorkTransactionOutcome.CommitUncertain, uow3.LastTransactionOutcome);
    }

    [Fact]
    public async Task P101A_T28_ProviderObserved_HealthyCommitAndDispose_ZeroProviderRollbackSql()
    {
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();

        List<string> txActions = [];
        await using (IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync())
        {
            SqliteUnitOfWork concrete = (SqliteUnitOfWork)uow;
            await concrete.BeginImmediateAsync();
            AttachTransactionAuthorizer(concrete.Connection, action =>
            {
                txActions.Add(action);
                return SQLitePCL.raw.SQLITE_OK;
            });

            await harness.Executor.ExecuteNonQueryAsync(
                concrete,
                "InsertT28",
                "INSERT INTO companies (company_id, company_name, database_path, provisioning_state, is_active, created_at, updated_at) " +
                "VALUES ($id, 'Healthy Co T28', $path, 'Provisioning', 0, '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');",
                new Dictionary<string, object?>
                {
                    ["$id"] = CompanyId,
                    ["$path"] = $"Companies/{CompanyId}/company.db"
                });

            await concrete.CommitAsync();
            Assert.Equal(UnitOfWorkTransactionOutcome.Committed, concrete.LastTransactionOutcome);
        }

        Assert.Contains(txActions, static a => string.Equals(a, "COMMIT", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(txActions, static a => string.Equals(a, "ROLLBACK", StringComparison.OrdinalIgnoreCase));

        await using SqliteLockedReadOnlySession ro = await harness.UnitOfWorkFactory.OpenRegistryReadOnlySessionAsync();
        long count = await harness.Executor.ExecuteScalarAsync<long>(ro, "CountT28", "SELECT COUNT(*) FROM companies;");
        Assert.Equal(1L, count);
    }

    [Fact]
    public async Task P101A_T29_ProviderObserved_CommitUncertain_DisposeAsync_MechanismCExecutesAsCleanup_PreservesCommitUncertain()
    {
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();

        List<string> txActions = [];
        int mechBRollbackCount = 0;

        IWorkspaceLockHandle ownedLock = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
        SqliteUnitOfWork uow = new(
            harness.ConnectionFactory,
            DatabaseKind.Registry,
            companyId: null,
            harness.WorkspaceLock,
            ownedLock,
            ownsLockHandle: true,
            cleanupHooks: new UnitOfWorkCleanupHooks(
                RollbackTransactionAsync: async (tx, ct) =>
                {
                    mechBRollbackCount++;
                    await tx.RollbackAsync(ct);
                }));

        await uow.BeginImmediateAsync();
        AttachTransactionAuthorizer(uow.Connection, action =>
        {
            txActions.Add(action);
            return SQLitePCL.raw.SQLITE_OK;
        });

        await TriggerDeferredFkCommitFailureAsync(harness, uow);
        Assert.Equal(UnitOfWorkTransactionOutcome.CommitUncertain, uow.LastTransactionOutcome);

        await uow.DisposeAsync();

        Assert.Equal(0, mechBRollbackCount);
        Assert.Equal(1, txActions.Count(static a => string.Equals(a, "COMMIT", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(1, txActions.Count(static a => string.Equals(a, "ROLLBACK", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(UnitOfWorkTransactionOutcome.CommitUncertain, uow.LastTransactionOutcome);
        await AssertLockImmediatelyAcquirableAsync(harness.WorkspaceLock);
    }

    [Fact]
    public async Task P101A_T30_ProviderObserved_CommitUncertain_MechanismCSucceeds_OutcomeRemainsCommitUncertainNeverRolledBack()
    {
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();

        int mechCCount = 0;
        IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync();
        SqliteUnitOfWork concrete = (SqliteUnitOfWork)uow;
        await concrete.BeginImmediateAsync();
        AttachTransactionAuthorizer(concrete.Connection, action =>
        {
            if (string.Equals(action, "ROLLBACK", StringComparison.OrdinalIgnoreCase))
            {
                mechCCount++;
            }

            return SQLitePCL.raw.SQLITE_OK;
        });

        await TriggerDeferredFkCommitFailureAsync(harness, concrete);
        await concrete.DisposeAsync();

        Assert.Equal(1, mechCCount);
        Assert.Equal(UnitOfWorkTransactionOutcome.CommitUncertain, concrete.LastTransactionOutcome);
        Assert.NotEqual(UnitOfWorkTransactionOutcome.RolledBack, concrete.LastTransactionOutcome);
        await AssertLockImmediatelyAcquirableAsync(harness.WorkspaceLock);
    }

    [Fact]
    public async Task P101A_T31_ProviderObserved_CommitUncertain_ProviderTxDisposeThrows_StillDisposesConnAndReleasesLockOnce()
    {
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();

        int txDisposeCount = 0;
        int connDisposeCount = 0;
        bool denyRollback = false;

        IWorkspaceLockHandle ownedLock = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
        SqliteUnitOfWork uow = new(
            harness.ConnectionFactory,
            DatabaseKind.Registry,
            companyId: null,
            harness.WorkspaceLock,
            ownedLock,
            ownsLockHandle: true,
            cleanupHooks: new UnitOfWorkCleanupHooks(
                DisposeTransactionAsync: async tx =>
                {
                    txDisposeCount++;
                    await tx.DisposeAsync();
                },
                DisposeConnectionAsync: async conn =>
                {
                    connDisposeCount++;
                    Assert.True(ownedLock.IsHeld);
                    await conn.DisposeAsync();
                }));

        await uow.BeginImmediateAsync();
        AttachTransactionAuthorizer(uow.Connection, action =>
        {
            if (denyRollback && string.Equals(action, "ROLLBACK", StringComparison.OrdinalIgnoreCase))
            {
                return SQLitePCL.raw.SQLITE_DENY;
            }

            return SQLitePCL.raw.SQLITE_OK;
        });

        await TriggerDeferredFkCommitFailureAsync(harness, uow);
        denyRollback = true;

        PersistenceException disposeEx = await Assert.ThrowsAsync<PersistenceException>(() => uow.DisposeAsync().AsTask());
        Assert.Equal(23, disposeEx.SqliteErrorCode); // SQLITE_AUTH from denied provider Mechanism C rollback
        Assert.Equal(1, txDisposeCount);
        Assert.Equal(1, connDisposeCount);
        Assert.False(ownedLock.IsHeld);
        Assert.Equal(UnitOfWorkTransactionOutcome.CommitUncertain, uow.LastTransactionOutcome);
        await AssertLockImmediatelyAcquirableAsync(harness.WorkspaceLock);
    }

    [Fact]
    public async Task P101A_T32_ProviderCharacterization_ConnectionCloseBeforeTxDispose_StillEmitsRollback_ProvingOptionP2False()
    {
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();

        List<string> txActions = [];
        await using SqliteConnection conn = await harness.ConnectionFactory.OpenExistingRegistryWriteConnectionAsync();
        AttachTransactionAuthorizer(conn, action =>
        {
            txActions.Add(action);
            return SQLitePCL.raw.SQLITE_OK;
        });

        SqliteTransaction tx = conn.BeginTransaction(System.Data.IsolationLevel.Unspecified, deferred: false);
        await ExecuteRawNonQueryAsync(
            conn,
            "INSERT INTO companies (company_id, company_name, database_path, provisioning_state, is_active, created_at, updated_at) " +
            $"VALUES ('{CompanyId}', 'Probe P2', 'Companies/{CompanyId}/company.db', 'Provisioning', 0, '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');",
            tx);

        // Close connection BEFORE disposing transaction: Microsoft.Data.Sqlite 11.0.1 Close() still invokes Transaction.Dispose() -> "ROLLBACK;".
        conn.Close();
        await tx.DisposeAsync();

        Assert.Equal(1, txActions.Count(static a => string.Equals(a, "ROLLBACK", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public async Task P101A_T33_ProviderObserved_ExplicitRollbackThenDispose_ExactlyOneRollbackSqlAndZeroMechanismC()
    {
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();

        int observedRollbacks = 0;
        await using (IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync())
        {
            SqliteUnitOfWork concrete = (SqliteUnitOfWork)uow;
            await concrete.BeginImmediateAsync();
            AttachTransactionAuthorizer(concrete.Connection, action =>
            {
                if (string.Equals(action, "ROLLBACK", StringComparison.OrdinalIgnoreCase))
                {
                    observedRollbacks++;
                }

                return SQLitePCL.raw.SQLITE_OK;
            });

            await harness.Executor.ExecuteNonQueryAsync(
                concrete,
                "InsertT33",
                "INSERT INTO companies (company_id, company_name, database_path, provisioning_state, is_active, created_at, updated_at) " +
                "VALUES ($id, 'Rollback T33', $path, 'Provisioning', 0, '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');",
                new Dictionary<string, object?>
                {
                    ["$id"] = CompanyId,
                    ["$path"] = $"Companies/{CompanyId}/company.db"
                });

            await concrete.RollbackAsync(CancellationToken.None);
            Assert.Equal(UnitOfWorkTransactionOutcome.RolledBack, concrete.LastTransactionOutcome);
            Assert.Equal(1, observedRollbacks);
        }

        // Total ROLLBACK SQL count across explicit rollback + DisposeAsync is strictly 1 (Mechanism C = 0).
        Assert.Equal(1, observedRollbacks);
    }

    [Fact]
    public async Task P101A_T34_ProviderObserved_CommitUncertain_NonBenignTxDisposeFailure_PreservesCommitUncertainAndCleansUp()
    {
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();

        int txDisposeCount = 0;
        int connDisposeCount = 0;
        IOException injectedTxDisposeError = new("Simulated non-benign tx dispose error after CommitUncertain.");

        IWorkspaceLockHandle ownedLock = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
        SqliteUnitOfWork uow = new(
            harness.ConnectionFactory,
            DatabaseKind.Registry,
            companyId: null,
            harness.WorkspaceLock,
            ownedLock,
            ownsLockHandle: true,
            cleanupHooks: new UnitOfWorkCleanupHooks(
                DisposeTransactionAsync: async tx =>
                {
                    txDisposeCount++;
                    await tx.DisposeAsync();
                    throw injectedTxDisposeError;
                },
                DisposeConnectionAsync: async conn =>
                {
                    connDisposeCount++;
                    await conn.DisposeAsync();
                }));

        await uow.BeginImmediateAsync();
        await TriggerDeferredFkCommitFailureAsync(harness, uow);

        IOException thrown = await Assert.ThrowsAsync<IOException>(() => uow.DisposeAsync().AsTask());
        Assert.Same(injectedTxDisposeError, thrown);
        Assert.Equal(1, txDisposeCount);
        Assert.Equal(1, connDisposeCount);
        Assert.False(ownedLock.IsHeld);
        Assert.Equal(UnitOfWorkTransactionOutcome.CommitUncertain, uow.LastTransactionOutcome);
        await AssertLockImmediatelyAcquirableAsync(harness.WorkspaceLock);
    }

    [Fact]
    public async Task P101A_T35_ProviderObserved_TaintedConnection_NextOpenReceivesFreshNativeSqliteHandle()
    {
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();

        nint taintedHandle;
        await using (IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync())
        {
            SqliteUnitOfWork concrete = (SqliteUnitOfWork)uow;
            await concrete.BeginImmediateAsync();
            taintedHandle = concrete.Connection.Handle!.DangerousGetHandle();
            await TriggerDeferredFkCommitFailureAsync(harness, concrete);
        }

        // Keep an unrelated temp handle allocated and verify a fresh native connection opens cleanly.
        await using IUnitOfWork nextUow = await harness.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync();
        SqliteUnitOfWork nextConcrete = (SqliteUnitOfWork)nextUow;
        await nextConcrete.BeginImmediateAsync();
        Assert.NotNull(nextConcrete.Connection.Handle);
        Assert.False(nextConcrete.Connection.Handle!.IsClosed);
        Assert.NotEqual(IntPtr.Zero, taintedHandle);
        await nextConcrete.CommitAsync();
        Assert.Equal(UnitOfWorkTransactionOutcome.Committed, nextConcrete.LastTransactionOutcome);
    }

    [Fact]
    public async Task P101A_T36_ProviderRealistic_AuthorizerDeniesRollback_SqliteAuth23_TaintsPoolIsolatesAndReleasesLockOnce()
    {
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();

        List<string> steps = [];
        int rollbackObserved = 0;

        IWorkspaceLockHandle ownedLock = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
        SqliteUnitOfWork uow = new(
            harness.ConnectionFactory,
            DatabaseKind.Registry,
            companyId: null,
            harness.WorkspaceLock,
            ownedLock,
            ownsLockHandle: true,
            cleanupHooks: new UnitOfWorkCleanupHooks(
                DisposeTransactionAsync: async tx =>
                {
                    steps.Add("TxDispose");
                    await tx.DisposeAsync();
                },
                DisposeConnectionAsync: async conn =>
                {
                    steps.Add("ConnDispose");
                    Assert.True(ownedLock.IsHeld);
                    await conn.DisposeAsync();
                }));

        await uow.BeginImmediateAsync();
        AttachTransactionAuthorizer(uow.Connection, action =>
        {
            if (string.Equals(action, "ROLLBACK", StringComparison.OrdinalIgnoreCase))
            {
                rollbackObserved++;
                return SQLitePCL.raw.SQLITE_DENY;
            }

            return SQLitePCL.raw.SQLITE_OK;
        });

        PersistenceException rollbackEx = await Assert.ThrowsAsync<PersistenceException>(() => uow.RollbackAsync());
        Assert.Equal(23, rollbackEx.SqliteErrorCode); // SQLITE_AUTH
        Assert.Null(rollbackEx.InnerException);
        Assert.Equal(1, rollbackObserved);
        Assert.Equal(UnitOfWorkTransactionOutcome.RollbackFailed, uow.LastTransactionOutcome);
        Assert.Equal(PoolClearOutcome.PoolClearNotRequired, uow.LastPoolClearOutcome); // Pool-C non-pooled
        Assert.Equal(["TxDispose", "ConnDispose"], steps);
        Assert.Null(uow.Transaction);

        await uow.DisposeAsync();
        Assert.Equal(2, steps.Count); // Zero double tx or conn disposal
        Assert.Equal(UnitOfWorkTransactionOutcome.RollbackFailed, uow.LastTransactionOutcome);
        Assert.False(ownedLock.IsHeld);
        await AssertLockImmediatelyAcquirableAsync(harness.WorkspaceLock);
    }

    [Fact]
    public async Task P101A_T37_Hybrid_RealRollbackSucceeds_TxDisposeThrows_PreservesRolledBack_NoDoubleDispose_AndCleansUp()
    {
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();

        int observedRollbacks = 0;
        int txDisposeCount = 0;
        int connDisposeCount = 0;
        InvalidOperationException injectedError = new("Simulated post-rollback transaction disposal error.");

        IWorkspaceLockHandle ownedLock = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
        SqliteUnitOfWork uow = new(
            harness.ConnectionFactory,
            DatabaseKind.Registry,
            companyId: null,
            harness.WorkspaceLock,
            ownedLock,
            ownsLockHandle: true,
            cleanupHooks: new UnitOfWorkCleanupHooks(
                DisposeTransactionAsync: async tx =>
                {
                    txDisposeCount++;
                    await tx.DisposeAsync();
                    throw injectedError;
                },
                DisposeConnectionAsync: async conn =>
                {
                    connDisposeCount++;
                    Assert.True(ownedLock.IsHeld);
                    await conn.DisposeAsync();
                }));

        await uow.BeginImmediateAsync();
        AttachTransactionAuthorizer(uow.Connection, action =>
        {
            if (string.Equals(action, "ROLLBACK", StringComparison.OrdinalIgnoreCase))
            {
                observedRollbacks++;
            }

            return SQLitePCL.raw.SQLITE_OK;
        });

        InvalidOperationException thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => uow.RollbackAsync());
        Assert.Same(injectedError, thrown);

        // RolledBack is strictly preserved (NEVER rewritten to CommitUncertain or RollbackFailed).
        Assert.Equal(UnitOfWorkTransactionOutcome.RolledBack, uow.LastTransactionOutcome);
        Assert.Equal(1, observedRollbacks);
        Assert.Equal(1, txDisposeCount);
        Assert.Equal(1, connDisposeCount);
        Assert.Null(uow.Transaction);

        await uow.DisposeAsync();
        Assert.Equal(1, txDisposeCount);
        Assert.Equal(1, connDisposeCount);
        Assert.Equal(UnitOfWorkTransactionOutcome.RolledBack, uow.LastTransactionOutcome);
        Assert.False(ownedLock.IsHeld);
        await AssertLockImmediatelyAcquirableAsync(harness.WorkspaceLock);
    }

    [Fact]
    public async Task P101A_T38_PooledFallback_PartialOrActivePoolClearFailure_DoesNotClaimGuaranteedIsolation_StillDisposesConnAndLock()
    {
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();

        PooledCustomConnectionFactory pooledFactory = new(harness.ConnectionFactory);
        List<string> steps = [];
        int clearCalls = 0;
        InvalidOperationException poolClearFailure = new("Simulated active-pool ClearPool failure.");

        IWorkspaceLockHandle ownedLock = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
        SqliteUnitOfWork uow = new(
            pooledFactory,
            DatabaseKind.Registry,
            companyId: null,
            harness.WorkspaceLock,
            ownedLock,
            ownsLockHandle: true,
            cleanupHooks: new UnitOfWorkCleanupHooks(
                DisposeTransactionAsync: async tx =>
                {
                    steps.Add("TxDispose");
                    await tx.DisposeAsync();
                },
                DisposeConnectionAsync: async conn =>
                {
                    steps.Add("ConnDispose");
                    Assert.True(ownedLock.IsHeld);
                    await conn.DisposeAsync();
                },
                ClearConnectionPool: _ =>
                {
                    clearCalls++;
                    steps.Add("ClearPool");
                    throw poolClearFailure;
                }));

        await uow.BeginImmediateAsync();
        await TriggerDeferredFkCommitFailureAsync(harness, uow);

        InvalidOperationException disposeEx = await Assert.ThrowsAsync<InvalidOperationException>(() => uow.DisposeAsync().AsTask());
        Assert.Same(poolClearFailure, disposeEx);
        Assert.Equal(1, clearCalls);
        Assert.Equal(["ClearPool", "TxDispose", "ConnDispose"], steps);
        Assert.Equal(PoolClearOutcome.PoolClearFailed, uow.LastPoolClearOutcome);
        Assert.NotEqual(PoolClearOutcome.PoolClearSucceeded, uow.LastPoolClearOutcome);
        Assert.Equal(UnitOfWorkTransactionOutcome.CommitUncertain, uow.LastTransactionOutcome);
        Assert.False(ownedLock.IsHeld);

        SqliteConnection.ClearAllPools();
        await AssertLockImmediatelyAcquirableAsync(harness.WorkspaceLock);
    }

    [Fact]
    public async Task P101A_T39_PooledFallback_PoolClearThrows_RecordsPoolClearFailed_StillDisposesTxConnAndLock()
    {
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();

        PooledCustomConnectionFactory pooledFactory = new(harness.ConnectionFactory);
        List<string> steps = [];
        IOException rollbackError = new("Simulated rollback error on pooled factory.");
        InvalidOperationException poolError = new("Simulated pool clear error before conn dispose.");

        IWorkspaceLockHandle ownedLock = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
        SqliteUnitOfWork uow = new(
            pooledFactory,
            DatabaseKind.Registry,
            companyId: null,
            harness.WorkspaceLock,
            ownedLock,
            ownsLockHandle: true,
            cleanupHooks: new UnitOfWorkCleanupHooks(
                RollbackTransactionAsync: async (tx, ct) =>
                {
                    steps.Add("Rollback");
                    await tx.RollbackAsync(ct);
                    throw rollbackError;
                },
                DisposeTransactionAsync: async tx =>
                {
                    steps.Add("TxDispose");
                    await tx.DisposeAsync();
                },
                DisposeConnectionAsync: async conn =>
                {
                    steps.Add("ConnDispose");
                    await conn.DisposeAsync();
                },
                ClearConnectionPool: _ =>
                {
                    steps.Add("ClearPool");
                    throw poolError;
                }));

        await uow.BeginImmediateAsync();
        AggregateException agg = await Assert.ThrowsAsync<AggregateException>(() => uow.RollbackAsync());

        Assert.Equal(["Rollback", "ClearPool", "TxDispose", "ConnDispose"], steps);
        Assert.Equal(2, agg.InnerExceptions.Count);
        Assert.Same(rollbackError, agg.InnerExceptions[0]);
        Assert.Same(poolError, agg.InnerExceptions[1]);
        Assert.Equal(PoolClearOutcome.PoolClearFailed, uow.LastPoolClearOutcome);
        Assert.Equal(UnitOfWorkTransactionOutcome.RollbackFailed, uow.LastTransactionOutcome);

        await uow.DisposeAsync();
        Assert.False(ownedLock.IsHeld);

        SqliteConnection.ClearAllPools();
        await AssertLockImmediatelyAcquirableAsync(harness.WorkspaceLock);
    }

    [Fact]
    public async Task P101A_T40_TaintedCleanup_PoolIsolationSucceeds_ConnDisposeThrows_StillReleasesLockOnce()
    {
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();

        PooledCustomConnectionFactory pooledFactory = new(harness.ConnectionFactory);
        List<string> steps = [];
        IOException connDisposeError = new("Simulated connection disposal failure after pool clear.");

        IWorkspaceLockHandle ownedLock = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
        SqliteUnitOfWork uow = new(
            pooledFactory,
            DatabaseKind.Registry,
            companyId: null,
            harness.WorkspaceLock,
            ownedLock,
            ownsLockHandle: true,
            cleanupHooks: new UnitOfWorkCleanupHooks(
                DisposeTransactionAsync: async tx =>
                {
                    steps.Add("TxDispose");
                    await tx.DisposeAsync();
                },
                DisposeConnectionAsync: async conn =>
                {
                    steps.Add("ConnDispose");
                    Assert.True(ownedLock.IsHeld);
                    await conn.DisposeAsync();
                    throw connDisposeError;
                },
                ClearConnectionPool: conn =>
                {
                    steps.Add("ClearPool");
                    SqliteConnection.ClearPool(conn);
                }));

        await uow.BeginImmediateAsync();
        await TriggerDeferredFkCommitFailureAsync(harness, uow);

        IOException thrown = await Assert.ThrowsAsync<IOException>(() => uow.DisposeAsync().AsTask());
        Assert.Same(connDisposeError, thrown);
        Assert.Equal(["ClearPool", "TxDispose", "ConnDispose"], steps);
        Assert.Equal(PoolClearOutcome.PoolClearSucceeded, uow.LastPoolClearOutcome);
        Assert.Equal(UnitOfWorkTransactionOutcome.CommitUncertain, uow.LastTransactionOutcome);
        Assert.False(ownedLock.IsHeld);

        await AssertLockImmediatelyAcquirableAsync(harness.WorkspaceLock);
    }

    [Fact]
    public async Task P101A_T41_LockReleaseFailure_AcrossCommittedRolledBackAndCommitUncertain_PreservesPrimaryOutcome()
    {
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();

        using Mutex mutexKeepAlive = new(initiallyOwned: false, name: harness.WorkspaceLock.MutexName);

        // Subcase 1: Committed -> lock release throws -> LastTransactionOutcome stays Committed.
        WorkspaceMutexLock failingLock1 = new(harness.Options, releaseMutexAction: static _ => throw new InvalidOperationException("Lock fail 1"));
        IWorkspaceLockHandle lock1 = await failingLock1.AcquireAsync(TimeSpan.FromSeconds(5));
        SqliteUnitOfWork uow1 = new(harness.ConnectionFactory, DatabaseKind.Registry, null, failingLock1, lock1, ownsLockHandle: true);
        await uow1.BeginImmediateAsync();
        await uow1.CommitAsync();
        await Assert.ThrowsAsync<WorkspaceLockUnavailableException>(() => uow1.DisposeAsync().AsTask());
        Assert.Equal(UnitOfWorkTransactionOutcome.Committed, uow1.LastTransactionOutcome);
        await using (IWorkspaceLockHandle rec1 = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.True(rec1.WasAbandoned);
        }

        // Subcase 2: RolledBack -> lock release throws -> LastTransactionOutcome stays RolledBack.
        WorkspaceMutexLock failingLock2 = new(harness.Options, releaseMutexAction: static _ => throw new InvalidOperationException("Lock fail 2"));
        IWorkspaceLockHandle lock2 = await failingLock2.AcquireAsync(TimeSpan.FromSeconds(5));
        SqliteUnitOfWork uow2 = new(harness.ConnectionFactory, DatabaseKind.Registry, null, failingLock2, lock2, ownsLockHandle: true);
        await uow2.BeginImmediateAsync();
        await uow2.RollbackAsync();
        await Assert.ThrowsAsync<WorkspaceLockUnavailableException>(() => uow2.DisposeAsync().AsTask());
        Assert.Equal(UnitOfWorkTransactionOutcome.RolledBack, uow2.LastTransactionOutcome);
        await using (IWorkspaceLockHandle rec2 = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.True(rec2.WasAbandoned);
        }

        // Subcase 3: CommitUncertain -> lock release throws -> LastTransactionOutcome stays CommitUncertain.
        WorkspaceMutexLock failingLock3 = new(harness.Options, releaseMutexAction: static _ => throw new InvalidOperationException("Lock fail 3"));
        IWorkspaceLockHandle lock3 = await failingLock3.AcquireAsync(TimeSpan.FromSeconds(5));
        SqliteUnitOfWork uow3 = new(harness.ConnectionFactory, DatabaseKind.Registry, null, failingLock3, lock3, ownsLockHandle: true);
        await uow3.BeginImmediateAsync();
        await TriggerDeferredFkCommitFailureAsync(harness, uow3);
        await Assert.ThrowsAsync<WorkspaceLockUnavailableException>(() => uow3.DisposeAsync().AsTask());
        Assert.Equal(UnitOfWorkTransactionOutcome.CommitUncertain, uow3.LastTransactionOutcome);
        await using (IWorkspaceLockHandle rec3 = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.True(rec3.WasAbandoned);
        }
    }

    [Fact]
    public async Task P101A_T42_PoolC_BothRuntimeReadWriteAndLegacyReadWriteCreate_OpenNonPooled_FreshNativeHandlesWithZeroClearPool()
    {
        using PersistenceTestHarness harness = new();
        await harness.MigrationRunner.MigrateRegistryAsync();
        await harness.MigrationRunner.MigrateCompanyAsync(CompanyId);

        // 1. Runtime ReadWrite path (OpenExistingRegistryWriteConnectionAsync & OpenExistingCompanyWriteConnectionAsync): Pooling = false!
        await using (SqliteConnection rwReg = await harness.ConnectionFactory.OpenExistingRegistryWriteConnectionAsync())
        {
            SqliteConnectionStringBuilder csb = new(rwReg.ConnectionString);
            Assert.False(csb.Pooling);
            Assert.Equal(SqliteOpenMode.ReadWrite, csb.Mode);
        }

        await using (SqliteConnection rwCmp = await harness.ConnectionFactory.OpenExistingCompanyWriteConnectionAsync(CompanyId))
        {
            SqliteConnectionStringBuilder csb = new(rwCmp.ConnectionString);
            Assert.False(csb.Pooling);
            Assert.Equal(SqliteOpenMode.ReadWrite, csb.Mode);
        }

        // 2. Legacy OpenConnectionAsync ReadWriteCreate path: Pooling = false!
        await using (SqliteConnection legacyConn = await harness.ConnectionFactory.OpenConnectionAsync(harness.ConnectionFactory.RegistryDatabasePath))
        {
            SqliteConnectionStringBuilder csb = new(legacyConn.ConnectionString);
            Assert.False(csb.Pooling);
            Assert.Equal(SqliteOpenMode.ReadWriteCreate, csb.Mode);
        }

        // 3. Tainted runtime UoW executes 0 ClearPool calls because connection is mechanically non-pooled (Pool-C).
        int clearPoolCalls = 0;
        IWorkspaceLockHandle ownedLock = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
        SqliteUnitOfWork taintedUow = new(
            harness.ConnectionFactory,
            DatabaseKind.Registry,
            companyId: null,
            harness.WorkspaceLock,
            ownedLock,
            ownsLockHandle: true,
            cleanupHooks: new UnitOfWorkCleanupHooks(
                ClearConnectionPool: _ => clearPoolCalls++));

        await taintedUow.BeginImmediateAsync();
        Assert.False(new SqliteConnectionStringBuilder(taintedUow.Connection.ConnectionString).Pooling);
        await TriggerDeferredFkCommitFailureAsync(harness, taintedUow);
        await taintedUow.DisposeAsync();

        Assert.Equal(0, clearPoolCalls);
        Assert.Equal(PoolClearOutcome.PoolClearNotRequired, taintedUow.LastPoolClearOutcome);

        // 4. Legacy SqliteUnitOfWork path also opens with Pooling = false and cleans up cleanly without pooling.
        await using SqliteUnitOfWork legacyUow = new(harness.ConnectionFactory);
        await legacyUow.BeginImmediateAsync();
        Assert.False(new SqliteConnectionStringBuilder(legacyUow.Connection.ConnectionString).Pooling);
        await legacyUow.CommitAsync();
        Assert.Equal(UnitOfWorkTransactionOutcome.Committed, legacyUow.LastTransactionOutcome);
    }

    private static void AttachTransactionAuthorizer(SqliteConnection connection, Func<string, int> onTransactionAction)
    {
        SQLitePCL.raw.sqlite3_set_authorizer(
            connection.Handle!,
            (_, actionCode, param0, _, _, _) =>
            {
                if (actionCode == SQLitePCL.raw.SQLITE_TRANSACTION)
                {
                    return onTransactionAction(param0 ?? string.Empty);
                }

                return SQLitePCL.raw.SQLITE_OK;
            },
            null);
    }

    private static async Task TriggerDeferredFkCommitFailureAsync(PersistenceTestHarness harness, SqliteUnitOfWork uow)
    {
        await ExecuteRawNonQueryAsync(uow.Connection, "PRAGMA defer_foreign_keys = ON;", uow.Transaction);
        await harness.Executor.ExecuteNonQueryAsync(
            uow,
            "InsertDeferredFkViolationHelper",
            "INSERT INTO workspace_operations_log " +
            "(operation_uuid, company_id, target_company_id, operation_type, state, staging_rel_path, destination_archive_path, started_at, updated_at) " +
            "VALUES ($op, $missingCompany, $missingCompany, 'Backup', 'Staged', $staging, 'C:\\backups\\test.abak', $ts, $ts);",
            new Dictionary<string, object?>
            {
                ["$op"] = OperationUuid1,
                ["$missingCompany"] = CompanyId,
                ["$staging"] = $".staging/{OperationUuid1}",
                ["$ts"] = new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero)
            });

        PersistenceConstraintViolationException ex = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => uow.CommitAsync());
        Assert.Equal(ConstraintViolationKind.ForeignKey, ex.ViolationKind);
    }

    private sealed class PooledCustomConnectionFactory(SqliteConnectionFactory inner) : ISqliteConnectionFactory
    {
        public WorkspacePathGuard PathGuard => inner.PathGuard;

        public string WorkspaceRootDirectory => inner.WorkspaceRootDirectory;

        public string RegistryDatabasePath => inner.RegistryDatabasePath;

        public string LogDirectory => inner.LogDirectory;

        public bool RegistryDatabaseExists() => inner.RegistryDatabaseExists();

        public bool CompanyDatabaseExists(string companyId) => inner.CompanyDatabaseExists(companyId);

        public string GetCompanyDatabasePath(string companyId) => inner.GetCompanyDatabasePath(companyId);

        public Task<SqliteConnection> OpenRegistryConnectionAsync(CancellationToken cancellationToken = default) =>
            OpenPooledAsync(RegistryDatabasePath, SqliteOpenMode.ReadWriteCreate, cancellationToken);

        public Task<SqliteConnection> OpenCompanyConnectionAsync(string companyId, CancellationToken cancellationToken = default) =>
            OpenPooledAsync(GetCompanyDatabasePath(companyId), SqliteOpenMode.ReadWriteCreate, cancellationToken);

        public Task<SqliteConnection> OpenExistingRegistryWriteConnectionAsync(CancellationToken cancellationToken = default) =>
            OpenPooledAsync(RegistryDatabasePath, SqliteOpenMode.ReadWrite, cancellationToken);

        public Task<SqliteConnection> OpenExistingCompanyWriteConnectionAsync(string companyId, CancellationToken cancellationToken = default) =>
            OpenPooledAsync(GetCompanyDatabasePath(companyId), SqliteOpenMode.ReadWrite, cancellationToken);

        public Task<SqliteConnection> OpenConnectionAsync(string databasePath, CancellationToken cancellationToken = default) =>
            OpenPooledAsync(databasePath, SqliteOpenMode.ReadWriteCreate, cancellationToken);

        public Task<SqliteConnection> OpenRegistryReadOnlyConnectionAsync(CancellationToken cancellationToken = default) =>
            inner.OpenRegistryReadOnlyConnectionAsync(cancellationToken);

        public Task<SqliteConnection> OpenCompanyReadOnlyConnectionAsync(string companyId, CancellationToken cancellationToken = default) =>
            inner.OpenCompanyReadOnlyConnectionAsync(companyId, cancellationToken);

        public Task<SqliteConnection> OpenReadOnlyVerificationConnectionAsync(string databasePath, CancellationToken cancellationToken = default) =>
            inner.OpenReadOnlyVerificationConnectionAsync(databasePath, cancellationToken);

        public void ClearPool(string databasePath) => inner.ClearPool(databasePath);

        private static async Task<SqliteConnection> OpenPooledAsync(
            string path,
            SqliteOpenMode mode,
            CancellationToken cancellationToken)
        {
            SqliteConnection conn = new(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = mode,
                ForeignKeys = true,
                Pooling = true
            }.ToString());
            await conn.OpenAsync(cancellationToken);
            return conn;
        }
    }

    private static async Task AssertReadWritePragmasAsync(SqliteConnection connection)
    {
        Assert.Equal("wal", await ExecuteRawScalarStringAsync(connection, "PRAGMA journal_mode;"), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(1L, await ExecuteRawScalarInt64Async(connection, "PRAGMA foreign_keys;"));
        Assert.Equal(2L, await ExecuteRawScalarInt64Async(connection, "PRAGMA synchronous;"));
        Assert.Equal(5000L, await ExecuteRawScalarInt64Async(connection, "PRAGMA busy_timeout;"));
        Assert.Equal(2L, await ExecuteRawScalarInt64Async(connection, "PRAGMA temp_store;"));
    }

    private static async Task AssertLockImmediatelyAcquirableAsync(WorkspaceMutexLock workspaceLock)
    {
        await using IWorkspaceLockHandle handle = await workspaceLock.AcquireAsync(TimeSpan.FromSeconds(2));
        Assert.True(handle.IsHeld);
    }

    private static Mutex CreateAbandonedWorkspaceMutex(string mutexName)
    {
        // Hold a non-owning kernel handle alive across GC so Windows preserves the named mutex's
        // WAIT_ABANDONED state deterministically even if GC finalizes the abandoner thread's handle.
        Mutex keepAliveHandle = new(initiallyOwned: false, name: mutexName);
        ManualResetEventSlim acquired = new(false);
        Thread abandoner = new(() =>
        {
            Mutex mutex = new(initiallyOwned: false, name: mutexName);
            try
            {
                bool got = mutex.WaitOne(TimeSpan.FromSeconds(5));
                Assert.True(got);
                acquired.Set();
                // Intentionally exit thread WITHOUT calling ReleaseMutex() or Dispose() so Windows marks mutex abandoned.
            }
            catch (AbandonedMutexException)
            {
                acquired.Set();
            }
        })
        {
            IsBackground = true
        };

        abandoner.Start();
        Assert.True(acquired.Wait(TimeSpan.FromSeconds(5)));
        abandoner.Join();
        acquired.Dispose();
        return keepAliveHandle;
    }

    private static async Task CreateEmptyDatabaseFileAsync(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using SqliteConnection conn = new(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString());
        await conn.OpenAsync();
    }

    private static async Task CreateRawDatabaseAsync(string path, string sql)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using SqliteConnection conn = new(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString());
        await conn.OpenAsync();
        await ExecuteRawNonQueryAsync(conn, sql);
    }

    private static async Task ExecuteRawNonQueryAsync(
        SqliteConnection connection,
        string sql,
        SqliteTransaction? transaction = null)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> ExecuteRawScalarInt64Async(SqliteConnection connection, string sql)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        object? result = await command.ExecuteScalarAsync();
        return Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    private static async Task<string?> ExecuteRawScalarStringAsync(SqliteConnection connection, string sql)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        object? result = await command.ExecuteScalarAsync();
        return Convert.ToString(result, CultureInfo.InvariantCulture);
    }

    private static string LocateRepositoryRoot()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "LedgerDesk.sln")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate LedgerDesk repository root containing LedgerDesk.sln.");
    }

    [GeneratedRegex(@"RAISE\s*\(\s*ABORT\s*,\s*'([A-Z0-9_]+):", RegexOptions.CultureInvariant)]
    private static partial Regex RaiseAbortCodeRegex();

    private sealed class PersistenceTestHarness : IDisposable
    {
        public PersistenceTestHarness(ILoggerFactory? loggerFactory = null)
        {
            WorkspaceRoot = Path.Combine(Path.GetTempPath(), $"ld_p93a_it_{Guid.NewGuid():N}");
            Directory.CreateDirectory(WorkspaceRoot);

            Options = new SqliteWorkspaceOptions(WorkspaceRoot);
            ConnectionFactory = new SqliteConnectionFactory(Options);
            WorkspaceLock = new WorkspaceMutexLock(Options);
            MigrationRunner = new SqliteMigrationRunner(Options, ConnectionFactory, WorkspaceLock);
            UnitOfWorkFactory = new SqliteUnitOfWorkFactory(
                Options,
                ConnectionFactory,
                WorkspaceLock,
                MigrationRunner,
                TimeSpan.FromSeconds(5),
                loggerFactory);
            Executor = new SqliteCommandExecutor(loggerFactory?.CreateLogger<SqliteCommandExecutor>());
        }

        public string WorkspaceRoot { get; }

        public SqliteWorkspaceOptions Options { get; }

        public SqliteConnectionFactory ConnectionFactory { get; }

        public WorkspaceMutexLock WorkspaceLock { get; }

        public SqliteMigrationRunner MigrationRunner { get; }

        public SqliteUnitOfWorkFactory UnitOfWorkFactory { get; }

        public SqliteCommandExecutor Executor { get; }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(WorkspaceRoot))
            {
                Directory.Delete(WorkspaceRoot, recursive: true);
            }
        }
    }

    private sealed class InMemoryLoggerFactory : ILoggerFactory
    {
        private readonly ConcurrentQueue<string> _entries = new();

        public IReadOnlyList<string> Entries => [.. _entries];

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(_entries, categoryName);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(ConcurrentQueue<string> entries, string categoryName) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                string formatted = formatter(state, exception);
                entries.Enqueue($"[{logLevel}][{categoryName}][{eventId.Id}] {formatted}");
            }
        }
    }

    private sealed class ThrowingOnEventLoggerFactory(int targetEventId, Exception exceptionToThrow) : ILoggerFactory
    {
        private readonly ConcurrentQueue<string> _entries = new();

        public IReadOnlyList<string> Entries => [.. _entries];

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public ILogger CreateLogger(string categoryName) =>
            new ThrowingCapturingLogger(_entries, categoryName, targetEventId, exceptionToThrow);

        public void Dispose()
        {
        }

        private sealed class ThrowingCapturingLogger(
            ConcurrentQueue<string> entries,
            string categoryName,
            int targetEventId,
            Exception exceptionToThrow) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                string formatted = formatter(state, exception);
                entries.Enqueue($"[{logLevel}][{categoryName}][{eventId.Id}] {formatted}");
                if (eventId.Id == targetEventId)
                {
                    throw exceptionToThrow;
                }
            }
        }
    }
}

