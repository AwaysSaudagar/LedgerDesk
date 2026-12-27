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
/// Live SQLite integration tests for <see cref="StockLedgerRepository"/> and <see cref="JournalEntryRepository"/>
/// covering scenarios <c>T-P93C2-04</c> through <c>T-P93C2-20</c>, <c>T-P93C2-31</c>, and <c>T-P93C2-32</c>
/// (<c>DEC-P93C-01..05</c>, <c>DEC-P93C2-PO-01..03</c>, <c>DEC-P93C2-TD-01</c>, <c>DB-02</c>).
/// </summary>
public sealed class StockLedgerAndJournalRepositoriesTests
{
    private const string CompanyIdA = "6fa85f64-5717-4562-b3fc-2c963f66afa6";
    private const string CompanyIdB = "7fa85f64-5717-4562-b3fc-2c963f66afa7";

    private static readonly DateOnly FyStart = new(2026, 4, 1);
    private static readonly DateOnly FyEnd = new(2027, 3, 31);
    private static readonly DateOnly DefaultDate = new(2026, 4, 15);
    private static readonly DateTimeOffset BaseTimestamp = new(2026, 4, 15, 10, 0, 0, TimeSpan.Zero);

    // T-P93C2-04
    [Fact]
    public async Task T_P93C2_04_StockLedger_AppendMovementAndCreateLotRoundTrip()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        StockLedgerRepository repo = new(workspace.UnitOfWorkFactory);

        long openMoveId;
        long purchaseMoveId;
        long saleMoveId;
        long openLotId;
        long purchaseLotId;

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            // Insert out of chronological order to verify deterministic (movement_date ASC, movement_id ASC) sorting.
            purchaseMoveId = await repo.AppendMovementAsync(uow, new StockMovementRecord
            {
                FinancialYearId = seed.FyId,
                ItemId = seed.ItemId,
                MovementDate = new DateOnly(2026, 4, 12),
                MovementType = StockMovementType.Purchase,
                SourceType = StockMovementSourceType.Voucher,
                SourceId = 101L,
                SourceLineId = 501L,
                QuantityDelta = Quantity.FromDecimalExact(25.5m, 1),
                UnitCost = Money.FromDecimalExact(120.25m),
                TotalCost = Money.FromDecimalExact(3066.375m),
                IsReversed = false,
                Notes = "Purchase voucher inbound",
                CreatedAtUtc = BaseTimestamp
            });

            openMoveId = await repo.AppendMovementAsync(uow, new StockMovementRecord
            {
                FinancialYearId = seed.FyId,
                ItemId = seed.ItemId,
                MovementDate = new DateOnly(2026, 4, 1),
                MovementType = StockMovementType.Opening,
                SourceType = StockMovementSourceType.ItemOpening,
                SourceId = seed.ItemId,
                SourceLineId = null,
                QuantityDelta = Quantity.FromDecimalExact(10m, 0),
                UnitCost = Money.FromDecimalExact(100m),
                TotalCost = Money.FromDecimalExact(1000m),
                IsReversed = false,
                Notes = "Opening stock lot",
                CreatedAtUtc = BaseTimestamp
            });

            saleMoveId = await repo.AppendMovementAsync(uow, new StockMovementRecord
            {
                FinancialYearId = seed.FyId,
                ItemId = seed.ItemId,
                MovementDate = new DateOnly(2026, 4, 15),
                MovementType = StockMovementType.Sale,
                SourceType = StockMovementSourceType.Voucher,
                SourceId = 202L,
                SourceLineId = 602L,
                QuantityDelta = Quantity.FromDecimalExact(-5m, 0),
                UnitCost = Money.FromDecimalExact(100m),
                TotalCost = Money.FromDecimalExact(-500m),
                IsReversed = false,
                Notes = "Outbound sale with negative signed total cost",
                CreatedAtUtc = BaseTimestamp
            });

            openLotId = await repo.CreateLotAsync(uow, new StockLotRecord
            {
                ItemId = seed.ItemId,
                SourceMovementId = openMoveId,
                OriginalQuantity = Quantity.FromDecimalExact(10m, 0),
                RemainingQuantity = Quantity.FromDecimalExact(10m, 0),
                UnitCost = Money.FromDecimalExact(100m),
                ReceivedAt = new DateOnly(2026, 4, 1),
                CreatedAtUtc = BaseTimestamp
            });

            purchaseLotId = await repo.CreateLotAsync(uow, new StockLotRecord
            {
                ItemId = seed.ItemId,
                SourceMovementId = purchaseMoveId,
                OriginalQuantity = Quantity.FromDecimalExact(25.5m, 1),
                RemainingQuantity = Quantity.FromDecimalExact(25.5m, 1),
                UnitCost = Money.FromDecimalExact(120.25m),
                ReceivedAt = new DateOnly(2026, 4, 12),
                CreatedAtUtc = BaseTimestamp
            });

            // Verify in-transaction UoW reads match before commit.
            StockMovementRecord? inTxMove = await repo.GetMovementByIdAsync(uow, purchaseMoveId);
            Assert.NotNull(inTxMove);
            Assert.Equal(StockMovementSourceType.Voucher, inTxMove.SourceType);
            Assert.Equal(501L, inTxMove.SourceLineId);

            StockLotRecord? inTxLot = await repo.GetLotBySourceMovementAsync(uow, purchaseMoveId);
            Assert.NotNull(inTxLot);
            Assert.Equal(purchaseLotId, inTxLot.StockLotId);

            IReadOnlyList<StockMovementRecord> inTxList = await repo.ListMovementsByItemAsync(uow, seed.ItemId);
            Assert.Equal([openMoveId, purchaseMoveId, saleMoveId], inTxList.Select(m => m.MovementId));

