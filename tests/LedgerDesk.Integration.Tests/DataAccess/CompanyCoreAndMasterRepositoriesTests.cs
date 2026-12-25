using System.Reflection;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.DataAccess.Repositories;
using LedgerDesk.DataAccess.TypeHandlers;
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

public sealed class CompanyCoreAndMasterRepositoriesTests
{
    private const string CompanyIdA = "3fa85f64-5717-4562-b3fc-2c963f66afa6";
    private const string CompanyIdB = "8d91c7b2-4e1a-4c32-9b1f-7f1234567890";

    private static readonly DateTimeOffset BaseTimestamp = new(2026, 4, 1, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task CompanyProfileRepository_SingletonUpsertPreservesCreatedAt_AndEnforcesSchemaConstraints()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        CompanyProfileRepository repo = new(workspace.UnitOfWorkFactory);

        // Initial singleton read returns null
        Assert.Null(await repo.GetAsync(CompanyIdA));

        CompanyProfileRecord initial = new()
        {
            ProfileId = 1,
            CompanyName = "Northwind Trading Private Limited",
            TradeName = "Northwind Traders",
            EntityType = PartyEntityType.Company,
            PriorFyTurnoverBand = PriorFyTurnoverBand.AuditApplicableBelow10Cr,
            AddressLine1 = "12 Industrial Estate",
            AddressLine2 = "Phase II",
            City = "Pune",
            PostalCode = "411001",
            StateName = "Maharashtra",
            StateCode = "27",
            CountryCode = "IN",
            GstRegistrationType = GstRegistrationType.Regular,
            AatoTier = AatoTier.Above5Cr,
            Gstin = "27AABCN1234F1Z5",
            Pan = "AABCN1234F",
            Tan = "PNEN12345A",
            DefaultCurrencyCode = "INR",
            CurrencyDisplayScale = 2,
            FyStartMonth = 4,
            InvoiceDisplayJson = """{"showLogo":true}""",
            CreatedAtUtc = BaseTimestamp,
            UpdatedAtUtc = BaseTimestamp
        };

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            await repo.UpsertAsync(uow, initial);

            // Visible inside transaction via UoW read overload
            CompanyProfileRecord? inTx = await repo.GetAsync(uow);
            Assert.NotNull(inTx);
            Assert.Equal(initial, inTx);

            await uow.CommitAsync();
        }

        // Visible via standalone locked read-only session
        CompanyProfileRecord? loaded = await repo.GetAsync(CompanyIdA);
        Assert.Equal(initial, loaded);

