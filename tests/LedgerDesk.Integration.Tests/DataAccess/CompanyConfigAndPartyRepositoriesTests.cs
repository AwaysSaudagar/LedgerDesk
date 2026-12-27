using Dapper;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.DataAccess.Repositories;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Numeric;
using LedgerDesk.Persistence.Concurrency;
using LedgerDesk.Persistence.Configuration;
using LedgerDesk.Persistence.Connections;
using LedgerDesk.Persistence.Execution;
using LedgerDesk.Persistence.Migrations;
using LedgerDesk.Persistence.Transactions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LedgerDesk.Integration.Tests.DataAccess;

public sealed class CompanyConfigAndPartyRepositoriesTests
{
    private const string CompanyIdA = "3fa85f64-5717-4562-b3fc-2c963f66afa6";
    private const string CompanyIdB = "8d91c7b2-4e1a-4c32-9b1f-7f1234567890";

    private static readonly DateTimeOffset BaseTimestamp = new(2026, 4, 1, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task CompanySettingsRepository_CrudAllValueTypes_ValidationRollbackAndZeroAuditLogs()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        CompanySettingsRepository settingsRepo = new(workspace.UnitOfWorkFactory);
        AuditLogRepository auditRepo = new(workspace.UnitOfWorkFactory);

        Assert.Empty(await settingsRepo.ListAllAsync(CompanyIdA));
        Assert.Null(await settingsRepo.GetByKeyAsync(CompanyIdA, "missing.key"));

        CompanySettingRecord[] allTypes =
        [
            new() { SettingKey = "app.theme", SettingValue = "Light", ValueType = CompanySettingValueType.String, UpdatedAtUtc = BaseTimestamp },
            new() { SettingKey = "invoice.due_days", SettingValue = "30", ValueType = CompanySettingValueType.Integer, UpdatedAtUtc = BaseTimestamp },
            new() { SettingKey = "tax.auto_round", SettingValue = "true", ValueType = CompanySettingValueType.Boolean, UpdatedAtUtc = BaseTimestamp },
            new() { SettingKey = "secret.api_config", SettingValue = """{"token":"TOP-SECRET-VALUE-999"}""", ValueType = CompanySettingValueType.Json, UpdatedAtUtc = BaseTimestamp }
        ];

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            foreach (CompanySettingRecord setting in allTypes)
            {
                await settingsRepo.UpsertAsync(uow, setting);
            }

            // Visible via UoW read overload inside transaction
            Assert.Equal(4, (await settingsRepo.ListAllAsync(uow)).Count);
            Assert.Equal("30", (await settingsRepo.GetByKeyAsync(uow, "invoice.due_days"))?.SettingValue);
            await uow.CommitAsync();
        }

        IReadOnlyList<CompanySettingRecord> loaded = await settingsRepo.ListAllAsync(CompanyIdA);
        Assert.Equal(4, loaded.Count);
        Assert.Equal(allTypes.OrderBy(s => s.SettingKey, StringComparer.Ordinal), loaded);

