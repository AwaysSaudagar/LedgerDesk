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

/// <summary>
/// Live SQLite integration tests for <see cref="BankTransferRepository"/>, <see cref="StockAdjustmentRepository"/>,
/// and cross-cutting transactional/isolation/concurrency safeguards across all four P9.3c-1 repositories,
/// covering scenarios <c>T-P93C1-19</c> through <c>T-P93C1-28</c> (<c>DEC-P93C-01..05</c>,
/// <c>DEC-P93C1-PO-01</c>, <c>DEC-P93C1-PO-03</c>).
/// </summary>
public sealed class BankTransferAndStockAdjustmentRepositoriesTests
{
    private const string CompanyIdA = "3fa85f64-5717-4562-b3fc-2c963f66afa6";
    private const string CompanyIdB = "8d91c7b2-4e1a-4c32-9b1f-7f1234567890";

    private static readonly DateOnly FyStart = new(2026, 4, 1);
    private static readonly DateOnly FyEnd = new(2027, 3, 31);
    private static readonly DateOnly DefaultDocDate = new(2026, 4, 20);
    private static readonly DateTimeOffset BaseTimestamp = new(2026, 4, 20, 10, 0, 0, TimeSpan.Zero);

    // T-P93C1-19
    [Fact]
    public async Task T_P93C1_19_BankTransfer_Full13ColumnCrudAndListByFinancialYear()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        BankTransferRepository repo = new(workspace.UnitOfWorkFactory);

        long id1;
        long id2;
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            id1 = await repo.CreateDraftAsync(uow, new BankTransferRecord
            {
                FinancialYearId = seed.FyId,
                TransferNumber = "TRF-2026-0001",
                TransferDate = DefaultDocDate,
                FromAccountId = seed.CashAccountId,
                ToAccountId = seed.BankAccountId,
                Amount = Money.FromDecimalExact(25_000.50m),
                ReferenceNumber = "NEFT-8899",
                Status = DocumentStatus.Draft,
                PostedAtUtc = null,
                Notes = "Cash deposit to bank",
                CreatedAtUtc = BaseTimestamp,
                UpdatedAtUtc = BaseTimestamp
            });

            id2 = await repo.CreateDraftAsync(uow, new BankTransferRecord
            {
                FinancialYearId = seed.FyId,
                TransferNumber = "TRF-2026-0002",
                TransferDate = DefaultDocDate.AddDays(1),
                FromAccountId = seed.BankAccountId,
                ToAccountId = seed.CashAccountId,
                Amount = Money.FromDecimalExact(5_000.00m),
                Status = DocumentStatus.Validated,
                CreatedAtUtc = BaseTimestamp,
                UpdatedAtUtc = BaseTimestamp
            });

