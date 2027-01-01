using System.Globalization;
using LedgerDesk.Persistence.Concurrency;
using LedgerDesk.Persistence.Configuration;
using LedgerDesk.Persistence.Connections;
using LedgerDesk.Persistence.Migrations;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LedgerDesk.Integration.Tests.Persistence;

public sealed class DatabaseSchemaTriggersIntegrationTests
{
    private const string CompanyId = "3fa85f64-5717-4562-b3fc-2c963f66afa6";
    private const string OperationUuid1 = "9b1deb4d-3b7d-4bad-9bdd-2b0d7b3dcb6d";
    private const string OperationUuid2 = "1b9d6bcd-bbfd-4b2d-9b5d-ab8dfbbd4bed";
    private const string SampleSha256 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [Fact]
    public async Task RegistrySchemaTriggers_EnforceDb01IdentityDb03StateMachineBkp13AndImmutability()
    {
        using SchemaHarness harness = new();
        await harness.Runner.MigrateRegistryAsync();

        await using SqliteConnection conn = await harness.Factory.OpenRegistryConnectionAsync();

        // schema_migrations is immutable (UPDATE / DELETE rejected).
        SqliteException migUpdEx = await Assert.ThrowsAsync<SqliteException>(
            () => ExecuteNonQueryAsync(conn, "UPDATE schema_migrations SET name = 'tampered' WHERE version = 1;"));
        Assert.Contains("MIGRATION_IMMUTABLE", migUpdEx.Message, StringComparison.Ordinal);

        SqliteException migDelEx = await Assert.ThrowsAsync<SqliteException>(
            () => ExecuteNonQueryAsync(conn, "DELETE FROM schema_migrations WHERE version = 1;"));
        Assert.Contains("MIGRATION_IMMUTABLE", migDelEx.Message, StringComparison.Ordinal);

        // DB-01: Uppercase UUID and mismatched database_path rejected.
        await Assert.ThrowsAsync<SqliteException>(() => ExecuteNonQueryAsync(conn, """
            INSERT INTO companies (company_id, company_name, database_path, created_at, updated_at)
            VALUES ('3FA85F64-5717-4562-B3FC-2C963F66AFA6', 'Bad Case', 'Companies/3FA85F64-5717-4562-B3FC-2C963F66AFA6/company.db', '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');
            """));

        await Assert.ThrowsAsync<SqliteException>(() => ExecuteNonQueryAsync(conn, $"""
            INSERT INTO companies (company_id, company_name, database_path, created_at, updated_at)
            VALUES ('{CompanyId}', 'Bad Path', 'Companies/other/company.db', '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');
            """));

        // Valid company insert via Path 2A Provisioning -> Ready lifecycle + identity immutability trigger.
        await ExecuteNonQueryAsync(conn, $"""
            INSERT INTO companies (company_id, company_name, database_path, created_at, updated_at, is_active, provisioning_state)
            VALUES ('{CompanyId}', 'Acme Trading', 'Companies/{CompanyId}/company.db', '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z', 0, 'Provisioning');
            UPDATE companies
            SET provisioning_state = 'Ready', is_active = 1, updated_at = '2026-04-01T00:00:01Z'
            WHERE company_id = '{CompanyId}';
            """);

        // Direct Ready insert without active Restore in TargetReplaced state must fail (DEC-P10-07.3 Path 2A).
        SqliteException directReadyEx = await Assert.ThrowsAsync<SqliteException>(() => ExecuteNonQueryAsync(conn, """
            INSERT INTO companies (company_id, company_name, database_path, created_at, updated_at, is_active, provisioning_state)
            VALUES ('4fa85f64-5717-4562-b3fc-2c963f66afa7', 'Direct Ready Co', 'Companies/4fa85f64-5717-4562-b3fc-2c963f66afa7/company.db', '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z', 1, 'Ready');
            """));
        Assert.Contains("COMPANY_DIRECT_READY_INSERT_FORBIDDEN", directReadyEx.Message, StringComparison.Ordinal);

        // Ready -> Provisioning must be permanently blocked.
        SqliteException revertProvEx = await Assert.ThrowsAsync<SqliteException>(() => ExecuteNonQueryAsync(
            conn,
            $"UPDATE companies SET provisioning_state = 'Provisioning', is_active = 0 WHERE company_id = '{CompanyId}';"));
        Assert.Contains("COMPANY_PROVISIONING_STATE_IMMUTABLE", revertProvEx.Message, StringComparison.Ordinal);

        // Rev 1 Correction 2: Provisioning row rejects direct-SQL ON CONFLICT DO UPDATE (even with is_active=0 & last_opened_at=NULL)
        // and blocks Backup/Restore staging in workspace_operations_log.
        const string provisioningOnlyId = "5fa85f64-5717-4562-b3fc-2c963f66afa8";
        await ExecuteNonQueryAsync(conn, $"""
            INSERT INTO companies (company_id, company_name, database_path, created_at, updated_at, is_active, last_opened_at, provisioning_state)
            VALUES ('{provisioningOnlyId}', 'In Flight Co', 'Companies/{provisioningOnlyId}/company.db', '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z', 0, NULL, 'Provisioning');
            """);

        // P9.4-style default-Ready ON CONFLICT DO UPDATE over a Provisioning row is blocked immediately by BEFORE INSERT guard.
        SqliteException defaultReadyUpsertEx = await Assert.ThrowsAsync<SqliteException>(() => ExecuteNonQueryAsync(conn, $"""
            INSERT INTO companies (company_id, company_name, database_path, created_at, updated_at, is_active, last_opened_at)
            VALUES ('{provisioningOnlyId}', 'Restored Co', 'Companies/{provisioningOnlyId}/company.db', '2026-04-01T00:00:00Z', '2026-04-02T00:00:00Z', 0, NULL)
            ON CONFLICT(company_id) DO UPDATE SET
                company_name = excluded.company_name,
                updated_at = excluded.updated_at,
                is_active = excluded.is_active,
                last_opened_at = excluded.last_opened_at;
            """));
        Assert.Contains("COMPANY_DIRECT_READY_INSERT_FORBIDDEN", defaultReadyUpsertEx.Message, StringComparison.Ordinal);

        // Even an explicit Provisioning ON CONFLICT DO UPDATE or direct UPDATE on a Provisioning row (is_active=0, last_opened_at=NULL)
        // is blocked by trg_companies_provisioning_transition_guard (COMPANY_PROVISIONING_INPLACE_UPDATE_FORBIDDEN).
        SqliteException inPlaceUpsertEx = await Assert.ThrowsAsync<SqliteException>(() => ExecuteNonQueryAsync(conn, $"""
            INSERT INTO companies (company_id, company_name, database_path, created_at, updated_at, is_active, last_opened_at, provisioning_state)
            VALUES ('{provisioningOnlyId}', 'Restored Co', 'Companies/{provisioningOnlyId}/company.db', '2026-04-01T00:00:00Z', '2026-04-02T00:00:00Z', 0, NULL, 'Provisioning')
            ON CONFLICT(company_id) DO UPDATE SET
                company_name = excluded.company_name,
                updated_at = excluded.updated_at,
                is_active = excluded.is_active,
                last_opened_at = excluded.last_opened_at;
            """));
        Assert.Contains("COMPANY_PROVISIONING_INPLACE_UPDATE_FORBIDDEN", inPlaceUpsertEx.Message, StringComparison.Ordinal);

        const string blockedRestoreOp = "6fa85f64-5717-4562-b3fc-2c963f66afa9";
        SqliteException blockedWopEx = await Assert.ThrowsAsync<SqliteException>(() => ExecuteNonQueryAsync(conn, $"""
            INSERT INTO workspace_operations_log
                (operation_uuid, company_id, target_company_id, operation_type, state, archive_sha256, staging_rel_path, pre_restore_rel_path, started_at, updated_at)
            VALUES
                ('{blockedRestoreOp}', '{provisioningOnlyId}', '{provisioningOnlyId}', 'Restore', 'Staged', '{SampleSha256}', '.staging/{blockedRestoreOp}', '.pre-restore/{blockedRestoreOp}', '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');
            """));
        Assert.Contains("COMPANY_PROVISIONING_OPERATION_FORBIDDEN", blockedWopEx.Message, StringComparison.Ordinal);

        SqliteException idMutEx = await Assert.ThrowsAsync<SqliteException>(
            () => ExecuteNonQueryAsync(conn, $"UPDATE companies SET created_at = '2026-04-02T00:00:00Z' WHERE company_id = '{CompanyId}';"));
        Assert.Contains("COMPANY_IDENTITY_IMMUTABLE", idMutEx.Message, StringComparison.Ordinal);

        // DB-03 & BKP-13: workspace_operations_log must enter as Staged, enforce Backup ArchiveStaged/Completed transitions,
        // enforce single active op per company, freeze terminal state, and forbid DELETE.
        SqliteException nonStagedEx = await Assert.ThrowsAsync<SqliteException>(() => ExecuteNonQueryAsync(conn, $"""
            INSERT INTO workspace_operations_log
                (operation_uuid, company_id, target_company_id, operation_type, state, archive_sha256, staging_rel_path, destination_archive_path, started_at, updated_at)
            VALUES
                ('{OperationUuid1}', '{CompanyId}', '{CompanyId}', 'Backup', 'Completed', '{SampleSha256}', '.staging/{OperationUuid1}', 'C:\Backups\acme.abak', '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');
            """));
        Assert.Contains("WOP_INSERT_STAGED_ONLY", nonStagedEx.Message, StringComparison.Ordinal);

        await ExecuteNonQueryAsync(conn, $"""
            INSERT INTO workspace_operations_log
                (operation_uuid, company_id, target_company_id, operation_type, state, staging_rel_path, destination_archive_path, started_at, updated_at)
            VALUES
                ('{OperationUuid1}', '{CompanyId}', '{CompanyId}', 'Backup', 'Staged', '.staging/{OperationUuid1}', 'C:\Backups\acme.abak', '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');
            """);

        // Second concurrent active op on same company blocked by uq_workspace_ops_single_active_per_company.
        await Assert.ThrowsAsync<SqliteException>(() => ExecuteNonQueryAsync(conn, $"""
            INSERT INTO workspace_operations_log
                (operation_uuid, company_id, target_company_id, operation_type, state, staging_rel_path, destination_archive_path, started_at, updated_at)
            VALUES
                ('{OperationUuid2}', '{CompanyId}', '{CompanyId}', 'Backup', 'Staged', '.staging/{OperationUuid2}', 'C:\Backups\acme2.abak', '2026-04-01T00:01:00Z', '2026-04-01T00:01:00Z');
            """));

        // ArchiveStaged requires archive_sha256.
        SqliteException hashReqEx = await Assert.ThrowsAsync<SqliteException>(
            () => ExecuteNonQueryAsync(conn, $"UPDATE workspace_operations_log SET state = 'ArchiveStaged', updated_at = '2026-04-01T00:02:00Z' WHERE operation_uuid = '{OperationUuid1}';"));
        Assert.Contains("WOP_ARCHIVE_HASH_REQUIRED", hashReqEx.Message, StringComparison.Ordinal);

        // Valid BKP-13 transitions: Staged -> ArchiveStaged -> Completed.
        await ExecuteNonQueryAsync(conn, $"""
            UPDATE workspace_operations_log
            SET state = 'ArchiveStaged', archive_sha256 = '{SampleSha256}', updated_at = '2026-04-01T00:02:00Z'
            WHERE operation_uuid = '{OperationUuid1}';
            UPDATE workspace_operations_log
            SET state = 'Completed', updated_at = '2026-04-01T00:03:00Z'
            WHERE operation_uuid = '{OperationUuid1}';
            """);

        // Terminal state frozen + DELETE blocked.
        SqliteException termEx = await Assert.ThrowsAsync<SqliteException>(
            () => ExecuteNonQueryAsync(conn, $"UPDATE workspace_operations_log SET state = 'Failed', updated_at = '2026-04-01T00:04:00Z' WHERE operation_uuid = '{OperationUuid1}';"));
        Assert.Contains("WOP_TERMINAL_IMMUTABLE", termEx.Message, StringComparison.Ordinal);

        SqliteException delOpEx = await Assert.ThrowsAsync<SqliteException>(
            () => ExecuteNonQueryAsync(conn, $"DELETE FROM workspace_operations_log WHERE operation_uuid = '{OperationUuid1}';"));
        Assert.Contains("AUDIT_IMMUTABLE", delOpEx.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TST_PAY_01_To_TST_PAY_08_DecP905OptionA_ConstraintsAndTriggersVerifiedEndToEnd()
    {
        using SchemaHarness harness = new();
        await harness.Runner.MigrateCompanyAsync(CompanyId);

        await using SqliteConnection conn = await harness.Factory.OpenCompanyConnectionAsync(CompanyId);
        await SeedBaselineCompanyFixturesAsync(conn);

        // TST-PAY-01: Positive cash payment (amount > 0, valid account_id, Cash mode) inserts, allocates, posts, and reverses cleanly.
        await ExecuteNonQueryAsync(conn, """
            INSERT INTO payments
                (financial_year_id, payment_type, payment_number, payment_date, party_id, account_id, payment_mode,
                 amount_money_scaled, discount_money_scaled, write_off_money_scaled, status, created_at, updated_at)
            VALUES
                (1, 'Receipt', 'RCP-001', '2026-05-01', 1, 1, 'Cash',
                 1000000, 0, 0, 'Draft', '2026-05-01T10:00:00Z', '2026-05-01T10:00:00Z');
            """);
        long pay1 = await LastInsertRowIdAsync(conn);

        await ExecuteNonQueryAsync(conn, $"""
            INSERT INTO payment_allocations
                (payment_id, voucher_id, allocated_money_scaled, discount_money_scaled, write_off_money_scaled, allocation_date, created_at)
            VALUES
                ({pay1}, 1, 1000000, 0, 0, '2026-05-01', '2026-05-01T10:00:00Z');
            UPDATE payments SET status = 'Posted', posted_at = '2026-05-01T10:00:00Z', updated_at = '2026-05-01T10:00:01Z' WHERE payment_id = {pay1};
            UPDATE payment_allocations SET is_reversed = 1, reversed_at = '2026-05-02T10:00:00Z' WHERE payment_id = {pay1};
            UPDATE payments SET status = 'Reversed', updated_at = '2026-05-02T10:00:00Z' WHERE payment_id = {pay1};
            """);

        // TST-PAY-02: Positive cash payment with NULL account_id OR SettlementAdjustment mode is rejected.
        await Assert.ThrowsAsync<SqliteException>(() => ExecuteNonQueryAsync(conn, """
            INSERT INTO payments
                (financial_year_id, payment_type, payment_number, payment_date, party_id, account_id, payment_mode,
                 amount_money_scaled, status, created_at, updated_at)
            VALUES
                (1, 'Receipt', 'RCP-BAD-1', '2026-05-01', 1, NULL, 'Cash',
                 500000, 'Draft', '2026-05-01T10:00:00Z', '2026-05-01T10:00:00Z');
            """));

        await Assert.ThrowsAsync<SqliteException>(() => ExecuteNonQueryAsync(conn, """
            INSERT INTO payments
                (financial_year_id, payment_type, payment_number, payment_date, party_id, account_id, payment_mode,
                 amount_money_scaled, status, created_at, updated_at)
            VALUES
                (1, 'Receipt', 'RCP-BAD-2', '2026-05-01', 1, 1, 'SettlementAdjustment',
                 500000, 'Draft', '2026-05-01T10:00:00Z', '2026-05-01T10:00:00Z');
            """));

        // TST-PAY-03: Zero-cash SettlementAdjustment (amount=0, account_id=NULL, write_off>0 or discount>0)
        // inserts, allocates (allocated=0, write_off>0), posts, rejects NULL->non-NULL account_id mutation,
        // and transitions Posted -> Reversed cleanly (directly proving OLD.account_id IS NEW.account_id!).
        await ExecuteNonQueryAsync(conn, """
            INSERT INTO payments
                (financial_year_id, payment_type, payment_number, payment_date, party_id, account_id, payment_mode,
                 amount_money_scaled, discount_money_scaled, write_off_money_scaled, status, created_at, updated_at)
            VALUES
                (1, 'Receipt', 'ADJ-001', '2026-05-03', 1, NULL, 'SettlementAdjustment',
                 0, 0, 5, 'Draft', '2026-05-03T10:00:00Z', '2026-05-03T10:00:00Z');
            """);
        long adjPayId = await LastInsertRowIdAsync(conn);

        await ExecuteNonQueryAsync(conn, $"""
            INSERT INTO payment_allocations
                (payment_id, voucher_id, allocated_money_scaled, discount_money_scaled, write_off_money_scaled, allocation_date, created_at)
            VALUES
                ({adjPayId}, 1, 0, 0, 5, '2026-05-03', '2026-05-03T10:00:00Z');
            UPDATE payments SET status = 'Posted', posted_at = '2026-05-03T10:00:00Z', updated_at = '2026-05-03T10:00:01Z' WHERE payment_id = {adjPayId};
            """);

        // Mutating account_id from NULL -> 1 on Posted SettlementAdjustment must still be blocked!
        SqliteException accMutEx = await Assert.ThrowsAsync<SqliteException>(
            () => ExecuteNonQueryAsync(conn, $"UPDATE payments SET account_id = 1 WHERE payment_id = {adjPayId};"));
        Assert.Contains("DOC_IMMUTABLE", accMutEx.Message, StringComparison.Ordinal);

        // Controlled Posted -> Reversed on NULL account_id MUST succeed (OLD.account_id IS NEW.account_id).
        await ExecuteNonQueryAsync(conn, $"""
            UPDATE payment_allocations SET is_reversed = 1, reversed_at = '2026-05-04T10:00:00Z' WHERE payment_id = {adjPayId};
            UPDATE payments SET status = 'Reversed', updated_at = '2026-05-04T10:00:00Z' WHERE payment_id = {adjPayId};
            """);

        // TST-PAY-04: Zero-cash payment with non-NULL account_id, OR cash mode, OR unallocated > 0, OR WHT > 0 rejected.
        await Assert.ThrowsAsync<SqliteException>(() => ExecuteNonQueryAsync(conn, """
            INSERT INTO payments
                (financial_year_id, payment_type, payment_number, payment_date, party_id, account_id, payment_mode,
                 amount_money_scaled, write_off_money_scaled, status, created_at, updated_at)
            VALUES
                (1, 'Receipt', 'ADJ-BAD-1', '2026-05-03', 1, 1, 'SettlementAdjustment',
                 0, 5, 'Draft', '2026-05-03T10:00:00Z', '2026-05-03T10:00:00Z');
            """));

        await Assert.ThrowsAsync<SqliteException>(() => ExecuteNonQueryAsync(conn, """
            INSERT INTO payments
                (financial_year_id, payment_type, payment_number, payment_date, party_id, account_id, payment_mode,
                 amount_money_scaled, discount_money_scaled, status, created_at, updated_at)
            VALUES
                (1, 'Receipt', 'ADJ-BAD-2', '2026-05-03', 1, NULL, 'Cash',
                 0, 5000, 'Draft', '2026-05-03T10:00:00Z', '2026-05-03T10:00:00Z');
            """));

        await Assert.ThrowsAsync<SqliteException>(() => ExecuteNonQueryAsync(conn, """
            INSERT INTO payments
                (financial_year_id, payment_type, payment_number, payment_date, party_id, account_id, payment_mode,
                 amount_money_scaled, write_off_money_scaled, cached_unallocated_money_scaled, status, created_at, updated_at)
            VALUES
                (1, 'Receipt', 'ADJ-BAD-3', '2026-05-03', 1, NULL, 'SettlementAdjustment',
                 0, 5, 1, 'Draft', '2026-05-03T10:00:00Z', '2026-05-03T10:00:00Z');
            """));

        await Assert.ThrowsAsync<SqliteException>(() => ExecuteNonQueryAsync(conn, """
            INSERT INTO payments
                (financial_year_id, payment_type, payment_number, payment_date, party_id, account_id, payment_mode,
                 amount_money_scaled, write_off_money_scaled, withholding_tax_money_scaled, status, created_at, updated_at)
            VALUES
                (1, 'Receipt', 'ADJ-BAD-4', '2026-05-03', 1, NULL, 'SettlementAdjustment',
                 0, 5, 100, 'Draft', '2026-05-03T10:00:00Z', '2026-05-03T10:00:00Z');
            """));

        // TST-PAY-05: All-zero payment and all-zero allocation rejected.
        await Assert.ThrowsAsync<SqliteException>(() => ExecuteNonQueryAsync(conn, """
            INSERT INTO payments
                (financial_year_id, payment_type, payment_number, payment_date, party_id, account_id, payment_mode,
                 amount_money_scaled, discount_money_scaled, write_off_money_scaled, status, created_at, updated_at)
            VALUES
                (1, 'Receipt', 'ADJ-ZERO', '2026-05-03', 1, NULL, 'SettlementAdjustment',
                 0, 0, 0, 'Draft', '2026-05-03T10:00:00Z', '2026-05-03T10:00:00Z');
            """));

        // TST-PAY-06: Multi-voucher positive-cash payment with Voucher 1 (cash allocated > 0) and Voucher 2 (allocated = 0, write_off > 0).
        await ExecuteNonQueryAsync(conn, """
            INSERT INTO payments
                (financial_year_id, payment_type, payment_number, payment_date, party_id, account_id, payment_mode,
                 amount_money_scaled, discount_money_scaled, write_off_money_scaled, status, created_at, updated_at)
            VALUES
                (1, 'Receipt', 'RCP-MULTI', '2026-05-05', 1, 1, 'UPI',
                 1000000, 0, 10, 'Draft', '2026-05-05T10:00:00Z', '2026-05-05T10:00:00Z');
            """);
        long multiPayId = await LastInsertRowIdAsync(conn);

        // Also proves all-zero allocation on valid payment is rejected (TST-PAY-05).
        await Assert.ThrowsAsync<SqliteException>(() => ExecuteNonQueryAsync(conn, $"""
            INSERT INTO payment_allocations
                (payment_id, voucher_id, allocated_money_scaled, discount_money_scaled, write_off_money_scaled, allocation_date, created_at)
            VALUES
                ({multiPayId}, 1, 0, 0, 0, '2026-05-05', '2026-05-05T10:00:00Z');
            """));

        await ExecuteNonQueryAsync(conn, $"""
            INSERT INTO payment_allocations
                (payment_id, voucher_id, allocated_money_scaled, discount_money_scaled, write_off_money_scaled, allocation_date, created_at)
            VALUES
                ({multiPayId}, 1, 1000000, 0, 0, '2026-05-05', '2026-05-05T10:00:00Z');
            """);
        long alloc1Id = await LastInsertRowIdAsync(conn);

        await ExecuteNonQueryAsync(conn, $"""
            INSERT INTO payment_allocations
                (payment_id, voucher_id, allocated_money_scaled, discount_money_scaled, write_off_money_scaled, allocation_date, created_at)
            VALUES
                ({multiPayId}, 2, 0, 0, 10, '2026-05-05', '2026-05-05T10:00:00Z');
            """);
        long alloc2Id = await LastInsertRowIdAsync(conn);

        await ExecuteNonQueryAsync(conn, $"UPDATE payments SET status = 'Posted', posted_at = '2026-05-05T10:00:00Z', updated_at = '2026-05-05T10:00:01Z' WHERE payment_id = {multiPayId};");

        // TST-PAY-07: Allocation guard rejects (a) cash allocation against zero-cash SettlementAdjustment header,
        // (b) allocation against Reversed payment, and (c) allocation against missing parent payment.
        await ExecuteNonQueryAsync(conn, """
            INSERT INTO payments
                (financial_year_id, payment_type, payment_number, payment_date, party_id, account_id, payment_mode,
                 amount_money_scaled, discount_money_scaled, status, created_at, updated_at)
            VALUES
                (1, 'Receipt', 'ADJ-DISC', '2026-05-06', 1, NULL, 'SettlementAdjustment',
                 0, 50000, 'Draft', '2026-05-06T10:00:00Z', '2026-05-06T10:00:00Z');
            """);
        long adjDiscId = await LastInsertRowIdAsync(conn);

        SqliteException zeroCashAllocEx = await Assert.ThrowsAsync<SqliteException>(() => ExecuteNonQueryAsync(conn, $"""
            INSERT INTO payment_allocations
                (payment_id, voucher_id, allocated_money_scaled, discount_money_scaled, write_off_money_scaled, allocation_date, created_at)
            VALUES
                ({adjDiscId}, 1, 10000, 0, 0, '2026-05-06', '2026-05-06T10:00:00Z');
            """));
        Assert.Contains("ALLOC_ZERO_CASH_PAYMENT", zeroCashAllocEx.Message, StringComparison.Ordinal);

        SqliteException reversedParentEx = await Assert.ThrowsAsync<SqliteException>(() => ExecuteNonQueryAsync(conn, $"""
            INSERT INTO payment_allocations
                (payment_id, voucher_id, allocated_money_scaled, discount_money_scaled, write_off_money_scaled, allocation_date, created_at)
            VALUES
                ({pay1}, 1, 10000, 0, 0, '2026-05-06', '2026-05-06T10:00:00Z');
            """));
        Assert.Contains("ALLOC_INVALID_PAYMENT", reversedParentEx.Message, StringComparison.Ordinal);

        SqliteException missingParentEx = await Assert.ThrowsAsync<SqliteException>(() => ExecuteNonQueryAsync(conn, """
            INSERT INTO payment_allocations
                (payment_id, voucher_id, allocated_money_scaled, discount_money_scaled, write_off_money_scaled, allocation_date, created_at)
            VALUES
                (999999, 1, 10000, 0, 0, '2026-05-06', '2026-05-06T10:00:00Z');
            """));
        Assert.Contains("ALLOC_INVALID_PAYMENT", missingParentEx.Message, StringComparison.Ordinal);

        // TST-PAY-08: Append-only partial reversal (reverse row #2 while row #1 stays active) succeeds;
        // financial mutation and DELETE are rejected.
        await ExecuteNonQueryAsync(conn, $"UPDATE payment_allocations SET is_reversed = 1, reversed_at = '2026-05-07T10:00:00Z' WHERE allocation_id = {alloc2Id};");

        Assert.Equal(1L, await ExecuteScalarInt64Async(conn, $"SELECT COUNT(1) FROM payment_allocations WHERE payment_id = {multiPayId} AND is_reversed = 0;"));
        Assert.Equal(1L, await ExecuteScalarInt64Async(conn, $"SELECT COUNT(1) FROM payment_allocations WHERE payment_id = {multiPayId} AND is_reversed = 1;"));

        SqliteException mutAllocEx = await Assert.ThrowsAsync<SqliteException>(
            () => ExecuteNonQueryAsync(conn, $"UPDATE payment_allocations SET allocated_money_scaled = 500000 WHERE allocation_id = {alloc1Id};"));
        Assert.Contains("DOC_IMMUTABLE", mutAllocEx.Message, StringComparison.Ordinal);

        SqliteException delAllocEx = await Assert.ThrowsAsync<SqliteException>(
            () => ExecuteNonQueryAsync(conn, $"DELETE FROM payment_allocations WHERE allocation_id = {alloc1Id};"));
        Assert.Contains("DOC_IMMUTABLE", delAllocEx.Message, StringComparison.Ordinal);

        Assert.Equal("ok", await ExecuteScalarStringAsync(conn, "PRAGMA integrity_check;"));
        Assert.Equal(0L, await CountRowsAsync(conn, "PRAGMA foreign_key_check;"));
    }

    [Fact]
    public async Task CoreCompanyTriggers_EnforceFinancialYearLockFifoDb02WithholdingTax03To05AndAuditAppendOnly()
    {
        using SchemaHarness harness = new();
        await harness.Runner.MigrateCompanyAsync(CompanyId);

        await using SqliteConnection conn = await harness.Factory.OpenCompanyConnectionAsync(CompanyId);
        await SeedBaselineCompanyFixturesAsync(conn);

        // 1. Overlapping FY rejected.
        SqliteException fyOverlapEx = await Assert.ThrowsAsync<SqliteException>(() => ExecuteNonQueryAsync(conn, """
            INSERT INTO financial_years (label, start_date, end_date, status, is_default, created_at, updated_at)
            VALUES ('FY26-Overlap', '2026-10-01', '2027-09-30', 'Open', 0, '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');
            """));
        Assert.Contains("FY_OVERLAP", fyOverlapEx.Message, StringComparison.Ordinal);

        // 2. audit_logs append-only (UPDATE & DELETE blocked).
        await ExecuteNonQueryAsync(conn, """
            INSERT INTO audit_logs (entity_type, entity_id, operation, occurred_at, new_state_json)
            VALUES ('Voucher', '1', 'Post', '2026-05-01T00:00:00Z', '{"status":"Posted"}');
            """);

        SqliteException auditUpdEx = await Assert.ThrowsAsync<SqliteException>(
            () => ExecuteNonQueryAsync(conn, "UPDATE audit_logs SET operation = 'Tamper' WHERE audit_log_id = 1;"));
        Assert.Contains("AUDIT_IMMUTABLE", auditUpdEx.Message, StringComparison.Ordinal);

        SqliteException auditDelEx = await Assert.ThrowsAsync<SqliteException>(
            () => ExecuteNonQueryAsync(conn, "DELETE FROM audit_logs WHERE audit_log_id = 1;"));
        Assert.Contains("AUDIT_IMMUTABLE", auditDelEx.Message, StringComparison.Ordinal);

        // 3. DB-02 FIFO algebraic reconciliation: stock_lots remaining_quantity_scaled must equal original - net allocated.
        await ExecuteNonQueryAsync(conn, """
            INSERT INTO units (unit_code, unit_name, decimal_places) VALUES ('PCS', 'Pieces', 0);
            INSERT INTO items (sku, item_name, item_type, base_unit_id, created_at, updated_at)
            VALUES ('ITM-01', 'Widget', 'Goods', 1, '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');
            INSERT INTO stock_movements
                (financial_year_id, item_id, movement_date, movement_type, source_type, source_id,
                 quantity_delta_scaled, unit_cost_money_scaled, total_cost_money_scaled, created_at)
            VALUES
                (1, 1, '2026-05-01', 'Purchase', 'Voucher', 1, 100000, 500000, 5000000, '2026-05-01T00:00:00Z');
            INSERT INTO stock_lots
                (item_id, source_movement_id, received_at, original_quantity_scaled, remaining_quantity_scaled, unit_cost_money_scaled, created_at)
            VALUES
                (1, 1, '2026-05-01', 100000, 100000, 500000, '2026-05-01T00:00:00Z');
            """);

        // Arbitrary remaining_quantity_scaled drift without matching stock_lot_allocations is rejected (DB-02).
        SqliteException fifoDriftEx = await Assert.ThrowsAsync<SqliteException>(
            () => ExecuteNonQueryAsync(conn, "UPDATE stock_lots SET remaining_quantity_scaled = 50000 WHERE stock_lot_id = 1;"));
        Assert.Contains("STOCK_LOT_ALLOCATION_MISMATCH", fifoDriftEx.Message, StringComparison.Ordinal);

        // 4. TAX-03 & TAX-05: Synthetic withholding rule + Posted withholding_event freeze (zero statutory production seed data).
        await ExecuteNonQueryAsync(conn, """
            INSERT INTO withholding_tax_rules
                (rule_code, tax_kind, statutory_regime, section_code, nature_classification,
                 payer_eligibility, payee_eligibility, pan_condition, trigger_event_type,
                 threshold_type, threshold_aggregation_period, calculation_base, rate_percentage_scaled,
                 effective_from, source_url, source_reference, rule_version, review_status, created_at)
            VALUES
                ('SYN-TDS-01', 'TDS', 'IT_ACT_1961', 'SYN-194X', 'TestServices',
                 'Any', 'Any', 'ValidPanFurnished', 'CreditOrPaymentEarlier',
                 'SingleTransaction', 'PerTransaction', 'PreTaxTaxableValue', 100000,
                 '2026-04-01', 'https://example.invalid/synthetic-rule', 'SYN-REF-01', 1, 'ApprovedByCA', '2026-04-01T00:00:00Z');

            INSERT INTO withholding_events
                (financial_year_id, party_id, tax_kind, event_kind, source_event_kind, voucher_id,
                 recognition_idempotency_key, posting_date, withholding_recognition_date, deposit_due_date,
                 withholding_rule_id, rule_code_snapshot, statutory_regime_snapshot, section_code_snapshot,
                 trigger_event_type_snapshot, pan_condition_snapshot, calculation_base_snapshot,
                 rounding_method_snapshot, rate_percentage_snapshot_scaled, rule_version_snapshot,
                 gross_event_amount_money_scaled, taxable_base_money_scaled, net_withholding_base_money_scaled,
                 withholding_tax_money_scaled, status, created_at)
            VALUES
                (1, 1, 'TDS', 'Recognition', 'VoucherCredit', 1,
                 'Voucher:1:TDS:Rule:1:Recognition', '2026-05-01', '2026-05-01', '2026-06-07',
                 1, 'SYN-TDS-01', 'IT_ACT_1961', 'SYN-194X',
                 'CreditOrPaymentEarlier', 'ValidPanFurnished', 'PreTaxTaxableValue',
                 'NearestRupee', 100000, 1,
                 1000000, 1000000, 1000000, 100000, 'Draft', '2026-05-01T00:00:00Z');

            UPDATE withholding_events SET status = 'Posted', posted_at = '2026-05-01T00:00:01Z' WHERE withholding_event_id = 1;
            """);

        // TAX-05: Referenced rule cannot be mutated (only retirement is_active 1->0 allowed).
        SqliteException ruleFreezeEx = await Assert.ThrowsAsync<SqliteException>(
            () => ExecuteNonQueryAsync(conn, "UPDATE withholding_tax_rules SET rate_percentage_scaled = 200000 WHERE withholding_rule_id = 1;"));
        Assert.Contains("WHT_RULE_IMMUTABLE", ruleFreezeEx.Message, StringComparison.Ordinal);

        // TAX-03: Posted withholding_event financial/date/snapshot columns frozen; only Posted -> Reversed permitted.
        SqliteException whtFreezeEx = await Assert.ThrowsAsync<SqliteException>(
            () => ExecuteNonQueryAsync(conn, "UPDATE withholding_events SET taxable_base_money_scaled = 500000 WHERE withholding_event_id = 1;"));
        Assert.Contains("WHT_IMMUTABLE", whtFreezeEx.Message, StringComparison.Ordinal);

        await ExecuteNonQueryAsync(conn, "UPDATE withholding_events SET status = 'Reversed' WHERE withholding_event_id = 1;");

        Assert.Equal("ok", await ExecuteScalarStringAsync(conn, "PRAGMA integrity_check;"));
        Assert.Equal(0L, await CountRowsAsync(conn, "PRAGMA foreign_key_check;"));
    }

    private static async Task SeedBaselineCompanyFixturesAsync(SqliteConnection conn)
    {
        await ExecuteNonQueryAsync(conn, """
            INSERT INTO financial_years (label, start_date, end_date, status, is_default, created_at, updated_at)
            VALUES ('FY2026-27', '2026-04-01', '2027-03-31', 'Open', 1, '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');

            INSERT INTO accounts (account_code, account_name, account_class, account_sub_type, normal_side, is_system, created_at, updated_at)
            VALUES ('1001', 'Cash In Hand', 'Asset', 'Cash', 'Debit', 1, '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');

            INSERT INTO parties (party_role, party_name, created_at, updated_at)
            VALUES ('Customer', 'Alpha Customer', '2026-04-01T00:00:00Z', '2026-04-01T00:00:00Z');

            INSERT INTO vouchers
                (financial_year_id, voucher_type, voucher_number, voucher_date, party_id,
                 subtotal_money_scaled, taxable_total_money_scaled, grand_total_money_scaled,
                 net_party_amount_money_scaled, cached_balance_money_scaled, status, created_at, updated_at)
            VALUES
                (1, 'Sale', 'INV-001', '2026-05-01', 1,
                 1000000, 1000000, 1000000, 1000000, 1000000, 'Draft', '2026-05-01T00:00:00Z', '2026-05-01T00:00:00Z'),
                (1, 'Sale', 'INV-002', '2026-05-02', 1,
                 500000, 500000, 500000, 500000, 500000, 'Draft', '2026-05-02T00:00:00Z', '2026-05-02T00:00:00Z');

            UPDATE vouchers SET status = 'Posted', posted_at = '2026-05-01T00:00:01Z', updated_at = '2026-05-01T00:00:01Z' WHERE voucher_id IN (1, 2);
            """);
    }

    private static async Task ExecuteNonQueryAsync(SqliteConnection conn, string sql)
    {
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<long> LastInsertRowIdAsync(SqliteConnection conn) =>
        await ExecuteScalarInt64Async(conn, "SELECT last_insert_rowid();");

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

    private sealed class SchemaHarness : IDisposable
    {
        private readonly string _root;

        public SchemaHarness()
        {
            _root = Path.Combine(Path.GetTempPath(), $"ld_p92_trg_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_root);
            SqliteWorkspaceOptions options = new(_root);
            Factory = new SqliteConnectionFactory(options);
            WorkspaceMutexLock workspaceLock = new(options);
            Runner = new SqliteMigrationRunner(options, Factory, workspaceLock, appVersion: "1.0.0-test");
        }

        public SqliteConnectionFactory Factory { get; }

        public SqliteMigrationRunner Runner { get; }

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

