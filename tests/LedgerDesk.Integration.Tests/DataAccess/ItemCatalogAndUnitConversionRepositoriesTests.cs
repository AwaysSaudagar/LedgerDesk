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

public sealed class ItemCatalogAndUnitConversionRepositoriesTests
{
    private const string CompanyIdA = "3fa85f64-5717-4562-b3fc-2c963f66afa6";
    private const string CompanyIdB = "8d91c7b2-4e1a-4c32-9b1f-7f1234567890";

    private static readonly DateTimeOffset BaseTimestamp = new(2026, 4, 1, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ItemCategoryRepository_ThreeLevelHierarchySameTxCteCyclePreventionAndUnreferencedDeletion()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        ItemCategoryRepository catRepo = new(workspace.UnitOfWorkFactory);

        long rootId;
        long midId;
        long leafId;

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            rootId = await catRepo.CreateAsync(uow, new ItemCategoryRecord { CategoryName = "Hardware", ParentCategoryId = null, IsActive = true });
            midId = await catRepo.CreateAsync(uow, new ItemCategoryRecord { CategoryName = "Fasteners", ParentCategoryId = rootId, IsActive = true });
            leafId = await catRepo.CreateAsync(uow, new ItemCategoryRecord { CategoryName = "Bolts", ParentCategoryId = midId, IsActive = true });

            await uow.CommitAsync();
        }

        Assert.Equal(3, (await catRepo.ListAllAsync(CompanyIdA)).Count);
        Assert.Equal([rootId], (await catRepo.ListChildrenAsync(CompanyIdA, null)).Select(c => c.CategoryId));
        Assert.Equal([midId], (await catRepo.ListChildrenAsync(CompanyIdA, rootId)).Select(c => c.CategoryId));
        Assert.Equal([leafId], (await catRepo.ListChildrenAsync(CompanyIdA, midId)).Select(c => c.CategoryId));
        Assert.Equal(midId, (await catRepo.GetByNameAsync(CompanyIdA, "Fasteners"))?.CategoryId);

        // DEC-P93B3-04: Self-parenting & multi-hop CTE cycle rejection + uncommitted same-tx cycle rejection
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            // Direct self-parent
            await Assert.ThrowsAsync<InvalidOperationException>(() => catRepo.UpdateAsync(uow, new ItemCategoryRecord
            {
                CategoryId = rootId,
                CategoryName = "Hardware",
                ParentCategoryId = rootId,
                IsActive = true
            }));

            // Multi-hop cycle (Hardware -> Bolts -> Fasteners -> Hardware)
            await Assert.ThrowsAsync<InvalidOperationException>(() => catRepo.UpdateAsync(uow, new ItemCategoryRecord
            {
                CategoryId = rootId,
                CategoryName = "Hardware",
                ParentCategoryId = leafId,
                IsActive = true
            }));

            // Uncommitted new child under leaf, then attempt to reparent root under uncommitted grand-child
            long uncommittedDeepId = await catRepo.CreateAsync(uow, new ItemCategoryRecord
            {
                CategoryName = "Hex Bolts",
                ParentCategoryId = leafId,
                IsActive = true
            });

            await Assert.ThrowsAsync<InvalidOperationException>(() => catRepo.UpdateAsync(uow, new ItemCategoryRecord
            {
                CategoryId = rootId,
                CategoryName = "Hardware",
                ParentCategoryId = uncommittedDeepId,
                IsActive = true
            }));

            // Hierarchy remains completely unchanged after rejected cycle attempts
            Assert.Null((await catRepo.GetByIdAsync(uow, rootId))!.ParentCategoryId);
            Assert.Equal(rootId, (await catRepo.GetByIdAsync(uow, midId))!.ParentCategoryId);
            Assert.Equal(midId, (await catRepo.GetByIdAsync(uow, leafId))!.ParentCategoryId);