            await uow.CommitAsync();
        }

        // Verify full 14-column movement & 8-column lot round-trip via standalone read-only session.
        StockMovementRecord? roPurchase = await repo.GetMovementByIdAsync(CompanyIdA, purchaseMoveId);
        Assert.NotNull(roPurchase);
        Assert.Equal(purchaseMoveId, roPurchase.MovementId);
        Assert.Equal(seed.FyId, roPurchase.FinancialYearId);
        Assert.Equal(seed.ItemId, roPurchase.ItemId);
        Assert.Equal(new DateOnly(2026, 4, 12), roPurchase.MovementDate);
        Assert.Equal(StockMovementType.Purchase, roPurchase.MovementType);
        Assert.Equal(StockMovementSourceType.Voucher, roPurchase.SourceType);
        Assert.Equal(101L, roPurchase.SourceId);
        Assert.Equal(501L, roPurchase.SourceLineId);
        Assert.Equal(Quantity.FromDecimalExact(25.5m, 1), roPurchase.QuantityDelta);
        Assert.Equal(Money.FromDecimalExact(120.25m), roPurchase.UnitCost);
        Assert.Equal(Money.FromDecimalExact(3066.375m), roPurchase.TotalCost);
        Assert.False(roPurchase.IsReversed);
        Assert.Equal("Purchase voucher inbound", roPurchase.Notes);
        Assert.Equal(BaseTimestamp, roPurchase.CreatedAtUtc);

        StockMovementRecord? roSale = await repo.GetMovementByIdAsync(CompanyIdA, saleMoveId);
        Assert.NotNull(roSale);
        Assert.Equal(Quantity.FromDecimalExact(-5m, 0), roSale.QuantityDelta);
        Assert.Equal(Money.FromDecimalExact(-500m), roSale.TotalCost);

        StockLotRecord? roLot = await repo.GetLotByIdAsync(CompanyIdA, openLotId);
        Assert.NotNull(roLot);
        Assert.Equal(openLotId, roLot.StockLotId);
        Assert.Equal(seed.ItemId, roLot.ItemId);
        Assert.Equal(openMoveId, roLot.SourceMovementId);
        Assert.Equal(Quantity.FromDecimalExact(10m, 0), roLot.OriginalQuantity);
        Assert.Equal(Quantity.FromDecimalExact(10m, 0), roLot.RemainingQuantity);
        Assert.Equal(Money.FromDecimalExact(100m), roLot.UnitCost);
        Assert.Equal(new DateOnly(2026, 4, 1), roLot.ReceivedAt);
        Assert.Equal(BaseTimestamp, roLot.CreatedAtUtc);
        Assert.Equal(roLot, await repo.GetLotBySourceMovementAsync(CompanyIdA, openMoveId));

        IReadOnlyList<StockMovementRecord> ranged = await repo.ListMovementsByItemAsync(
            CompanyIdA,
            seed.ItemId,
            fromDate: new DateOnly(2026, 4, 10),
            toDate: new DateOnly(2026, 4, 13));
        StockMovementRecord onlyRanged = Assert.Single(ranged);
        Assert.Equal(purchaseMoveId, onlyRanged.MovementId);
    }

    // T-P93C2-05
    [Fact]
    public async Task T_P93C2_05_StockLedger_FifoLotOrderingAndFutureDatedLotIsolation()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        StockLedgerRepository repo = new(workspace.UnitOfWorkFactory);

        long depletedLotId;
        long lotSameDateFirstId;
        long lotSameDateSecondId;
        long futureLotId;

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            (_, depletedLotId) = await SeedInboundLotAsync(repo, uow, seed.FyId, seed.ItemId, new DateOnly(2026, 4, 5), 10m, 100m, 1L);
            (_, futureLotId) = await SeedInboundLotAsync(repo, uow, seed.FyId, seed.ItemId, new DateOnly(2026, 4, 20), 25m, 130m, 2L);
            (_, lotSameDateFirstId) = await SeedInboundLotAsync(repo, uow, seed.FyId, seed.ItemId, new DateOnly(2026, 4, 10), 15m, 110m, 3L);
            (_, lotSameDateSecondId) = await SeedInboundLotAsync(repo, uow, seed.FyId, seed.ItemId, new DateOnly(2026, 4, 10), 20m, 115m, 4L);

            // Fully deplete earliest lot so remaining_quantity_scaled = 0.
            long saleMoveId = await repo.AppendMovementAsync(uow, CreateOutboundMovement(seed.FyId, seed.ItemId, new DateOnly(2026, 4, 6), -10m, 100m, -1000m, 10L));
            await repo.AppendLotAllocationAndReconcileLotAsync(
                uow,
                new StockLotAllocationRecord
                {
                    StockLotId = depletedLotId,
                    MovementId = saleMoveId,
                    AllocationKind = StockAllocationKind.Consumption,
                    Quantity = Quantity.FromDecimalExact(10m, 0),
                    UnitCost = Money.FromDecimalExact(100m),
                    TotalCost = Money.FromDecimalExact(1000m),
                    CreatedAtUtc = BaseTimestamp
                },
                expectedNewRemainingQuantity: Quantity.Zero);

            // In-transaction FIFO read with future-dated cutoff (DEC-M226-01).
            IReadOnlyList<StockLotRecord> inTxFiltered = await repo.ListOpenLotsFifoAsync(
                uow,
                seed.ItemId,
                receivedOnOrBefore: new DateOnly(2026, 4, 15));
            Assert.Equal([lotSameDateFirstId, lotSameDateSecondId], inTxFiltered.Select(l => l.StockLotId));

            await uow.CommitAsync();
        }

        IReadOnlyList<StockLotRecord> allOpen = await repo.ListOpenLotsFifoAsync(CompanyIdA, seed.ItemId);
        Assert.Equal([lotSameDateFirstId, lotSameDateSecondId, futureLotId], allOpen.Select(l => l.StockLotId));
        Assert.DoesNotContain(allOpen, l => l.StockLotId == depletedLotId);

        IReadOnlyList<StockLotRecord> cutoffOpen = await repo.ListOpenLotsFifoAsync(
            CompanyIdA,
            seed.ItemId,
            receivedOnOrBefore: new DateOnly(2026, 4, 15));
        Assert.Equal([lotSameDateFirstId, lotSameDateSecondId], cutoffOpen.Select(l => l.StockLotId));
    }

    // T-P93C2-06
    [Fact]
    public async Task T_P93C2_06_StockLedger_Db02ConsumptionAndReconciliationFlow()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        StockLedgerRepository repo = new(workspace.UnitOfWorkFactory);

        Assert.Null(await repo.GetLatestActiveAllocationDateAsync(CompanyIdA, seed.ItemId));

        long lotAId;
        long lotBId;
        long saleMoveId;
        long allocAId;
        long allocBId;
        DateOnly saleDate = new(2026, 4, 16);

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            (_, lotAId) = await SeedInboundLotAsync(repo, uow, seed.FyId, seed.ItemId, new DateOnly(2026, 4, 5), 10m, 100m, 1L);
            (_, lotBId) = await SeedInboundLotAsync(repo, uow, seed.FyId, seed.ItemId, new DateOnly(2026, 4, 10), 20m, 120m, 2L);

            saleMoveId = await repo.AppendMovementAsync(uow, CreateOutboundMovement(seed.FyId, seed.ItemId, saleDate, -15m, 106.6667m, -1600m, 20L));

            allocAId = await repo.AppendLotAllocationAndReconcileLotAsync(
                uow,
                new StockLotAllocationRecord
                {
                    StockLotId = lotAId,
                    MovementId = saleMoveId,
                    AllocationKind = StockAllocationKind.Consumption,
                    Quantity = Quantity.FromDecimalExact(10m, 0),
                    UnitCost = Money.FromDecimalExact(100m),
                    TotalCost = Money.FromDecimalExact(1000m),
                    CreatedAtUtc = BaseTimestamp
                },
                expectedNewRemainingQuantity: Quantity.Zero);

            allocBId = await repo.AppendLotAllocationAndReconcileLotAsync(
                uow,
                new StockLotAllocationRecord
                {
                    StockLotId = lotBId,
                    MovementId = saleMoveId,
                    AllocationKind = StockAllocationKind.Consumption,
                    Quantity = Quantity.FromDecimalExact(5m, 0),
                    UnitCost = Money.FromDecimalExact(120m),
                    TotalCost = Money.FromDecimalExact(600m),
                    CreatedAtUtc = BaseTimestamp
                },
                expectedNewRemainingQuantity: Quantity.FromDecimalExact(15m, 0));

            Assert.Equal(saleDate, await repo.GetLatestActiveAllocationDateAsync(uow, seed.ItemId));
            Assert.Equal([allocAId, allocBId], (await repo.ListAllocationsByMovementAsync(uow, saleMoveId)).Select(a => a.LotAllocationId));
            Assert.Single(await repo.ListAllocationsByLotAsync(uow, lotBId));

            await uow.CommitAsync();
        }

        Assert.Equal(Quantity.Zero, (await repo.GetLotByIdAsync(CompanyIdA, lotAId))!.RemainingQuantity);
        Assert.Equal(Quantity.FromDecimalExact(15m, 0), (await repo.GetLotByIdAsync(CompanyIdA, lotBId))!.RemainingQuantity);

        IReadOnlyList<StockLotAllocationRecord> byMove = await repo.ListAllocationsByMovementAsync(CompanyIdA, saleMoveId);
        Assert.Equal([allocAId, allocBId], byMove.Select(a => a.LotAllocationId));
        Assert.Equal(StockAllocationKind.Consumption, byMove[0].AllocationKind);
        Assert.Equal(Money.FromDecimalExact(1000m), byMove[0].TotalCost);
        Assert.Equal(Money.FromDecimalExact(600m), byMove[1].TotalCost);
        Assert.Null(byMove[0].ReferenceAllocationId);

        StockLotAllocationRecord onlyLotBAlloc = Assert.Single(await repo.ListAllocationsByLotAsync(CompanyIdA, lotBId));
        Assert.Equal(allocBId, onlyLotBAlloc.LotAllocationId);
        Assert.Equal(saleDate, await repo.GetLatestActiveAllocationDateAsync(CompanyIdA, seed.ItemId));
        Assert.Null(await repo.GetLatestActiveAllocationDateAsync(CompanyIdA, seed.SecondItemId));
    }

    // T-P93C2-07
    [Fact]
    public async Task T_P93C2_07_StockLedger_SalesReturnRestorePurchaseReturnReverseAndCumulativeCap()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        StockLedgerRepository repo = new(workspace.UnitOfWorkFactory);

        long lotId;
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            (_, lotId) = await SeedInboundLotAsync(repo, uow, seed.FyId, seed.ItemId, new DateOnly(2026, 4, 5), 12m, 100m, 1L);

            long saleMoveId = await repo.AppendMovementAsync(uow, CreateOutboundMovement(seed.FyId, seed.ItemId, new DateOnly(2026, 4, 10), -6m, 100m, -600m, 2L));
            long consumeAllocId = await repo.AppendLotAllocationAndReconcileLotAsync(
                uow,
                new StockLotAllocationRecord
                {
                    StockLotId = lotId,
                    MovementId = saleMoveId,
                    AllocationKind = StockAllocationKind.Consumption,
                    Quantity = Quantity.FromDecimalExact(6m, 0),
                    UnitCost = Money.FromDecimalExact(100m),
                    TotalCost = Money.FromDecimalExact(600m),
                    CreatedAtUtc = BaseTimestamp
                },
                expectedNewRemainingQuantity: Quantity.FromDecimalExact(6m, 0));

            // Second sale consumes 3 more (remaining: 6 -> 3) so subsequent return test stays below original=12
            // and isolates STOCK_RETURN_EXCEEDS_CONSUMED without hitting STOCK_OVER_RESTORATION first.
            long sale2MoveId = await repo.AppendMovementAsync(uow, CreateOutboundMovement(seed.FyId, seed.ItemId, new DateOnly(2026, 4, 11), -3m, 100m, -300m, 21L));
            await repo.AppendLotAllocationAndReconcileLotAsync(
                uow,
                new StockLotAllocationRecord
                {
                    StockLotId = lotId,
                    MovementId = sale2MoveId,
                    AllocationKind = StockAllocationKind.Consumption,
                    Quantity = Quantity.FromDecimalExact(3m, 0),
                    UnitCost = Money.FromDecimalExact(100m),
                    TotalCost = Money.FromDecimalExact(300m),
                    CreatedAtUtc = BaseTimestamp
                },
                expectedNewRemainingQuantity: Quantity.FromDecimalExact(3m, 0));

            // Linked SalesReturnRestore of 4 (remaining: 3 -> 7).
            long salesReturnMoveId = await repo.AppendMovementAsync(uow, new StockMovementRecord
            {
                FinancialYearId = seed.FyId,
                ItemId = seed.ItemId,
                MovementDate = new DateOnly(2026, 4, 12),
                MovementType = StockMovementType.SalesReturn,
                SourceType = StockMovementSourceType.Voucher,
                SourceId = 3L,
                QuantityDelta = Quantity.FromDecimalExact(4m, 0),
                UnitCost = Money.FromDecimalExact(100m),
                TotalCost = Money.FromDecimalExact(400m),
                CreatedAtUtc = BaseTimestamp
            });

            // Reject invalid reference (null reference_allocation_id).
            PersistenceConstraintViolationException invalidRefEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.AppendLotAllocationAndReconcileLotAsync(
                    uow,
                    new StockLotAllocationRecord
                    {
                        StockLotId = lotId,
                        MovementId = salesReturnMoveId,
                        AllocationKind = StockAllocationKind.SalesReturnRestore,
                        Quantity = Quantity.FromDecimalExact(4m, 0),
                        UnitCost = Money.FromDecimalExact(100m),
                        TotalCost = Money.FromDecimalExact(400m),
                        ReferenceAllocationId = null,
                        CreatedAtUtc = BaseTimestamp
                    },
                    expectedNewRemainingQuantity: Quantity.FromDecimalExact(7m, 0)));
            Assert.Equal("STOCK_RETURN_INVALID_REF", invalidRefEx.TriggerCode);

            long srRestoreAllocId = await repo.AppendLotAllocationAndReconcileLotAsync(
                uow,
                new StockLotAllocationRecord
                {
                    StockLotId = lotId,
                    MovementId = salesReturnMoveId,
                    AllocationKind = StockAllocationKind.SalesReturnRestore,
                    Quantity = Quantity.FromDecimalExact(4m, 0),
                    UnitCost = Money.FromDecimalExact(100m),
                    TotalCost = Money.FromDecimalExact(400m),
                    ReferenceAllocationId = consumeAllocId,
                    CreatedAtUtc = BaseTimestamp
                },
                expectedNewRemainingQuantity: Quantity.FromDecimalExact(7m, 0));

            // Cumulative return cap: returning 3 more stays <= original (7+3=10 <= 12) but 4+3=7 > 6 consumed -> STOCK_RETURN_EXCEEDS_CONSUMED.
            PersistenceConstraintViolationException exceedsEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.AppendLotAllocationAndReconcileLotAsync(
                    uow,
                    new StockLotAllocationRecord
                    {
                        StockLotId = lotId,
                        MovementId = salesReturnMoveId,
                        AllocationKind = StockAllocationKind.SalesReturnRestore,
                        Quantity = Quantity.FromDecimalExact(3m, 0),
                        UnitCost = Money.FromDecimalExact(100m),
                        TotalCost = Money.FromDecimalExact(300m),
                        ReferenceAllocationId = consumeAllocId,
                        CreatedAtUtc = BaseTimestamp
                    },
                    expectedNewRemainingQuantity: Quantity.FromDecimalExact(10m, 0)));
            Assert.Equal("STOCK_RETURN_EXCEEDS_CONSUMED", exceedsEx.TriggerCode);
            Assert.Equal(Quantity.FromDecimalExact(7m, 0), (await repo.GetLotByIdAsync(uow, lotId))!.RemainingQuantity);

            // Reverse the SalesReturnRestore via ReversalConsume (remaining: 7 -> 3), freeing cumulative return headroom.
            long revConsumeMoveId = await repo.AppendMovementAsync(uow, new StockMovementRecord
            {
                FinancialYearId = seed.FyId,
                ItemId = seed.ItemId,
                MovementDate = new DateOnly(2026, 4, 13),
                MovementType = StockMovementType.Reversal,
                SourceType = StockMovementSourceType.Reversal,
                SourceId = 4L,
                QuantityDelta = Quantity.FromDecimalExact(-4m, 0),
                UnitCost = Money.FromDecimalExact(100m),
                TotalCost = Money.FromDecimalExact(-400m),
                CreatedAtUtc = BaseTimestamp
            });

            await repo.AppendLotAllocationAndReconcileLotAsync(
                uow,
                new StockLotAllocationRecord
                {
                    StockLotId = lotId,
                    MovementId = revConsumeMoveId,
                    AllocationKind = StockAllocationKind.ReversalConsume,
                    Quantity = Quantity.FromDecimalExact(4m, 0),
                    UnitCost = Money.FromDecimalExact(100m),
                    TotalCost = Money.FromDecimalExact(400m),
                    ReferenceAllocationId = srRestoreAllocId,
                    CreatedAtUtc = BaseTimestamp
                },
                expectedNewRemainingQuantity: Quantity.FromDecimalExact(3m, 0));

            // Now returning 5 against original 6 consumed succeeds (remaining: 3 -> 8).
            await repo.AppendLotAllocationAndReconcileLotAsync(
                uow,
                new StockLotAllocationRecord
                {
                    StockLotId = lotId,
                    MovementId = salesReturnMoveId,
                    AllocationKind = StockAllocationKind.SalesReturnRestore,
                    Quantity = Quantity.FromDecimalExact(5m, 0),
                    UnitCost = Money.FromDecimalExact(100m),
                    TotalCost = Money.FromDecimalExact(500m),
                    ReferenceAllocationId = consumeAllocId,
                    CreatedAtUtc = BaseTimestamp
                },
                expectedNewRemainingQuantity: Quantity.FromDecimalExact(8m, 0));

            // PurchaseReturnReverse of 4 (remaining: 8 -> 4) and ReversalRestore of 2 (remaining: 4 -> 6).
            long prMoveId = await repo.AppendMovementAsync(uow, new StockMovementRecord
            {
                FinancialYearId = seed.FyId,
                ItemId = seed.ItemId,
                MovementDate = new DateOnly(2026, 4, 14),
                MovementType = StockMovementType.PurchaseReturn,
                SourceType = StockMovementSourceType.Voucher,
                SourceId = 5L,
                QuantityDelta = Quantity.FromDecimalExact(-4m, 0),
                UnitCost = Money.FromDecimalExact(100m),
                TotalCost = Money.FromDecimalExact(-400m),
                CreatedAtUtc = BaseTimestamp
            });
            long prAllocId = await repo.AppendLotAllocationAndReconcileLotAsync(
                uow,
                new StockLotAllocationRecord
                {
                    StockLotId = lotId,
                    MovementId = prMoveId,
                    AllocationKind = StockAllocationKind.PurchaseReturnReverse,
                    Quantity = Quantity.FromDecimalExact(4m, 0),
                    UnitCost = Money.FromDecimalExact(100m),
                    TotalCost = Money.FromDecimalExact(400m),
                    CreatedAtUtc = BaseTimestamp
                },
                expectedNewRemainingQuantity: Quantity.FromDecimalExact(4m, 0));

            long revRestoreMoveId = await repo.AppendMovementAsync(uow, new StockMovementRecord
            {
                FinancialYearId = seed.FyId,
                ItemId = seed.ItemId,
                MovementDate = new DateOnly(2026, 4, 15),
                MovementType = StockMovementType.Reversal,
                SourceType = StockMovementSourceType.Reversal,
                SourceId = 6L,
                QuantityDelta = Quantity.FromDecimalExact(2m, 0),
                UnitCost = Money.FromDecimalExact(100m),
                TotalCost = Money.FromDecimalExact(200m),
                CreatedAtUtc = BaseTimestamp
            });
            await repo.AppendLotAllocationAndReconcileLotAsync(
                uow,
                new StockLotAllocationRecord
                {
                    StockLotId = lotId,
                    MovementId = revRestoreMoveId,
                    AllocationKind = StockAllocationKind.ReversalRestore,
                    Quantity = Quantity.FromDecimalExact(2m, 0),
                    UnitCost = Money.FromDecimalExact(100m),
                    TotalCost = Money.FromDecimalExact(200m),
                    ReferenceAllocationId = prAllocId,
                    CreatedAtUtc = BaseTimestamp
                },
                expectedNewRemainingQuantity: Quantity.FromDecimalExact(6m, 0));

            // Over-consumption (7 > 6 remaining) -> STOCK_OVER_CONSUMPTION.
            PersistenceConstraintViolationException overConsumeEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.AppendLotAllocationAndReconcileLotAsync(
                    uow,
                    new StockLotAllocationRecord
                    {
                        StockLotId = lotId,
                        MovementId = saleMoveId,
                        AllocationKind = StockAllocationKind.Consumption,
                        Quantity = Quantity.FromDecimalExact(7m, 0),
                        UnitCost = Money.FromDecimalExact(100m),
                        TotalCost = Money.FromDecimalExact(700m),
                        CreatedAtUtc = BaseTimestamp
                    },
                    expectedNewRemainingQuantity: Quantity.Zero));
            Assert.Equal("STOCK_OVER_CONSUMPTION", overConsumeEx.TriggerCode);

            // Over-restoration (6 + 7 = 13 > 12 original) -> STOCK_OVER_RESTORATION.
            PersistenceConstraintViolationException overRestoreEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.AppendLotAllocationAndReconcileLotAsync(
                    uow,
                    new StockLotAllocationRecord
                    {
                        StockLotId = lotId,
                        MovementId = revRestoreMoveId,
                        AllocationKind = StockAllocationKind.ReversalRestore,
                        Quantity = Quantity.FromDecimalExact(7m, 0),
                        UnitCost = Money.FromDecimalExact(100m),
                        TotalCost = Money.FromDecimalExact(700m),
                        CreatedAtUtc = BaseTimestamp
                    },
                    expectedNewRemainingQuantity: Quantity.FromDecimalExact(12m, 0)));
            Assert.Equal("STOCK_OVER_RESTORATION", overRestoreEx.TriggerCode);

            await uow.CommitAsync();
        }

        Assert.Equal(Quantity.FromDecimalExact(6m, 0), (await repo.GetLotByIdAsync(CompanyIdA, lotId))!.RemainingQuantity);
        Assert.Equal(7, (await repo.ListAllocationsByLotAsync(CompanyIdA, lotId)).Count);
    }

    // T-P93C2-08
    [Fact]
    public async Task T_P93C2_08_StockLedger_AllocationMismatchSavepointAtomicityAndItemCostGuards()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        StockLedgerRepository repo = new(workspace.UnitOfWorkFactory);

        long lotId;
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            long inboundMoveId = await repo.AppendMovementAsync(uow, new StockMovementRecord
            {
                FinancialYearId = seed.FyId,
                ItemId = seed.ItemId,
                MovementDate = DefaultDate,
                MovementType = StockMovementType.Purchase,
                SourceType = StockMovementSourceType.Voucher,
                SourceId = 1L,
                QuantityDelta = Quantity.FromDecimalExact(10m, 0),
                UnitCost = Money.FromDecimalExact(100m),
                TotalCost = Money.FromDecimalExact(1000m),
                CreatedAtUtc = BaseTimestamp
            });

            // STOCK_LOT_INIT_MISMATCH (remaining != original on creation).
            PersistenceConstraintViolationException initMismatch = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.CreateLotAsync(uow, new StockLotRecord
                {
                    ItemId = seed.ItemId,
                    SourceMovementId = inboundMoveId,
                    OriginalQuantity = Quantity.FromDecimalExact(10m, 0),
                    RemainingQuantity = Quantity.FromDecimalExact(9m, 0),
                    UnitCost = Money.FromDecimalExact(100m),
                    ReceivedAt = DefaultDate,
                    CreatedAtUtc = BaseTimestamp
                }));
            Assert.Equal("STOCK_LOT_INIT_MISMATCH", initMismatch.TriggerCode);

            // STOCK_LOT_INVALID_SOURCE (outbound Sale movement cannot create a lot).
            long outboundMoveId = await repo.AppendMovementAsync(uow, CreateOutboundMovement(seed.FyId, seed.ItemId, DefaultDate, -3m, 100m, -300m, 2L));
            PersistenceConstraintViolationException invalidSource = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.CreateLotAsync(uow, new StockLotRecord
                {
                    ItemId = seed.ItemId,
                    SourceMovementId = outboundMoveId,
                    OriginalQuantity = Quantity.FromDecimalExact(3m, 0),
                    RemainingQuantity = Quantity.FromDecimalExact(3m, 0),
                    UnitCost = Money.FromDecimalExact(100m),
                    ReceivedAt = DefaultDate,
                    CreatedAtUtc = BaseTimestamp
                }));
            Assert.Equal("STOCK_LOT_INVALID_SOURCE", invalidSource.TriggerCode);

            lotId = await repo.CreateLotAsync(uow, new StockLotRecord
            {
                ItemId = seed.ItemId,
                SourceMovementId = inboundMoveId,
                OriginalQuantity = Quantity.FromDecimalExact(10m, 0),
                RemainingQuantity = Quantity.FromDecimalExact(10m, 0),
                UnitCost = Money.FromDecimalExact(100m),
                ReceivedAt = DefaultDate,
                CreatedAtUtc = BaseTimestamp
            });

            // STOCK_ALLOC_ITEM_MISMATCH (item 2 movement against item 1 lot).
            long otherItemMoveId = await repo.AppendMovementAsync(uow, CreateOutboundMovement(seed.FyId, seed.SecondItemId, DefaultDate, -2m, 100m, -200m, 3L));
            PersistenceConstraintViolationException itemMismatch = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.AppendLotAllocationAndReconcileLotAsync(
                    uow,
                    new StockLotAllocationRecord
                    {
                        StockLotId = lotId,
                        MovementId = otherItemMoveId,
                        AllocationKind = StockAllocationKind.Consumption,
                        Quantity = Quantity.FromDecimalExact(2m, 0),
                        UnitCost = Money.FromDecimalExact(100m),
                        TotalCost = Money.FromDecimalExact(200m),
                        CreatedAtUtc = BaseTimestamp
                    },
                    expectedNewRemainingQuantity: Quantity.FromDecimalExact(8m, 0)));
            Assert.Equal("STOCK_ALLOC_ITEM_MISMATCH", itemMismatch.TriggerCode);

            // STOCK_ALLOC_COST_MISMATCH (unit cost 105 != lot unit cost 100).
            PersistenceConstraintViolationException costMismatch = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.AppendLotAllocationAndReconcileLotAsync(
                    uow,
                    new StockLotAllocationRecord
                    {
                        StockLotId = lotId,
                        MovementId = outboundMoveId,
                        AllocationKind = StockAllocationKind.Consumption,
                        Quantity = Quantity.FromDecimalExact(3m, 0),
                        UnitCost = Money.FromDecimalExact(105m),
                        TotalCost = Money.FromDecimalExact(315m),
                        CreatedAtUtc = BaseTimestamp
                    },
                    expectedNewRemainingQuantity: Quantity.FromDecimalExact(7m, 0)));
            Assert.Equal("STOCK_ALLOC_COST_MISMATCH", costMismatch.TriggerCode);

            // STOCK_LOT_ALLOCATION_MISMATCH: step 1 insert succeeds, step 2 update fails -> savepoint rolls back step 1!
            PersistenceConstraintViolationException allocMismatch = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.AppendLotAllocationAndReconcileLotAsync(
                    uow,
                    new StockLotAllocationRecord
                    {
                        StockLotId = lotId,
                        MovementId = outboundMoveId,
                        AllocationKind = StockAllocationKind.Consumption,
                        Quantity = Quantity.FromDecimalExact(3m, 0),
                        UnitCost = Money.FromDecimalExact(100m),
                        TotalCost = Money.FromDecimalExact(300m),
                        CreatedAtUtc = BaseTimestamp
                    },
                    expectedNewRemainingQuantity: Quantity.FromDecimalExact(8m, 0)));
            Assert.Equal("STOCK_LOT_ALLOCATION_MISMATCH", allocMismatch.TriggerCode);

            Assert.Empty(await repo.ListAllocationsByLotAsync(uow, lotId));
            Assert.Equal(Quantity.FromDecimalExact(10m, 0), (await repo.GetLotByIdAsync(uow, lotId))!.RemainingQuantity);

            await uow.CommitAsync();
        }

        Assert.Empty(await repo.ListAllocationsByLotAsync(CompanyIdA, lotId));
    }

    // T-P93C2-09
    [Fact]
    public async Task T_P93C2_09_StockLedger_CrossFyCarryoverLotConsumptionAndFyLocks()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        FinancialYearRepository fyRepo = new(workspace.UnitOfWorkFactory);
        StockLedgerRepository repo = new(workspace.UnitOfWorkFactory);

        long priorFyId;
        long priorInboundMoveId;
        long carryoverLotId;

        // Seed an open FY 2024-25, create carryover lot, then lock FY 2024-25.
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            priorFyId = await fyRepo.CreateAsync(uow, new FinancialYearRecord
            {
                Label = "FY 2024-25",
                StartDate = new DateOnly(2024, 4, 1),
                EndDate = new DateOnly(2025, 3, 31),
                Status = FinancialYearStatus.Open,
                IsDefault = false,
                CreatedAtUtc = BaseTimestamp,
                UpdatedAtUtc = BaseTimestamp
            });

            (priorInboundMoveId, carryoverLotId) = await SeedInboundLotAsync(
                repo,
                uow,
                priorFyId,
                seed.ItemId,
                new DateOnly(2025, 3, 20),
                10m,
                95m,
                1L);

            Assert.True(await fyRepo.SetStatusAsync(
                uow,
                priorFyId,
                FinancialYearStatus.Locked,
                new DateOnly(2025, 3, 31),
                BaseTimestamp));

            await uow.CommitAsync();
        }

        // Cross-FY carryover consumption from locked FY 2024-25 lot inside open FY 2026-27 MUST succeed.
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            long fy2SaleMoveId = await repo.AppendMovementAsync(
                uow,
                CreateOutboundMovement(seed.FyId, seed.ItemId, new DateOnly(2026, 4, 18), -4m, 95m, -380m, 2L));

            await repo.AppendLotAllocationAndReconcileLotAsync(
                uow,
                new StockLotAllocationRecord
                {
                    StockLotId = carryoverLotId,
                    MovementId = fy2SaleMoveId,
                    AllocationKind = StockAllocationKind.Consumption,
                    Quantity = Quantity.FromDecimalExact(4m, 0),
                    UnitCost = Money.FromDecimalExact(95m),
                    TotalCost = Money.FromDecimalExact(380m),
                    CreatedAtUtc = BaseTimestamp
                },
                expectedNewRemainingQuantity: Quantity.FromDecimalExact(6m, 0));

            // Locked FY rejects new movement, movement reversal, and allocation referencing a locked-FY movement.
            PersistenceConstraintViolationException lockedInsert = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.AppendMovementAsync(uow, CreateOutboundMovement(priorFyId, seed.ItemId, new DateOnly(2025, 3, 25), -1m, 95m, -95m, 3L)));
            Assert.Equal("FY_LOCKED", lockedInsert.TriggerCode);

            PersistenceConstraintViolationException lockedRev = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.MarkMovementReversedAsync(uow, priorInboundMoveId));
            Assert.Equal("FY_LOCKED", lockedRev.TriggerCode);

            PersistenceConstraintViolationException lockedAlloc = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.AppendLotAllocationAndReconcileLotAsync(
                    uow,
                    new StockLotAllocationRecord
                    {
                        StockLotId = carryoverLotId,
                        MovementId = priorInboundMoveId,
                        AllocationKind = StockAllocationKind.Consumption,
                        Quantity = Quantity.FromDecimalExact(1m, 0),
                        UnitCost = Money.FromDecimalExact(95m),
                        TotalCost = Money.FromDecimalExact(95m),
                        CreatedAtUtc = BaseTimestamp
                    },
                    expectedNewRemainingQuantity: Quantity.FromDecimalExact(5m, 0)));
            Assert.Equal("FY_LOCKED", lockedAlloc.TriggerCode);

            // Out-of-range movement_date in open FY -> FY_DATE_RANGE.
            PersistenceConstraintViolationException dateRange = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.AppendMovementAsync(uow, CreateOutboundMovement(seed.FyId, seed.ItemId, new DateOnly(2027, 4, 1), -1m, 95m, -95m, 4L)));
            Assert.Equal("FY_DATE_RANGE", dateRange.TriggerCode);

            await uow.CommitAsync();
        }

        Assert.Equal(Quantity.FromDecimalExact(6m, 0), (await repo.GetLotByIdAsync(CompanyIdA, carryoverLotId))!.RemainingQuantity);
    }

    // T-P93C2-10
    [Fact]
    public async Task T_P93C2_10_StockLedger_MovementReversalImmutabilityAndZeroDeleteProtection()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        StockLedgerRepository repo = new(workspace.UnitOfWorkFactory);

        long inboundMoveId;
        long lotId;
        long saleMoveId;
        long allocId;

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            // AppendMovementAsync must reject IsReversed = true upfront.
            await Assert.ThrowsAsync<ArgumentException>(() => repo.AppendMovementAsync(uow, new StockMovementRecord
            {
                FinancialYearId = seed.FyId,
                ItemId = seed.ItemId,
                MovementDate = DefaultDate,
                MovementType = StockMovementType.Purchase,
                SourceType = StockMovementSourceType.Voucher,
                SourceId = 99L,
                QuantityDelta = Quantity.FromDecimalExact(5m, 0),
                UnitCost = Money.FromDecimalExact(100m),
                TotalCost = Money.FromDecimalExact(500m),
                IsReversed = true,
                CreatedAtUtc = BaseTimestamp
            }));

            // Undefined enum casts throw ArgumentOutOfRangeException.
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repo.AppendMovementAsync(uow, new StockMovementRecord
            {
                FinancialYearId = seed.FyId,
                ItemId = seed.ItemId,
                MovementDate = DefaultDate,
                MovementType = (StockMovementType)999,
                SourceType = StockMovementSourceType.Voucher,
                SourceId = 99L,
                QuantityDelta = Quantity.FromDecimalExact(5m, 0),
                CreatedAtUtc = BaseTimestamp
            }));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repo.AppendMovementAsync(uow, new StockMovementRecord
            {
                FinancialYearId = seed.FyId,
                ItemId = seed.ItemId,
                MovementDate = DefaultDate,
                MovementType = StockMovementType.Purchase,
                SourceType = (StockMovementSourceType)999,
                SourceId = 99L,
                QuantityDelta = Quantity.FromDecimalExact(5m, 0),
                CreatedAtUtc = BaseTimestamp
            }));

            (inboundMoveId, lotId) = await SeedInboundLotAsync(repo, uow, seed.FyId, seed.ItemId, new DateOnly(2026, 4, 10), 10m, 100m, 1L);
            saleMoveId = await repo.AppendMovementAsync(uow, CreateOutboundMovement(seed.FyId, seed.ItemId, new DateOnly(2026, 4, 15), -3m, 100m, -300m, 2L));
            allocId = await repo.AppendLotAllocationAndReconcileLotAsync(
                uow,
                new StockLotAllocationRecord
                {
                    StockLotId = lotId,
                    MovementId = saleMoveId,
                    AllocationKind = StockAllocationKind.Consumption,
                    Quantity = Quantity.FromDecimalExact(3m, 0),
                    UnitCost = Money.FromDecimalExact(100m),
                    TotalCost = Money.FromDecimalExact(300m),
                    CreatedAtUtc = BaseTimestamp
                },
                expectedNewRemainingQuantity: Quantity.FromDecimalExact(7m, 0));

            Assert.Equal(new DateOnly(2026, 4, 15), await repo.GetLatestActiveAllocationDateAsync(uow, seed.ItemId));

            // One-way is_reversed: 0 -> 1 updates GetLatestActiveAllocationDateAsync & includeReversed filter.
            Assert.True(await repo.MarkMovementReversedAsync(uow, saleMoveId));
            Assert.Null(await repo.GetLatestActiveAllocationDateAsync(uow, seed.ItemId));
            Assert.Single(await repo.ListMovementsByItemAsync(uow, seed.ItemId, includeReversed: false));
            Assert.Equal(2, (await repo.ListMovementsByItemAsync(uow, seed.ItemId, includeReversed: true)).Count);

            // Repeat MarkMovementReversedAsync hits STOCK_IMMUTABLE.
            PersistenceConstraintViolationException repeatRev = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.MarkMovementReversedAsync(uow, saleMoveId));
            Assert.Equal("STOCK_IMMUTABLE", repeatRev.TriggerCode);

            // Missing IDs return false/null.
            Assert.False(await repo.MarkMovementReversedAsync(uow, 0L));
            Assert.False(await repo.MarkMovementReversedAsync(uow, -5L));
            Assert.False(await repo.MarkMovementReversedAsync(uow, 999_999L));

            // Direct SQL DELETE/UPDATE guards verify zero-delete & append-only immutability.
            ISqliteTransactionContext ctx = SqliteTransactionContextAccessor.GetRequiredContext(uow);
            SqliteException delMove = await Assert.ThrowsAsync<SqliteException>(() =>
                ctx.Connection.ExecuteAsync("DELETE FROM stock_movements WHERE movement_id = @Id;", new { Id = inboundMoveId }, ctx.Transaction));
            Assert.Contains("STOCK_IMMUTABLE", delMove.Message, StringComparison.Ordinal);

            SqliteException delLot = await Assert.ThrowsAsync<SqliteException>(() =>
                ctx.Connection.ExecuteAsync("DELETE FROM stock_lots WHERE stock_lot_id = @Id;", new { Id = lotId }, ctx.Transaction));
            Assert.Contains("STOCK_IMMUTABLE", delLot.Message, StringComparison.Ordinal);

            SqliteException updLotIdentity = await Assert.ThrowsAsync<SqliteException>(() =>
                ctx.Connection.ExecuteAsync("UPDATE stock_lots SET unit_cost_money_scaled = 2000000 WHERE stock_lot_id = @Id;", new { Id = lotId }, ctx.Transaction));
            Assert.Contains("STOCK_LOT_IMMUTABLE", updLotIdentity.Message, StringComparison.Ordinal);

            SqliteException updAlloc = await Assert.ThrowsAsync<SqliteException>(() =>
                ctx.Connection.ExecuteAsync("UPDATE stock_lot_allocations SET quantity_scaled = 10000 WHERE lot_allocation_id = @Id;", new { Id = allocId }, ctx.Transaction));
            Assert.Contains("STOCK_IMMUTABLE", updAlloc.Message, StringComparison.Ordinal);

            SqliteException delAlloc = await Assert.ThrowsAsync<SqliteException>(() =>
                ctx.Connection.ExecuteAsync("DELETE FROM stock_lot_allocations WHERE lot_allocation_id = @Id;", new { Id = allocId }, ctx.Transaction));
            Assert.Contains("STOCK_IMMUTABLE", delAlloc.Message, StringComparison.Ordinal);

            await uow.CommitAsync();
        }

        Assert.Null(await repo.GetMovementByIdAsync(CompanyIdA, 999_999L));
        Assert.Null(await repo.GetLotByIdAsync(CompanyIdA, 999_999L));
        Assert.Null(await repo.GetLotBySourceMovementAsync(CompanyIdA, 999_999L));
    }

    // T-P93C2-11
    [Fact]
    public async Task T_P93C2_11_JournalEntry_Full20ColumnDraftCrudAndLineOwnership()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        JournalEntryRepository repo = new(workspace.UnitOfWorkFactory);

        long manualId;
        long voucherJournalId;

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            manualId = await repo.CreateDraftAsync(uow, new JournalEntryRecord
            {
                EntryNumber = "JV-2026-0001",
                FinancialYearId = seed.FyId,
                EntryDate = DefaultDate,
                SourceType = JournalEntrySourceType.ManualJournal,
                SourceId = null,
                PostingAction = JournalPostingAction.Post,
                PostingKey = "MANUAL:JV-2026-0001:POST",
                ReversedEntryId = null,
                Status = JournalStatus.Draft,
                Narration = "Manual draft entry",
                CreatedAtUtc = BaseTimestamp,
                PostedAtUtc = null
            });

            voucherJournalId = await repo.CreateDraftAsync(uow, new JournalEntryRecord
            {
                EntryNumber = "JV-2026-0002",
                FinancialYearId = seed.FyId,
                EntryDate = new DateOnly(2026, 4, 16),
                SourceType = JournalEntrySourceType.Voucher,
                SourceId = 400L,
                PostingAction = JournalPostingAction.Post,
                PostingKey = "VOUCHER:400:POST",
                ReversedEntryId = manualId,
                Status = JournalStatus.Draft,
                Narration = "Voucher journal draft",
                CreatedAtUtc = BaseTimestamp,
                PostedAtUtc = null
            });

            // ReplaceDraftLinesAsync binds default JournalEntryId = 0 and orders by journal_line_id ASC.
            Assert.True(await repo.ReplaceDraftLinesAsync(uow, voucherJournalId, [
                new JournalLineRecord
                {
                    AccountId = seed.CashAccountId,
                    PartyId = seed.CustomerId,
                    Debit = Money.FromDecimalExact(1500.25m),
                    Credit = Money.Zero,
                    Narration = "Debit Cash"
                },
                new JournalLineRecord
                {
                    AccountId = seed.SalesAccountId,
                    PartyId = null,
                    Debit = Money.Zero,
                    Credit = Money.FromDecimalExact(1500.25m),
                    Narration = "Credit Sales"
                }
            ]));

            // Reject mismatched line ownership before mutating anything.
            await Assert.ThrowsAsync<ArgumentException>(() => repo.ReplaceDraftLinesAsync(uow, voucherJournalId, [
                new JournalLineRecord
                {
                    JournalEntryId = manualId,
                    AccountId = seed.CashAccountId,
                    Debit = Money.FromDecimalExact(100m),
                    Narration = "Wrong parent"
                }
            ]));

            // Mid-replacement CHECK failure rolls back savepoint cleanly, preserving original 2 lines.
            PersistenceConstraintViolationException checkEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.ReplaceDraftLinesAsync(uow, voucherJournalId, [
                    new JournalLineRecord
                    {
                        AccountId = seed.CashAccountId,
                        Debit = Money.FromDecimalExact(100m),
                        Credit = Money.Zero,
                        Narration = "Valid line 1"
                    },
                    new JournalLineRecord
                    {
                        AccountId = seed.SalesAccountId,
                        Debit = Money.FromDecimalExact(50m),
                        Credit = Money.FromDecimalExact(50m),
                        Narration = "Invalid both-sided line"
                    }
                ]));
            Assert.Equal(ConstraintViolationKind.Check, checkEx.ViolationKind);

            // UpdateDraftHeaderAsync updates narration and preserves created_at & posted_at.
            DateTimeOffset later = BaseTimestamp.AddHours(3);
            JournalEntryRecord currentHeader = (await repo.GetByIdAsync(uow, voucherJournalId))!;
            Assert.True(await repo.UpdateDraftHeaderAsync(uow, currentHeader with
            {
                Narration = "Updated voucher journal draft",
                CreatedAtUtc = later,
                PostedAtUtc = later
            }));

            JournalEntryAggregateRecord? inTxAgg = await repo.GetAggregateByIdAsync(uow, voucherJournalId);
            Assert.NotNull(inTxAgg);
            Assert.Equal("Updated voucher journal draft", inTxAgg.Header.Narration);
            Assert.Equal(BaseTimestamp, inTxAgg.Header.CreatedAtUtc);
            Assert.Null(inTxAgg.Header.PostedAtUtc);
            Assert.Equal(2, inTxAgg.Lines.Count);
            Assert.Equal("Debit Cash", inTxAgg.Lines[0].Narration);
            Assert.Equal(voucherJournalId, (await repo.GetByPostingKeyAsync(uow, "VOUCHER:400:POST"))?.JournalEntryId);
            Assert.Equal(voucherJournalId, (await repo.GetBySourceActionAsync(uow, JournalEntrySourceType.Voucher, 400L, JournalPostingAction.Post))?.JournalEntryId);
            Assert.Equal(2, (await repo.ListByFinancialYearAsync(uow, seed.FyId)).Count);

            await uow.CommitAsync();
        }

        // Verify all 20 columns via standalone read-only session.
        JournalEntryAggregateRecord? roAgg = await repo.GetAggregateByIdAsync(CompanyIdA, voucherJournalId);
        Assert.NotNull(roAgg);
        Assert.Equal(voucherJournalId, roAgg.Header.JournalEntryId);
        Assert.Equal("JV-2026-0002", roAgg.Header.EntryNumber);
        Assert.Equal(seed.FyId, roAgg.Header.FinancialYearId);
        Assert.Equal(new DateOnly(2026, 4, 16), roAgg.Header.EntryDate);
        Assert.Equal(JournalEntrySourceType.Voucher, roAgg.Header.SourceType);
        Assert.Equal(400L, roAgg.Header.SourceId);
        Assert.Equal(JournalPostingAction.Post, roAgg.Header.PostingAction);
        Assert.Equal("VOUCHER:400:POST", roAgg.Header.PostingKey);
        Assert.Equal(manualId, roAgg.Header.ReversedEntryId);
        Assert.Equal(JournalStatus.Draft, roAgg.Header.Status);
        Assert.Equal("Updated voucher journal draft", roAgg.Header.Narration);
        Assert.Equal(BaseTimestamp, roAgg.Header.CreatedAtUtc);
        Assert.Null(roAgg.Header.PostedAtUtc);

        Assert.Equal(2, roAgg.Lines.Count);
        Assert.Equal(voucherJournalId, roAgg.Lines[0].JournalEntryId);
        Assert.Equal(seed.CashAccountId, roAgg.Lines[0].AccountId);
        Assert.Equal(seed.CustomerId, roAgg.Lines[0].PartyId);
        Assert.Equal(Money.FromDecimalExact(1500.25m), roAgg.Lines[0].Debit);
        Assert.Equal(Money.Zero, roAgg.Lines[0].Credit);
        Assert.Equal("Debit Cash", roAgg.Lines[0].Narration);
        Assert.Equal(seed.SalesAccountId, roAgg.Lines[1].AccountId);
        Assert.Null(roAgg.Lines[1].PartyId);
        Assert.Equal(Money.Zero, roAgg.Lines[1].Debit);
        Assert.Equal(Money.FromDecimalExact(1500.25m), roAgg.Lines[1].Credit);

        Assert.Equal(roAgg.Header, await repo.GetByIdAsync(CompanyIdA, voucherJournalId));
        Assert.Equal(roAgg.Header, await repo.GetByPostingKeyAsync(CompanyIdA, "VOUCHER:400:POST"));
        Assert.Equal(roAgg.Header, await repo.GetBySourceActionAsync(CompanyIdA, JournalEntrySourceType.Voucher, 400L, JournalPostingAction.Post));
        Assert.Equal([manualId, voucherJournalId], (await repo.ListByFinancialYearAsync(CompanyIdA, seed.FyId)).Select(j => j.JournalEntryId));
        Assert.Single(await repo.ListByFinancialYearAsync(CompanyIdA, seed.FyId, sourceType: JournalEntrySourceType.ManualJournal));
        Assert.Equal(2, (await repo.ListByFinancialYearAsync(CompanyIdA, seed.FyId, status: JournalStatus.Draft)).Count);
    }

    // T-P93C2-12
    [Fact]
    public async Task T_P93C2_12_JournalEntry_DeleteDraftCleansLinesBeforeHeader()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        JournalEntryRepository repo = new(workspace.UnitOfWorkFactory);

        long journalId;
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            journalId = await CreateBalancedDraftJournalAsync(repo, uow, seed, "JV-DEL-01", "KEY:DEL:01", 250m);
            await uow.CommitAsync();
        }

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            Assert.True(await repo.DeleteDraftAsync(uow, journalId));
            Assert.False(await repo.DeleteDraftAsync(uow, journalId));
            await uow.CommitAsync();
        }

        Assert.Null(await repo.GetByIdAsync(CompanyIdA, journalId));
        await using SqliteLockedReadOnlySession ro = await workspace.UnitOfWorkFactory.OpenCompanyReadOnlySessionAsync(CompanyIdA);
        Assert.Equal(0L, await ro.Connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM journal_entries;"));
        Assert.Equal(0L, await ro.Connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM journal_lines;"));
    }

    // T-P93C2-13
    [Fact]
    public async Task T_P93C2_13_JournalEntry_BalancedPostingMinLinesUnbalancedAndDoublePostGuards()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        JournalEntryRepository repo = new(workspace.UnitOfWorkFactory);

        DateTimeOffset postedAt = BaseTimestamp.AddMinutes(30);
        long journalId;

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            // CHECK violations on ManualJournal/source_id coupling.
            PersistenceConstraintViolationException manualWithSource = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.CreateDraftAsync(uow, new JournalEntryRecord
                {
                    EntryNumber = "JV-BAD-01",
                    FinancialYearId = seed.FyId,
                    EntryDate = DefaultDate,
                    SourceType = JournalEntrySourceType.ManualJournal,
                    SourceId = 123L,
                    PostingKey = "KEY:BAD:01",
                    CreatedAtUtc = BaseTimestamp
                }));
            Assert.Equal(ConstraintViolationKind.Check, manualWithSource.ViolationKind);

            PersistenceConstraintViolationException voucherNoSource = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.CreateDraftAsync(uow, new JournalEntryRecord
                {
                    EntryNumber = "JV-BAD-02",
                    FinancialYearId = seed.FyId,
                    EntryDate = DefaultDate,
                    SourceType = JournalEntrySourceType.Voucher,
                    SourceId = null,
                    PostingKey = "KEY:BAD:02",
                    CreatedAtUtc = BaseTimestamp
                }));
            Assert.Equal(ConstraintViolationKind.Check, voucherNoSource.ViolationKind);

            journalId = await repo.CreateDraftAsync(uow, new JournalEntryRecord
            {
                EntryNumber = "JV-POST-01",
                FinancialYearId = seed.FyId,
                EntryDate = DefaultDate,
                SourceType = JournalEntrySourceType.ManualJournal,
                SourceId = null,
                PostingKey = "KEY:POST:01",
                CreatedAtUtc = BaseTimestamp
            });

            // 0 lines -> JRN_MIN_LINES.
            PersistenceConstraintViolationException zeroLines = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.MarkPostedAsync(uow, journalId, postedAt));
            Assert.Equal("JRN_MIN_LINES", zeroLines.TriggerCode);

            // 1 line -> JRN_MIN_LINES.
            await repo.ReplaceDraftLinesAsync(uow, journalId, [
                new JournalLineRecord { AccountId = seed.CashAccountId, Debit = Money.FromDecimalExact(100m) }
            ]);
            PersistenceConstraintViolationException oneLine = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.MarkPostedAsync(uow, journalId, postedAt));
            Assert.Equal("JRN_MIN_LINES", oneLine.TriggerCode);

            // Unbalanced 2 lines -> JRN_UNBALANCED.
            await repo.ReplaceDraftLinesAsync(uow, journalId, [
                new JournalLineRecord { AccountId = seed.CashAccountId, Debit = Money.FromDecimalExact(100m) },
                new JournalLineRecord { AccountId = seed.SalesAccountId, Credit = Money.FromDecimalExact(99.99m) }
            ]);
            PersistenceConstraintViolationException unbalanced = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.MarkPostedAsync(uow, journalId, postedAt));
            Assert.Equal("JRN_UNBALANCED", unbalanced.TriggerCode);

            // Balanced 2 lines -> posts cleanly.
            await repo.ReplaceDraftLinesAsync(uow, journalId, [
                new JournalLineRecord { AccountId = seed.CashAccountId, Debit = Money.FromDecimalExact(100m) },
                new JournalLineRecord { AccountId = seed.SalesAccountId, Credit = Money.FromDecimalExact(100m) }
            ]);
            Assert.True(await repo.MarkPostedAsync(uow, journalId, postedAt));

            // DEC-P93C2-PO-01: Double-post on already-Posted throws InvalidOperationException.
            await Assert.ThrowsAsync<InvalidOperationException>(() => repo.MarkPostedAsync(uow, journalId, postedAt.AddMinutes(1)));

            await uow.CommitAsync();
        }

        JournalEntryRecord? posted = await repo.GetByIdAsync(CompanyIdA, journalId);
        Assert.NotNull(posted);
        Assert.Equal(JournalStatus.Posted, posted.Status);
        Assert.Equal(postedAt, posted.PostedAtUtc);

        // Persistence-only boundary: zero side-effect rows in unrelated tables.
        await using SqliteLockedReadOnlySession ro = await workspace.UnitOfWorkFactory.OpenCompanyReadOnlySessionAsync(CompanyIdA);
        Assert.Equal(0L, await ro.Connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM vouchers;"));
        Assert.Equal(0L, await ro.Connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM stock_movements;"));
        Assert.Equal(0L, await ro.Connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM withholding_events;"));
        Assert.Equal(0L, await ro.Connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM audit_logs;"));
    }

    // T-P93C2-14
    [Fact]
    public async Task T_P93C2_14_JournalEntry_IdempotencyUniquenessAndLineSideConstraints()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        JournalEntryRepository repo = new(workspace.UnitOfWorkFactory);

        await using IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA);
        await uow.BeginImmediateAsync();

        long firstId = await repo.CreateDraftAsync(uow, new JournalEntryRecord
        {
            EntryNumber = "JV-UNIQ-01",
            FinancialYearId = seed.FyId,
            EntryDate = DefaultDate,
            SourceType = JournalEntrySourceType.Voucher,
            SourceId = 700L,
            PostingAction = JournalPostingAction.Post,
            PostingKey = "KEY:UNIQ:01",
            CreatedAtUtc = BaseTimestamp
        });

        // Duplicate posting_key -> Unique.
        PersistenceConstraintViolationException dupKey = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.CreateDraftAsync(uow, new JournalEntryRecord
            {
                EntryNumber = "JV-UNIQ-02",
                FinancialYearId = seed.FyId,
                EntryDate = DefaultDate,
                SourceType = JournalEntrySourceType.ManualJournal,
                SourceId = null,
                PostingKey = "KEY:UNIQ:01",
                CreatedAtUtc = BaseTimestamp
            }));
        Assert.Equal(ConstraintViolationKind.Unique, dupKey.ViolationKind);

        // Duplicate (financial_year_id, entry_number) -> Unique.
        PersistenceConstraintViolationException dupNum = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.CreateDraftAsync(uow, new JournalEntryRecord
            {
                EntryNumber = "JV-UNIQ-01",
                FinancialYearId = seed.FyId,
                EntryDate = DefaultDate,
                SourceType = JournalEntrySourceType.ManualJournal,
                SourceId = null,
                PostingKey = "KEY:UNIQ:02",
                CreatedAtUtc = BaseTimestamp
            }));
        Assert.Equal(ConstraintViolationKind.Unique, dupNum.ViolationKind);

        // Duplicate (source_type, source_id, posting_action) -> Unique.
        PersistenceConstraintViolationException dupSrc = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.CreateDraftAsync(uow, new JournalEntryRecord
            {
                EntryNumber = "JV-UNIQ-03",
                FinancialYearId = seed.FyId,
                EntryDate = DefaultDate,
                SourceType = JournalEntrySourceType.Voucher,
                SourceId = 700L,
                PostingAction = JournalPostingAction.Post,
                PostingKey = "KEY:UNIQ:03",
                CreatedAtUtc = BaseTimestamp
            }));
        Assert.Equal(ConstraintViolationKind.Unique, dupSrc.ViolationKind);

        // Distinct PostingAction.Reverse on same source succeeds.
        long reverseId = await repo.CreateDraftAsync(uow, new JournalEntryRecord
        {
            EntryNumber = "JV-UNIQ-04",
            FinancialYearId = seed.FyId,
            EntryDate = DefaultDate,
            SourceType = JournalEntrySourceType.Voucher,
            SourceId = 700L,
            PostingAction = JournalPostingAction.Reverse,
            PostingKey = "KEY:UNIQ:04",
            ReversedEntryId = firstId,
            CreatedAtUtc = BaseTimestamp
        });
        Assert.True(reverseId > 0L);

        // Line side CHECK: both > 0 or both 0 rejected.
        PersistenceConstraintViolationException bothPositive = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.ReplaceDraftLinesAsync(uow, firstId, [
                new JournalLineRecord { AccountId = seed.CashAccountId, Debit = Money.FromDecimalExact(10m), Credit = Money.FromDecimalExact(10m) }
            ]));
        Assert.Equal(ConstraintViolationKind.Check, bothPositive.ViolationKind);

        PersistenceConstraintViolationException bothZero = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.ReplaceDraftLinesAsync(uow, firstId, [
                new JournalLineRecord { AccountId = seed.CashAccountId, Debit = Money.Zero, Credit = Money.Zero }
            ]));
        Assert.Equal(ConstraintViolationKind.Check, bothZero.ViolationKind);

        // Invalid FK -> ForeignKey.
        PersistenceConstraintViolationException badAccount = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.ReplaceDraftLinesAsync(uow, firstId, [
                new JournalLineRecord { AccountId = 999_999L, Debit = Money.FromDecimalExact(10m) }
            ]));
        Assert.Equal(ConstraintViolationKind.ForeignKey, badAccount.ViolationKind);

        PersistenceConstraintViolationException badParty = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.ReplaceDraftLinesAsync(uow, firstId, [
                new JournalLineRecord { AccountId = seed.CashAccountId, PartyId = 999_999L, Debit = Money.FromDecimalExact(10m) }
            ]));
        Assert.Equal(ConstraintViolationKind.ForeignKey, badParty.ViolationKind);

        // Undefined enum casts -> ArgumentOutOfRangeException.
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repo.CreateDraftAsync(uow, new JournalEntryRecord
        {
            EntryNumber = "JV-ENUM-1",
            FinancialYearId = seed.FyId,
            EntryDate = DefaultDate,
            SourceType = (JournalEntrySourceType)999,
            PostingKey = "KEY:ENUM:1",
            CreatedAtUtc = BaseTimestamp
        }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repo.CreateDraftAsync(uow, new JournalEntryRecord
        {
            EntryNumber = "JV-ENUM-2",
            FinancialYearId = seed.FyId,
            EntryDate = DefaultDate,
            SourceType = JournalEntrySourceType.ManualJournal,
            PostingAction = (JournalPostingAction)999,
            PostingKey = "KEY:ENUM:2",
            CreatedAtUtc = BaseTimestamp
        }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repo.CreateDraftAsync(uow, new JournalEntryRecord
        {
            EntryNumber = "JV-ENUM-3",
            FinancialYearId = seed.FyId,
            EntryDate = DefaultDate,
            SourceType = JournalEntrySourceType.ManualJournal,
            Status = (JournalStatus)999,
            PostingKey = "KEY:ENUM:3",
            CreatedAtUtc = BaseTimestamp
        }));

        await uow.RollbackAsync();
    }

    // T-P93C2-15
    [Fact]
    public async Task T_P93C2_15_JournalEntry_PostedToReversedImmutabilityAndEmptyReplaceGuard()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        JournalEntryRepository repo = new(workspace.UnitOfWorkFactory);

        DateTimeOffset postedAt = BaseTimestamp.AddHours(1);
        long journalId;

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            journalId = await CreateBalancedDraftJournalAsync(repo, uow, seed, "JV-IMM-01", "KEY:IMM:01", 500m);

            // Draft -> Reversed rejected by JRN_INVALID_TRANSITION.
            PersistenceConstraintViolationException draftToRev = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.MarkReversedAsync(uow, journalId));
            Assert.Equal("JRN_INVALID_TRANSITION", draftToRev.TriggerCode);

            Assert.True(await repo.MarkPostedAsync(uow, journalId, postedAt));

            // Verify immutability on Posted entry.
            JournalEntryRecord postedHeader = (await repo.GetByIdAsync(uow, journalId))!;
            PersistenceConstraintViolationException updPosted = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.UpdateDraftHeaderAsync(uow, postedHeader with { Narration = "Tamper" }));
            Assert.Equal("JRN_IMMUTABLE", updPosted.TriggerCode);

            PersistenceConstraintViolationException delPosted = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.DeleteDraftAsync(uow, journalId));
            Assert.Equal("JRN_IMMUTABLE", delPosted.TriggerCode);

            PersistenceConstraintViolationException nonEmptyReplacePosted = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.ReplaceDraftLinesAsync(uow, journalId, [
                    new JournalLineRecord { AccountId = seed.CashAccountId, Debit = Money.FromDecimalExact(500m) }
                ]));
            Assert.Equal("JRN_IMMUTABLE", nonEmptyReplacePosted.TriggerCode);

            // DEC-P93C2-PO-02: Empty replacement list on Posted throws InvalidOperationException & preserves lines.
            await Assert.ThrowsAsync<InvalidOperationException>(() => repo.ReplaceDraftLinesAsync(uow, journalId, []));
            Assert.Equal(2, (await repo.GetAggregateByIdAsync(uow, journalId))!.Lines.Count);

            // Posted -> Reversed succeeds and preserves posted_at.
            Assert.True(await repo.MarkReversedAsync(uow, journalId));
            JournalEntryRecord reversedHeader = (await repo.GetByIdAsync(uow, journalId))!;
            Assert.Equal(JournalStatus.Reversed, reversedHeader.Status);
            Assert.Equal(postedAt, reversedHeader.PostedAtUtc);

            // Verify immutability on Reversed entry.
            PersistenceConstraintViolationException updRev = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.UpdateDraftHeaderAsync(uow, reversedHeader with { Narration = "Tamper2" }));
            Assert.Equal("JRN_IMMUTABLE", updRev.TriggerCode);

            PersistenceConstraintViolationException delRev = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.DeleteDraftAsync(uow, journalId));
            Assert.Equal("JRN_IMMUTABLE", delRev.TriggerCode);

            PersistenceConstraintViolationException nonEmptyReplaceRev = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.ReplaceDraftLinesAsync(uow, journalId, [
                    new JournalLineRecord { AccountId = seed.CashAccountId, Debit = Money.FromDecimalExact(500m) }
                ]));
            Assert.Equal("JRN_IMMUTABLE", nonEmptyReplaceRev.TriggerCode);

            // DEC-P93C2-PO-02: Empty replacement list on Reversed throws InvalidOperationException & preserves lines.
            await Assert.ThrowsAsync<InvalidOperationException>(() => repo.ReplaceDraftLinesAsync(uow, journalId, []));
            Assert.Equal(2, (await repo.GetAggregateByIdAsync(uow, journalId))!.Lines.Count);

            // Repeat MarkReversedAsync & Reversed -> Posted both hit JRN_IMMUTABLE (DEC-P93C2-PO-01).
            PersistenceConstraintViolationException repeatRev = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.MarkReversedAsync(uow, journalId));
            Assert.Equal("JRN_IMMUTABLE", repeatRev.TriggerCode);

            PersistenceConstraintViolationException revToPost = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.MarkPostedAsync(uow, journalId, postedAt.AddHours(2)));
            Assert.Equal("JRN_IMMUTABLE", revToPost.TriggerCode);

            await uow.CommitAsync();
        }

        JournalEntryAggregateRecord? finalAgg = await repo.GetAggregateByIdAsync(CompanyIdA, journalId);
        Assert.NotNull(finalAgg);
        Assert.Equal(JournalStatus.Reversed, finalAgg.Header.Status);
        Assert.Equal(postedAt, finalAgg.Header.PostedAtUtc);
        Assert.Equal(2, finalAgg.Lines.Count);
    }

    // T-P93C2-16
    [Fact]
    public async Task T_P93C2_16_JournalEntry_InsertDraftOnlyAndFinancialYearGuards()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        JournalEntryRepository repo = new(workspace.UnitOfWorkFactory);

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            foreach (JournalStatus badStatus in new[] { JournalStatus.Posted, JournalStatus.Reversed })
            {
                PersistenceConstraintViolationException draftOnly = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                    () => repo.CreateDraftAsync(uow, new JournalEntryRecord
                    {
                        EntryNumber = "JV-ND-" + badStatus,
                        FinancialYearId = seed.FyId,
                        EntryDate = DefaultDate,
                        SourceType = JournalEntrySourceType.ManualJournal,
                        PostingKey = "KEY:ND:" + badStatus,
                        Status = badStatus,
                        CreatedAtUtc = BaseTimestamp
                    }));
                Assert.Equal("JRN_INSERT_DRAFT_ONLY", draftOnly.TriggerCode);
            }

            // Locked FY -> FY_LOCKED.
            PersistenceConstraintViolationException lockedFy = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.CreateDraftAsync(uow, new JournalEntryRecord
                {
                    EntryNumber = "JV-LOCK-01",
                    FinancialYearId = seed.LockedFyId,
                    EntryDate = new DateOnly(2025, 5, 1),
                    SourceType = JournalEntrySourceType.ManualJournal,
                    PostingKey = "KEY:LOCK:01",
                    CreatedAtUtc = BaseTimestamp
                }));
            Assert.Equal("FY_LOCKED", lockedFy.TriggerCode);

            // Out-of-range entry_date -> FY_DATE_RANGE.
            PersistenceConstraintViolationException outOfRange = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.CreateDraftAsync(uow, new JournalEntryRecord
                {
                    EntryNumber = "JV-DATE-01",
                    FinancialYearId = seed.FyId,
                    EntryDate = new DateOnly(2027, 4, 1),
                    SourceType = JournalEntrySourceType.ManualJournal,
                    PostingKey = "KEY:DATE:01",
                    CreatedAtUtc = BaseTimestamp
                }));
            Assert.Equal("FY_DATE_RANGE", outOfRange.TriggerCode);

            // Missing IDs return false/null.
            Assert.False(await repo.UpdateDraftHeaderAsync(uow, new JournalEntryRecord
            {
                JournalEntryId = 0L,
                EntryNumber = "JV-NONE",
                FinancialYearId = seed.FyId,
                EntryDate = DefaultDate,
                SourceType = JournalEntrySourceType.ManualJournal,
                PostingKey = "KEY:NONE",
                CreatedAtUtc = BaseTimestamp
            }));
            Assert.False(await repo.ReplaceDraftLinesAsync(uow, 999_999L, []));
            Assert.False(await repo.DeleteDraftAsync(uow, 999_999L));
            Assert.False(await repo.MarkPostedAsync(uow, 999_999L, BaseTimestamp));
            Assert.False(await repo.MarkReversedAsync(uow, 999_999L));

            await uow.RollbackAsync();
        }

        Assert.Null(await repo.GetByIdAsync(CompanyIdA, 999_999L));
        Assert.Null(await repo.GetAggregateByIdAsync(CompanyIdA, 999_999L));
        Assert.Null(await repo.GetByPostingKeyAsync(CompanyIdA, "NO-SUCH-KEY"));
        Assert.Null(await repo.GetBySourceActionAsync(CompanyIdA, JournalEntrySourceType.Voucher, 999_999L, JournalPostingAction.Post));
    }

    // T-P93C2-17
    [Fact]
    public async Task T_P93C2_17_StockAndJournal_AtomicMultiRepoRollback()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        StockLedgerRepository stockRepo = new(workspace.UnitOfWorkFactory);
        JournalEntryRepository journalRepo = new(workspace.UnitOfWorkFactory);

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            (_, long lotId) = await SeedInboundLotAsync(stockRepo, uow, seed.FyId, seed.ItemId, DefaultDate, 10m, 100m, 1L);
            long outMoveId = await stockRepo.AppendMovementAsync(uow, CreateOutboundMovement(seed.FyId, seed.ItemId, DefaultDate, -2m, 100m, -200m, 2L));
            await stockRepo.AppendLotAllocationAndReconcileLotAsync(
                uow,
                new StockLotAllocationRecord
                {
                    StockLotId = lotId,
                    MovementId = outMoveId,
                    AllocationKind = StockAllocationKind.Consumption,
                    Quantity = Quantity.FromDecimalExact(2m, 0),
                    UnitCost = Money.FromDecimalExact(100m),
                    TotalCost = Money.FromDecimalExact(200m),
                    CreatedAtUtc = BaseTimestamp
                },
                expectedNewRemainingQuantity: Quantity.FromDecimalExact(8m, 0));

            long journalId = await CreateBalancedDraftJournalAsync(journalRepo, uow, seed, "JV-RB-01", "KEY:RB:01", 200m);
            Assert.True(await journalRepo.MarkPostedAsync(uow, journalId, BaseTimestamp));

            await uow.RollbackAsync();
        }

        await using SqliteLockedReadOnlySession ro = await workspace.UnitOfWorkFactory.OpenCompanyReadOnlySessionAsync(CompanyIdA);
        Assert.Equal(0L, await ro.Connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM stock_movements;"));
        Assert.Equal(0L, await ro.Connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM stock_lots;"));
        Assert.Equal(0L, await ro.Connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM stock_lot_allocations;"));
        Assert.Equal(0L, await ro.Connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM journal_entries;"));
        Assert.Equal(0L, await ro.Connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM journal_lines;"));
    }

    // T-P93C2-18
    [Fact]
    public async Task T_P93C2_18_StockAndJournal_TransactionOwnershipAndRegistryRejection()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        StockLedgerRepository stockRepo = new(workspace.UnitOfWorkFactory);
        JournalEntryRepository journalRepo = new(workspace.UnitOfWorkFactory);

        // Unstarted Company UoW must be rejected.
        await using (IUnitOfWork noTxUow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => stockRepo.AppendMovementAsync(noTxUow, new StockMovementRecord
            {
                FinancialYearId = seed.FyId,
                ItemId = seed.ItemId,
                MovementDate = DefaultDate,
                MovementType = StockMovementType.Opening,
                SourceType = StockMovementSourceType.ItemOpening,
                SourceId = 1L,
                QuantityDelta = Quantity.FromDecimalExact(1m, 0),
                CreatedAtUtc = BaseTimestamp
            }));
            await Assert.ThrowsAsync<InvalidOperationException>(() => stockRepo.MarkMovementReversedAsync(noTxUow, 1L));
            await Assert.ThrowsAsync<InvalidOperationException>(() => journalRepo.CreateDraftAsync(noTxUow, new JournalEntryRecord
            {
                EntryNumber = "JV-NOTX",
                FinancialYearId = seed.FyId,
                EntryDate = DefaultDate,
                SourceType = JournalEntrySourceType.ManualJournal,
                PostingKey = "KEY:NOTX",
                CreatedAtUtc = BaseTimestamp
            }));
            await Assert.ThrowsAsync<InvalidOperationException>(() => journalRepo.MarkPostedAsync(noTxUow, 1L, BaseTimestamp));
        }

        // Registry UoW with active tx must also be rejected.
        await using (IUnitOfWork regUow = await workspace.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync())
        {
            await regUow.BeginImmediateAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => stockRepo.MarkMovementReversedAsync(regUow, 1L));
            await Assert.ThrowsAsync<InvalidOperationException>(() => stockRepo.GetMovementByIdAsync(regUow, 1L));
            await Assert.ThrowsAsync<InvalidOperationException>(() => journalRepo.MarkPostedAsync(regUow, 1L, BaseTimestamp));
            await Assert.ThrowsAsync<InvalidOperationException>(() => journalRepo.GetByIdAsync(regUow, 1L));
            await regUow.RollbackAsync();
        }
    }

    // T-P93C2-19
    [Fact]
    public async Task T_P93C2_19_StockAndJournal_CompanyIsolationAndLockedReadOnlyCoordination()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA, CompanyIdB);
        SeedIds seedA = await SeedMasterDataAsync(workspace, CompanyIdA);
        SeedIds seedB = await SeedMasterDataAsync(workspace, CompanyIdB);
        StockLedgerRepository stockRepo = new(workspace.UnitOfWorkFactory);
        JournalEntryRepository journalRepo = new(workspace.UnitOfWorkFactory);

        long moveAId;
        long journalAId;
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            (moveAId, _) = await SeedInboundLotAsync(stockRepo, uow, seedA.FyId, seedA.ItemId, DefaultDate, 10m, 100m, 1L);
            journalAId = await CreateBalancedDraftJournalAsync(journalRepo, uow, seedA, "JV-ISO-A", "KEY:ISO:A", 100m);
            await uow.CommitAsync();
        }

        // Company B must see zero rows from Company A.
        Assert.Empty(await stockRepo.ListMovementsByItemAsync(CompanyIdB, seedB.ItemId));
        Assert.Empty(await journalRepo.ListByFinancialYearAsync(CompanyIdB, seedB.FyId));
        Assert.Null(await journalRepo.GetByPostingKeyAsync(CompanyIdB, "KEY:ISO:A"));

        // Exclusive IWorkspaceLock must block standalone read-only queries until canceled or released.
        await using (IWorkspaceLockHandle exclusiveLock = await workspace.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5)))
        {
            using CancellationTokenSource cts1 = new(TimeSpan.FromMilliseconds(200));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => stockRepo.GetMovementByIdAsync(CompanyIdA, moveAId, cts1.Token));

            using CancellationTokenSource cts2 = new(TimeSpan.FromMilliseconds(200));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => journalRepo.GetByIdAsync(CompanyIdA, journalAId, cts2.Token));
        }

        // Immediately succeeds once exclusive lock is released.
        Assert.NotNull(await stockRepo.GetMovementByIdAsync(CompanyIdA, moveAId));
        Assert.NotNull(await journalRepo.GetByIdAsync(CompanyIdA, journalAId));
    }

    // T-P93C2-20
    [Fact]
    public async Task T_P93C2_20_StockAndJournal_ConcurrentMultiTaskWriteSerialization()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        StockLedgerRepository stockRepo = new(workspace.UnitOfWorkFactory);
        JournalEntryRepository journalRepo = new(workspace.UnitOfWorkFactory);

        const int workers = 8;
        Task[] tasks = Enumerable.Range(1, workers).Select(async index =>
        {
            await using IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA);
            await uow.BeginImmediateAsync();

            await SeedInboundLotAsync(stockRepo, uow, seed.FyId, seed.ItemId, DefaultDate, 5m, 100m, index);
            long journalId = await CreateBalancedDraftJournalAsync(
                journalRepo,
                uow,
                seed,
                $"JV-CONC-{index:00}",
                $"KEY:CONC:{index:00}",
                500m);
            Assert.True(await journalRepo.MarkPostedAsync(uow, journalId, BaseTimestamp));

            await uow.CommitAsync();
        }).ToArray();

        await Task.WhenAll(tasks);

        Assert.Equal(workers, (await stockRepo.ListMovementsByItemAsync(CompanyIdA, seed.ItemId)).Count);
        Assert.Equal(workers, (await stockRepo.ListOpenLotsFifoAsync(CompanyIdA, seed.ItemId)).Count);
        Assert.Equal(workers, (await journalRepo.ListByFinancialYearAsync(CompanyIdA, seed.FyId, status: JournalStatus.Posted)).Count);
    }

    // T-P93C2-31
    [Fact]
    public async Task T_P93C2_31_JournalEntry_DecimalOverflowGuardPreventsSqliteInt64SumOverflow()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        JournalEntryRepository repo = new(workspace.UnitOfWorkFactory);

        // Two equal positive lines whose sum strictly exceeds long.MaxValue: 2 * (long.MaxValue / 2 + 100).
        Money halfPlus100 = Money.FromScaled((long.MaxValue / 2L) + 100L);
        long journalId;

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            journalId = await repo.CreateDraftAsync(uow, new JournalEntryRecord
            {
                EntryNumber = "JV-OVF-01",
                FinancialYearId = seed.FyId,
                EntryDate = DefaultDate,
                SourceType = JournalEntrySourceType.ManualJournal,
                SourceId = null,
                PostingKey = "KEY:OVF:01",
                CreatedAtUtc = BaseTimestamp
            });

            Assert.True(await repo.ReplaceDraftLinesAsync(uow, journalId, [
                new JournalLineRecord { AccountId = seed.CashAccountId, Debit = halfPlus100, Narration = "Dr 1" },
                new JournalLineRecord { AccountId = seed.CashAccountId, Debit = halfPlus100, Narration = "Dr 2" },
                new JournalLineRecord { AccountId = seed.SalesAccountId, Credit = halfPlus100, Narration = "Cr 1" },
                new JournalLineRecord { AccountId = seed.SalesAccountId, Credit = halfPlus100, Narration = "Cr 2" }
            ]));

            // DEC-P93C2-TD-01: Must throw OverflowException before SQLite SUM() executes.
            await Assert.ThrowsAsync<OverflowException>(() => repo.MarkPostedAsync(uow, journalId, BaseTimestamp.AddMinutes(5)));

            await uow.CommitAsync();
        }

        JournalEntryAggregateRecord? agg = await repo.GetAggregateByIdAsync(CompanyIdA, journalId);
        Assert.NotNull(agg);
        Assert.Equal(JournalStatus.Draft, agg.Header.Status);
        Assert.Null(agg.Header.PostedAtUtc);
        Assert.Equal(4, agg.Lines.Count);
    }

    // T-P93C2-32
    [Fact]
    public async Task T_P93C2_32_StockLedger_InvalidExpectedRemainingQuantitySavepointZeroPartialMutation()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        StockLedgerRepository repo = new(workspace.UnitOfWorkFactory);

        long lotId;
        long outMoveId;

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            (_, lotId) = await SeedInboundLotAsync(repo, uow, seed.FyId, seed.ItemId, new DateOnly(2026, 4, 5), 10m, 100m, 1L);
            outMoveId = await repo.AppendMovementAsync(uow, CreateOutboundMovement(seed.FyId, seed.ItemId, new DateOnly(2026, 4, 15), -4m, 100m, -400m, 2L));

            StockLotAllocationRecord candidateAlloc = new()
            {
                StockLotId = lotId,
                MovementId = outMoveId,
                AllocationKind = StockAllocationKind.Consumption,
                Quantity = Quantity.FromDecimalExact(4m, 0),
                UnitCost = Money.FromDecimalExact(100m),
                TotalCost = Money.FromDecimalExact(400m),
                CreatedAtUtc = BaseTimestamp
            };

            // Note on SQLite VM execution order: BEFORE UPDATE trigger trg_stock_lots_immutable_update executes
            // before table CHECK constraints, so negative, above-original, and off-by-one values all fail closed
            // via STOCK_LOT_ALLOCATION_MISMATCH (TriggerAbort) and roll back the local savepoint cleanly.

            // (a) Negative expectedNewRemainingQuantity -> rejected + savepoint rollback.
            PersistenceConstraintViolationException negEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.AppendLotAllocationAndReconcileLotAsync(uow, candidateAlloc, Quantity.FromDecimalExact(-1m, 0)));
            Assert.Equal(ConstraintViolationKind.TriggerAbort, negEx.ViolationKind);
            Assert.Equal("STOCK_LOT_ALLOCATION_MISMATCH", negEx.TriggerCode);
            Assert.Empty(await repo.ListAllocationsByLotAsync(uow, lotId));
            Assert.Equal(Quantity.FromDecimalExact(10m, 0), (await repo.GetLotByIdAsync(uow, lotId))!.RemainingQuantity);

            // (b) Above-original expectedNewRemainingQuantity -> rejected + savepoint rollback.
            PersistenceConstraintViolationException overOrigEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.AppendLotAllocationAndReconcileLotAsync(uow, candidateAlloc, Quantity.FromDecimalExact(11m, 0)));
            Assert.Equal(ConstraintViolationKind.TriggerAbort, overOrigEx.ViolationKind);
            Assert.Equal("STOCK_LOT_ALLOCATION_MISMATCH", overOrigEx.TriggerCode);
            Assert.Empty(await repo.ListAllocationsByLotAsync(uow, lotId));
            Assert.Equal(Quantity.FromDecimalExact(10m, 0), (await repo.GetLotByIdAsync(uow, lotId))!.RemainingQuantity);

            // (c) Positive off-by-one expectedNewRemainingQuantity -> STOCK_LOT_ALLOCATION_MISMATCH + savepoint rollback.
            PersistenceConstraintViolationException offByOneEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.AppendLotAllocationAndReconcileLotAsync(uow, candidateAlloc, Quantity.FromDecimalExact(7m, 0)));
            Assert.Equal(ConstraintViolationKind.TriggerAbort, offByOneEx.ViolationKind);
            Assert.Equal("STOCK_LOT_ALLOCATION_MISMATCH", offByOneEx.TriggerCode);
            Assert.Empty(await repo.ListAllocationsByLotAsync(uow, lotId));
            Assert.Equal(Quantity.FromDecimalExact(10m, 0), (await repo.GetLotByIdAsync(uow, lotId))!.RemainingQuantity);

            // Subsequent valid call inside the SAME transaction succeeds cleanly.
            long allocId = await repo.AppendLotAllocationAndReconcileLotAsync(
                uow,
                candidateAlloc,
                expectedNewRemainingQuantity: Quantity.FromDecimalExact(6m, 0));
            Assert.True(allocId > 0L);

            await uow.CommitAsync();
        }

        Assert.Equal(Quantity.FromDecimalExact(6m, 0), (await repo.GetLotByIdAsync(CompanyIdA, lotId))!.RemainingQuantity);
        Assert.Single(await repo.ListAllocationsByLotAsync(CompanyIdA, lotId));
    }

    private static StockMovementRecord CreateOutboundMovement(
        long fyId,
        long itemId,
        DateOnly date,
        decimal signedQty,
        decimal unitCost,
        decimal signedTotalCost,
        long sourceId) => new()
    {
        FinancialYearId = fyId,
        ItemId = itemId,
        MovementDate = date,
        MovementType = StockMovementType.Sale,
        SourceType = StockMovementSourceType.Voucher,
        SourceId = sourceId,
        QuantityDelta = Quantity.FromDecimalExact(signedQty, 0),
        UnitCost = Money.FromDecimalExact(unitCost),
        TotalCost = Money.FromDecimalExact(signedTotalCost),
        CreatedAtUtc = BaseTimestamp
    };

    private static async Task<(long MovementId, long LotId)> SeedInboundLotAsync(
        StockLedgerRepository repo,
        IUnitOfWork uow,
        long fyId,
        long itemId,
        DateOnly date,
        decimal qty,
        decimal unitCost,
        long sourceId)
    {
        long moveId = await repo.AppendMovementAsync(uow, new StockMovementRecord
        {
            FinancialYearId = fyId,
            ItemId = itemId,
            MovementDate = date,
            MovementType = StockMovementType.Purchase,
            SourceType = StockMovementSourceType.Voucher,
            SourceId = sourceId,
            QuantityDelta = Quantity.FromDecimalExact(qty, 0),
            UnitCost = Money.FromDecimalExact(unitCost),
            TotalCost = Money.FromDecimalExact(qty * unitCost),
            CreatedAtUtc = BaseTimestamp
        });

        long lotId = await repo.CreateLotAsync(uow, new StockLotRecord
        {
            ItemId = itemId,
            SourceMovementId = moveId,
            OriginalQuantity = Quantity.FromDecimalExact(qty, 0),
            RemainingQuantity = Quantity.FromDecimalExact(qty, 0),
            UnitCost = Money.FromDecimalExact(unitCost),
            ReceivedAt = date,
            CreatedAtUtc = BaseTimestamp
        });

        return (moveId, lotId);
    }

    private static async Task<long> CreateBalancedDraftJournalAsync(
        JournalEntryRepository repo,
        IUnitOfWork uow,
        SeedIds seed,
        string entryNumber,
        string postingKey,
        decimal amount)
    {
        long id = await repo.CreateDraftAsync(uow, new JournalEntryRecord
        {
            EntryNumber = entryNumber,
            FinancialYearId = seed.FyId,
            EntryDate = DefaultDate,
            SourceType = JournalEntrySourceType.ManualJournal,
            SourceId = null,
            PostingKey = postingKey,
            Narration = "Balanced draft journal",
            CreatedAtUtc = BaseTimestamp
        });

        await repo.ReplaceDraftLinesAsync(uow, id, [
            new JournalLineRecord
            {
                AccountId = seed.CashAccountId,
                PartyId = seed.CustomerId,
                Debit = Money.FromDecimalExact(amount),
                Narration = "Dr Cash"
            },
            new JournalLineRecord
            {
                AccountId = seed.SalesAccountId,
                Credit = Money.FromDecimalExact(amount),
                Narration = "Cr Sales"
            }
        ]);

        return id;
    }

    private static async Task<SeedIds> SeedMasterDataAsync(TestCompanyWorkspace workspace, string companyId)
    {
        FinancialYearRepository fyRepo = new(workspace.UnitOfWorkFactory);
        AccountRepository accountRepo = new(workspace.UnitOfWorkFactory);
        PartyRepository partyRepo = new(workspace.UnitOfWorkFactory);
        UnitRepository unitRepo = new(workspace.UnitOfWorkFactory);
        TaxRateRepository taxRepo = new(workspace.UnitOfWorkFactory);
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

        long salesAccountId = await accountRepo.CreateAsync(uow, new AccountRecord
        {
            AccountCode = "4010",
            AccountName = "Sales Revenue",
            AccountClass = AccountClass.Income,
            AccountSubType = "DirectIncome",
            NormalSide = AccountNormalSide.Credit,
            CreatedAtUtc = BaseTimestamp,
            UpdatedAtUtc = BaseTimestamp
        });

        long customerId = await partyRepo.CreateAsync(uow, new PartyRecord
        {
            PartyCode = "CUST-01",
            PartyName = "Acme Retail Pvt Ltd",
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
            DecimalPlaces = 2
        });

        long taxRateId = await taxRepo.CreateAsync(uow, new TaxRateRecord
        {
            TaxName = "GST 18%",
            TaxType = GstTaxType.Gst,
            TaxPercentage = PercentageRate.FromPercent(18m),
            CgstPercentage = PercentageRate.FromPercent(9m),
            SgstPercentage = PercentageRate.FromPercent(9m),
            IgstPercentage = PercentageRate.FromPercent(18m),
            CessPercentage = PercentageRate.Zero,
            EffectiveFrom = new DateOnly(2025, 4, 1),
            CreatedAtUtc = BaseTimestamp
        });

        long itemId = await itemRepo.CreateAsync(uow, new ItemRecord
        {
            Sku = "SKU-001",
            ItemName = "Widget Standard",
            ItemType = ItemType.Goods,
            BaseUnitId = unitId,
            DefaultTaxRateId = taxRateId,
            SalePrice = Money.FromDecimalExact(500m),
            CreatedAtUtc = BaseTimestamp,
            UpdatedAtUtc = BaseTimestamp
        });

        long secondItemId = await itemRepo.CreateAsync(uow, new ItemRecord
        {
            Sku = "SKU-002",
            ItemName = "Widget Deluxe",
            ItemType = ItemType.Goods,
            BaseUnitId = unitId,
            DefaultTaxRateId = taxRateId,
            SalePrice = Money.FromDecimalExact(750m),
            CreatedAtUtc = BaseTimestamp,
            UpdatedAtUtc = BaseTimestamp
        });

        await uow.CommitAsync();
        return new SeedIds(fyId, lockedFyId, cashAccountId, salesAccountId, customerId, itemId, secondItemId);
    }

    private sealed record SeedIds(
        long FyId,
        long LockedFyId,
        long CashAccountId,
        long SalesAccountId,
        long CustomerId,
        long ItemId,
        long SecondItemId);

    private sealed class TestCompanyWorkspace : IDisposable
    {
        private readonly string _rootDirectory;

        private TestCompanyWorkspace(
            string rootDirectory,
            SqliteUnitOfWorkFactory unitOfWorkFactory,
            WorkspaceMutexLock workspaceLock)
        {
            _rootDirectory = rootDirectory;
            UnitOfWorkFactory = unitOfWorkFactory;
            WorkspaceLock = workspaceLock;
        }

        public SqliteUnitOfWorkFactory UnitOfWorkFactory { get; }

        public WorkspaceMutexLock WorkspaceLock { get; }

        public static async Task<TestCompanyWorkspace> CreateAsync(params string[] companyIds)
        {
            string root = Path.Combine(
                Path.GetTempPath(),
                "LedgerDesk_P93c2_SJ_" + Guid.NewGuid().ToString("N"));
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
            return new TestCompanyWorkspace(root, factory, workspaceLock);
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