        // Update singleton while supplying a different CreatedAtUtc — DB must preserve original created_at
        DateTimeOffset later = BaseTimestamp.AddHours(6);
        CompanyProfileRecord updated = initial with
        {
            CompanyName = "Northwind Trading India Pvt Ltd",
            TradeName = null,
            GstRegistrationType = GstRegistrationType.Composition,
            CurrencyDisplayScale = 4,
            FyStartMonth = 1,
            CreatedAtUtc = later,
            UpdatedAtUtc = later
        };

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            await repo.UpsertAsync(uow, updated);
            await uow.CommitAsync();
        }

        CompanyProfileRecord? afterUpdate = await repo.GetAsync(CompanyIdA);
        Assert.NotNull(afterUpdate);
        Assert.Equal("Northwind Trading India Pvt Ltd", afterUpdate.CompanyName);
        Assert.Null(afterUpdate.TradeName);
        Assert.Equal(GstRegistrationType.Composition, afterUpdate.GstRegistrationType);
        Assert.Equal(4, afterUpdate.CurrencyDisplayScale);
        Assert.Equal(1, afterUpdate.FyStartMonth);
        Assert.Equal(BaseTimestamp, afterUpdate.CreatedAtUtc);
        Assert.Equal(later, afterUpdate.UpdatedAtUtc);

        // Schema constraint checks: GstRegistrationType.Uin rejected by company_profile subset CHECK,
        // invalid currency_display_scale (5) and fy_start_month (13) rejected, non-1 ProfileId rejected.
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            PersistenceConstraintViolationException uinEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.UpsertAsync(uow, updated with { GstRegistrationType = GstRegistrationType.Uin }));
            Assert.Equal(ConstraintViolationKind.Check, uinEx.ViolationKind);

            PersistenceConstraintViolationException scaleEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.UpsertAsync(uow, updated with { CurrencyDisplayScale = 5 }));
            Assert.Equal(ConstraintViolationKind.Check, scaleEx.ViolationKind);

            PersistenceConstraintViolationException monthEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.UpsertAsync(uow, updated with { FyStartMonth = 13 }));
            Assert.Equal(ConstraintViolationKind.Check, monthEx.ViolationKind);

            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
                () => repo.UpsertAsync(uow, updated with { ProfileId = 2 }));

            await uow.RollbackAsync();
        }
    }

    [Fact]
    public async Task FinancialYearRepository_CrudDateBoundariesOverlap_AndSafeDefaultSwitching()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        FinancialYearRepository repo = new(workspace.UnitOfWorkFactory);

        long fy1Id;
        long fy2Id;

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            fy1Id = await repo.CreateAsync(uow, new FinancialYearRecord
            {
                Label = "FY 2025-26",
                StartDate = new DateOnly(2025, 4, 1),
                EndDate = new DateOnly(2026, 3, 31),
                Status = FinancialYearStatus.Open,
                LockDate = null,
                IsDefault = true,
                CreatedAtUtc = BaseTimestamp,
                UpdatedAtUtc = BaseTimestamp
            });

            fy2Id = await repo.CreateAsync(uow, new FinancialYearRecord
            {
                Label = "FY 2026-27",
                StartDate = new DateOnly(2026, 4, 1),
                EndDate = new DateOnly(2027, 3, 31),
                Status = FinancialYearStatus.Open,
                LockDate = null,
                IsDefault = false,
                CreatedAtUtc = BaseTimestamp,
                UpdatedAtUtc = BaseTimestamp
            });

            await uow.CommitAsync();
        }

        // Inclusive date boundary lookups and list ordering
        Assert.Equal(fy1Id, (await repo.GetByDateAsync(CompanyIdA, new DateOnly(2025, 4, 1)))?.FinancialYearId);
        Assert.Equal(fy1Id, (await repo.GetByDateAsync(CompanyIdA, new DateOnly(2025, 10, 15)))?.FinancialYearId);
        Assert.Equal(fy1Id, (await repo.GetByDateAsync(CompanyIdA, new DateOnly(2026, 3, 31)))?.FinancialYearId);
        Assert.Equal(fy2Id, (await repo.GetByDateAsync(CompanyIdA, new DateOnly(2026, 4, 1)))?.FinancialYearId);
        Assert.Null(await repo.GetByDateAsync(CompanyIdA, new DateOnly(2025, 3, 31)));
        Assert.Null(await repo.GetByDateAsync(CompanyIdA, new DateOnly(2027, 4, 1)));
        Assert.Equal(fy1Id, (await repo.GetByLabelAsync(CompanyIdA, "FY 2025-26"))?.FinancialYearId);

        IReadOnlyList<FinancialYearRecord> allFys = await repo.ListAllAsync(CompanyIdA);
        Assert.Equal([fy1Id, fy2Id], allFys.Select(x => x.FinancialYearId));

        // Correction 1: SetDefaultAsync with non-existent ID must return false and leave existing default intact
        DateTimeOffset badSwitchTime = BaseTimestamp.AddHours(2);
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            bool switchedMissing = await repo.SetDefaultAsync(uow, 999_999L, badSwitchTime);
            Assert.False(switchedMissing);

            FinancialYearRecord? inTxDefault = await repo.GetDefaultAsync(uow);
            Assert.NotNull(inTxDefault);
            Assert.Equal(fy1Id, inTxDefault.FinancialYearId);
            Assert.True(inTxDefault.IsDefault);
            Assert.Equal(BaseTimestamp, inTxDefault.UpdatedAtUtc);

            await uow.CommitAsync();
        }

        FinancialYearRecord? persistedDefault = await repo.GetDefaultAsync(CompanyIdA);
        Assert.NotNull(persistedDefault);
        Assert.Equal(fy1Id, persistedDefault.FinancialYearId);
        Assert.Equal(BaseTimestamp, persistedDefault.UpdatedAtUtc);
        Assert.False((await repo.GetByIdAsync(CompanyIdA, fy2Id))!.IsDefault);

        // Valid atomic switch from FY1 -> FY2
        DateTimeOffset validSwitchTime = BaseTimestamp.AddHours(3);
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            Assert.True(await repo.SetDefaultAsync(uow, fy2Id, validSwitchTime));
            await uow.CommitAsync();
        }

        Assert.Equal(fy2Id, (await repo.GetDefaultAsync(CompanyIdA))?.FinancialYearId);
        Assert.False((await repo.GetByIdAsync(CompanyIdA, fy1Id))!.IsDefault);
        Assert.True((await repo.GetByIdAsync(CompanyIdA, fy2Id))!.IsDefault);

        // Caller rollback reverses an uncommitted default switch
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            Assert.True(await repo.SetDefaultAsync(uow, fy1Id, BaseTimestamp.AddHours(4)));
            Assert.Equal(fy1Id, (await repo.GetDefaultAsync(uow))?.FinancialYearId);
            await uow.RollbackAsync();
        }

        Assert.Equal(fy2Id, (await repo.GetDefaultAsync(CompanyIdA))?.FinancialYearId);

        // Status & metadata updates
        DateTimeOffset lockTime = BaseTimestamp.AddHours(5);
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            Assert.True(await repo.SetStatusAsync(uow, fy1Id, FinancialYearStatus.Locked, new DateOnly(2026, 3, 31), lockTime));
            Assert.True(await repo.UpdateMetadataAsync(
                uow,
                fy2Id,
                "FY 2026-27 Revised",
                new DateOnly(2026, 4, 1),
                new DateOnly(2027, 3, 31),
                lockTime));
            await uow.CommitAsync();
        }

        FinancialYearRecord? lockedFy1 = await repo.GetByIdAsync(CompanyIdA, fy1Id);
        Assert.Equal(FinancialYearStatus.Locked, lockedFy1!.Status);
        Assert.Equal(new DateOnly(2026, 3, 31), lockedFy1.LockDate);
        Assert.Equal("FY 2026-27 Revised", (await repo.GetByIdAsync(CompanyIdA, fy2Id))!.Label);

        // Constraint & trigger enforcement: duplicate label, start >= end, overlap insert & update
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            PersistenceConstraintViolationException dupEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.CreateAsync(uow, new FinancialYearRecord
                {
                    Label = "FY 2025-26",
                    StartDate = new DateOnly(2027, 4, 1),
                    EndDate = new DateOnly(2028, 3, 31),
                    Status = FinancialYearStatus.Open,
                    CreatedAtUtc = BaseTimestamp,
                    UpdatedAtUtc = BaseTimestamp
                }));
            Assert.Equal(ConstraintViolationKind.Unique, dupEx.ViolationKind);

            PersistenceConstraintViolationException rangeEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.CreateAsync(uow, new FinancialYearRecord
                {
                    Label = "FY Invalid",
                    StartDate = new DateOnly(2028, 4, 1),
                    EndDate = new DateOnly(2028, 4, 1),
                    Status = FinancialYearStatus.Open,
                    CreatedAtUtc = BaseTimestamp,
                    UpdatedAtUtc = BaseTimestamp
                }));
            Assert.Equal(ConstraintViolationKind.Check, rangeEx.ViolationKind);

            PersistenceConstraintViolationException overlapInsertEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.CreateAsync(uow, new FinancialYearRecord
                {
                    Label = "FY Overlap",
                    StartDate = new DateOnly(2026, 3, 15),
                    EndDate = new DateOnly(2026, 5, 15),
                    Status = FinancialYearStatus.Open,
                    CreatedAtUtc = BaseTimestamp,
                    UpdatedAtUtc = BaseTimestamp
                }));
            Assert.Equal(ConstraintViolationKind.TriggerAbort, overlapInsertEx.ViolationKind);
            Assert.Equal("FY_OVERLAP", overlapInsertEx.TriggerCode);

            PersistenceConstraintViolationException overlapUpdateEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.UpdateMetadataAsync(
                    uow,
                    fy2Id,
                    "FY 2026-27 Overlap",
                    new DateOnly(2026, 3, 31),
                    new DateOnly(2027, 3, 31),
                    BaseTimestamp.AddHours(6)));
            Assert.Equal(ConstraintViolationKind.TriggerAbort, overlapUpdateEx.ViolationKind);
            Assert.Equal("FY_OVERLAP", overlapUpdateEx.TriggerCode);

            await uow.RollbackAsync();
        }
    }

    [Fact]
    public async Task AuditLogRepository_AppendOnlyApi_DirectSqliteTriggerRejection_AndRollback()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        AuditLogRepository repo = new(workspace.UnitOfWorkFactory);

        // Verify repository contract exposes zero Update or Delete operations
        string[] interfaceMethods = typeof(IAuditLogRepository)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Select(m => m.Name)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(["AppendAsync", "GetByEntityAsync", "ListRecentAsync"], interfaceMethods);

        long id1;
        long id2;
        long id3;

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            id1 = await repo.AppendAsync(uow, new AuditLogRecord
            {
                EntityType = "CompanyProfile",
                EntityId = "1",
                Operation = "Create",
                OccurredAtUtc = BaseTimestamp,
                PreviousStateJson = null,
                NewStateJson = """{"companyName":"Initial"}""",
                Reason = "Initial setup",
                OperatorId = "op-01"
            });

            id2 = await repo.AppendAsync(uow, new AuditLogRecord
            {
                EntityType = "CompanyProfile",
                EntityId = "1",
                Operation = "Update",
                OccurredAtUtc = BaseTimestamp.AddMinutes(5),
                PreviousStateJson = """{"companyName":"Initial"}""",
                NewStateJson = """{"companyName":"Updated"}""",
                Reason = "Renamed",
                OperatorId = "op-02"
            });

            id3 = await repo.AppendAsync(uow, new AuditLogRecord
            {
                EntityType = "FinancialYear",
                EntityId = "10",
                Operation = "Lock",
                OccurredAtUtc = BaseTimestamp.AddMinutes(10),
                PreviousStateJson = """{"status":"Open"}""",
                NewStateJson = """{"status":"Locked"}""",
                Reason = "Year-end close",
                OperatorId = "op-02"
            });

            await uow.CommitAsync();
        }

        // Entity query ordered chronologically
        IReadOnlyList<AuditLogRecord> profileLogs = await repo.GetByEntityAsync(CompanyIdA, "CompanyProfile", "1");
        Assert.Equal([id1, id2], profileLogs.Select(x => x.AuditLogId));
        Assert.Equal("Initial setup", profileLogs[0].Reason);
        Assert.Equal("op-02", profileLogs[1].OperatorId);

        // Recent query ordered reverse-chronologically and bounded by maxCount
        IReadOnlyList<AuditLogRecord> recentTwo = await repo.ListRecentAsync(CompanyIdA, 2);
        Assert.Equal([id3, id2], recentTwo.Select(x => x.AuditLogId));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repo.ListRecentAsync(CompanyIdA, 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repo.ListRecentAsync(CompanyIdA, -3));

        // Direct SQLite UPDATE and DELETE must be rejected by real schema triggers (AUDIT_IMMUTABLE)
        SqliteCommandExecutor executor = new();
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            ISqliteTransactionContext ctx = SqliteTransactionContextAccessor.GetRequiredContext(uow);

            PersistenceConstraintViolationException updateEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => executor.ExecuteNonQueryAsync(
                    ctx,
                    "Test.AuditLogDirectUpdate",
                    "UPDATE audit_logs SET reason = @Reason WHERE audit_log_id = @Id;",
                    new Dictionary<string, object?> { ["@Reason"] = "Tampered", ["@Id"] = id1 }));
            Assert.Equal(ConstraintViolationKind.TriggerAbort, updateEx.ViolationKind);
            Assert.Equal("AUDIT_IMMUTABLE", updateEx.TriggerCode);

            PersistenceConstraintViolationException deleteEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => executor.ExecuteNonQueryAsync(
                    ctx,
                    "Test.AuditLogDirectDelete",
                    "DELETE FROM audit_logs WHERE audit_log_id = @Id;",
                    new Dictionary<string, object?> { ["@Id"] = id1 }));
            Assert.Equal(ConstraintViolationKind.TriggerAbort, deleteEx.ViolationKind);
            Assert.Equal("AUDIT_IMMUTABLE", deleteEx.TriggerCode);

            await uow.RollbackAsync();
        }

        // Uncommitted audit entry must be visible inside its transaction and discarded upon rollback
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            long rolledBackId = await repo.AppendAsync(uow, new AuditLogRecord
            {
                EntityType = "Account",
                EntityId = "42",
                Operation = "Create",
                OccurredAtUtc = BaseTimestamp.AddMinutes(20),
                Reason = "Should roll back"
            });

            IReadOnlyList<AuditLogRecord> inTx = await repo.GetByEntityAsync(uow, "Account", "42");
            Assert.Single(inTx);
            Assert.Equal(rolledBackId, inTx[0].AuditLogId);

            await uow.RollbackAsync();
        }

        Assert.Empty(await repo.GetByEntityAsync(CompanyIdA, "Account", "42"));
        Assert.Equal(3, (await repo.ListRecentAsync(CompanyIdA, 10)).Count);
    }

    [Fact]
    public async Task AccountAndExpenseCategoryRepositories_HierarchyCycleGuardPreservesState_AndConstraints()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        AccountRepository accountRepo = new(workspace.UnitOfWorkFactory);
        ExpenseCategoryRepository categoryRepo = new(workspace.UnitOfWorkFactory);

        long idA;
        long idB;
        long idC;
        long idExpenseAcct;

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            idA = await accountRepo.CreateAsync(uow, new AccountRecord
            {
                AccountCode = "1000",
                AccountName = "Assets",
                ParentAccountId = null,
                AccountClass = AccountClass.Asset,
                AccountSubType = "Root",
                NormalSide = AccountNormalSide.Debit,
                IsSystem = true,
                IsActive = true,
                CreatedAtUtc = BaseTimestamp,
                UpdatedAtUtc = BaseTimestamp
            });

            idB = await accountRepo.CreateAsync(uow, new AccountRecord
            {
                AccountCode = "1100",
                AccountName = "Current Assets",
                ParentAccountId = idA,
                AccountClass = AccountClass.Asset,
                AccountSubType = "CurrentAsset",
                NormalSide = AccountNormalSide.Debit,
                IsSystem = true,
                IsActive = true,
                CreatedAtUtc = BaseTimestamp,
                UpdatedAtUtc = BaseTimestamp
            });

            idC = await accountRepo.CreateAsync(uow, new AccountRecord
            {
                AccountCode = "1110",
                AccountName = "Cash on Hand",
                ParentAccountId = idB,
                AccountClass = AccountClass.Asset,
                AccountSubType = "Cash",
                NormalSide = AccountNormalSide.Debit,
                IsSystem = true,
                IsActive = true,
                CreatedAtUtc = BaseTimestamp,
                UpdatedAtUtc = BaseTimestamp
            });

            idExpenseAcct = await accountRepo.CreateAsync(uow, new AccountRecord
            {
                AccountCode = "5100",
                AccountName = "Office Rent",
                ParentAccountId = null,
                AccountClass = AccountClass.Expense,
                AccountSubType = "IndirectExpense",
                NormalSide = AccountNormalSide.Debit,
                IsSystem = false,
                IsActive = true,
                CreatedAtUtc = BaseTimestamp,
                UpdatedAtUtc = BaseTimestamp
            });

            await uow.CommitAsync();
        }

        // Lookup, class filtering, and parent/child queries
        Assert.Equal("1110", (await accountRepo.GetByIdAsync(CompanyIdA, idC))?.AccountCode);
        Assert.Equal(idB, (await accountRepo.GetByCodeAsync(CompanyIdA, "1100"))?.AccountId);
        Assert.Equal([idA, idB, idC], (await accountRepo.ListByClassAsync(CompanyIdA, AccountClass.Asset)).Select(a => a.AccountId));
        Assert.Equal([idA, idExpenseAcct], (await accountRepo.ListChildrenAsync(CompanyIdA, parentAccountId: null)).Select(a => a.AccountId));
        Assert.Equal([idB], (await accountRepo.ListChildrenAsync(CompanyIdA, idA)).Select(a => a.AccountId));
        Assert.Equal([idC], (await accountRepo.ListChildrenAsync(CompanyIdA, idB)).Select(a => a.AccountId));

        // Correction 3: Self-parent rejection (A -> A) and multi-hop cycle rejection (A -> B -> C -> A)
        // must execute in the same transaction and leave the persisted hierarchy completely unchanged.
        AccountRecord accountA = (await accountRepo.GetByIdAsync(CompanyIdA, idA))!;
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            // Self-parent A -> A rejected
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => accountRepo.UpdateAsync(uow, accountA with
                {
                    AccountName = "Should Not Persist Self",
                    ParentAccountId = idA,
                    UpdatedAtUtc = BaseTimestamp.AddHours(1)
                }));

            // Multi-hop cycle A -> C (where C -> B -> A) rejected
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => accountRepo.UpdateAsync(uow, accountA with
                {
                    AccountName = "Should Not Persist Cycle",
                    ParentAccountId = idC,
                    UpdatedAtUtc = BaseTimestamp.AddHours(1)
                }));

            // Verify unchanged inside transaction
            Assert.Null((await accountRepo.GetByIdAsync(uow, idA))!.ParentAccountId);
            Assert.Equal("Assets", (await accountRepo.GetByIdAsync(uow, idA))!.AccountName);
            Assert.Equal(idA, (await accountRepo.GetByIdAsync(uow, idB))!.ParentAccountId);
            Assert.Equal(idB, (await accountRepo.GetByIdAsync(uow, idC))!.ParentAccountId);

            // Same-transaction uncommitted cycle detection: create D under C, then try B -> D
            long idD = await accountRepo.CreateAsync(uow, new AccountRecord
            {
                AccountCode = "1111",
                AccountName = "Petty Cash",
                ParentAccountId = idC,
                AccountClass = AccountClass.Asset,
                AccountSubType = "Cash",
                NormalSide = AccountNormalSide.Debit,
                CreatedAtUtc = BaseTimestamp,
                UpdatedAtUtc = BaseTimestamp
            });

            AccountRecord accountB = (await accountRepo.GetByIdAsync(uow, idB))!;
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => accountRepo.UpdateAsync(uow, accountB with
                {
                    ParentAccountId = idD,
                    UpdatedAtUtc = BaseTimestamp.AddHours(1)
                }));

            Assert.Equal(idA, (await accountRepo.GetByIdAsync(uow, idB))!.ParentAccountId);

            await uow.RollbackAsync();
        }

        // Verify persisted hierarchy after rollback is intact
        Assert.Null((await accountRepo.GetByIdAsync(CompanyIdA, idA))!.ParentAccountId);
        Assert.Equal("Assets", (await accountRepo.GetByIdAsync(CompanyIdA, idA))!.AccountName);
        Assert.Equal(idA, (await accountRepo.GetByIdAsync(CompanyIdA, idB))!.ParentAccountId);
        Assert.Equal(idB, (await accountRepo.GetByIdAsync(CompanyIdA, idC))!.ParentAccountId);
        Assert.Null(await accountRepo.GetByCodeAsync(CompanyIdA, "1111"));

        // Valid non-cyclic reparenting (C from B -> A) and SetActiveAsync
        AccountRecord accountC = (await accountRepo.GetByIdAsync(CompanyIdA, idC))!;
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            Assert.True(await accountRepo.UpdateAsync(uow, accountC with
            {
                ParentAccountId = idA,
                UpdatedAtUtc = BaseTimestamp.AddHours(2)
            }));
            Assert.True(await accountRepo.SetActiveAsync(uow, idExpenseAcct, isActive: false, BaseTimestamp.AddHours(2)));
            await uow.CommitAsync();
        }

        Assert.Equal(idA, (await accountRepo.GetByIdAsync(CompanyIdA, idC))!.ParentAccountId);
        Assert.Equal([idB, idC], (await accountRepo.ListChildrenAsync(CompanyIdA, idA)).Select(a => a.AccountId));
        Assert.Equal(3, (await accountRepo.ListAllAsync(CompanyIdA, includeInactive: false)).Count);
        Assert.Equal(4, (await accountRepo.ListAllAsync(CompanyIdA, includeInactive: true)).Count);

        // Unique account_code and invalid parent_account_id FK
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            PersistenceConstraintViolationException dupCodeEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => accountRepo.CreateAsync(uow, new AccountRecord
                {
                    AccountCode = "1000",
                    AccountName = "Duplicate",
                    AccountClass = AccountClass.Asset,
                    AccountSubType = "Other",
                    NormalSide = AccountNormalSide.Debit,
                    CreatedAtUtc = BaseTimestamp,
                    UpdatedAtUtc = BaseTimestamp
                }));
            Assert.Equal(ConstraintViolationKind.Unique, dupCodeEx.ViolationKind);

            PersistenceConstraintViolationException fkEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => accountRepo.CreateAsync(uow, new AccountRecord
                {
                    AccountCode = "9999",
                    AccountName = "Orphan",
                    ParentAccountId = 999_999L,
                    AccountClass = AccountClass.Asset,
                    AccountSubType = "Other",
                    NormalSide = AccountNormalSide.Debit,
                    CreatedAtUtc = BaseTimestamp,
                    UpdatedAtUtc = BaseTimestamp
                }));
            Assert.Equal(ConstraintViolationKind.ForeignKey, fkEx.ViolationKind);

            await uow.RollbackAsync();
        }

        // ExpenseCategoryRepository CRUD, unique name, invalid account FK, active toggle
        long catId;
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            catId = await categoryRepo.CreateAsync(uow, new ExpenseCategoryRecord
            {
                CategoryName = "Rent & Lease",
                AccountId = idExpenseAcct,
                IsDirectExpense = false,
                IsActive = true
            });
            await uow.CommitAsync();
        }

        ExpenseCategoryRecord? loadedCat = await categoryRepo.GetByNameAsync(CompanyIdA, "Rent & Lease");
        Assert.NotNull(loadedCat);
        Assert.Equal(catId, loadedCat.ExpenseCategoryId);
        Assert.Equal(idExpenseAcct, loadedCat.AccountId);

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            Assert.True(await categoryRepo.UpdateAsync(uow, loadedCat with
            {
                CategoryName = "Facility Rent",
                IsDirectExpense = true
            }));
            Assert.True(await categoryRepo.SetActiveAsync(uow, catId, isActive: false));

            PersistenceConstraintViolationException dupCatEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => categoryRepo.CreateAsync(uow, new ExpenseCategoryRecord
                {
                    CategoryName = "Facility Rent",
                    AccountId = idExpenseAcct
                }));
            Assert.Equal(ConstraintViolationKind.Unique, dupCatEx.ViolationKind);

            PersistenceConstraintViolationException fkCatEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => categoryRepo.CreateAsync(uow, new ExpenseCategoryRecord
                {
                    CategoryName = "Invalid Account Category",
                    AccountId = 999_999L
                }));
            Assert.Equal(ConstraintViolationKind.ForeignKey, fkCatEx.ViolationKind);

            await uow.CommitAsync();
        }

        Assert.Empty(await categoryRepo.ListAllAsync(CompanyIdA, includeInactive: false));
        IReadOnlyList<ExpenseCategoryRecord> allCats = await categoryRepo.ListAllAsync(CompanyIdA, includeInactive: true);
        Assert.Single(allCats);
        Assert.Equal("Facility Rent", allCats[0].CategoryName);
        Assert.True(allCats[0].IsDirectExpense);
        Assert.False(allCats[0].IsActive);
    }

    [Fact]
    public async Task UnitRepository_CrudUniqueCode_AndDecimalPlacesBounds()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        UnitRepository repo = new(workspace.UnitOfWorkFactory);

        long pcsId;
        long kgId;

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            pcsId = await repo.CreateAsync(uow, new UnitRecord
            {
                UnitCode = "PCS",
                UnitName = "Pieces",
                GstUqc = "PCS-PIECES",
                DecimalPlaces = 0,
                IsActive = true
            });

            kgId = await repo.CreateAsync(uow, new UnitRecord
            {
                UnitCode = "KGS",
                UnitName = "Kilograms",
                GstUqc = "KGS-KILOGRAMS",
                DecimalPlaces = 4,
                IsActive = true
            });

            await uow.CommitAsync();
        }

        Assert.Equal(0, (await repo.GetByCodeAsync(CompanyIdA, "PCS"))!.DecimalPlaces);
        Assert.Equal(4, (await repo.GetByIdAsync(CompanyIdA, kgId))!.DecimalPlaces);

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            Assert.True(await repo.UpdateAsync(uow, new UnitRecord
            {
                UnitId = pcsId,
                UnitCode = "PCS",
                UnitName = "Pieces (Count)",
                GstUqc = "PCS",
                DecimalPlaces = 2,
                IsActive = true
            }));
            Assert.True(await repo.SetActiveAsync(uow, kgId, isActive: false));

            PersistenceConstraintViolationException dupEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.CreateAsync(uow, new UnitRecord
                {
                    UnitCode = "PCS",
                    UnitName = "Duplicate",
                    DecimalPlaces = 0
                }));
            Assert.Equal(ConstraintViolationKind.Unique, dupEx.ViolationKind);

            PersistenceConstraintViolationException lowEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.CreateAsync(uow, new UnitRecord
                {
                    UnitCode = "BAD1",
                    UnitName = "Negative Decimals",
                    DecimalPlaces = -1
                }));
            Assert.Equal(ConstraintViolationKind.Check, lowEx.ViolationKind);

            PersistenceConstraintViolationException highEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.CreateAsync(uow, new UnitRecord
                {
                    UnitCode = "BAD2",
                    UnitName = "Too Many Decimals",
                    DecimalPlaces = 5
                }));
            Assert.Equal(ConstraintViolationKind.Check, highEx.ViolationKind);

            await uow.CommitAsync();
        }

        IReadOnlyList<UnitRecord> activeUnits = await repo.ListAllAsync(CompanyIdA, includeInactive: false);
        Assert.Single(activeUnits);
        Assert.Equal("Pieces (Count)", activeUnits[0].UnitName);
        Assert.Equal(2, (await repo.ListAllAsync(CompanyIdA, includeInactive: true)).Count);
    }

    [Fact]
    public async Task TaxRateRepository_EffectiveDateFilteringPercentageRoundTrip_AndConstraints()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        TaxRateRepository repo = new(workspace.UnitOfWorkFactory);

        long gst18OldId;
        long gst18CurrentId;
        long exemptId;

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            gst18OldId = await repo.CreateAsync(uow, new TaxRateRecord
            {
                TaxName = "GST 18% (Historical)",
                TaxType = GstTaxType.Gst,
                TaxPercentage = PercentageRate.FromPercent(18.0000m),
                CgstPercentage = PercentageRate.FromPercent(9.0000m),
                SgstPercentage = PercentageRate.FromPercent(9.0000m),
                IgstPercentage = PercentageRate.FromPercent(18.0000m),
                CessPercentage = PercentageRate.FromPercent(1.2500m),
                HsnSacCode = "8471",
                EffectiveFrom = new DateOnly(2024, 4, 1),
                EffectiveTo = new DateOnly(2025, 3, 31),
                IsActive = true,
                SourceReference = "SYNTH-TEST",
                CreatedAtUtc = BaseTimestamp
            });

            gst18CurrentId = await repo.CreateAsync(uow, new TaxRateRecord
            {
                TaxName = "GST 18%",
                TaxType = GstTaxType.Gst,
                TaxPercentage = PercentageRate.FromPercent(18.0000m),
                CgstPercentage = PercentageRate.FromPercent(9.0000m),
                SgstPercentage = PercentageRate.FromPercent(9.0000m),
                IgstPercentage = PercentageRate.FromPercent(18.0000m),
                CessPercentage = PercentageRate.Zero,
                HsnSacCode = null,
                EffectiveFrom = new DateOnly(2025, 4, 1),
                EffectiveTo = null,
                IsActive = true,
                SourceReference = "SYNTH-TEST",
                CreatedAtUtc = BaseTimestamp
            });

            exemptId = await repo.CreateAsync(uow, new TaxRateRecord
            {
                TaxName = "Exempt Supply",
                TaxType = GstTaxType.Exempt,
                TaxPercentage = PercentageRate.Zero,
                CgstPercentage = PercentageRate.Zero,
                SgstPercentage = PercentageRate.Zero,
                IgstPercentage = PercentageRate.Zero,
                CessPercentage = PercentageRate.Zero,
                EffectiveFrom = new DateOnly(2024, 4, 1),
                EffectiveTo = null,
                IsActive = true,
                SourceReference = "SYNTH-TEST",
                CreatedAtUtc = BaseTimestamp
            });

            await uow.CommitAsync();
        }

        // Exact PercentageRate round-trip
        TaxRateRecord? loadedOld = await repo.GetByIdAsync(CompanyIdA, gst18OldId);
        Assert.NotNull(loadedOld);
        Assert.Equal(PercentageRate.FromPercent(18.0000m), loadedOld.TaxPercentage);
        Assert.Equal(PercentageRate.FromPercent(9.0000m), loadedOld.CgstPercentage);
        Assert.Equal(PercentageRate.FromPercent(9.0000m), loadedOld.SgstPercentage);
        Assert.Equal(PercentageRate.FromPercent(18.0000m), loadedOld.IgstPercentage);
        Assert.Equal(PercentageRate.FromPercent(1.2500m), loadedOld.CessPercentage);

        // Effective-date boundary queries
        Assert.Equal([gst18OldId], (await repo.ListEffectiveAsync(CompanyIdA, new DateOnly(2024, 4, 1), GstTaxType.Gst)).Select(r => r.TaxRateId));
        Assert.Equal([gst18OldId], (await repo.ListEffectiveAsync(CompanyIdA, new DateOnly(2025, 3, 31), GstTaxType.Gst)).Select(r => r.TaxRateId));
        Assert.Equal([gst18CurrentId], (await repo.ListEffectiveAsync(CompanyIdA, new DateOnly(2025, 4, 1), GstTaxType.Gst)).Select(r => r.TaxRateId));
        Assert.Empty(await repo.ListEffectiveAsync(CompanyIdA, new DateOnly(2024, 3, 31)));
        Assert.Equal(2, (await repo.ListEffectiveAsync(CompanyIdA, new DateOnly(2025, 6, 1))).Count);
        Assert.Equal([exemptId], (await repo.ListEffectiveAsync(CompanyIdA, new DateOnly(2025, 6, 1), GstTaxType.Exempt)).Select(r => r.TaxRateId));

        // Update preserves created_at and SetActive toggles active filtering
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            Assert.True(await repo.UpdateAsync(uow, loadedOld with
            {
                SourceReference = "SYNTH-TEST-V2",
                CreatedAtUtc = BaseTimestamp.AddDays(5)
            }));
            Assert.True(await repo.SetActiveAsync(uow, gst18OldId, isActive: false));
            await uow.CommitAsync();
        }

        TaxRateRecord? updatedOld = await repo.GetByIdAsync(CompanyIdA, gst18OldId);
        Assert.Equal("SYNTH-TEST-V2", updatedOld!.SourceReference);
        Assert.Equal(BaseTimestamp, updatedOld.CreatedAtUtc);
        Assert.Empty(await repo.ListEffectiveAsync(CompanyIdA, new DateOnly(2024, 10, 1), GstTaxType.Gst, activeOnly: true));
        Assert.Single(await repo.ListEffectiveAsync(CompanyIdA, new DateOnly(2024, 10, 1), GstTaxType.Gst, activeOnly: false));

        // Schema constraint checks: invalid GST split, non-GST non-zero rate, effective_to < effective_from, duplicate key
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            PersistenceConstraintViolationException splitEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.CreateAsync(uow, new TaxRateRecord
                {
                    TaxName = "Bad Split",
                    TaxType = GstTaxType.Gst,
                    TaxPercentage = PercentageRate.FromPercent(18m),
                    CgstPercentage = PercentageRate.FromPercent(8m),
                    SgstPercentage = PercentageRate.FromPercent(9m),
                    IgstPercentage = PercentageRate.FromPercent(18m),
                    CessPercentage = PercentageRate.Zero,
                    EffectiveFrom = new DateOnly(2026, 4, 1),
                    CreatedAtUtc = BaseTimestamp
                }));
            Assert.Equal(ConstraintViolationKind.Check, splitEx.ViolationKind);

            PersistenceConstraintViolationException nonGstEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.CreateAsync(uow, new TaxRateRecord
                {
                    TaxName = "Bad Exempt",
                    TaxType = GstTaxType.Exempt,
                    TaxPercentage = PercentageRate.FromPercent(5m),
                    CgstPercentage = PercentageRate.Zero,
                    SgstPercentage = PercentageRate.Zero,
                    IgstPercentage = PercentageRate.Zero,
                    CessPercentage = PercentageRate.Zero,
                    EffectiveFrom = new DateOnly(2026, 4, 1),
                    CreatedAtUtc = BaseTimestamp
                }));
            Assert.Equal(ConstraintViolationKind.Check, nonGstEx.ViolationKind);

            PersistenceConstraintViolationException dateEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.CreateAsync(uow, new TaxRateRecord
                {
                    TaxName = "Bad Dates",
                    TaxType = GstTaxType.ZeroRated,
                    TaxPercentage = PercentageRate.Zero,
                    CgstPercentage = PercentageRate.Zero,
                    SgstPercentage = PercentageRate.Zero,
                    IgstPercentage = PercentageRate.Zero,
                    CessPercentage = PercentageRate.Zero,
                    EffectiveFrom = new DateOnly(2026, 5, 1),
                    EffectiveTo = new DateOnly(2026, 4, 1),
                    CreatedAtUtc = BaseTimestamp
                }));
            Assert.Equal(ConstraintViolationKind.Check, dateEx.ViolationKind);

            PersistenceConstraintViolationException dupEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.CreateAsync(uow, new TaxRateRecord
                {
                    TaxName = "GST 18%",
                    TaxType = GstTaxType.Gst,
                    TaxPercentage = PercentageRate.FromPercent(18.0000m),
                    CgstPercentage = PercentageRate.FromPercent(9.0000m),
                    SgstPercentage = PercentageRate.FromPercent(9.0000m),
                    IgstPercentage = PercentageRate.FromPercent(18.0000m),
                    CessPercentage = PercentageRate.Zero,
                    EffectiveFrom = new DateOnly(2025, 4, 1),
                    CreatedAtUtc = BaseTimestamp
                }));
            Assert.Equal(ConstraintViolationKind.Unique, dupEx.ViolationKind);

            await uow.RollbackAsync();
        }
    }

    [Fact]
    public async Task WithholdingTaxRuleRepository_UnreferencedAndReferencedImmutability_Retirement_AndNewVersion()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        WithholdingTaxRuleRepository ruleRepo = new(workspace.UnitOfWorkFactory);
        FinancialYearRepository fyRepo = new(workspace.UnitOfWorkFactory);

        // Synthetic test fixtures only (TAX-GATE-01: zero hardcoded production statutory rate seeds)
        WithholdingTaxRuleRecord syntheticRuleV1 = new()
        {
            RuleCode = "SYNTH-TDS-CONTRACT-TEST",
            StatutoryRegime = StatutoryRegime.ItAct1961,
            TaxKind = WithholdingTaxKind.Tds,
            SectionCode = "SYN-100",
            TableItemRef = "TBL-SYN-1",
            NatureClassification = "Synthetic Test Service",
            EffectiveFrom = new DateOnly(2025, 4, 1),
            EffectiveTo = new DateOnly(2026, 3, 31),
            PayerEligibility = WithholdingPayerEligibility.CompanyOrFirm,
            PayeeEligibility = WithholdingPayeeEligibility.ResidentOtherThanIndHuf,
            PanCondition = PanCondition.ValidPanFurnished,
            TriggerEventType = WithholdingTriggerEventType.CreditOrPaymentEarlier,
            ThresholdType = WithholdingThresholdType.SingleOrAnnualAggregate,
            ThresholdAggregationPeriod = WithholdingAggregationPeriod.FinancialYear,
            SingleThreshold = Money.FromDecimal(12345.5000m),
            AggregateThreshold = Money.FromDecimal(54321.2500m),
            CalculationBase = WithholdingCalculationBase.PreTaxTaxableValue,
            RatePercentage = PercentageRate.FromPercent(2.5000m),
            SurchargeApplicable = false,
            CessApplicable = false,
            RoundingMethod = WithholdingRoundingMethod.NearestRupee,
            SourceUrl = "https://example.invalid/synthetic-wht-rule-v1",
            SourceReference = "SYNTH-REF-001",
            RuleVersion = 1,
            ReviewStatus = WithholdingRuleReviewStatus.ApprovedByCA,
            ReviewedBy = "Synthetic Reviewer",
            ReviewedAtUtc = BaseTimestamp.AddMinutes(30),
            IsActive = true,
            CreatedAtUtc = BaseTimestamp
        };

        WithholdingTaxRuleRecord syntheticDeletable = syntheticRuleV1 with
        {
            RuleCode = "SYNTH-TCS-TEMP-TEST",
            StatutoryRegime = StatutoryRegime.ItAct2025,
            TaxKind = WithholdingTaxKind.Tcs,
            SectionCode = "SYN-200",
            EffectiveFrom = new DateOnly(2026, 4, 1),
            EffectiveTo = null,
            TriggerEventType = WithholdingTriggerEventType.DebitOrReceiptEarlier,
            ThresholdType = WithholdingThresholdType.AnnualAggregate,
            CalculationBase = WithholdingCalculationBase.ExcessOverThreshold,
            RatePercentage = PercentageRate.FromPercent(0.2500m),
            ReviewStatus = WithholdingRuleReviewStatus.PendingProfessionalReview,
            ReviewedBy = null,
            ReviewedAtUtc = null
        };

        long ruleV1Id;
        long deletableId;
        long fyId;

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            ruleV1Id = await ruleRepo.CreateAsync(uow, syntheticRuleV1);
            deletableId = await ruleRepo.CreateAsync(uow, syntheticDeletable);
            fyId = await fyRepo.CreateAsync(uow, new FinancialYearRecord
            {
                Label = "FY 2025-26",
                StartDate = new DateOnly(2025, 4, 1),
                EndDate = new DateOnly(2026, 3, 31),
                Status = FinancialYearStatus.Open,
                IsDefault = true,
                CreatedAtUtc = BaseTimestamp,
                UpdatedAtUtc = BaseTimestamp
            });
            await uow.CommitAsync();
        }

        // Full 30-column round-trip verification
        WithholdingTaxRuleRecord? loadedV1 = await ruleRepo.GetByIdAsync(CompanyIdA, ruleV1Id);
        Assert.NotNull(loadedV1);
        Assert.Equal(syntheticRuleV1 with { WithholdingRuleId = ruleV1Id }, loadedV1);

        // Unreferenced update and unreferenced delete must both succeed
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            WithholdingTaxRuleRecord unreferencedEdit = loadedV1 with
            {
                RatePercentage = PercentageRate.FromPercent(3.0000m),
                SourceReference = "SYNTH-REF-001-EDITED",
                CreatedAtUtc = BaseTimestamp.AddDays(3)
            };
            Assert.True(await ruleRepo.UpdateAsync(uow, unreferencedEdit));
            Assert.True(await ruleRepo.DeleteIfUnreferencedAsync(uow, deletableId));

            await uow.CommitAsync();
        }

        WithholdingTaxRuleRecord? editedV1 = await ruleRepo.GetByIdAsync(CompanyIdA, ruleV1Id);
        Assert.NotNull(editedV1);
        Assert.Equal(PercentageRate.FromPercent(3.0000m), editedV1.RatePercentage);
        Assert.Equal("SYNTH-REF-001-EDITED", editedV1.SourceReference);
        Assert.Equal(BaseTimestamp, editedV1.CreatedAtUtc);
        Assert.Null(await ruleRepo.GetByIdAsync(CompanyIdA, deletableId));

        // Reference rule V1 from a voucher row so TAX-05 immutability triggers activate
        SqliteCommandExecutor executor = new();
        long voucherId;
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            ISqliteTransactionContext ctx = SqliteTransactionContextAccessor.GetRequiredContext(uow);

            voucherId = await executor.ExecuteScalarAsync<long>(
                ctx,
                "Test.InsertReferencingVoucher",
                """
                INSERT INTO vouchers (
                    financial_year_id,
                    voucher_type,
                    voucher_number,
                    voucher_date,
                    tds_rule_id,
                    status,
                    created_at,
                    updated_at
                )
                VALUES (
                    @FyId,
                    'Purchase',
                    'PUR-SYN-0001',
                    '2025-05-15',
                    @RuleId,
                    'Draft',
                    @Now,
                    @Now
                );
                SELECT last_insert_rowid();
                """,
                new Dictionary<string, object?>
                {
                    ["@FyId"] = fyId,
                    ["@RuleId"] = ruleV1Id,
                    ["@Now"] = BaseTimestamp
                });

            await uow.CommitAsync();
        }

        // Referenced rule: UpdateAsync and DeleteIfUnreferencedAsync MUST fail with WHT_RULE_IMMUTABLE
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            PersistenceConstraintViolationException updateEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => ruleRepo.UpdateAsync(uow, editedV1 with { RatePercentage = PercentageRate.FromPercent(4.0000m) }));
            Assert.Equal(ConstraintViolationKind.TriggerAbort, updateEx.ViolationKind);
            Assert.Equal("WHT_RULE_IMMUTABLE", updateEx.TriggerCode);

            PersistenceConstraintViolationException reviewUpdateEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => ruleRepo.UpdateAsync(uow, editedV1 with { ReviewStatus = WithholdingRuleReviewStatus.Superseded }));
            Assert.Equal(ConstraintViolationKind.TriggerAbort, reviewUpdateEx.ViolationKind);
            Assert.Equal("WHT_RULE_IMMUTABLE", reviewUpdateEx.TriggerCode);

            PersistenceConstraintViolationException deleteEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => ruleRepo.DeleteIfUnreferencedAsync(uow, ruleV1Id));
            Assert.Equal(ConstraintViolationKind.TriggerAbort, deleteEx.ViolationKind);
            Assert.Equal("WHT_RULE_IMMUTABLE", deleteEx.TriggerCode);

            await uow.RollbackAsync();
        }

        // Referenced rule remains completely unchanged after rejected mutations
        Assert.Equal(editedV1, await ruleRepo.GetByIdAsync(CompanyIdA, ruleV1Id));

        // Permitted TAX-05 retirement (is_active: 1 -> 0 only) succeeds on referenced rule,
        // and creating a new rule_version = 2 succeeds without altering historical V1.
        long ruleV2Id;
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            Assert.True(await ruleRepo.RetireAsync(uow, ruleV1Id));
            // Second retirement on already-inactive rule is a safe no-op returning false
            Assert.False(await ruleRepo.RetireAsync(uow, ruleV1Id));

            ruleV2Id = await ruleRepo.CreateAsync(uow, editedV1 with
            {
                WithholdingRuleId = 0,
                RuleVersion = 2,
                RatePercentage = PercentageRate.FromPercent(3.5000m),
                SourceUrl = "https://example.invalid/synthetic-wht-rule-v2",
                SourceReference = "SYNTH-REF-002",
                IsActive = true,
                CreatedAtUtc = BaseTimestamp.AddDays(1)
            });

            await uow.CommitAsync();
        }

        // Verify V1 has IsActive = false and all 29 historical columns unchanged
        WithholdingTaxRuleRecord? retiredV1 = await ruleRepo.GetByIdAsync(CompanyIdA, ruleV1Id);
        Assert.NotNull(retiredV1);
        Assert.Equal(editedV1 with { IsActive = false }, retiredV1);

        // Active-only effective query returns only V2; includeInactive returns both V2 and V1
        IReadOnlyList<WithholdingTaxRuleRecord> activeEffective = await ruleRepo.ListEffectiveAsync(
            CompanyIdA,
            WithholdingTaxKind.Tds,
            StatutoryRegime.ItAct1961,
            new DateOnly(2025, 6, 1),
            sectionCode: "SYN-100",
            activeOnly: true);
        Assert.Single(activeEffective);
        Assert.Equal(ruleV2Id, activeEffective[0].WithholdingRuleId);
        Assert.Equal(2, activeEffective[0].RuleVersion);
        Assert.Equal(PercentageRate.FromPercent(3.5000m), activeEffective[0].RatePercentage);

        IReadOnlyList<WithholdingTaxRuleRecord> allEffective = await ruleRepo.ListEffectiveAsync(
            CompanyIdA,
            WithholdingTaxKind.Tds,
            StatutoryRegime.ItAct1961,
            new DateOnly(2025, 6, 1),
            sectionCode: "SYN-100",
            activeOnly: false);
        Assert.Equal([ruleV2Id, ruleV1Id], allEffective.Select(r => r.WithholdingRuleId));

        // Verify historical voucher still references original V1 rule
        await using (SqliteLockedReadOnlySession ro = await workspace.UnitOfWorkFactory.OpenCompanyReadOnlySessionAsync(CompanyIdA))
        {
            long? referencedRuleId = await executor.ExecuteScalarAsync<long?>(
                ro,
                "Test.ReadVoucherTdsRuleId",
                "SELECT tds_rule_id FROM vouchers WHERE voucher_id = @VoucherId;",
                new Dictionary<string, object?> { ["@VoucherId"] = voucherId });
            Assert.Equal(ruleV1Id, referencedRuleId);
        }
    }

    [Fact]
    public async Task DapperRegistration_RepeatedAndConcurrentRepositoryInitialization_IsSafeAndPreservesHandlers()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);

        // Repeated direct registration is idempotent
        for (int i = 0; i < 10; i++)
        {
            DapperTypeHandlerRegistrar.RegisterAll();
            Assert.True(DapperTypeHandlerRegistrar.IsRegistered);
        }

        // Concurrent RegisterAll() + concurrent instantiation of all 8 repositories across parallel tasks
        Task[] parallelInit = Enumerable.Range(0, 16)
            .Select(workerIndex => Task.Run(() =>
            {
                DapperTypeHandlerRegistrar.RegisterAll();
                IRepository[] repos =
                [
                    new CompanyProfileRepository(workspace.UnitOfWorkFactory),
                    new FinancialYearRepository(workspace.UnitOfWorkFactory),
                    new AuditLogRepository(workspace.UnitOfWorkFactory),
                    new AccountRepository(workspace.UnitOfWorkFactory),
                    new ExpenseCategoryRepository(workspace.UnitOfWorkFactory),
                    new UnitRepository(workspace.UnitOfWorkFactory),
                    new TaxRateRepository(workspace.UnitOfWorkFactory),
                    new WithholdingTaxRuleRepository(workspace.UnitOfWorkFactory)
                ];
                Assert.Equal(8, repos.Length);
                Assert.True(workerIndex >= 0);
            }))
            .ToArray();

        await Task.WhenAll(parallelInit);
        Assert.True(DapperTypeHandlerRegistrar.IsRegistered);

        // Verify enum, DateOnly, DateTimeOffset, Money, and PercentageRate handlers all round-trip intact
        WithholdingTaxRuleRepository whtRepo = new(workspace.UnitOfWorkFactory);
        long ruleId;
        DateTimeOffset nonUtcInput = new(2026, 4, 15, 14, 30, 0, TimeSpan.FromHours(5.5));

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            ruleId = await whtRepo.CreateAsync(uow, new WithholdingTaxRuleRecord
            {
                RuleCode = "SYNTH-CONC-REG-01",
                StatutoryRegime = StatutoryRegime.ItAct2025,
                TaxKind = WithholdingTaxKind.Tds,
                SectionCode = "SYN-300",
                NatureClassification = "Concurrent Init Verification",
                EffectiveFrom = new DateOnly(2026, 4, 1),
                EffectiveTo = new DateOnly(2027, 3, 31),
                PayerEligibility = WithholdingPayerEligibility.Any,
                PayeeEligibility = WithholdingPayeeEligibility.ResidentAny,
                PanCondition = PanCondition.ValidPanFurnished,
                TriggerEventType = WithholdingTriggerEventType.PaymentOnly,
                ThresholdType = WithholdingThresholdType.SingleTransaction,
                ThresholdAggregationPeriod = WithholdingAggregationPeriod.PerTransaction,
                SingleThreshold = Money.FromDecimal(7777.1250m),
                AggregateThreshold = Money.Zero,
                CalculationBase = WithholdingCalculationBase.PreTaxTaxableValue,
                RatePercentage = PercentageRate.FromPercent(1.7500m),
                RoundingMethod = WithholdingRoundingMethod.NearestRupee,
                SourceUrl = "https://example.invalid/concurrent-reg",
                SourceReference = "SYNTH-CONC-REF",
                RuleVersion = 1,
                ReviewStatus = WithholdingRuleReviewStatus.ApprovedByCA,
                CreatedAtUtc = nonUtcInput
            });
            await uow.CommitAsync();
        }

        WithholdingTaxRuleRecord? roundTripped = await whtRepo.GetByIdAsync(CompanyIdA, ruleId);
        Assert.NotNull(roundTripped);
        Assert.Equal(StatutoryRegime.ItAct2025, roundTripped.StatutoryRegime);
        Assert.Equal(Money.FromDecimal(7777.1250m), roundTripped.SingleThreshold);
        Assert.Equal(PercentageRate.FromPercent(1.7500m), roundTripped.RatePercentage);
        Assert.Equal(new DateOnly(2026, 4, 1), roundTripped.EffectiveFrom);
        Assert.Equal(nonUtcInput.ToUniversalTime(), roundTripped.CreatedAtUtc);
        Assert.Equal(TimeSpan.Zero, roundTripped.CreatedAtUtc.Offset);
    }

    [Fact]
    public async Task CrossCuttingGuards_CompanyIsolation_RegistryRejection_ActiveTx_MissingIds_InvalidEnum_AndLockCoordination()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA, CompanyIdB);

        CompanyProfileRepository profileRepo = new(workspace.UnitOfWorkFactory);
        FinancialYearRepository fyRepo = new(workspace.UnitOfWorkFactory);
        AuditLogRepository auditRepo = new(workspace.UnitOfWorkFactory);
        AccountRepository accountRepo = new(workspace.UnitOfWorkFactory);
        ExpenseCategoryRepository catRepo = new(workspace.UnitOfWorkFactory);
        UnitRepository unitRepo = new(workspace.UnitOfWorkFactory);
        TaxRateRepository taxRepo = new(workspace.UnitOfWorkFactory);
        WithholdingTaxRuleRepository whtRepo = new(workspace.UnitOfWorkFactory);

        // 1. Multi-company isolation (CMP-001)
        await using (IUnitOfWork uowA = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uowA.BeginImmediateAsync();
            await unitRepo.CreateAsync(uowA, new UnitRecord
            {
                UnitCode = "ONLY-A",
                UnitName = "Company A Unit",
                DecimalPlaces = 2
            });
            await uowA.CommitAsync();
        }

        Assert.NotNull(await unitRepo.GetByCodeAsync(CompanyIdA, "ONLY-A"));
        Assert.Null(await unitRepo.GetByCodeAsync(CompanyIdB, "ONLY-A"));
        Assert.Empty(await unitRepo.ListAllAsync(CompanyIdB, includeInactive: true));

        // 2. Write without active BEGIN IMMEDIATE transaction fails closed
        await using (IUnitOfWork inactiveUow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => unitRepo.CreateAsync(inactiveUow, new UnitRecord
                {
                    UnitCode = "NO-TX",
                    UnitName = "Should Fail"
                }));
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => unitRepo.ListAllAsync(inactiveUow));
        }

        // 3. Registry IUnitOfWork rejected by every Company repository
        await using (IUnitOfWork registryUow = await workspace.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync())
        {
            await registryUow.BeginImmediateAsync();

            await Assert.ThrowsAsync<InvalidOperationException>(() => profileRepo.GetAsync(registryUow));
            await Assert.ThrowsAsync<InvalidOperationException>(() => fyRepo.ListAllAsync(registryUow));
            await Assert.ThrowsAsync<InvalidOperationException>(() => auditRepo.ListRecentAsync(registryUow, 5));
            await Assert.ThrowsAsync<InvalidOperationException>(() => accountRepo.ListAllAsync(registryUow));
            await Assert.ThrowsAsync<InvalidOperationException>(() => catRepo.ListAllAsync(registryUow));
            await Assert.ThrowsAsync<InvalidOperationException>(() => unitRepo.ListAllAsync(registryUow));
            await Assert.ThrowsAsync<InvalidOperationException>(() => taxRepo.ListAllAsync(registryUow));
            await Assert.ThrowsAsync<InvalidOperationException>(() => whtRepo.ListAllAsync(registryUow));

            await registryUow.RollbackAsync();
        }

        // 4. Missing IDs return null on Get* and false on Update*/Set*/Retire*/Delete*
        Assert.Null(await fyRepo.GetByIdAsync(CompanyIdA, 777_777L));
        Assert.Null(await accountRepo.GetByIdAsync(CompanyIdA, 777_777L));
        Assert.Null(await catRepo.GetByIdAsync(CompanyIdA, 777_777L));
        Assert.Null(await unitRepo.GetByIdAsync(CompanyIdA, 777_777L));
        Assert.Null(await taxRepo.GetByIdAsync(CompanyIdA, 777_777L));
        Assert.Null(await whtRepo.GetByIdAsync(CompanyIdA, 777_777L));

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            Assert.False(await fyRepo.SetStatusAsync(uow, 777_777L, FinancialYearStatus.Locked, null, BaseTimestamp));
            Assert.False(await fyRepo.SetDefaultAsync(uow, 777_777L, BaseTimestamp));
            Assert.False(await accountRepo.SetActiveAsync(uow, 777_777L, false, BaseTimestamp));
            Assert.False(await catRepo.SetActiveAsync(uow, 777_777L, false));
            Assert.False(await unitRepo.SetActiveAsync(uow, 777_777L, false));
            Assert.False(await taxRepo.SetActiveAsync(uow, 777_777L, false));
            Assert.False(await whtRepo.RetireAsync(uow, 777_777L));
            Assert.False(await whtRepo.DeleteIfUnreferencedAsync(uow, 777_777L));

            // 5. Undefined enum value fails closed via SqlEnumCodec
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
                () => accountRepo.CreateAsync(uow, new AccountRecord
                {
                    AccountCode = "BAD-ENUM",
                    AccountName = "Invalid Class",
                    AccountClass = (AccountClass)999,
                    AccountSubType = "Invalid",
                    NormalSide = AccountNormalSide.Debit,
                    CreatedAtUtc = BaseTimestamp,
                    UpdatedAtUtc = BaseTimestamp
                }));

            await uow.RollbackAsync();
        }

        // 6. Standalone locked read-only session coordinates with IWorkspaceLock
        await using (IWorkspaceLockHandle exclusiveLock = await workspace.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5)))
        {
            using CancellationTokenSource cts = new(TimeSpan.FromMilliseconds(150));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => unitRepo.GetByCodeAsync(CompanyIdA, "ONLY-A", cts.Token));
        }

        // Immediately after exclusive lock release, standalone read succeeds cleanly
        UnitRecord? afterRelease = await unitRepo.GetByCodeAsync(CompanyIdA, "ONLY-A");
        Assert.NotNull(afterRelease);
        Assert.Equal("ONLY-A", afterRelease.UnitCode);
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
                "LedgerDesk_P93b2_Tests_" + Guid.NewGuid().ToString("N"));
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