            await uow.RollbackAsync();
        }

        // Referenced parent cannot be deleted (ForeignKey); leaf can be deleted; SetActive toggles visibility
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            PersistenceConstraintViolationException fkEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => catRepo.DeleteIfUnreferencedAsync(uow, rootId));
            Assert.Equal(ConstraintViolationKind.ForeignKey, fkEx.ViolationKind);

            Assert.True(await catRepo.SetActiveAsync(uow, midId, false));
            Assert.True(await catRepo.DeleteIfUnreferencedAsync(uow, leafId));
            await uow.CommitAsync();
        }

        Assert.Null(await catRepo.GetByIdAsync(CompanyIdA, leafId));
        Assert.Single(await catRepo.ListAllAsync(CompanyIdA, includeInactive: false));
        Assert.Equal(2, (await catRepo.ListAllAsync(CompanyIdA, includeInactive: true)).Count);
    }

    [Fact]
    public async Task ItemRepository_Full21ColumnCrudCachedStockIsolationAndConversionValidation()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        ItemRepository itemRepo = new(workspace.UnitOfWorkFactory);
        ItemCategoryRepository catRepo = new(workspace.UnitOfWorkFactory);
        (long pcsId, long boxId, long cartonId, long taxRateId) = await SeedUnitsAndTaxRateAsync(workspace, CompanyIdA);

        long categoryId;
        long itemId;
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            categoryId = await catRepo.CreateAsync(uow, new ItemCategoryRecord { CategoryName = "Beverages", IsActive = true });

            ItemRecord initial = new()
            {
                Sku = "BEV-001",
                ItemName = "Sparkling Water 500ml",
                ItemType = ItemType.Goods,
                CategoryId = categoryId,
                HsnSacCode = "2201",
                BaseUnitId = pcsId,
                SalePrice = Money.FromDecimalExact(40.00m),
                SaleTaxInclusive = true,
                PurchasePrice = Money.FromDecimalExact(25.50m),
                PurchaseTaxInclusive = false,
                Mrp = Money.FromDecimalExact(45.00m),
                TaxCalculationMode = TaxCalculationMode.MrpDeemedTax,
                DefaultTaxRateId = taxRateId,
                OpeningQuantity = Quantity.FromDecimalExact(100m, 0),
                OpeningUnitCost = Money.FromDecimalExact(25.50m),
                MinStockQuantity = Quantity.FromDecimalExact(10m, 0),
                CachedStockQuantity = Quantity.FromDecimalExact(100m, 0),
                IsActive = true,
                CreatedAtUtc = BaseTimestamp,
                UpdatedAtUtc = BaseTimestamp
            };

            itemId = await itemRepo.CreateAsync(uow, initial);
            await uow.CommitAsync();
        }

        ItemRecord? loaded = await itemRepo.GetByIdAsync(CompanyIdA, itemId);
        Assert.NotNull(loaded);
        Assert.Equal("BEV-001", loaded.Sku);
        Assert.Equal(Money.FromDecimalExact(40.00m), loaded.SalePrice);
        Assert.Equal(TaxCalculationMode.MrpDeemedTax, loaded.TaxCalculationMode);
        Assert.Equal(Quantity.FromDecimalExact(100m, 0), loaded.CachedStockQuantity);
        Assert.Equal(itemId, (await itemRepo.GetBySkuAsync(CompanyIdA, "BEV-001"))?.ItemId);
        Assert.Single(await itemRepo.ListByCategoryAsync(CompanyIdA, categoryId));

        // UpdateAsync preserves created_at and cached_stock_quantity_scaled; UpdateCachedStockQuantityAsync updates cached stock
        DateTimeOffset later = BaseTimestamp.AddHours(3);
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            Assert.True(await itemRepo.UpdateAsync(uow, loaded with
            {
                ItemName = "Sparkling Water 500ml Pack",
                CachedStockQuantity = Quantity.FromDecimalExact(999m, 0),
                CreatedAtUtc = later,
                UpdatedAtUtc = later
            }));

            ItemRecord? afterUpdate = await itemRepo.GetByIdAsync(uow, itemId);
            Assert.Equal("Sparkling Water 500ml Pack", afterUpdate!.ItemName);
            Assert.Equal(BaseTimestamp, afterUpdate.CreatedAtUtc);
            Assert.Equal(Quantity.FromDecimalExact(100m, 0), afterUpdate.CachedStockQuantity);

            Assert.True(await itemRepo.UpdateCachedStockQuantityAsync(uow, itemId, Quantity.FromDecimalExact(85.25m, 2), later.AddMinutes(5)));
            Assert.Equal(Quantity.FromDecimalExact(85.25m, 2), (await itemRepo.GetByIdAsync(uow, itemId))!.CachedStockQuantity);

            // DEC-P93B3-03 & DEC-P93B3-04: ConversionRateScaled bounds (1..long.MaxValue vs <= 0) & self-unit rejection
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => itemRepo.AddUnitConversionAsync(uow, new ItemUnitConversionRecord
            {
                ItemId = itemId,
                SecondaryUnitId = boxId,
                ConversionRateScaled = 0L
            }));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => itemRepo.AddUnitConversionAsync(uow, new ItemUnitConversionRecord
            {
                ItemId = itemId,
                SecondaryUnitId = boxId,
                ConversionRateScaled = -10_000L
            }));
            await Assert.ThrowsAsync<InvalidOperationException>(() => itemRepo.AddUnitConversionAsync(uow, new ItemUnitConversionRecord
            {
                ItemId = itemId,
                SecondaryUnitId = pcsId, // same as base_unit_id!
                ConversionRateScaled = 10_000L
            }));

            // Valid conversions: 1 Box = 12 Pcs (120,000), 1 Carton = long.MaxValue scaled boundary
            long boxConvId = await itemRepo.AddUnitConversionAsync(uow, new ItemUnitConversionRecord
            {
                ItemId = itemId,
                SecondaryUnitId = boxId,
                ConversionRateScaled = 120_000L
            });
            long cartonConvId = await itemRepo.AddUnitConversionAsync(uow, new ItemUnitConversionRecord
            {
                ItemId = itemId,
                SecondaryUnitId = cartonId,
                ConversionRateScaled = long.MaxValue
            });

            // Plain AddUnitConversionAsync rejects duplicate (Unique); UpsertUnitConversionAsync updates in place
            PersistenceConstraintViolationException dupEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => itemRepo.AddUnitConversionAsync(uow, new ItemUnitConversionRecord
                {
                    ItemId = itemId,
                    SecondaryUnitId = boxId,
                    ConversionRateScaled = 240_000L
                }));
            Assert.Equal(ConstraintViolationKind.Unique, dupEx.ViolationKind);

            long upsertedId = await itemRepo.UpsertUnitConversionAsync(uow, new ItemUnitConversionRecord
            {
                ItemId = itemId,
                SecondaryUnitId = boxId,
                ConversionRateScaled = 240_000L
            });
            Assert.Equal(boxConvId, upsertedId);
            Assert.True(cartonConvId > 0L);

            await uow.CommitAsync();
        }

        ItemAggregateRecord? agg = await itemRepo.GetAggregateByIdAsync(CompanyIdA, itemId);
        Assert.NotNull(agg);
        Assert.Equal(2, agg.UnitConversions.Count);
        Assert.Contains(agg.UnitConversions, c => c.SecondaryUnitId == boxId && c.ConversionRateScaled == 240_000L);
        Assert.Contains(agg.UnitConversions, c => c.SecondaryUnitId == cartonId && c.ConversionRateScaled == long.MaxValue);
    }

    [Fact]
    public async Task ItemRepository_Po3_BaseUnitProtection_AtomicReplacementRollbackSiblingIsolationAndZeroHistoryMutation()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        ItemRepository itemRepo = new(workspace.UnitOfWorkFactory);
        (long pcsId, long boxId, long cartonId, _) = await SeedUnitsAndTaxRateAsync(workspace, CompanyIdA);

        long targetItemId;
        long siblingItemId;
        long plainItemId;

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            targetItemId = await itemRepo.CreateAsync(uow, NewItem("TGT-1", "Target Item", pcsId));
            siblingItemId = await itemRepo.CreateAsync(uow, NewItem("SIB-1", "Sibling Item", pcsId));
            plainItemId = await itemRepo.CreateAsync(uow, NewItem("PLN-1", "Plain Item No Conversions", pcsId));

            await itemRepo.AddUnitConversionAsync(uow, new ItemUnitConversionRecord { ItemId = targetItemId, SecondaryUnitId = boxId, ConversionRateScaled = 120_000L });
            await itemRepo.AddUnitConversionAsync(uow, new ItemUnitConversionRecord { ItemId = siblingItemId, SecondaryUnitId = boxId, ConversionRateScaled = 60_000L });

            await uow.CommitAsync();
        }

        // 1. PO-3: Ordinary UpdateAsync succeeds when NO conversions exist, and REJECTS when conversions exist
        DateTimeOffset t1 = BaseTimestamp.AddHours(1);
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            ItemRecord? plain = await itemRepo.GetByIdAsync(uow, plainItemId);
            Assert.True(await itemRepo.UpdateAsync(uow, plain! with { BaseUnitId = boxId, UpdatedAtUtc = t1 }));
            Assert.Equal(boxId, (await itemRepo.GetByIdAsync(uow, plainItemId))!.BaseUnitId);

            ItemRecord? target = await itemRepo.GetByIdAsync(uow, targetItemId);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                itemRepo.UpdateAsync(uow, target! with { BaseUnitId = boxId, UpdatedAtUtc = t1 }));
            Assert.Equal(pcsId, (await itemRepo.GetByIdAsync(uow, targetItemId))!.BaseUnitId);

            await uow.CommitAsync();
        }

        // 2. Invalid ChangeBaseUnitWithConversionsAsync inputs fail upfront with zero partial writes
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            // Self-unit in replacements
            await Assert.ThrowsAsync<InvalidOperationException>(() => itemRepo.ChangeBaseUnitWithConversionsAsync(
                uow, targetItemId, boxId, [new ItemUnitConversionReplacement(boxId, 10_000L)], t1));

            // Duplicate secondary unit in replacements
            await Assert.ThrowsAsync<InvalidOperationException>(() => itemRepo.ChangeBaseUnitWithConversionsAsync(
                uow, targetItemId, boxId,
                [new ItemUnitConversionReplacement(pcsId, 833L), new ItemUnitConversionReplacement(pcsId, 1_000L)],
                t1));

            // Non-positive rate
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => itemRepo.ChangeBaseUnitWithConversionsAsync(
                uow, targetItemId, boxId, [new ItemUnitConversionReplacement(pcsId, 0L)], t1));

            // Invalid FK on newBaseUnitId fails and rolls back cleanly
            await Assert.ThrowsAsync<PersistenceConstraintViolationException>(() => itemRepo.ChangeBaseUnitWithConversionsAsync(
                uow, targetItemId, 999_999L, [], t1));
            await uow.RollbackAsync();
        }

        // Target item and its original conversion untouched after all failures/rollback
        ItemAggregateRecord? stillOriginal = await itemRepo.GetAggregateByIdAsync(CompanyIdA, targetItemId);
        Assert.Equal(pcsId, stillOriginal!.Item.BaseUnitId);
        Assert.Single(stillOriginal.UnitConversions);
        Assert.Equal(boxId, stillOriginal.UnitConversions[0].SecondaryUnitId);

        // 3. Valid atomic replacement: switch targetItem base_unit_id pcs -> box with explicit carton replacement (1 carton = 2 boxes = 20,000)
        DateTimeOffset t2 = BaseTimestamp.AddHours(2);
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            Assert.True(await itemRepo.ChangeBaseUnitWithConversionsAsync(
                uow,
                targetItemId,
                boxId,
                [new ItemUnitConversionReplacement(cartonId, 20_000L)],
                t2));

            await uow.CommitAsync();
        }

        ItemAggregateRecord? replaced = await itemRepo.GetAggregateByIdAsync(CompanyIdA, targetItemId);
        Assert.Equal(boxId, replaced!.Item.BaseUnitId);
        Assert.Single(replaced.UnitConversions);
        Assert.Equal(cartonId, replaced.UnitConversions[0].SecondaryUnitId);
        Assert.Equal(20_000L, replaced.UnitConversions[0].ConversionRateScaled);

        // Sibling item completely untouched (zero cross-item override!)
        ItemAggregateRecord? sibling = await itemRepo.GetAggregateByIdAsync(CompanyIdA, siblingItemId);
        Assert.Equal(pcsId, sibling!.Item.BaseUnitId);
        Assert.Single(sibling.UnitConversions);
        Assert.Equal(60_000L, sibling.UnitConversions[0].ConversionRateScaled);

        // 4. Explicit atomic removal using empty replacement list (PO-3) + zero historical stock/journal rows mutated
        DateTimeOffset t3 = BaseTimestamp.AddHours(3);
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            Assert.True(await itemRepo.ChangeBaseUnitWithConversionsAsync(uow, targetItemId, cartonId, [], t3));
            ISqliteTransactionContext ctx = SqliteTransactionContextAccessor.GetRequiredContext(uow);
            Assert.Equal(0L, await ctx.Connection.ExecuteScalarAsync<long>("SELECT COUNT(1) FROM stock_movements;", transaction: ctx.Transaction));
            Assert.Equal(0L, await ctx.Connection.ExecuteScalarAsync<long>("SELECT COUNT(1) FROM journal_entries;", transaction: ctx.Transaction));
            await uow.CommitAsync();
        }

        ItemAggregateRecord? removed = await itemRepo.GetAggregateByIdAsync(CompanyIdA, targetItemId);
        Assert.Equal(cartonId, removed!.Item.BaseUnitId);
        Assert.Empty(removed.UnitConversions);

        // 5. Concurrent ChangeBaseUnitWithConversionsAsync calls serialize cleanly
        Task<bool>[] concurrentCalls =
        [
            Task.Run(async () =>
            {
                await using IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA);
                await uow.BeginImmediateAsync();
                bool ok = await itemRepo.ChangeBaseUnitWithConversionsAsync(uow, targetItemId, pcsId, [new ItemUnitConversionReplacement(boxId, 120_000L)], t3.AddSeconds(1));
                await uow.CommitAsync();
                return ok;
            }),
            Task.Run(async () =>
            {
                await using IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA);
                await uow.BeginImmediateAsync();
                bool ok = await itemRepo.ChangeBaseUnitWithConversionsAsync(uow, targetItemId, boxId, [new ItemUnitConversionReplacement(cartonId, 20_000L)], t3.AddSeconds(2));
                await uow.CommitAsync();
                return ok;
            })
        ];

        bool[] outcomes = await Task.WhenAll(concurrentCalls);
        Assert.All(outcomes, Assert.True);
        ItemAggregateRecord? finalState = await itemRepo.GetAggregateByIdAsync(CompanyIdA, targetItemId);
        Assert.NotNull(finalState);
        Assert.Single(finalState.UnitConversions);
        Assert.DoesNotContain(finalState.UnitConversions, c => c.SecondaryUnitId == finalState.Item.BaseUnitId);
    }

    [Fact]
    public async Task ItemCatalogRepositories_CrossCuttingIsolationTransactionOwnershipAndLockedReads()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA, CompanyIdB);
        ItemCategoryRepository catRepo = new(workspace.UnitOfWorkFactory);
        ItemRepository itemRepo = new(workspace.UnitOfWorkFactory);

        // Inactive UoW rejected for writes
        await using (IUnitOfWork inactiveUow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => catRepo.CreateAsync(inactiveUow, new ItemCategoryRecord { CategoryName = "NoTx" }));
            await Assert.ThrowsAsync<InvalidOperationException>(() => itemRepo.DeleteIfUnreferencedAsync(inactiveUow, 1L));
        }

        // Registry UoW rejected
        await using (IUnitOfWork regUow = await workspace.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync())
        {
            await regUow.BeginImmediateAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => catRepo.ListAllAsync(regUow));
            await Assert.ThrowsAsync<InvalidOperationException>(() => itemRepo.ListAllAsync(regUow));
            await regUow.RollbackAsync();
        }

        // Company A vs B isolation
        await using (IUnitOfWork uowA = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uowA.BeginImmediateAsync();
            await catRepo.CreateAsync(uowA, new ItemCategoryRecord { CategoryName = "OnlyA" });
            await uowA.CommitAsync();
        }

        Assert.NotNull(await catRepo.GetByNameAsync(CompanyIdA, "OnlyA"));
        Assert.Null(await catRepo.GetByNameAsync(CompanyIdB, "OnlyA"));

        // Locked RO coordinates with exclusive workspace lock
        await using (IWorkspaceLockHandle exclusiveLock = await workspace.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5)))
        {
            using CancellationTokenSource cts = new(TimeSpan.FromMilliseconds(150));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => catRepo.GetByNameAsync(CompanyIdA, "OnlyA", cts.Token));
        }

        Assert.NotNull(await catRepo.GetByNameAsync(CompanyIdA, "OnlyA"));
    }

    private static ItemRecord NewItem(string sku, string name, long baseUnitId) =>
        new()
        {
            Sku = sku,
            ItemName = name,
            ItemType = ItemType.Goods,
            BaseUnitId = baseUnitId,
            CreatedAtUtc = BaseTimestamp,
            UpdatedAtUtc = BaseTimestamp
        };

    private static async Task<(long PcsId, long BoxId, long CartonId, long TaxRateId)> SeedUnitsAndTaxRateAsync(
        TestCompanyWorkspace workspace,
        string companyId)
    {
        UnitRepository unitRepo = new(workspace.UnitOfWorkFactory);
        TaxRateRepository taxRepo = new(workspace.UnitOfWorkFactory);

        await using IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(companyId);
        await uow.BeginImmediateAsync();

        long pcsId = await unitRepo.CreateAsync(uow, new UnitRecord { UnitCode = "PCS", UnitName = "Pieces", GstUqc = "PCS", DecimalPlaces = 0 });
        long boxId = await unitRepo.CreateAsync(uow, new UnitRecord { UnitCode = "BOX", UnitName = "Box", GstUqc = "BOX", DecimalPlaces = 2 });
        long cartonId = await unitRepo.CreateAsync(uow, new UnitRecord { UnitCode = "CTN", UnitName = "Carton", GstUqc = "CTN", DecimalPlaces = 2 });

        long taxId = await taxRepo.CreateAsync(uow, new TaxRateRecord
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

        await uow.CommitAsync();
        return (pcsId, boxId, cartonId, taxId);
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
                "LedgerDesk_P93b3_Catalog_" + Guid.NewGuid().ToString("N"));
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