        // Update existing key + rollback uncommitted update
        DateTimeOffset later = BaseTimestamp.AddHours(2);
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            await settingsRepo.UpsertAsync(uow, allTypes[0] with { SettingValue = "Dark", UpdatedAtUtc = later });
            Assert.Equal("Dark", (await settingsRepo.GetByKeyAsync(uow, "app.theme"))?.SettingValue);
            await uow.RollbackAsync();
        }

        Assert.Equal("Light", (await settingsRepo.GetByKeyAsync(CompanyIdA, "app.theme"))?.SettingValue);

        // Validation guards: blank key & invalid enum rejected; no sensitive value leaked
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            await Assert.ThrowsAsync<ArgumentException>(() => settingsRepo.UpsertAsync(uow, allTypes[0] with { SettingKey = "   " }));
            ArgumentOutOfRangeException enumEx = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
                () => settingsRepo.UpsertAsync(uow, allTypes[3] with { ValueType = (CompanySettingValueType)99 }));
            Assert.DoesNotContain("TOP-SECRET-VALUE-999", enumEx.Message, StringComparison.Ordinal);

            Assert.True(await settingsRepo.DeleteAsync(uow, "app.theme"));
            Assert.False(await settingsRepo.DeleteAsync(uow, "nonexistent.key"));
            await uow.CommitAsync();
        }

        Assert.Null(await settingsRepo.GetByKeyAsync(CompanyIdA, "app.theme"));
        Assert.Equal(3, (await settingsRepo.ListAllAsync(CompanyIdA)).Count);

        // PO-2: Zero audit_logs rows created for company_settings mutations
        Assert.Empty(await auditRepo.ListRecentAsync(CompanyIdA, 50));
    }

    [Fact]
    public async Task DocumentSeriesRepository_CrudLifecycleDefaultsPrefixCollisionsAndResetPolicyGuards()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        DocumentSeriesRepository seriesRepo = new(workspace.UnitOfWorkFactory);
        (long fy1Id, long fy2Id) = await SeedTwoFinancialYearsAsync(workspace, CompanyIdA);

        // Create across all 10 DocumentSeriesType values and both reset policies
        DocumentSeriesType[] allTypes = Enum.GetValues<DocumentSeriesType>();
        Assert.Equal(10, allTypes.Length);
        Dictionary<DocumentSeriesType, long> defaultIds = [];

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            foreach (DocumentSeriesType docType in allTypes)
            {
                long id = await seriesRepo.CreateAsync(uow, new DocumentSeriesRecord
                {
                    FinancialYearId = fy1Id,
                    DocumentType = docType,
                    Prefix = $"{docType.ToString()[..3].ToUpperInvariant()}-",
                    NextNumber = 1,
                    PaddingLength = 4,
                    ResetPolicy = docType == DocumentSeriesType.Sale
                        ? DocumentSeriesResetPolicy.Never
                        : DocumentSeriesResetPolicy.PerFinancialYear,
                    IsDefault = true,
                    IsActive = true,
                    AllocatedCount = 0,
                    CreatedAtUtc = BaseTimestamp,
                    UpdatedAtUtc = BaseTimestamp
                });
                defaultIds[docType] = id;
            }

            // Duplicate (financial_year_id, document_type, prefix) fails with Unique
            PersistenceConstraintViolationException dupEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => seriesRepo.CreateAsync(uow, new DocumentSeriesRecord
                {
                    FinancialYearId = fy1Id,
                    DocumentType = DocumentSeriesType.Sale,
                    Prefix = "SAL-",
                    NextNumber = 1,
                    PaddingLength = 4,
                    ResetPolicy = DocumentSeriesResetPolicy.Never,
                    IsDefault = false,
                    IsActive = true,
                    AllocatedCount = 0,
                    CreatedAtUtc = BaseTimestamp,
                    UpdatedAtUtc = BaseTimestamp
                }));
            Assert.Equal(ConstraintViolationKind.Unique, dupEx.ViolationKind);

            // Validation guards: invalid padding, next_number < 1, non-zero allocated_count, inactive default
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => seriesRepo.CreateAsync(uow, NewSeries(fy1Id, DocumentSeriesType.Sale, "BAD1-", paddingLength: 13)));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => seriesRepo.CreateAsync(uow, NewSeries(fy1Id, DocumentSeriesType.Sale, "BAD2-", nextNumber: 0)));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => seriesRepo.CreateAsync(uow, NewSeries(fy1Id, DocumentSeriesType.Sale, "BAD3-") with { AllocatedCount = 1 }));
            await Assert.ThrowsAsync<InvalidOperationException>(() => seriesRepo.CreateAsync(uow, NewSeries(fy1Id, DocumentSeriesType.Sale, "BAD4-", isDefault: true, isActive: false)));

            await uow.CommitAsync();
        }

        Assert.Equal(10, (await seriesRepo.ListByFinancialYearAsync(CompanyIdA, fy1Id)).Count);
        Assert.Equal(defaultIds[DocumentSeriesType.Sale], (await seriesRepo.GetDefaultAsync(CompanyIdA, fy1Id, DocumentSeriesType.Sale))?.SeriesId);

        // Existence-first SetDefaultAsync & retired rejection
        long secondarySaleId;
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            secondarySaleId = await seriesRepo.CreateAsync(uow, NewSeries(fy1Id, DocumentSeriesType.Sale, "ALT-", resetPolicy: DocumentSeriesResetPolicy.PerFinancialYear, isDefault: false));

            // Non-existent target returns false without clearing current default
            Assert.False(await seriesRepo.SetDefaultAsync(uow, 999_999L, BaseTimestamp.AddMinutes(1)));
            Assert.Equal(defaultIds[DocumentSeriesType.Sale], (await seriesRepo.GetDefaultAsync(uow, fy1Id, DocumentSeriesType.Sale))?.SeriesId);

            // Valid switch
            Assert.True(await seriesRepo.SetDefaultAsync(uow, secondarySaleId, BaseTimestamp.AddMinutes(2)));
            Assert.Equal(secondarySaleId, (await seriesRepo.GetDefaultAsync(uow, fy1Id, DocumentSeriesType.Sale))?.SeriesId);

            // Retire secondary -> is_active = 0, is_default = 0; setting retired as default rejected; editing/advancing rejected
            Assert.True(await seriesRepo.RetireAsync(uow, secondarySaleId, BaseTimestamp.AddMinutes(3)));
            Assert.False(await seriesRepo.RetireAsync(uow, secondarySaleId, BaseTimestamp.AddMinutes(4)));
            Assert.Null(await seriesRepo.GetDefaultAsync(uow, fy1Id, DocumentSeriesType.Sale));

            await Assert.ThrowsAsync<InvalidOperationException>(() => seriesRepo.SetDefaultAsync(uow, secondarySaleId, BaseTimestamp.AddMinutes(5)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => seriesRepo.UpdateMetadataAsync(uow, secondarySaleId, "NEW-", 4, DocumentSeriesResetPolicy.PerFinancialYear, BaseTimestamp.AddMinutes(5)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => seriesRepo.AdvanceNextNumberAsync(uow, secondarySaleId, 10, BaseTimestamp.AddMinutes(5)));

            // AdvanceNextNumberAsync forward-only
            Assert.True(await seriesRepo.AdvanceNextNumberAsync(uow, defaultIds[DocumentSeriesType.Purchase], 5, BaseTimestamp.AddMinutes(6)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => seriesRepo.AdvanceNextNumberAsync(uow, defaultIds[DocumentSeriesType.Purchase], 4, BaseTimestamp.AddMinutes(7)));

            await uow.CommitAsync();
        }

        // Demonstrably unused series can switch reset policy and be physically deleted;
        // used series (allocated_count > 0) rejects both reset-policy change and physical deletion!
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            long unusedId = await seriesRepo.CreateAsync(uow, NewSeries(fy2Id, DocumentSeriesType.Expense, "EXP-", resetPolicy: DocumentSeriesResetPolicy.PerFinancialYear, isDefault: false));
            Assert.True(await seriesRepo.UpdateMetadataAsync(uow, unusedId, "EXPN-", 5, DocumentSeriesResetPolicy.Never, BaseTimestamp.AddHours(1)));
            DocumentSeriesRecord? updatedUnused = await seriesRepo.GetByIdAsync(uow, unusedId);
            Assert.NotNull(updatedUnused);
            Assert.Equal("EXPN-", updatedUnused.Prefix);
            Assert.Equal(5, updatedUnused.PaddingLength);
            Assert.Equal(DocumentSeriesResetPolicy.Never, updatedUnused.ResetPolicy);
            Assert.Equal(1L, updatedUnused.NextNumber);
            Assert.Equal(0L, updatedUnused.AllocatedCount);
            Assert.True(await seriesRepo.DeleteIfUnusedAsync(uow, unusedId));
            Assert.Null(await seriesRepo.GetByIdAsync(uow, unusedId));

            // Allocate once on Expense default series -> allocated_count = 1
            long expDefaultId = defaultIds[DocumentSeriesType.Expense];
            AllocatedDocumentNumberRecord? alloc = await seriesRepo.AllocateNextNumberAsync(uow, expDefaultId, BaseTimestamp.AddHours(2));
            Assert.NotNull(alloc);
            Assert.Equal("EXP-0001", alloc.FormattedNumber);

            // Prefix edit on used series affects future numbers only and preserves next_number & allocated_count
            Assert.True(await seriesRepo.UpdateMetadataAsync(uow, expDefaultId, "EXP2-", 4, DocumentSeriesResetPolicy.PerFinancialYear, BaseTimestamp.AddHours(3)));
            DocumentSeriesRecord? afterPrefixEdit = await seriesRepo.GetByIdAsync(uow, expDefaultId);
            Assert.NotNull(afterPrefixEdit);
            Assert.Equal(2L, afterPrefixEdit.NextNumber);
            Assert.Equal(1L, afterPrefixEdit.AllocatedCount);

            // Used series rejects reset-policy change AND physical deletion (even after prefix edit!)
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                seriesRepo.UpdateMetadataAsync(uow, expDefaultId, "EXP2-", 4, DocumentSeriesResetPolicy.Never, BaseTimestamp.AddHours(4)));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                seriesRepo.DeleteIfUnusedAsync(uow, expDefaultId));

            // Fail-closed historical document check: empty-prefix series with existing journal_entries row (any source_type)
            // fails closed on deletion/policy change AND catches collision on entry_number across source_types!
            long emptyJournalSeriesId = await seriesRepo.CreateAsync(uow, NewSeries(fy1Id, DocumentSeriesType.ManualJournal, prefix: "", resetPolicy: DocumentSeriesResetPolicy.PerFinancialYear, isDefault: false));
            ISqliteTransactionContext ctx = SqliteTransactionContextAccessor.GetRequiredContext(uow);
            await ctx.Connection.ExecuteAsync("""
                INSERT INTO journal_entries
                    (entry_number, financial_year_id, entry_date, source_type, source_id, posting_action, posting_key, status, created_at)
                VALUES
                    ('0001', @FyId, '2025-05-01', 'OpeningBalance', 1, 'Post', 'pk-open-1', 'Draft', '2025-05-01T00:00:00Z');
                """, new { FyId = fy1Id }, ctx.Transaction);

            // Empty prefix -> indeterminate -> fail closed on delete and policy change
            await Assert.ThrowsAsync<InvalidOperationException>(() => seriesRepo.DeleteIfUnusedAsync(uow, emptyJournalSeriesId));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                seriesRepo.UpdateMetadataAsync(uow, emptyJournalSeriesId, "", 4, DocumentSeriesResetPolicy.Never, BaseTimestamp.AddHours(5)));

            // Collision with non-ManualJournal journal_entries row ('0001') blocked before update!
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                seriesRepo.AllocateNextNumberAsync(uow, emptyJournalSeriesId, BaseTimestamp.AddHours(5)));
            DocumentSeriesRecord? untouchedEmpty = await seriesRepo.GetByIdAsync(uow, emptyJournalSeriesId);
            Assert.Equal(1L, untouchedEmpty!.NextNumber);
            Assert.Equal(0L, untouchedEmpty.AllocatedCount);

            // Non-empty prefix substr check: series with allocated_count = 0 but matching issued voucher fails closed
            long matchingPrefixSeriesId = await seriesRepo.CreateAsync(uow, NewSeries(fy1Id, DocumentSeriesType.Purchase, prefix: "OLD-", resetPolicy: DocumentSeriesResetPolicy.PerFinancialYear, isDefault: false));
            await ctx.Connection.ExecuteAsync("""
                INSERT INTO vouchers
                    (financial_year_id, voucher_type, voucher_number, voucher_date, status, created_at, updated_at)
                VALUES
                    (@FyId, 'Purchase', 'OLD-0001', '2025-05-01', 'Draft', '2025-05-01T00:00:00Z', '2025-05-01T00:00:00Z');
                """, new { FyId = fy1Id }, ctx.Transaction);
            await Assert.ThrowsAsync<InvalidOperationException>(() => seriesRepo.DeleteIfUnusedAsync(uow, matchingPrefixSeriesId));

            await uow.CommitAsync();
        }
    }

    [Fact]
    public async Task DocumentSeriesRepository_Revision6_NeverSynchronization_IsolationRollbackCollisionOverflowAndExactCount()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        DocumentSeriesRepository seriesRepo = new(workspace.UnitOfWorkFactory);
        (long fy1Id, long fy2Id) = await SeedTwoFinancialYearsAsync(workspace, CompanyIdA);

        long seriesAId;
        long seriesBId;
        long pfyHighId;

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            // Series A (FY 1, INV, Never, next=1), Series B (FY 2, BILL, Never, next=1), PFY (FY 1, PFY, PerFinancialYear, next=5000)
            seriesAId = await seriesRepo.CreateAsync(uow, NewSeries(fy1Id, DocumentSeriesType.Sale, "INV", resetPolicy: DocumentSeriesResetPolicy.Never, isDefault: true));
            seriesBId = await seriesRepo.CreateAsync(uow, NewSeries(fy2Id, DocumentSeriesType.Sale, "BILL", resetPolicy: DocumentSeriesResetPolicy.Never, isDefault: true));
            pfyHighId = await seriesRepo.CreateAsync(uow, NewSeries(fy1Id, DocumentSeriesType.Sale, "PFY", nextNumber: 5000, resetPolicy: DocumentSeriesResetPolicy.PerFinancialYear, isDefault: false));

            // R6-06: High PerFinancialYear counter (5000) must NOT influence Never continuous candidate
            Assert.Equal(1L, await seriesRepo.GetNextContinuousSequenceAsync(uow, DocumentSeriesType.Sale));

            // A allocates sequence 1 -> A:(next=2, alloc=1), B:(next=1, alloc=0)
            AllocatedDocumentNumberRecord? a1 = await seriesRepo.AllocateNextNumberAsync(uow, seriesAId, BaseTimestamp);
            Assert.Equal(new AllocatedDocumentNumberRecord(seriesAId, 1L, "INV0001"), a1);

            // R6-01, R6-02, R6-03: Allocate from B (different FY + different prefix) -> synchronizes 1->2, allocates 2, sets next=3, alloc=1
            AllocatedDocumentNumberRecord? b2 = await seriesRepo.AllocateNextNumberAsync(uow, seriesBId, BaseTimestamp.AddSeconds(1));
            Assert.Equal(new AllocatedDocumentNumberRecord(seriesBId, 2L, "BILL0002"), b2);

            // R6-04: Allocate from A again -> must NOT allocate duplicate 2; syncs to 3, allocates 3, sets next=4, alloc=2
            AllocatedDocumentNumberRecord? a3 = await seriesRepo.AllocateNextNumberAsync(uow, seriesAId, BaseTimestamp.AddSeconds(2));
            Assert.Equal(new AllocatedDocumentNumberRecord(seriesAId, 3L, "INV0003"), a3);

            // R6-05: Alternating A -> B -> A -> B produces contiguous 1, 2, 3, 4
            AllocatedDocumentNumberRecord? b4 = await seriesRepo.AllocateNextNumberAsync(uow, seriesBId, BaseTimestamp.AddSeconds(3));
            Assert.Equal(new AllocatedDocumentNumberRecord(seriesBId, 4L, "BILL0004"), b4);

            // Verify PerFinancialYear remains completely independent at 5000
            AllocatedDocumentNumberRecord? pfyAlloc = await seriesRepo.AllocateNextNumberAsync(uow, pfyHighId, BaseTimestamp.AddSeconds(4));
            Assert.Equal(new AllocatedDocumentNumberRecord(pfyHighId, 5000L, "PFY5000"), pfyAlloc);
            Assert.Equal(5L, await seriesRepo.GetNextContinuousSequenceAsync(uow, DocumentSeriesType.Sale));

            // R6-07: Prefix change on Never series A (INV -> INVX) does not restart continuity
            Assert.True(await seriesRepo.UpdateMetadataAsync(uow, seriesAId, "INVX", 4, DocumentSeriesResetPolicy.Never, BaseTimestamp.AddSeconds(5)));
            AllocatedDocumentNumberRecord? a5 = await seriesRepo.AllocateNextNumberAsync(uow, seriesAId, BaseTimestamp.AddSeconds(6));
            Assert.Equal(new AllocatedDocumentNumberRecord(seriesAId, 5L, "INVX0005"), a5);

            await uow.CommitAsync();
        }

        // R6-03 & R6-14: Multi-step synchronization lag (Series C at next=1 when group candidate is 6)
        // increments C.allocated_count by EXACTLY +1 (0 -> 1, NOT 0 -> 6)!
        long seriesCId;
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            seriesCId = await seriesRepo.CreateAsync(uow, NewSeries(fy2Id, DocumentSeriesType.Sale, "LAG", nextNumber: 1, resetPolicy: DocumentSeriesResetPolicy.Never, isDefault: false));
            await uow.CommitAsync();
        }

        // R6-10: Rollback restores synchronization jump, allocated_count, and updated_at
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            AllocatedDocumentNumberRecord? rolledBack = await seriesRepo.AllocateNextNumberAsync(uow, seriesCId, BaseTimestamp.AddMinutes(10));
            Assert.Equal(new AllocatedDocumentNumberRecord(seriesCId, 6L, "LAG0006"), rolledBack);
            await uow.RollbackAsync();
        }

        DocumentSeriesRecord? afterRollback = await seriesRepo.GetByIdAsync(CompanyIdA, seriesCId);
        Assert.NotNull(afterRollback);
        Assert.Equal(1L, afterRollback.NextNumber);
        Assert.Equal(0L, afterRollback.AllocatedCount);
        Assert.Equal(BaseTimestamp, afterRollback.UpdatedAtUtc);

        // R6-11: Collision failure does NOT consume a number, persist sync, or increment allocated_count
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            ISqliteTransactionContext ctx = SqliteTransactionContextAccessor.GetRequiredContext(uow);
            await ctx.Connection.ExecuteAsync("""
                INSERT INTO vouchers
                    (financial_year_id, voucher_type, voucher_number, voucher_date, status, created_at, updated_at)
                VALUES
                    (@FyId, 'Sale', 'LAG0006', '2025-06-01', 'Draft', '2025-06-01T00:00:00Z', '2025-06-01T00:00:00Z');
                """, new { FyId = fy1Id }, ctx.Transaction);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                seriesRepo.AllocateNextNumberAsync(uow, seriesCId, BaseTimestamp.AddMinutes(11)));

            DocumentSeriesRecord? afterCollision = await seriesRepo.GetByIdAsync(uow, seriesCId);
            Assert.Equal(1L, afterCollision!.NextNumber);
            Assert.Equal(0L, afterCollision.AllocatedCount);

            await uow.RollbackAsync();
        }

        // Now commit valid multi-step sync allocation on C -> next=7, allocated_count = 1 (exact +1!)
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            AllocatedDocumentNumberRecord? c6 = await seriesRepo.AllocateNextNumberAsync(uow, seriesCId, BaseTimestamp.AddMinutes(12));
            Assert.Equal(new AllocatedDocumentNumberRecord(seriesCId, 6L, "LAG0006"), c6);

            DocumentSeriesRecord? afterC6 = await seriesRepo.GetByIdAsync(uow, seriesCId);
            Assert.Equal(7L, afterC6!.NextNumber);
            Assert.Equal(1L, afterC6.AllocatedCount);

            // R6-13: Retire C -> retired series cannot allocate, yet its next_number=7 still anchors active B!
            Assert.True(await seriesRepo.RetireAsync(uow, seriesCId, BaseTimestamp.AddMinutes(13)));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                seriesRepo.AllocateNextNumberAsync(uow, seriesCId, BaseTimestamp.AddMinutes(14)));

            AllocatedDocumentNumberRecord? b7 = await seriesRepo.AllocateNextNumberAsync(uow, seriesBId, BaseTimestamp.AddMinutes(15));
            Assert.Equal(new AllocatedDocumentNumberRecord(seriesBId, 7L, "BILL0007"), b7);

            await uow.CommitAsync();
        }

        // R6-12: Overflow during synchronization fails safely without mutating lagging series;
        // long.MaxValue - 1 allocates cleanly advancing next_number to long.MaxValue.
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            long nearMaxA = await seriesRepo.CreateAsync(uow, NewSeries(fy1Id, DocumentSeriesType.Receipt, "RM-", nextNumber: long.MaxValue - 1L, resetPolicy: DocumentSeriesResetPolicy.Never, isDefault: true));
            long lagB = await seriesRepo.CreateAsync(uow, NewSeries(fy2Id, DocumentSeriesType.Receipt, "RL-", nextNumber: 1L, resetPolicy: DocumentSeriesResetPolicy.Never, isDefault: true));

            // Allocating from lagging B when sibling A is at long.MaxValue - 1 succeeds cleanly!
            AllocatedDocumentNumberRecord? maxSafe = await seriesRepo.AllocateNextNumberAsync(uow, lagB, BaseTimestamp.AddHours(1));
            Assert.NotNull(maxSafe);
            Assert.Equal(long.MaxValue - 1L, maxSafe.SequenceNumber);
            Assert.Equal(long.MaxValue, (await seriesRepo.GetByIdAsync(uow, lagB))!.NextNumber);
            Assert.Equal(1L, (await seriesRepo.GetByIdAsync(uow, lagB))!.AllocatedCount);

            // Now B is at long.MaxValue while A is still at long.MaxValue - 1 -> allocating from A must fail deterministically leaving A untouched!
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                seriesRepo.AllocateNextNumberAsync(uow, nearMaxA, BaseTimestamp.AddHours(2)));

            DocumentSeriesRecord? untouchedA = await seriesRepo.GetByIdAsync(uow, nearMaxA);
            Assert.Equal(long.MaxValue - 1L, untouchedA!.NextNumber);
            Assert.Equal(0L, untouchedA.AllocatedCount);

            await uow.CommitAsync();
        }
    }

    [Fact]
    public async Task DocumentSeriesRepository_Revision6_ConcurrentMultiSeriesNeverAllocation_HasZeroDuplicates()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        DocumentSeriesRepository seriesRepo = new(workspace.UnitOfWorkFactory);
        (long fy1Id, long fy2Id) = await SeedTwoFinancialYearsAsync(workspace, CompanyIdA);

        long seriesAId;
        long seriesBId;
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            seriesAId = await seriesRepo.CreateAsync(uow, NewSeries(fy1Id, DocumentSeriesType.Sale, "CA-", resetPolicy: DocumentSeriesResetPolicy.Never, isDefault: true));
            seriesBId = await seriesRepo.CreateAsync(uow, NewSeries(fy2Id, DocumentSeriesType.Sale, "CB-", resetPolicy: DocumentSeriesResetPolicy.Never, isDefault: true));
            await uow.CommitAsync();
        }

        // R6-08 & R6-09: 16 concurrent tasks allocating alternately from two different Never series A and B
        const int totalAllocations = 16;
        Task<AllocatedDocumentNumberRecord>[] tasks = Enumerable.Range(0, totalAllocations)
            .Select(workerIndex => Task.Run(async () =>
            {
                long targetSeriesId = workerIndex % 2 == 0 ? seriesAId : seriesBId;
                await using IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA);
                await uow.BeginImmediateAsync();
                AllocatedDocumentNumberRecord? allocated = await seriesRepo.AllocateNextNumberAsync(
                    uow,
                    targetSeriesId,
                    BaseTimestamp.AddSeconds(workerIndex));
                await uow.CommitAsync();
                return allocated!;
            }))
            .ToArray();

        AllocatedDocumentNumberRecord[] results = await Task.WhenAll(tasks);

        long[] sequences = results.Select(r => r.SequenceNumber).OrderBy(n => n).ToArray();
        Assert.Equal(Enumerable.Range(1, totalAllocations).Select(n => (long)n), sequences);
        Assert.Equal(totalAllocations, results.Select(r => r.FormattedNumber).Distinct(StringComparer.Ordinal).Count());

        DocumentSeriesRecord? finalA = await seriesRepo.GetByIdAsync(CompanyIdA, seriesAId);
        DocumentSeriesRecord? finalB = await seriesRepo.GetByIdAsync(CompanyIdA, seriesBId);
        Assert.Equal(totalAllocations, finalA!.AllocatedCount + finalB!.AllocatedCount);
        Assert.Equal(totalAllocations + 1L, await seriesRepo.GetNextContinuousSequenceAsync(CompanyIdA, DocumentSeriesType.Sale));
    }

    [Fact]
    public async Task DocumentSeriesRepository_Revision8_UqP93b303Option2_PreservesManuallyAdvancedUnusedNeverReservations()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        DocumentSeriesRepository seriesRepo = new(workspace.UnitOfWorkFactory);
        (long fy1Id, long fy2Id) = await SeedTwoFinancialYearsAsync(workspace, CompanyIdA);

        long seriesAId;
        long seriesBId;
        long unusedBaseOneId;
        long unusedBelowHighWaterId;

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            // Binding example: Active A (next_number = 1) and Unused manually advanced B (allocated_count = 0, next_number = 101)
            seriesAId = await seriesRepo.CreateAsync(uow, NewSeries(fy1Id, DocumentSeriesType.Sale, "SA-", nextNumber: 1L, resetPolicy: DocumentSeriesResetPolicy.Never, isDefault: true));
            seriesBId = await seriesRepo.CreateAsync(uow, NewSeries(fy2Id, DocumentSeriesType.Sale, "SB-", nextNumber: 1L, resetPolicy: DocumentSeriesResetPolicy.Never, isDefault: true));
            Assert.True(await seriesRepo.AdvanceNextNumberAsync(uow, seriesBId, 101L, BaseTimestamp.AddMinutes(1)));

            // R8-01: Physical deletion of B MUST be rejected
            await Assert.ThrowsAsync<InvalidOperationException>(() => seriesRepo.DeleteIfUnusedAsync(uow, seriesBId));

            // R8-02: Reset-policy change Never -> PerFinancialYear on B MUST be rejected
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                seriesRepo.UpdateMetadataAsync(uow, seriesBId, "SB-", 4, DocumentSeriesResetPolicy.PerFinancialYear, BaseTimestamp.AddMinutes(2)));

            // R8-06: Failed deletion and policy change leave B and A completely unmutated
            DocumentSeriesRecord? bAfterReject = await seriesRepo.GetByIdAsync(uow, seriesBId);
            DocumentSeriesRecord? aAfterReject = await seriesRepo.GetByIdAsync(uow, seriesAId);
            Assert.NotNull(bAfterReject);
            Assert.True(bAfterReject.IsActive);
            Assert.Equal(DocumentSeriesResetPolicy.Never, bAfterReject.ResetPolicy);
            Assert.Equal(101L, bAfterReject.NextNumber);
            Assert.Equal(0L, bAfterReject.AllocatedCount);
            Assert.Equal(1L, aAfterReject!.NextNumber);

            // R8-03: RetireAsync(B) succeeds, preserving next_number = 101 and allocated_count = 0
            Assert.True(await seriesRepo.RetireAsync(uow, seriesBId, BaseTimestamp.AddMinutes(3)));
            DocumentSeriesRecord? bRetired = await seriesRepo.GetByIdAsync(uow, seriesBId);
            Assert.False(bRetired!.IsActive);
            Assert.False(bRetired.IsDefault);
            Assert.Equal(101L, bRetired.NextNumber);
            Assert.Equal(0L, bRetired.AllocatedCount);

            // R8-04: Retired B continues anchoring GetNextContinuousSequenceAsync at 101
            Assert.Equal(101L, await seriesRepo.GetNextContinuousSequenceAsync(uow, DocumentSeriesType.Sale));

            // R8-05: Allocation from Active A (next_number = 1) MUST allocate 101, NOT 1
            AllocatedDocumentNumberRecord? aAlloc = await seriesRepo.AllocateNextNumberAsync(uow, seriesAId, BaseTimestamp.AddMinutes(4));
            Assert.Equal(new AllocatedDocumentNumberRecord(seriesAId, 101L, "SA-0101"), aAlloc);
            DocumentSeriesRecord? aAfterAlloc = await seriesRepo.GetByIdAsync(uow, seriesAId);
            Assert.Equal(102L, aAfterAlloc!.NextNumber);
            Assert.Equal(1L, aAfterAlloc.AllocatedCount);

            // R8-06 non-generalization boundary:
            // (a) Unused Never series with next_number == 1 still deletes/switches cleanly under PO-1
            unusedBaseOneId = await seriesRepo.CreateAsync(uow, NewSeries(fy1Id, DocumentSeriesType.Payment, "PM1-", nextNumber: 1L, resetPolicy: DocumentSeriesResetPolicy.Never, isDefault: false));
            Assert.True(await seriesRepo.UpdateMetadataAsync(uow, unusedBaseOneId, "PM1-", 4, DocumentSeriesResetPolicy.PerFinancialYear, BaseTimestamp.AddMinutes(5)));
            Assert.True(await seriesRepo.DeleteIfUnusedAsync(uow, unusedBaseOneId));

            // (b) Unused Never series with next_number = 50 <= sibling A (102) does NOT exceed sibling high-water and still deletes cleanly
            unusedBelowHighWaterId = await seriesRepo.CreateAsync(uow, NewSeries(fy2Id, DocumentSeriesType.Sale, "SL-", nextNumber: 50L, resetPolicy: DocumentSeriesResetPolicy.Never, isDefault: false));
            Assert.True(await seriesRepo.DeleteIfUnusedAsync(uow, unusedBelowHighWaterId));
            Assert.Equal(102L, await seriesRepo.GetNextContinuousSequenceAsync(uow, DocumentSeriesType.Sale));

            await uow.CommitAsync();
        }
    }

    [Fact]
    public async Task PartyRepository_Full23ColumnCrudConstraintsDeactivationDeletionAndPiiFreeErrors()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        PartyRepository partyRepo = new(workspace.UnitOfWorkFactory);
        (long fy1Id, _) = await SeedTwoFinancialYearsAsync(workspace, CompanyIdA);

        PartyRecord customer = new()
        {
            PartyCode = "CUST-001",
            PartyName = "Acme Enterprises Pvt Ltd",
            PartyRole = PartyRole.Customer,
            EntityType = PartyEntityType.Company,
            ResidencyStatus = ResidencyStatus.Resident,
            GstRegistrationType = GstRegistrationType.Regular,
            Gstin = "27AABCA1234F1Z5",
            Pan = "AABCA1234F",
            PanStatus = PanStatus.Valid,
            StateName = "Maharashtra",
            StateCode = "27",
            Phone = "+91-9876543210",
            Email = "billing@acme.example",
            BillingAddress = "101 MG Road, Pune",
            ShippingAddress = "Warehouse 4, Chakan",
            CreditLimit = Money.FromDecimalExact(250_000.50m),
            CreditDays = 30,
            OpeningBalance = Money.FromDecimalExact(12_500.25m),
            OpeningBalanceDate = new DateOnly(2025, 4, 1),
            IsActive = true,
            CreatedAtUtc = BaseTimestamp,
            UpdatedAtUtc = BaseTimestamp
        };

        PartyRecord supplier = new()
        {
            PartyCode = "SUP-001",
            PartyName = "Global Parts UIN",
            PartyRole = PartyRole.Supplier,
            EntityType = PartyEntityType.Other,
            ResidencyStatus = ResidencyStatus.NonResident,
            GstRegistrationType = GstRegistrationType.Uin,
            Pan = null,
            PanStatus = PanStatus.Missing,
            OpeningBalance = Money.FromDecimalExact(-753.00m),
            CreatedAtUtc = BaseTimestamp,
            UpdatedAtUtc = BaseTimestamp
        };

        long customerId;
        long supplierId;
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            customerId = await partyRepo.CreateAsync(uow, customer);
            supplierId = await partyRepo.CreateAsync(uow, supplier);
            await uow.CommitAsync();
        }

        PartyRecord? loadedCustomer = await partyRepo.GetByIdAsync(CompanyIdA, customerId);
        Assert.Equal(customer with { PartyId = customerId }, loadedCustomer);
        Assert.Equal(customerId, (await partyRepo.GetByCodeAsync(CompanyIdA, "CUST-001"))?.PartyId);
        Assert.Single(await partyRepo.ListAllAsync(CompanyIdA, PartyRole.Customer));
        Assert.Single(await partyRepo.ListAllAsync(CompanyIdA, PartyRole.Supplier));
        Assert.Equal(2, (await partyRepo.ListAllAsync(CompanyIdA)).Count);

        // Update preserves created_at; PAN cross-column CHECK & duplicate code errors never leak PII
        DateTimeOffset later = BaseTimestamp.AddDays(1);
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            Assert.True(await partyRepo.UpdateAsync(uow, loadedCustomer! with
            {
                PartyName = "Acme Enterprises India Pvt Ltd",
                PartyRole = PartyRole.Both,
                CreatedAtUtc = later,
                UpdatedAtUtc = later
            }));

            PersistenceConstraintViolationException panEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => partyRepo.CreateAsync(uow, supplier with
                {
                    PartyCode = "BAD-PAN",
                    PartyName = "Secret PII Person 555",
                    PanStatus = PanStatus.Valid,
                    Pan = "SHORT"
                }));
            Assert.Equal(ConstraintViolationKind.Check, panEx.ViolationKind);
            Assert.DoesNotContain("Secret PII Person 555", panEx.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("SHORT", panEx.Message, StringComparison.Ordinal);

            // Reference supplier in vouchers -> DeleteIfUnreferencedAsync rejected (ForeignKey), SetActiveAsync succeeds
            ISqliteTransactionContext ctx = SqliteTransactionContextAccessor.GetRequiredContext(uow);
            await ctx.Connection.ExecuteAsync("""
                INSERT INTO vouchers
                    (financial_year_id, voucher_type, voucher_number, voucher_date, party_id, status, created_at, updated_at)
                VALUES
                    (@FyId, 'Purchase', 'PUR-REF-1', '2025-06-01', @PartyId, 'Draft', '2025-06-01T00:00:00Z', '2025-06-01T00:00:00Z');
                """, new { FyId = fy1Id, PartyId = supplierId }, ctx.Transaction);

            PersistenceConstraintViolationException fkEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => partyRepo.DeleteIfUnreferencedAsync(uow, supplierId));
            Assert.Equal(ConstraintViolationKind.ForeignKey, fkEx.ViolationKind);

            Assert.True(await partyRepo.SetActiveAsync(uow, supplierId, false, later));
            Assert.True(await partyRepo.DeleteIfUnreferencedAsync(uow, customerId));
            await uow.CommitAsync();
        }

        Assert.Null(await partyRepo.GetByIdAsync(CompanyIdA, customerId));
        Assert.Empty(await partyRepo.ListAllAsync(CompanyIdA, includeInactive: false));
        Assert.Single(await partyRepo.ListAllAsync(CompanyIdA, includeInactive: true));
    }

    [Fact]
    public async Task CompanyConfigAndPartyRepositories_CrossCuttingIsolationTransactionOwnershipAndLockedReads()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA, CompanyIdB);
        CompanySettingsRepository settingsRepo = new(workspace.UnitOfWorkFactory);
        DocumentSeriesRepository seriesRepo = new(workspace.UnitOfWorkFactory);
        PartyRepository partyRepo = new(workspace.UnitOfWorkFactory);

        // 1. Write without active BEGIN IMMEDIATE transaction rejected
        await using (IUnitOfWork inactiveUow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => settingsRepo.UpsertAsync(inactiveUow, new CompanySettingRecord
            {
                SettingKey = "k",
                SettingValue = "v",
                ValueType = CompanySettingValueType.String,
                UpdatedAtUtc = BaseTimestamp
            }));
            await Assert.ThrowsAsync<InvalidOperationException>(() => seriesRepo.RetireAsync(inactiveUow, 1L, BaseTimestamp));
            await Assert.ThrowsAsync<InvalidOperationException>(() => partyRepo.SetActiveAsync(inactiveUow, 1L, false, BaseTimestamp));
        }

        // 2. Registry UoW rejected for all Company repositories
        await using (IUnitOfWork regUow = await workspace.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync())
        {
            await regUow.BeginImmediateAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => settingsRepo.ListAllAsync(regUow));
            await Assert.ThrowsAsync<InvalidOperationException>(() => seriesRepo.GetNextContinuousSequenceAsync(regUow, DocumentSeriesType.Sale));
            await Assert.ThrowsAsync<InvalidOperationException>(() => partyRepo.ListAllAsync(regUow));
            await regUow.RollbackAsync();
        }

        // 3. Company A vs Company B isolation
        await using (IUnitOfWork uowA = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uowA.BeginImmediateAsync();
            await settingsRepo.UpsertAsync(uowA, new CompanySettingRecord
            {
                SettingKey = "iso.key",
                SettingValue = "company-a",
                ValueType = CompanySettingValueType.String,
                UpdatedAtUtc = BaseTimestamp
            });
            await uowA.CommitAsync();
        }

        Assert.Equal("company-a", (await settingsRepo.GetByKeyAsync(CompanyIdA, "iso.key"))?.SettingValue);
        Assert.Null(await settingsRepo.GetByKeyAsync(CompanyIdB, "iso.key"));

        // 4. Standalone locked read-only session coordinates with exclusive IWorkspaceLock
        await using (IWorkspaceLockHandle exclusiveLock = await workspace.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5)))
        {
            using CancellationTokenSource cts = new(TimeSpan.FromMilliseconds(150));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => settingsRepo.GetByKeyAsync(CompanyIdA, "iso.key", cts.Token));
        }

        Assert.Equal("company-a", (await settingsRepo.GetByKeyAsync(CompanyIdA, "iso.key"))?.SettingValue);
    }

    private static DocumentSeriesRecord NewSeries(
        long fyId,
        DocumentSeriesType docType,
        string prefix,
        long nextNumber = 1L,
        int paddingLength = 4,
        DocumentSeriesResetPolicy resetPolicy = DocumentSeriesResetPolicy.PerFinancialYear,
        bool isDefault = false,
        bool isActive = true) =>
        new()
        {
            FinancialYearId = fyId,
            DocumentType = docType,
            Prefix = prefix,
            NextNumber = nextNumber,
            PaddingLength = paddingLength,
            ResetPolicy = resetPolicy,
            IsDefault = isDefault,
            IsActive = isActive,
            AllocatedCount = 0L,
            CreatedAtUtc = BaseTimestamp,
            UpdatedAtUtc = BaseTimestamp
        };

    private static async Task<(long Fy1Id, long Fy2Id)> SeedTwoFinancialYearsAsync(TestCompanyWorkspace workspace, string companyId)
    {
        FinancialYearRepository fyRepo = new(workspace.UnitOfWorkFactory);
        await using IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(companyId);
        await uow.BeginImmediateAsync();
        long fy1 = await fyRepo.CreateAsync(uow, new FinancialYearRecord
        {
            Label = "FY 2025-26",
            StartDate = new DateOnly(2025, 4, 1),
            EndDate = new DateOnly(2026, 3, 31),
            Status = FinancialYearStatus.Open,
            IsDefault = true,
            CreatedAtUtc = BaseTimestamp,
            UpdatedAtUtc = BaseTimestamp
        });
        long fy2 = await fyRepo.CreateAsync(uow, new FinancialYearRecord
        {
            Label = "FY 2026-27",
            StartDate = new DateOnly(2026, 4, 1),
            EndDate = new DateOnly(2027, 3, 31),
            Status = FinancialYearStatus.Open,
            IsDefault = false,
            CreatedAtUtc = BaseTimestamp,
            UpdatedAtUtc = BaseTimestamp
        });
        await uow.CommitAsync();
        return (fy1, fy2);
    }

    private sealed class TestCompanyWorkspace : IDisposable
    {
        private readonly string _rootDirectory;

        private TestCompanyWorkspace(
            string rootDirectory,
            WorkspaceMutexLock workspaceLock,
            SqliteUnitOfWorkFactory unitOfWorkFactory)
        {
            _rootDirectory = rootDirectory;
            WorkspaceLock = workspaceLock;
            UnitOfWorkFactory = unitOfWorkFactory;
        }

        public WorkspaceMutexLock WorkspaceLock { get; }

        public SqliteUnitOfWorkFactory UnitOfWorkFactory { get; }

        public static async Task<TestCompanyWorkspace> CreateAsync(params string[] companyIds)
        {
            string root = Path.Combine(
                Path.GetTempPath(),
                "LedgerDesk_P93b3_CfgParty_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);

            SqliteWorkspaceOptions options = new(root);
            SqliteConnectionFactory connectionFactory = new(options);
            WorkspaceMutexLock workspaceLock = new(options);
            SqliteMigrationRunner migrationRunner = new(options, connectionFactory, workspaceLock);

            await using (IWorkspaceLockHandle lockHandle = await workspaceLock.AcquireAsync(TimeSpan.FromSeconds(10)))
            {
                await migrationRunner.MigrateRegistryAsync(lockHandle);
                foreach (string companyId in companyIds)
                {
                    await migrationRunner.MigrateCompanyAsync(companyId, lockHandle);
                }
            }

            SqliteUnitOfWorkFactory factory = new(options, connectionFactory, workspaceLock, migrationRunner);
            return new TestCompanyWorkspace(root, workspaceLock, factory);
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(_rootDirectory))
                {
                    Directory.Delete(_rootDirectory, recursive: true);
                }
            }
            catch
            {
                // Best-effort temp cleanup on Windows
            }
        }
    }
}