            await uow.CommitAsync();
        }

        BankTransferRecord? loaded = await repo.GetByIdAsync(CompanyIdA, id1);
        Assert.NotNull(loaded);
        Assert.Equal(id1, loaded.TransferId);
        Assert.Equal(seed.FyId, loaded.FinancialYearId);
        Assert.Equal("TRF-2026-0001", loaded.TransferNumber);
        Assert.Equal(DefaultDocDate, loaded.TransferDate);
        Assert.Equal(seed.CashAccountId, loaded.FromAccountId);
        Assert.Equal(seed.BankAccountId, loaded.ToAccountId);
        Assert.Equal(Money.FromDecimalExact(25_000.50m), loaded.Amount);
        Assert.Equal("NEFT-8899", loaded.ReferenceNumber);
        Assert.Equal(DocumentStatus.Draft, loaded.Status);
        Assert.Null(loaded.PostedAtUtc);
        Assert.Equal("Cash deposit to bank", loaded.Notes);
        Assert.Equal(BaseTimestamp, loaded.CreatedAtUtc);
        Assert.Equal(BaseTimestamp, loaded.UpdatedAtUtc);

        Assert.Equal(loaded, await repo.GetByNumberAsync(CompanyIdA, seed.FyId, "TRF-2026-0001"));
        Assert.Equal(2, (await repo.ListByFinancialYearAsync(CompanyIdA, seed.FyId)).Count);
        Assert.Single(await repo.ListByFinancialYearAsync(CompanyIdA, seed.FyId, DocumentStatus.Validated));

        // UpdateDraftAsync preserves created_at; DeleteDraftAsync succeeds
        DateTimeOffset later = BaseTimestamp.AddHours(2);
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            Assert.True(await repo.UpdateDraftAsync(uow, loaded with
            {
                Notes = "Updated deposit note",
                CreatedAtUtc = later,
                UpdatedAtUtc = later
            }));

            BankTransferRecord? updated = await repo.GetByIdAsync(uow, id1);
            Assert.NotNull(updated);
            Assert.Equal("Updated deposit note", updated.Notes);
            Assert.Equal(BaseTimestamp, updated.CreatedAtUtc);
            Assert.Equal(later, updated.UpdatedAtUtc);
            Assert.Equal(id1, (await repo.GetByNumberAsync(uow, seed.FyId, "TRF-2026-0001"))?.TransferId);
            Assert.Equal(2, (await repo.ListByFinancialYearAsync(uow, seed.FyId)).Count);

            Assert.True(await repo.DeleteDraftAsync(uow, id2));
            Assert.Null(await repo.GetByIdAsync(uow, id2));
            await uow.CommitAsync();
        }
    }

    // T-P93C1-20
    [Fact]
    public async Task T_P93C1_20_BankTransfer_ConstraintsAndLifecycleTriggers()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        BankTransferRepository repo = new(workspace.UnitOfWorkFactory);

        Assert.Null(await repo.GetByIdAsync(CompanyIdA, 999_999L));
        Assert.Null(await repo.GetByNumberAsync(CompanyIdA, seed.FyId, "MISSING"));

        await using IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA);
        await uow.BeginImmediateAsync();

        // Same from/to account -> Check
        PersistenceConstraintViolationException sameAcctEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.CreateDraftAsync(uow, CreateBaseTransfer(seed, "TRF-C1") with { ToAccountId = seed.CashAccountId }));
        Assert.Equal(ConstraintViolationKind.Check, sameAcctEx.ViolationKind);

        // amount <= 0 -> Check
        PersistenceConstraintViolationException zeroAmtEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.CreateDraftAsync(uow, CreateBaseTransfer(seed, "TRF-C2") with { Amount = Money.Zero }));
        Assert.Equal(ConstraintViolationKind.Check, zeroAmtEx.ViolationKind);

        // Insert as Posted -> DOC_INSERT_DRAFT_ONLY
        PersistenceConstraintViolationException draftOnlyEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.CreateDraftAsync(uow, CreateBaseTransfer(seed, "TRF-C3") with { Status = DocumentStatus.Posted }));
        Assert.Equal("DOC_INSERT_DRAFT_ONLY", draftOnlyEx.TriggerCode);

        // Locked FY -> FY_LOCKED
        PersistenceConstraintViolationException lockedEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.CreateDraftAsync(uow, CreateBaseTransfer(seed, "TRF-C4") with
            {
                FinancialYearId = seed.LockedFyId,
                TransferDate = new DateOnly(2025, 5, 1)
            }));
        Assert.Equal("FY_LOCKED", lockedEx.TriggerCode);

        // Out-of-range date -> FY_DATE_RANGE
        PersistenceConstraintViolationException rangeEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.CreateDraftAsync(uow, CreateBaseTransfer(seed, "TRF-C5") with { TransferDate = new DateOnly(2028, 1, 1) }));
        Assert.Equal("FY_DATE_RANGE", rangeEx.TriggerCode);

        // Duplicate (fy, transfer_number) -> Unique
        long id = await repo.CreateDraftAsync(uow, CreateBaseTransfer(seed, "TRF-DUP"));
        PersistenceConstraintViolationException dupEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.CreateDraftAsync(uow, CreateBaseTransfer(seed, "TRF-DUP")));
        Assert.Equal(ConstraintViolationKind.Unique, dupEx.ViolationKind);

        // Draft -> Reversed -> DOC_INVALID_TRANSITION
        PersistenceConstraintViolationException transEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.MarkReversedOrCancelledAsync(uow, id, DocumentStatus.Reversed, BaseTimestamp.AddHours(1)));
        Assert.Equal("DOC_INVALID_TRANSITION", transEx.TriggerCode);

        // Invalid targetStatus & missing IDs
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => repo.MarkReversedOrCancelledAsync(uow, id, DocumentStatus.Posted, BaseTimestamp));
        Assert.False(await repo.UpdateDraftAsync(uow, CreateBaseTransfer(seed, "M") with { TransferId = 0L }));
        Assert.False(await repo.DeleteDraftAsync(uow, 999_999L));
        Assert.False(await repo.MarkPostedAsync(uow, 999_999L, BaseTimestamp, BaseTimestamp));
        Assert.False(await repo.MarkReversedOrCancelledAsync(uow, 999_999L, DocumentStatus.Cancelled, BaseTimestamp));

        await uow.RollbackAsync();
    }

    // T-P93C1-21 (DEC-P93C1-PO-01, Posting-vs-Persistence Boundary §7.6)
    [Fact]
    public async Task T_P93C1_21_BankTransfer_MarkPostedDoublePostZeroSideEffectsAndImmutability()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        BankTransferRepository repo = new(workspace.UnitOfWorkFactory);

        DateTimeOffset tPost = BaseTimestamp.AddHours(1);
        DateTimeOffset tRev = BaseTimestamp.AddHours(2);
        long revId;
        long cancId;

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            revId = await repo.CreateDraftAsync(uow, CreateBaseTransfer(seed, "TRF-POST-01"));
            cancId = await repo.CreateDraftAsync(uow, CreateBaseTransfer(seed, "TRF-POST-02"));

            Assert.True(await repo.MarkPostedAsync(uow, revId, tPost, tPost));
            Assert.True(await repo.MarkPostedAsync(uow, cancId, tPost, tPost));

            // DEC-P93C1-PO-01: Double posting throws InvalidOperationException
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => repo.MarkPostedAsync(uow, revId, tPost.AddMinutes(5), tPost.AddMinutes(5)));

            // Posted edit & delete rejected (DOC_IMMUTABLE)
            BankTransferRecord postedRec = (await repo.GetByIdAsync(uow, revId))!;
            PersistenceConstraintViolationException editEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.UpdateDraftAsync(uow, postedRec with { Notes = "Tamper", UpdatedAtUtc = tRev }));
            Assert.Equal("DOC_IMMUTABLE", editEx.TriggerCode);

            PersistenceConstraintViolationException delEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.DeleteDraftAsync(uow, revId));
            Assert.Equal("DOC_IMMUTABLE", delEx.TriggerCode);

            // Posted -> Reversed / Cancelled preserve posted_at and freeze permanently
            Assert.True(await repo.MarkReversedOrCancelledAsync(uow, revId, DocumentStatus.Reversed, tRev));
            Assert.True(await repo.MarkReversedOrCancelledAsync(uow, cancId, DocumentStatus.Cancelled, tRev));

            PersistenceConstraintViolationException frozenEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.MarkPostedAsync(uow, revId, tRev.AddMinutes(5), tRev.AddMinutes(5)));
            Assert.Equal("DOC_IMMUTABLE", frozenEx.TriggerCode);

            await uow.CommitAsync();
        }

        BankTransferRecord? loaded = await repo.GetByIdAsync(CompanyIdA, revId);
        Assert.NotNull(loaded);
        Assert.Equal(DocumentStatus.Reversed, loaded.Status);
        Assert.Equal(tPost, loaded.PostedAtUtc);

        await AssertZeroPostingSideEffectRowsAsync(workspace, CompanyIdA);
    }

    // T-P93C1-22
    [Fact]
    public async Task T_P93C1_22_StockAdjustment_HeaderAndSignedQuantityLinesCrudAndCascadeDelete()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        StockAdjustmentRepository repo = new(workspace.UnitOfWorkFactory);

        long adjId;
        long otherAdjId;
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            adjId = await repo.CreateDraftAsync(uow, CreateBaseAdjustment(seed, "ADJ-2026-0001"));
            otherAdjId = await repo.CreateDraftAsync(uow, CreateBaseAdjustment(seed, "ADJ-2026-0002"));

            Assert.True(await repo.ReplaceDraftLinesAsync(uow, adjId, [
                new StockAdjustmentLineRecord
                {
                    LineNo = 2,
                    ItemId = seed.ItemId,
                    QuantityDelta = Quantity.FromDecimalExact(-3.5m, 1),
                    CostingMethod = StockCostingMethod.Fifo,
                    UnitCost = Money.Zero,
                    TargetStockLotId = null,
                    Notes = "Damaged goods write-off"
                },
                new StockAdjustmentLineRecord
                {
                    LineNo = 1,
                    ItemId = seed.ItemId,
                    QuantityDelta = Quantity.FromDecimalExact(10.25m, 2),
                    CostingMethod = StockCostingMethod.ExplicitUnitCost,
                    UnitCost = Money.FromDecimalExact(125.75m),
                    TargetStockLotId = null,
                    Notes = "Found stock surplus"
                }
            ]));

            // Reject mismatched AdjustmentId ownership upfront
            await Assert.ThrowsAsync<ArgumentException>(() => repo.ReplaceDraftLinesAsync(uow, adjId, [
                new StockAdjustmentLineRecord
                {
                    AdjustmentId = otherAdjId,
                    LineNo = 1,
                    ItemId = seed.ItemId,
                    QuantityDelta = Quantity.FromDecimalExact(1m, 0)
                }
            ]));

            // Mid-replacement failure (quantity_delta == 0) rolls back savepoint cleanly leaving existing 2 lines intact
            PersistenceConstraintViolationException checkEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.ReplaceDraftLinesAsync(uow, adjId, [
                    new StockAdjustmentLineRecord { LineNo = 1, ItemId = seed.ItemId, QuantityDelta = Quantity.FromDecimalExact(1m, 0) },
                    new StockAdjustmentLineRecord { LineNo = 2, ItemId = seed.ItemId, QuantityDelta = Quantity.Zero }
                ]));
            Assert.Equal(ConstraintViolationKind.Check, checkEx.ViolationKind);

            Assert.Equal(2, (await repo.GetAggregateByIdAsync(uow, adjId))!.Lines.Count);
            await uow.CommitAsync();
        }

        StockAdjustmentAggregateRecord? agg = await repo.GetAggregateByIdAsync(CompanyIdA, adjId);
        Assert.NotNull(agg);
        Assert.Equal("ADJ-2026-0001", agg.Header.AdjustmentNumber);
        Assert.Equal("Cycle count variance", agg.Header.Reason);
        Assert.Equal("OP-01", agg.Header.OperatorId);
        Assert.Equal([1, 2], agg.Lines.Select(l => l.LineNo));
        Assert.Equal(Quantity.FromDecimalExact(10.25m, 2), agg.Lines[0].QuantityDelta);
        Assert.Equal(StockCostingMethod.ExplicitUnitCost, agg.Lines[0].CostingMethod);
        Assert.Equal(Money.FromDecimalExact(125.75m), agg.Lines[0].UnitCost);
        Assert.Equal(Quantity.FromDecimalExact(-3.5m, 1), agg.Lines[1].QuantityDelta);
        Assert.Equal(StockCostingMethod.Fifo, agg.Lines[1].CostingMethod);
        Assert.Equal(agg.Header, await repo.GetByNumberAsync(CompanyIdA, seed.FyId, "ADJ-2026-0001"));
        Assert.Equal(2, (await repo.ListByFinancialYearAsync(CompanyIdA, seed.FyId)).Count);

        // UpdateDraftHeaderAsync preserves created_at; DeleteDraftAsync cascades lines
        DateTimeOffset later = BaseTimestamp.AddHours(3);
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            Assert.True(await repo.UpdateDraftHeaderAsync(uow, agg.Header with
            {
                Notes = "Updated adjustment note",
                CreatedAtUtc = later,
                UpdatedAtUtc = later
            }));

            StockAdjustmentRecord? updated = await repo.GetByIdAsync(uow, adjId);
            Assert.NotNull(updated);
            Assert.Equal(BaseTimestamp, updated.CreatedAtUtc);
            Assert.Equal("Updated adjustment note", updated.Notes);

            Assert.True(await repo.DeleteDraftAsync(uow, adjId));
            Assert.Null(await repo.GetByIdAsync(uow, adjId));
            await uow.CommitAsync();
        }

        await using SqliteLockedReadOnlySession ro = await workspace.UnitOfWorkFactory.OpenCompanyReadOnlySessionAsync(CompanyIdA);
        long remainingLines = await ro.Connection.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM stock_adjustment_lines WHERE adjustment_id = @Id;", new { Id = adjId });
        Assert.Equal(0L, remainingLines);
    }

    // T-P93C1-23
    [Fact]
    public async Task T_P93C1_23_StockAdjustment_ConstraintsAndLifecycleTriggers()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        StockAdjustmentRepository repo = new(workspace.UnitOfWorkFactory);

        Assert.Null(await repo.GetByIdAsync(CompanyIdA, 999_999L));
        Assert.Null(await repo.GetAggregateByIdAsync(CompanyIdA, 999_999L));
        Assert.Null(await repo.GetByNumberAsync(CompanyIdA, seed.FyId, "MISSING"));

        await using IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA);
        await uow.BeginImmediateAsync();

        // Blank/whitespace reason -> Check
        PersistenceConstraintViolationException blankReasonEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.CreateDraftAsync(uow, CreateBaseAdjustment(seed, "ADJ-C1") with { Reason = "   " }));
        Assert.Equal(ConstraintViolationKind.Check, blankReasonEx.ViolationKind);

        // Insert as Posted -> DOC_INSERT_DRAFT_ONLY
        PersistenceConstraintViolationException draftOnlyEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.CreateDraftAsync(uow, CreateBaseAdjustment(seed, "ADJ-C2") with { Status = DocumentStatus.Posted }));
        Assert.Equal("DOC_INSERT_DRAFT_ONLY", draftOnlyEx.TriggerCode);

        // Locked FY -> FY_LOCKED
        PersistenceConstraintViolationException lockedEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.CreateDraftAsync(uow, CreateBaseAdjustment(seed, "ADJ-C3") with
            {
                FinancialYearId = seed.LockedFyId,
                AdjustmentDate = new DateOnly(2025, 5, 1)
            }));
        Assert.Equal("FY_LOCKED", lockedEx.TriggerCode);

        // Out-of-range date -> FY_DATE_RANGE
        PersistenceConstraintViolationException rangeEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.CreateDraftAsync(uow, CreateBaseAdjustment(seed, "ADJ-C4") with { AdjustmentDate = new DateOnly(2028, 1, 1) }));
        Assert.Equal("FY_DATE_RANGE", rangeEx.TriggerCode);

        // Duplicate (fy, adjustment_number) -> Unique
        long adjId = await repo.CreateDraftAsync(uow, CreateBaseAdjustment(seed, "ADJ-DUP"));
        PersistenceConstraintViolationException dupNumEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.CreateDraftAsync(uow, CreateBaseAdjustment(seed, "ADJ-DUP")));
        Assert.Equal(ConstraintViolationKind.Unique, dupNumEx.ViolationKind);

        // quantity_delta == 0 -> Check; duplicate (adjustment_id, line_no) -> Unique
        PersistenceConstraintViolationException zeroQtyEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.ReplaceDraftLinesAsync(uow, adjId, [
                new StockAdjustmentLineRecord { LineNo = 1, ItemId = seed.ItemId, QuantityDelta = Quantity.Zero }
            ]));
        Assert.Equal(ConstraintViolationKind.Check, zeroQtyEx.ViolationKind);

        PersistenceConstraintViolationException dupLineEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.ReplaceDraftLinesAsync(uow, adjId, [
                new StockAdjustmentLineRecord { LineNo = 1, ItemId = seed.ItemId, QuantityDelta = Quantity.FromDecimalExact(1m, 0) },
                new StockAdjustmentLineRecord { LineNo = 1, ItemId = seed.ItemId, QuantityDelta = Quantity.FromDecimalExact(2m, 0) }
            ]));
        Assert.Equal(ConstraintViolationKind.Unique, dupLineEx.ViolationKind);

        // Draft -> Reversed -> DOC_INVALID_TRANSITION
        PersistenceConstraintViolationException transEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.MarkReversedOrCancelledAsync(uow, adjId, DocumentStatus.Reversed, BaseTimestamp.AddHours(1)));
        Assert.Equal("DOC_INVALID_TRANSITION", transEx.TriggerCode);

        // Invalid targetStatus & missing IDs
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => repo.MarkReversedOrCancelledAsync(uow, adjId, DocumentStatus.Posted, BaseTimestamp));
        Assert.False(await repo.UpdateDraftHeaderAsync(uow, CreateBaseAdjustment(seed, "M") with { AdjustmentId = 0L }));
        Assert.False(await repo.ReplaceDraftLinesAsync(uow, 999_999L, []));
        Assert.False(await repo.DeleteDraftAsync(uow, 999_999L));
        Assert.False(await repo.MarkPostedAsync(uow, 999_999L, BaseTimestamp, BaseTimestamp));
        Assert.False(await repo.MarkReversedOrCancelledAsync(uow, 999_999L, DocumentStatus.Cancelled, BaseTimestamp));

        await uow.RollbackAsync();
    }

    // T-P93C1-24 (DEC-P93C1-PO-01, DEC-P93C1-PO-03, Posting-vs-Persistence Boundary §7.6)
    [Fact]
    public async Task T_P93C1_24_StockAdjustment_MarkPostedDoublePostZeroSideEffectsAndEmptyReplacementGuard()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        StockAdjustmentRepository repo = new(workspace.UnitOfWorkFactory);

        DateTimeOffset tPost = BaseTimestamp.AddHours(1);
        DateTimeOffset tRev = BaseTimestamp.AddHours(2);
        long postedId;
        long reversedId;
        long cancelledId;

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            postedId = await CreateAdjustmentWithLineAsync(repo, uow, seed, "ADJ-IMM-POST");
            reversedId = await CreateAdjustmentWithLineAsync(repo, uow, seed, "ADJ-IMM-REV");
            cancelledId = await CreateAdjustmentWithLineAsync(repo, uow, seed, "ADJ-IMM-CANC");

            Assert.True(await repo.MarkPostedAsync(uow, postedId, tPost, tPost));
            Assert.True(await repo.MarkPostedAsync(uow, reversedId, tPost, tPost));
            Assert.True(await repo.MarkPostedAsync(uow, cancelledId, tPost, tPost));

            // DEC-P93C1-PO-01: Double posting throws InvalidOperationException
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => repo.MarkPostedAsync(uow, postedId, tPost.AddMinutes(5), tPost.AddMinutes(5)));

            Assert.True(await repo.MarkReversedOrCancelledAsync(uow, reversedId, DocumentStatus.Reversed, tRev));
            Assert.True(await repo.MarkReversedOrCancelledAsync(uow, cancelledId, DocumentStatus.Cancelled, tRev));

            foreach (long immutableId in new[] { postedId, reversedId, cancelledId })
            {
                StockAdjustmentRecord existing = (await repo.GetByIdAsync(uow, immutableId))!;

                // Header edit & delete hit DOC_IMMUTABLE
                PersistenceConstraintViolationException hdrEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                    () => repo.UpdateDraftHeaderAsync(uow, existing with { Reason = "Tampered", UpdatedAtUtc = tRev.AddMinutes(5) }));
                Assert.Equal("DOC_IMMUTABLE", hdrEx.TriggerCode);

                PersistenceConstraintViolationException delEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                    () => repo.DeleteDraftAsync(uow, immutableId));
                Assert.Equal("DOC_IMMUTABLE", delEx.TriggerCode);

                // Non-empty line replacement hits SQLite DOC_IMMUTABLE trigger
                PersistenceConstraintViolationException lineEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                    () => repo.ReplaceDraftLinesAsync(uow, immutableId, [
                        new StockAdjustmentLineRecord { LineNo = 1, ItemId = seed.ItemId, QuantityDelta = Quantity.FromDecimalExact(5m, 0) }
                    ]));
                Assert.Equal("DOC_IMMUTABLE", lineEx.TriggerCode);

                // DEC-P93C1-PO-03: Empty replacement list on Posted, Reversed, or Cancelled MUST throw InvalidOperationException
                await Assert.ThrowsAsync<InvalidOperationException>(() => repo.ReplaceDraftLinesAsync(uow, immutableId, []));
            }

            await uow.CommitAsync();
        }

        StockAdjustmentRecord? revLoaded = await repo.GetByIdAsync(CompanyIdA, reversedId);
        Assert.NotNull(revLoaded);
        Assert.Equal(DocumentStatus.Reversed, revLoaded.Status);
        Assert.Equal(tPost, revLoaded.PostedAtUtc);

        foreach (long immutableId in new[] { postedId, reversedId, cancelledId })
        {
            Assert.Single((await repo.GetAggregateByIdAsync(CompanyIdA, immutableId))!.Lines);
        }

        await AssertZeroPostingSideEffectRowsAsync(workspace, CompanyIdA);
    }

    // T-P93C1-25
    [Fact]
    public async Task T_P93C1_25_CrossCutting_TransactionOwnershipAcrossAllFourRepositories()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        VoucherRepository voucherRepo = new(workspace.UnitOfWorkFactory);
        PaymentRepository paymentRepo = new(workspace.UnitOfWorkFactory);
        BankTransferRepository transferRepo = new(workspace.UnitOfWorkFactory);
        StockAdjustmentRepository adjRepo = new(workspace.UnitOfWorkFactory);

        // Reject Company UoW without active BEGIN IMMEDIATE transaction
        await using (IUnitOfWork noTxUow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => voucherRepo.CreateDraftAsync(noTxUow, CreateBaseVoucher(seed, "V-NOTX")));
            await Assert.ThrowsAsync<InvalidOperationException>(() => paymentRepo.CreateDraftAsync(noTxUow, CreateBasePayment(seed, "P-NOTX")));
            await Assert.ThrowsAsync<InvalidOperationException>(() => transferRepo.CreateDraftAsync(noTxUow, CreateBaseTransfer(seed, "T-NOTX")));
            await Assert.ThrowsAsync<InvalidOperationException>(() => adjRepo.CreateDraftAsync(noTxUow, CreateBaseAdjustment(seed, "A-NOTX")));
        }

        // Reject Registry UoW even with active transaction
        await using (IUnitOfWork regUow = await workspace.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync())
        {
            await regUow.BeginImmediateAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => voucherRepo.CreateDraftAsync(regUow, CreateBaseVoucher(seed, "V-REG")));
            await Assert.ThrowsAsync<InvalidOperationException>(() => paymentRepo.CreateDraftAsync(regUow, CreateBasePayment(seed, "P-REG")));
            await Assert.ThrowsAsync<InvalidOperationException>(() => transferRepo.CreateDraftAsync(regUow, CreateBaseTransfer(seed, "T-REG")));
            await Assert.ThrowsAsync<InvalidOperationException>(() => adjRepo.CreateDraftAsync(regUow, CreateBaseAdjustment(seed, "A-REG")));
            await regUow.RollbackAsync();
        }

        // Rollback leaves zero rows persisted across all 4 repositories
        await using (IUnitOfWork rbUow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await rbUow.BeginImmediateAsync();
            await voucherRepo.CreateDraftAsync(rbUow, CreateBaseVoucher(seed, "V-RB"));
            await paymentRepo.CreateDraftAsync(rbUow, CreateBasePayment(seed, "P-RB"));
            await transferRepo.CreateDraftAsync(rbUow, CreateBaseTransfer(seed, "T-RB"));
            await adjRepo.CreateDraftAsync(rbUow, CreateBaseAdjustment(seed, "A-RB"));
            await rbUow.RollbackAsync();
        }

        Assert.Empty(await voucherRepo.ListByFinancialYearAsync(CompanyIdA, seed.FyId));
        Assert.Empty(await paymentRepo.ListByPartyAsync(CompanyIdA, seed.CustomerId));
        Assert.Empty(await transferRepo.ListByFinancialYearAsync(CompanyIdA, seed.FyId));
        Assert.Empty(await adjRepo.ListByFinancialYearAsync(CompanyIdA, seed.FyId));
    }

    // T-P93C1-26 (CMP-001)
    [Fact]
    public async Task T_P93C1_26_CrossCutting_CompanyIsolationAcrossAllFourRepositories()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA, CompanyIdB);
        SeedIds seedA = await SeedMasterDataAsync(workspace, CompanyIdA);
        SeedIds seedB = await SeedMasterDataAsync(workspace, CompanyIdB);

        VoucherRepository voucherRepo = new(workspace.UnitOfWorkFactory);
        PaymentRepository paymentRepo = new(workspace.UnitOfWorkFactory);
        BankTransferRepository transferRepo = new(workspace.UnitOfWorkFactory);
        StockAdjustmentRepository adjRepo = new(workspace.UnitOfWorkFactory);

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            await voucherRepo.CreateDraftAsync(uow, CreateBaseVoucher(seedA, "ISO-V-1"));
            await paymentRepo.CreateDraftAsync(uow, CreateBasePayment(seedA, "ISO-P-1"));
            await transferRepo.CreateDraftAsync(uow, CreateBaseTransfer(seedA, "ISO-T-1"));
            await adjRepo.CreateDraftAsync(uow, CreateBaseAdjustment(seedA, "ISO-A-1"));
            await uow.CommitAsync();
        }

        Assert.Single(await voucherRepo.ListByFinancialYearAsync(CompanyIdA, seedA.FyId));
        Assert.Single(await paymentRepo.ListByPartyAsync(CompanyIdA, seedA.CustomerId));
        Assert.Single(await transferRepo.ListByFinancialYearAsync(CompanyIdA, seedA.FyId));
        Assert.Single(await adjRepo.ListByFinancialYearAsync(CompanyIdA, seedA.FyId));

        Assert.Empty(await voucherRepo.ListByFinancialYearAsync(CompanyIdB, seedB.FyId));
        Assert.Empty(await paymentRepo.ListByPartyAsync(CompanyIdB, seedB.CustomerId));
        Assert.Empty(await transferRepo.ListByFinancialYearAsync(CompanyIdB, seedB.FyId));
        Assert.Empty(await adjRepo.ListByFinancialYearAsync(CompanyIdB, seedB.FyId));
    }

    // T-P93C1-27
    [Fact]
    public async Task T_P93C1_27_CrossCutting_StandaloneLockedReadOnlyCoordinationWithWorkspaceLock()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);

        VoucherRepository voucherRepo = new(workspace.UnitOfWorkFactory);
        PaymentRepository paymentRepo = new(workspace.UnitOfWorkFactory);
        BankTransferRepository transferRepo = new(workspace.UnitOfWorkFactory);
        StockAdjustmentRepository adjRepo = new(workspace.UnitOfWorkFactory);

        await using (IWorkspaceLockHandle exclusiveLock = await workspace.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.True(exclusiveLock.IsHeld);

            using CancellationTokenSource cts1 = new(TimeSpan.FromMilliseconds(150));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => voucherRepo.ListByFinancialYearAsync(CompanyIdA, seed.FyId, cancellationToken: cts1.Token));

            using CancellationTokenSource cts2 = new(TimeSpan.FromMilliseconds(150));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => paymentRepo.ListByPartyAsync(CompanyIdA, seed.CustomerId, cancellationToken: cts2.Token));

            using CancellationTokenSource cts3 = new(TimeSpan.FromMilliseconds(150));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => transferRepo.ListByFinancialYearAsync(CompanyIdA, seed.FyId, cancellationToken: cts3.Token));

            using CancellationTokenSource cts4 = new(TimeSpan.FromMilliseconds(150));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => adjRepo.ListByFinancialYearAsync(CompanyIdA, seed.FyId, cancellationToken: cts4.Token));
        }

        // Immediately succeeds once exclusive lock is released
        Assert.Empty(await voucherRepo.ListByFinancialYearAsync(CompanyIdA, seed.FyId));
        Assert.Empty(await paymentRepo.ListByPartyAsync(CompanyIdA, seed.CustomerId));
        Assert.Empty(await transferRepo.ListByFinancialYearAsync(CompanyIdA, seed.FyId));
        Assert.Empty(await adjRepo.ListByFinancialYearAsync(CompanyIdA, seed.FyId));
    }

    // T-P93C1-28
    [Fact]
    public async Task T_P93C1_28_CrossCutting_ConcurrentMultiTaskWriteSerializationAcrossAllFourRepositories()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);

        VoucherRepository voucherRepo = new(workspace.UnitOfWorkFactory);
        PaymentRepository paymentRepo = new(workspace.UnitOfWorkFactory);
        BankTransferRepository transferRepo = new(workspace.UnitOfWorkFactory);
        StockAdjustmentRepository adjRepo = new(workspace.UnitOfWorkFactory);

        const int workersPerRepository = 4;
        List<Task> tasks = [];

        for (int i = 0; i < workersPerRepository; i++)
        {
            int idx = i;
            tasks.Add(Task.Run(async () =>
            {
                await using IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA);
                await uow.BeginImmediateAsync();
                await voucherRepo.CreateDraftAsync(uow, CreateBaseVoucher(seed, $"CONC-V-{idx}"));
                await uow.CommitAsync();
            }));

            tasks.Add(Task.Run(async () =>
            {
                await using IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA);
                await uow.BeginImmediateAsync();
                await paymentRepo.CreateDraftAsync(uow, CreateBasePayment(seed, $"CONC-P-{idx}"));
                await uow.CommitAsync();
            }));

            tasks.Add(Task.Run(async () =>
            {
                await using IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA);
                await uow.BeginImmediateAsync();
                await transferRepo.CreateDraftAsync(uow, CreateBaseTransfer(seed, $"CONC-T-{idx}"));
                await uow.CommitAsync();
            }));

            tasks.Add(Task.Run(async () =>
            {
                await using IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA);
                await uow.BeginImmediateAsync();
                await adjRepo.CreateDraftAsync(uow, CreateBaseAdjustment(seed, $"CONC-A-{idx}"));
                await uow.CommitAsync();
            }));
        }

        await Task.WhenAll(tasks);

        Assert.Equal(workersPerRepository, (await voucherRepo.ListByFinancialYearAsync(CompanyIdA, seed.FyId)).Count);
        Assert.Equal(workersPerRepository, (await paymentRepo.ListByPartyAsync(CompanyIdA, seed.CustomerId)).Count);
        Assert.Equal(workersPerRepository, (await transferRepo.ListByFinancialYearAsync(CompanyIdA, seed.FyId)).Count);
        Assert.Equal(workersPerRepository, (await adjRepo.ListByFinancialYearAsync(CompanyIdA, seed.FyId)).Count);
    }

    private static VoucherHeaderRecord CreateBaseVoucher(SeedIds seed, string number) => new()
    {
        FinancialYearId = seed.FyId,
        VoucherType = VoucherType.Sale,
        VoucherNumber = number,
        VoucherDate = DefaultDocDate,
        PartyId = seed.CustomerId,
        PartyNameSnapshot = "Acme Retail",
        PlaceOfSupplyCode = "27",
        GrandTotal = Money.FromDecimalExact(500m),
        NetPartyAmount = Money.FromDecimalExact(500m),
        CachedBalance = Money.FromDecimalExact(500m),
        CreatedAtUtc = BaseTimestamp,
        UpdatedAtUtc = BaseTimestamp
    };

    private static PaymentRecord CreateBasePayment(SeedIds seed, string number) => new()
    {
        FinancialYearId = seed.FyId,
        PaymentType = PaymentType.Receipt,
        PaymentNumber = number,
        PaymentDate = DefaultDocDate,
        PartyId = seed.CustomerId,
        AccountId = seed.CashAccountId,
        PaymentMode = PaymentMode.Cash,
        Amount = Money.FromDecimalExact(250m),
        CachedUnallocated = Money.FromDecimalExact(250m),
        CreatedAtUtc = BaseTimestamp,
        UpdatedAtUtc = BaseTimestamp
    };

    private static BankTransferRecord CreateBaseTransfer(SeedIds seed, string number) => new()
    {
        FinancialYearId = seed.FyId,
        TransferNumber = number,
        TransferDate = DefaultDocDate,
        FromAccountId = seed.CashAccountId,
        ToAccountId = seed.BankAccountId,
        Amount = Money.FromDecimalExact(1000m),
        CreatedAtUtc = BaseTimestamp,
        UpdatedAtUtc = BaseTimestamp
    };

    private static StockAdjustmentRecord CreateBaseAdjustment(SeedIds seed, string number) => new()
    {
        FinancialYearId = seed.FyId,
        AdjustmentNumber = number,
        AdjustmentDate = DefaultDocDate,
        Reason = "Cycle count variance",
        OperatorId = "OP-01",
        CreatedAtUtc = BaseTimestamp,
        UpdatedAtUtc = BaseTimestamp
    };

    private static async Task<long> CreateAdjustmentWithLineAsync(
        StockAdjustmentRepository repo,
        IUnitOfWork uow,
        SeedIds seed,
        string number)
    {
        long id = await repo.CreateDraftAsync(uow, CreateBaseAdjustment(seed, number));
        await repo.ReplaceDraftLinesAsync(uow, id, [
            new StockAdjustmentLineRecord
            {
                LineNo = 1,
                ItemId = seed.ItemId,
                QuantityDelta = Quantity.FromDecimalExact(5m, 0),
                CostingMethod = StockCostingMethod.ExplicitUnitCost,
                UnitCost = Money.FromDecimalExact(100m)
            }
        ]);
        return id;
    }

    private static async Task AssertZeroPostingSideEffectRowsAsync(TestCompanyWorkspace workspace, string companyId)
    {
        await using SqliteLockedReadOnlySession ro = await workspace.UnitOfWorkFactory.OpenCompanyReadOnlySessionAsync(companyId);
        string[] sideEffectTables =
        [
            "journal_entries",
            "journal_lines",
            "stock_movements",
            "stock_lots",
            "stock_lot_allocations",
            "withholding_events",
            "audit_logs"
        ];
        foreach (string table in sideEffectTables)
        {
            long count = await ro.Connection.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {table};");
            Assert.Equal(0L, count);
        }
    }

    private static async Task<SeedIds> SeedMasterDataAsync(TestCompanyWorkspace workspace, string companyId)
    {
        FinancialYearRepository fyRepo = new(workspace.UnitOfWorkFactory);
        AccountRepository accountRepo = new(workspace.UnitOfWorkFactory);
        PartyRepository partyRepo = new(workspace.UnitOfWorkFactory);
        UnitRepository unitRepo = new(workspace.UnitOfWorkFactory);
        ItemRepository itemRepo = new(workspace.UnitOfWorkFactory);

        await using IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(companyId);
        await uow.BeginImmediateAsync();

        long lockedFyId = await fyRepo.CreateAsync(uow, new FinancialYearRecord
        {
            Label = "FY 2025-26",
            StartDate = new DateOnly(2025, 4, 1),
            EndDate = new DateOnly(2026, 3, 31),
            Status = FinancialYearStatus.Locked,
            LockDate = new DateOnly(2026, 3, 31),
            IsDefault = false,
            CreatedAtUtc = BaseTimestamp,
            UpdatedAtUtc = BaseTimestamp
        });

        long fyId = await fyRepo.CreateAsync(uow, new FinancialYearRecord
        {
            Label = "FY 2026-27",
            StartDate = FyStart,
            EndDate = FyEnd,
            Status = FinancialYearStatus.Open,
            IsDefault = true,
            CreatedAtUtc = BaseTimestamp,
            UpdatedAtUtc = BaseTimestamp
        });

        long cashAccountId = await accountRepo.CreateAsync(uow, new AccountRecord
        {
            AccountCode = "1010",
            AccountName = "Cash in Hand",
            AccountClass = AccountClass.Asset,
            AccountSubType = "Cash",
            NormalSide = AccountNormalSide.Debit,
            CreatedAtUtc = BaseTimestamp,
            UpdatedAtUtc = BaseTimestamp
        });

        long bankAccountId = await accountRepo.CreateAsync(uow, new AccountRecord
        {
            AccountCode = "1020",
            AccountName = "HDFC Current Account",
            AccountClass = AccountClass.Asset,
            AccountSubType = "Bank",
            NormalSide = AccountNormalSide.Debit,
            CreatedAtUtc = BaseTimestamp,
            UpdatedAtUtc = BaseTimestamp
        });

        long customerId = await partyRepo.CreateAsync(uow, new PartyRecord
        {
            PartyCode = "CUST-01",
            PartyName = "Acme Retail",
            PartyRole = PartyRole.Customer,
            StateName = "Maharashtra",
            StateCode = "27",
            CreatedAtUtc = BaseTimestamp,
            UpdatedAtUtc = BaseTimestamp
        });

        long unitId = await unitRepo.CreateAsync(uow, new UnitRecord
        {
            UnitCode = "PCS",
            UnitName = "Pieces",
            GstUqc = "PCS",
            DecimalPlaces = 0
        });

        long itemId = await itemRepo.CreateAsync(uow, new ItemRecord
        {
            Sku = "SKU-ADJ-01",
            ItemName = "Warehouse Bolt",
            ItemType = ItemType.Goods,
            BaseUnitId = unitId,
            SalePrice = Money.FromDecimalExact(100m),
            CreatedAtUtc = BaseTimestamp,
            UpdatedAtUtc = BaseTimestamp
        });

        await uow.CommitAsync();
        return new SeedIds(fyId, lockedFyId, cashAccountId, bankAccountId, customerId, itemId);
    }

    private sealed record SeedIds(
        long FyId,
        long LockedFyId,
        long CashAccountId,
        long BankAccountId,
        long CustomerId,
        long ItemId);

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
                "LedgerDesk_P93c1_BS_" + Guid.NewGuid().ToString("N"));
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

