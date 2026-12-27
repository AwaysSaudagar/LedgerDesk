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
/// Live SQLite integration tests for <see cref="VoucherRepository"/> and <see cref="PaymentRepository"/>
/// covering scenarios <c>T-P93C1-01</c> through <c>T-P93C1-18</c> (<c>DEC-P93C-01..05</c>,
/// <c>DEC-P93C1-PO-01..03</c>, <c>DEC-P9-05</c>).
/// </summary>
public sealed class VoucherAndPaymentRepositoriesTests
{
    private const string CompanyIdA = "3fa85f64-5717-4562-b3fc-2c963f66afa6";

    private static readonly DateOnly FyStart = new(2026, 4, 1);
    private static readonly DateOnly FyEnd = new(2027, 3, 31);
    private static readonly DateOnly DefaultDocDate = new(2026, 4, 15);
    private static readonly DateTimeOffset BaseTimestamp = new(2026, 4, 15, 10, 0, 0, TimeSpan.Zero);

    // T-P93C1-01
    [Fact]
    public async Task T_P93C1_01_Voucher_Full45ColumnDraftCrudAndListByFinancialYear()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        VoucherRepository repo = new(workspace.UnitOfWorkFactory);

        long originalVoucherId;
        long voucherId;
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            originalVoucherId = await repo.CreateDraftAsync(uow, CreateBaseVoucherHeader(seed.FyId, seed.CustomerId, "INV-2026-0001"));

            VoucherHeaderRecord fullHeader = new()
            {
                FinancialYearId = seed.FyId,
                VoucherType = VoucherType.SalesReturn,
                VoucherNumber = "CN-2026-0001",
                VoucherDate = DefaultDocDate,
                DueDate = new DateOnly(2026, 5, 15),
                PartyId = seed.CustomerId,
                ExpenseCategoryId = seed.ExpenseCategoryId,
                OriginalVoucherId = originalVoucherId,
                OriginalVoucherNumber = "INV-2026-0001",
                OriginalVoucherDate = new DateOnly(2026, 4, 10),
                PartyNameSnapshot = "Acme Retail Pvt Ltd",
                PartyGstinSnapshot = "27AABCA1234A1Z5",
                PlaceOfSupplyCode = "27",
                IsInterState = true,
                IsReverseCharge = true,
                IsTaxInclusive = true,
                RoundingPolicyJson = "{\"mode\":\"Nearest\",\"increment\":10000}",
                Subtotal = Money.FromDecimalExact(1000.00m),
                DiscountTotal = Money.FromDecimalExact(50.00m),
                TaxableTotal = Money.FromDecimalExact(950.00m),
                CgstTotal = Money.FromDecimalExact(85.50m),
                SgstTotal = Money.FromDecimalExact(85.50m),
                IgstTotal = Money.FromDecimalExact(171.00m),
                CessTotal = Money.FromDecimalExact(9.50m),
                ChargesTotal = Money.FromDecimalExact(25.00m),
                RoundOff = Money.FromDecimalExact(-0.50m),
                TdsRuleId = seed.TdsRuleId,
                TdsPercentageSnapshot = PercentageRate.FromPercent(2.00m),
                TdsAmount = Money.FromDecimalExact(19.00m),
                TcsRuleId = seed.TcsRuleId,
                TcsPercentageSnapshot = PercentageRate.FromPercent(0.10m),
                TcsAmount = Money.FromDecimalExact(1.00m),
                GrandTotal = Money.FromDecimalExact(1145.50m),
                NetPartyAmount = Money.FromDecimalExact(1126.50m),
                CachedPaid = Money.FromDecimalExact(126.50m),
                CachedBalance = Money.FromDecimalExact(1000.00m),
                CachedPaymentStatus = PaymentSettlementStatus.Partial,
                Status = DocumentStatus.Validated,
                PostedAtUtc = null,
                ReversedAtUtc = null,
                ReversalReason = null,
                Notes = "Full 45-column round-trip verification",
                CreatedAtUtc = BaseTimestamp,
                UpdatedAtUtc = BaseTimestamp
            };

            voucherId = await repo.CreateDraftAsync(uow, fullHeader);
            await uow.CommitAsync();
        }

        VoucherHeaderRecord? loaded = await repo.GetByIdAsync(CompanyIdA, voucherId);
        Assert.NotNull(loaded);
        Assert.Equal(voucherId, loaded.VoucherId);
        Assert.Equal(seed.FyId, loaded.FinancialYearId);
        Assert.Equal(VoucherType.SalesReturn, loaded.VoucherType);
        Assert.Equal("CN-2026-0001", loaded.VoucherNumber);
        Assert.Equal(DefaultDocDate, loaded.VoucherDate);
        Assert.Equal(new DateOnly(2026, 5, 15), loaded.DueDate);
        Assert.Equal(seed.CustomerId, loaded.PartyId);
        Assert.Equal(seed.ExpenseCategoryId, loaded.ExpenseCategoryId);
        Assert.Equal(originalVoucherId, loaded.OriginalVoucherId);
        Assert.Equal("INV-2026-0001", loaded.OriginalVoucherNumber);
        Assert.Equal(new DateOnly(2026, 4, 10), loaded.OriginalVoucherDate);
        Assert.Equal("Acme Retail Pvt Ltd", loaded.PartyNameSnapshot);
        Assert.Equal("27AABCA1234A1Z5", loaded.PartyGstinSnapshot);
        Assert.Equal("27", loaded.PlaceOfSupplyCode);
        Assert.True(loaded.IsInterState);
        Assert.True(loaded.IsReverseCharge);
        Assert.True(loaded.IsTaxInclusive);
        Assert.Equal("{\"mode\":\"Nearest\",\"increment\":10000}", loaded.RoundingPolicyJson);
        Assert.Equal(Money.FromDecimalExact(1000.00m), loaded.Subtotal);
        Assert.Equal(Money.FromDecimalExact(50.00m), loaded.DiscountTotal);
        Assert.Equal(Money.FromDecimalExact(950.00m), loaded.TaxableTotal);
        Assert.Equal(Money.FromDecimalExact(85.50m), loaded.CgstTotal);
        Assert.Equal(Money.FromDecimalExact(85.50m), loaded.SgstTotal);
        Assert.Equal(Money.FromDecimalExact(171.00m), loaded.IgstTotal);
        Assert.Equal(Money.FromDecimalExact(9.50m), loaded.CessTotal);
        Assert.Equal(Money.FromDecimalExact(25.00m), loaded.ChargesTotal);
        Assert.Equal(Money.FromDecimalExact(-0.50m), loaded.RoundOff);
        Assert.Equal(seed.TdsRuleId, loaded.TdsRuleId);
        Assert.Equal(PercentageRate.FromPercent(2.00m), loaded.TdsPercentageSnapshot);
        Assert.Equal(Money.FromDecimalExact(19.00m), loaded.TdsAmount);
        Assert.Equal(seed.TcsRuleId, loaded.TcsRuleId);
        Assert.Equal(PercentageRate.FromPercent(0.10m), loaded.TcsPercentageSnapshot);
        Assert.Equal(Money.FromDecimalExact(1.00m), loaded.TcsAmount);
        Assert.Equal(Money.FromDecimalExact(1145.50m), loaded.GrandTotal);
        Assert.Equal(Money.FromDecimalExact(1126.50m), loaded.NetPartyAmount);
        Assert.Equal(Money.FromDecimalExact(126.50m), loaded.CachedPaid);
        Assert.Equal(Money.FromDecimalExact(1000.00m), loaded.CachedBalance);
        Assert.Equal(PaymentSettlementStatus.Partial, loaded.CachedPaymentStatus);
        Assert.Equal(DocumentStatus.Validated, loaded.Status);
        Assert.Null(loaded.PostedAtUtc);
        Assert.Null(loaded.ReversedAtUtc);
        Assert.Null(loaded.ReversalReason);
        Assert.Equal("Full 45-column round-trip verification", loaded.Notes);
        Assert.Equal(BaseTimestamp, loaded.CreatedAtUtc);
        Assert.Equal(BaseTimestamp, loaded.UpdatedAtUtc);

        VoucherHeaderRecord? byNumber = await repo.GetByNumberAsync(CompanyIdA, seed.FyId, VoucherType.SalesReturn, "CN-2026-0001");
        Assert.Equal(loaded, byNumber);

        // UpdateDraftHeaderAsync preserves created_at and updates mutable fields.
        DateTimeOffset later = BaseTimestamp.AddHours(2);
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            Assert.True(await repo.UpdateDraftHeaderAsync(uow, loaded with
            {
                Notes = "Updated draft note",
                CreatedAtUtc = later,
                UpdatedAtUtc = later
            }));

            VoucherHeaderRecord? inTx = await repo.GetByIdAsync(uow, voucherId);
            Assert.NotNull(inTx);
            Assert.Equal("Updated draft note", inTx.Notes);
            Assert.Equal(BaseTimestamp, inTx.CreatedAtUtc);
            Assert.Equal(later, inTx.UpdatedAtUtc);
            Assert.Equal(voucherId, (await repo.GetByNumberAsync(uow, seed.FyId, VoucherType.SalesReturn, "CN-2026-0001"))?.VoucherId);

            IReadOnlyList<VoucherHeaderRecord> allInTx = await repo.ListByFinancialYearAsync(uow, seed.FyId);
            Assert.Equal(2, allInTx.Count);
            await uow.CommitAsync();
        }

        Assert.Equal(2, (await repo.ListByFinancialYearAsync(CompanyIdA, seed.FyId)).Count);
        Assert.Single(await repo.ListByFinancialYearAsync(CompanyIdA, seed.FyId, voucherType: VoucherType.SalesReturn));
        Assert.Single(await repo.ListByFinancialYearAsync(CompanyIdA, seed.FyId, status: DocumentStatus.Validated));
        Assert.Single(await repo.ListByFinancialYearAsync(CompanyIdA, seed.FyId, voucherType: VoucherType.Sale, status: DocumentStatus.Draft));
    }

    // T-P93C1-02
    [Fact]
    public async Task T_P93C1_02_Voucher_AggregateChildrenCrudAndOwnershipEnforcement()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        VoucherRepository repo = new(workspace.UnitOfWorkFactory);

        long voucherId;
        long otherVoucherId;
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            voucherId = await repo.CreateDraftAsync(uow, CreateBaseVoucherHeader(seed.FyId, seed.CustomerId, "INV-AGG-01"));
            otherVoucherId = await repo.CreateDraftAsync(uow, CreateBaseVoucherHeader(seed.FyId, seed.CustomerId, "INV-AGG-02"));

            // Insert lines out of line_no order with default VoucherId = 0 to verify binding & ordering
            Assert.True(await repo.ReplaceDraftLinesAsync(uow, voucherId, [
                CreateSampleLine(seed, lineNo: 2, description: "Line Two", unitConversionScaled: 120_000L),
                CreateSampleLine(seed, lineNo: 1, description: "Line One", unitConversionScaled: 10_000L)
            ]));

            Assert.True(await repo.ReplaceDraftChargesAsync(uow, voucherId, [
                new VoucherChargeRecord
                {
                    ChargeName = "Freight",
                    SacCodeSnapshot = "9965",
                    CostTreatment = ChargeCostTreatment.CapitalizeToInventory,
                    TaxableAmount = Money.FromDecimalExact(100m),
                    TaxRateId = seed.TaxRateId,
                    GstPercentageSnapshot = PercentageRate.FromPercent(18m),
                    CgstAmount = Money.FromDecimalExact(9m),
                    SgstAmount = Money.FromDecimalExact(9m),
                    ItcEligibility = ItcEligibility.EligibleServices,
                    TotalAmount = Money.FromDecimalExact(118m)
                }
            ]));

            Assert.True(await repo.ReplaceDraftTaxBreakupsAsync(uow, voucherId, [
                new VoucherTaxBreakupRecord
                {
                    TaxType = GstTaxType.Gst,
                    GstPercentage = PercentageRate.FromPercent(18m),
                    CessPercentage = PercentageRate.Zero,
                    SupplyClassification = SupplyClassification.IntraState,
                    ItcEligibility = ItcEligibility.EligibleInputs,
                    TaxableAmount = Money.FromDecimalExact(1000m),
                    CgstAmount = Money.FromDecimalExact(90m),
                    SgstAmount = Money.FromDecimalExact(90m)
                }
            ]));

            // Reject mismatched child VoucherId ownership before mutating anything
            await Assert.ThrowsAsync<ArgumentException>(() => repo.ReplaceDraftLinesAsync(uow, voucherId, [
                CreateSampleLine(seed, lineNo: 1, description: "Cross-Voucher", voucherId: otherVoucherId)
            ]));
            await Assert.ThrowsAsync<ArgumentException>(() => repo.ReplaceDraftChargesAsync(uow, voucherId, [
                new VoucherChargeRecord { VoucherId = otherVoucherId, ChargeName = "Bad Charge" }
            ]));
            await Assert.ThrowsAsync<ArgumentException>(() => repo.ReplaceDraftTaxBreakupsAsync(uow, voucherId, [
                new VoucherTaxBreakupRecord
                {
                    VoucherId = otherVoucherId,
                    TaxType = GstTaxType.Gst,
                    SupplyClassification = SupplyClassification.IntraState,
                    ItcEligibility = ItcEligibility.EligibleInputs
                }
            ]));

            // Mid-replacement failure (duplicate line_no) rolls back local savepoint cleanly with zero partial mutation
            PersistenceConstraintViolationException dupEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.ReplaceDraftLinesAsync(uow, voucherId, [
                    CreateSampleLine(seed, lineNo: 1, description: "Replacement A"),
                    CreateSampleLine(seed, lineNo: 1, description: "Duplicate LineNo")
                ]));
            Assert.Equal(ConstraintViolationKind.Unique, dupEx.ViolationKind);

            VoucherAggregateRecord? inTxAgg = await repo.GetAggregateByIdAsync(uow, voucherId);
            Assert.NotNull(inTxAgg);
            Assert.Equal(2, inTxAgg.Lines.Count);
            Assert.Equal(["Line One", "Line Two"], inTxAgg.Lines.Select(l => l.DescriptionSnapshot));
            Assert.All(inTxAgg.Lines, l => Assert.Equal(voucherId, l.VoucherId));

            await uow.CommitAsync();
        }

        VoucherAggregateRecord? roAgg = await repo.GetAggregateByIdAsync(CompanyIdA, voucherId);
        Assert.NotNull(roAgg);
        Assert.Equal([1, 2], roAgg.Lines.Select(l => l.LineNo));
        Assert.Equal(["Line One", "Line Two"], roAgg.Lines.Select(l => l.DescriptionSnapshot));
        Assert.Single(roAgg.Charges);
        Assert.Equal("Freight", roAgg.Charges[0].ChargeName);
        Assert.Single(roAgg.TaxBreakups);
        Assert.Equal(SupplyClassification.IntraState, roAgg.TaxBreakups[0].SupplyClassification);
    }

    // T-P93C1-03
    [Fact]
    public async Task T_P93C1_03_VoucherLine_UnitConversionScaled_ExactInt64RoundTripAndInvalidRejection()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        VoucherRepository repo = new(workspace.UnitOfWorkFactory);

        long voucherId;
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            voucherId = await repo.CreateDraftAsync(uow, CreateBaseVoucherHeader(seed.FyId, seed.CustomerId, "INV-CONV-01"));

            // Default UnitConversionScaled must be 10_000L (DEC-P93C-04 Option B)
            VoucherLineRecord defaultLine = new()
            {
                LineNo = 3,
                ItemId = seed.ItemId,
                DescriptionSnapshot = "Default 10_000L",
                UnitId = seed.UnitId,
                Quantity = Quantity.FromDecimalExact(1m, 0)
            };
            Assert.Equal(10_000L, defaultLine.UnitConversionScaled);

            Assert.True(await repo.ReplaceDraftLinesAsync(uow, voucherId, [
                CreateSampleLine(seed, lineNo: 1, description: "Min 1L", unitConversionScaled: 1L),
                CreateSampleLine(seed, lineNo: 2, description: "Half 5_000L", unitConversionScaled: 5_000L),
                defaultLine,
                CreateSampleLine(seed, lineNo: 4, description: "Box 120_000L", unitConversionScaled: 120_000L),
                CreateSampleLine(seed, lineNo: 5, description: "Max Int64", unitConversionScaled: long.MaxValue)
            ]));

            // Invalid <= 0 values must fail CHECK constraint with zero partial mutation
            foreach (long invalidScaled in new[] { 0L, -1L, long.MinValue })
            {
                PersistenceConstraintViolationException checkEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                    () => repo.ReplaceDraftLinesAsync(uow, voucherId, [
                        CreateSampleLine(seed, lineNo: 1, description: "Invalid", unitConversionScaled: invalidScaled)
                    ]));
                Assert.Equal(ConstraintViolationKind.Check, checkEx.ViolationKind);
            }

            await uow.CommitAsync();
        }

        VoucherAggregateRecord? agg = await repo.GetAggregateByIdAsync(CompanyIdA, voucherId);
        Assert.NotNull(agg);
        Assert.Equal([1L, 5_000L, 10_000L, 120_000L, long.MaxValue], agg.Lines.Select(l => l.UnitConversionScaled));
    }

    // T-P93C1-04
    [Fact]
    public async Task T_P93C1_04_Voucher_DeleteDraftCascadesAllChildTables()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        VoucherRepository repo = new(workspace.UnitOfWorkFactory);

        long voucherId;
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            voucherId = await repo.CreateDraftAsync(uow, CreateBaseVoucherHeader(seed.FyId, seed.CustomerId, "INV-DEL-01"));
            await repo.ReplaceDraftLinesAsync(uow, voucherId, [CreateSampleLine(seed, 1, "Cascaded Line")]);
            await repo.ReplaceDraftChargesAsync(uow, voucherId, [new VoucherChargeRecord { ChargeName = "Cascaded Charge" }]);
            await repo.ReplaceDraftTaxBreakupsAsync(uow, voucherId, [
                new VoucherTaxBreakupRecord
                {
                    TaxType = GstTaxType.Gst,
                    SupplyClassification = SupplyClassification.IntraState,
                    ItcEligibility = ItcEligibility.EligibleInputs
                }
            ]);

            Assert.True(await repo.DeleteDraftAsync(uow, voucherId));
            Assert.Null(await repo.GetByIdAsync(uow, voucherId));
            await uow.CommitAsync();
        }

        await AssertChildRowCountsZeroAsync(workspace, CompanyIdA, voucherId);
    }

    // T-P93C1-05 (DEC-P93C1-PO-01, Posting-vs-Persistence Boundary §7.6)
    [Fact]
    public async Task T_P93C1_05_Voucher_MarkPostedNarrowTransition_DoublePostRejectionAndZeroSideEffects()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        VoucherRepository repo = new(workspace.UnitOfWorkFactory);

        long draftId;
        long validatedId;
        DateTimeOffset postedAt = BaseTimestamp.AddMinutes(30);
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            draftId = await repo.CreateDraftAsync(uow, CreateBaseVoucherHeader(seed.FyId, seed.CustomerId, "INV-POST-01"));
            validatedId = await repo.CreateDraftAsync(uow, CreateBaseVoucherHeader(seed.FyId, seed.CustomerId, "INV-POST-02") with
            {
                Status = DocumentStatus.Validated
            });

            Assert.True(await repo.MarkPostedAsync(uow, draftId, postedAt, postedAt));
            Assert.True(await repo.MarkPostedAsync(uow, validatedId, postedAt, postedAt));

            // DEC-P93C1-PO-01: Calling MarkPostedAsync on an already-Posted voucher must throw InvalidOperationException.
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => repo.MarkPostedAsync(uow, draftId, postedAt.AddMinutes(5), postedAt.AddMinutes(5)));

            await uow.CommitAsync();
        }

        VoucherHeaderRecord? posted = await repo.GetByIdAsync(CompanyIdA, draftId);
        Assert.NotNull(posted);
        Assert.Equal(DocumentStatus.Posted, posted.Status);
        Assert.Equal(postedAt, posted.PostedAtUtc);

        await AssertZeroPostingSideEffectRowsAsync(workspace, CompanyIdA);
    }

    // T-P93C1-06 (DEC-P93C1-PO-02, DEC-M225-03)
    [Fact]
    public async Task T_P93C1_06_Voucher_UpdateSettlementCachesStatusMatrixAndListOpenByParty()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        VoucherRepository repo = new(workspace.UnitOfWorkFactory);

        long draftId;
        long validatedId;
        long openPostedId;
        long paidPostedId;
        long reversedId;
        long cancelledId;
        DateTimeOffset t1 = BaseTimestamp.AddHours(1);

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            draftId = await repo.CreateDraftAsync(uow, CreateBaseVoucherHeader(seed.FyId, seed.CustomerId, "INV-CACHE-DRAFT"));
            validatedId = await repo.CreateDraftAsync(uow, CreateBaseVoucherHeader(seed.FyId, seed.CustomerId, "INV-CACHE-VAL") with
            {
                Status = DocumentStatus.Validated
            });
            openPostedId = await repo.CreateDraftAsync(uow, CreateBaseVoucherHeader(seed.FyId, seed.CustomerId, "INV-CACHE-OPEN"));
            paidPostedId = await repo.CreateDraftAsync(uow, CreateBaseVoucherHeader(seed.FyId, seed.CustomerId, "INV-CACHE-PAID"));
            reversedId = await repo.CreateDraftAsync(uow, CreateBaseVoucherHeader(seed.FyId, seed.CustomerId, "INV-CACHE-REV"));
            cancelledId = await repo.CreateDraftAsync(uow, CreateBaseVoucherHeader(seed.FyId, seed.CustomerId, "INV-CACHE-CANC"));

            // DEC-P93C1-PO-02: Draft and Validated must be rejected with InvalidOperationException
            await Assert.ThrowsAsync<InvalidOperationException>(() => repo.UpdateSettlementCachesAsync(
                uow, draftId, Money.FromDecimalExact(100m), Money.FromDecimalExact(900m), PaymentSettlementStatus.Partial, t1));
            await Assert.ThrowsAsync<InvalidOperationException>(() => repo.UpdateSettlementCachesAsync(
                uow, validatedId, Money.FromDecimalExact(100m), Money.FromDecimalExact(900m), PaymentSettlementStatus.Partial, t1));

            await repo.MarkPostedAsync(uow, openPostedId, t1, t1);
            await repo.MarkPostedAsync(uow, paidPostedId, t1, t1);
            await repo.MarkPostedAsync(uow, reversedId, t1, t1);
            await repo.MarkPostedAsync(uow, cancelledId, t1, t1);

            // DEC-P93C1-PO-02: Posted permitted subject to SQLite CHECK constraints
            Assert.True(await repo.UpdateSettlementCachesAsync(
                uow, openPostedId, Money.FromDecimalExact(400m), Money.FromDecimalExact(600m), PaymentSettlementStatus.Partial, t1.AddMinutes(5)));
            Assert.True(await repo.UpdateSettlementCachesAsync(
                uow, paidPostedId, Money.FromDecimalExact(1000m), Money.Zero, PaymentSettlementStatus.Paid, t1.AddMinutes(5)));

            // SQLite CHECK: cached_balance_money_scaled <= net_party_amount_money_scaled
            PersistenceConstraintViolationException checkEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.UpdateSettlementCachesAsync(
                    uow, openPostedId, Money.Zero, Money.FromDecimalExact(1500m), PaymentSettlementStatus.Unpaid, t1.AddMinutes(6)));
            Assert.Equal(ConstraintViolationKind.Check, checkEx.ViolationKind);

            // DEC-P93C1-PO-02: Reversed and Cancelled must be rejected by existing SQLite DOC_IMMUTABLE triggers
            await repo.MarkReversedOrCancelledAsync(uow, reversedId, DocumentStatus.Reversed, t1.AddMinutes(10), "Reversal test", t1.AddMinutes(10));
            await repo.MarkReversedOrCancelledAsync(uow, cancelledId, DocumentStatus.Cancelled, t1.AddMinutes(10), "Cancel test", t1.AddMinutes(10));

            PersistenceConstraintViolationException revEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.UpdateSettlementCachesAsync(
                    uow, reversedId, Money.FromDecimalExact(100m), Money.FromDecimalExact(900m), PaymentSettlementStatus.Partial, t1.AddMinutes(12)));
            Assert.Equal("DOC_IMMUTABLE", revEx.TriggerCode);

            PersistenceConstraintViolationException cancEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.UpdateSettlementCachesAsync(
                    uow, cancelledId, Money.FromDecimalExact(100m), Money.FromDecimalExact(900m), PaymentSettlementStatus.Partial, t1.AddMinutes(12)));
            Assert.Equal("DOC_IMMUTABLE", cancEx.TriggerCode);

            IReadOnlyList<VoucherHeaderRecord> openInTx = await repo.ListOpenByPartyAsync(uow, seed.CustomerId);
            Assert.Single(openInTx);
            Assert.Equal(openPostedId, openInTx[0].VoucherId);

            await uow.CommitAsync();
        }

        IReadOnlyList<VoucherHeaderRecord> openRo = await repo.ListOpenByPartyAsync(CompanyIdA, seed.CustomerId);
        Assert.Single(openRo);
        Assert.Equal(openPostedId, openRo[0].VoucherId);
        Assert.Equal(Money.FromDecimalExact(600m), openRo[0].CachedBalance);
        Assert.Equal(PaymentSettlementStatus.Partial, openRo[0].CachedPaymentStatus);
    }

    // T-P93C1-07
    [Fact]
    public async Task T_P93C1_07_Voucher_MarkReversedOrCancelledLifecycleTransitions()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        VoucherRepository repo = new(workspace.UnitOfWorkFactory);

        DateTimeOffset tPost = BaseTimestamp.AddHours(1);
        DateTimeOffset tRev = BaseTimestamp.AddHours(2);

        long draftCancelId;
        long postedRevId;
        long postedCancelId;
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            draftCancelId = await repo.CreateDraftAsync(uow, CreateBaseVoucherHeader(seed.FyId, seed.CustomerId, "INV-LC-01"));
            postedRevId = await repo.CreateDraftAsync(uow, CreateBaseVoucherHeader(seed.FyId, seed.CustomerId, "INV-LC-02"));
            postedCancelId = await repo.CreateDraftAsync(uow, CreateBaseVoucherHeader(seed.FyId, seed.CustomerId, "INV-LC-03"));

            // Draft -> Reversed rejected (DOC_INVALID_TRANSITION)
            PersistenceConstraintViolationException invalidEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.MarkReversedOrCancelledAsync(uow, draftCancelId, DocumentStatus.Reversed, tRev, "Invalid", tRev));
            Assert.Equal("DOC_INVALID_TRANSITION", invalidEx.TriggerCode);

            // Draft -> Cancelled succeeds
            Assert.True(await repo.MarkReversedOrCancelledAsync(uow, draftCancelId, DocumentStatus.Cancelled, tRev, "Abandoned draft", tRev));

            // Posted -> Reversed and Posted -> Cancelled preserve posted_at
            await repo.MarkPostedAsync(uow, postedRevId, tPost, tPost);
            await repo.MarkPostedAsync(uow, postedCancelId, tPost, tPost);
            Assert.True(await repo.MarkReversedOrCancelledAsync(uow, postedRevId, DocumentStatus.Reversed, tRev, "Wrong party", tRev));
            Assert.True(await repo.MarkReversedOrCancelledAsync(uow, postedCancelId, DocumentStatus.Cancelled, tRev, "Cancelled post", tRev));

            // Terminal rows cannot transition or be re-posted (DOC_IMMUTABLE)
            PersistenceConstraintViolationException termEx1 = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.MarkReversedOrCancelledAsync(uow, postedRevId, DocumentStatus.Cancelled, tRev.AddMinutes(5), "Again", tRev.AddMinutes(5)));
            Assert.Equal("DOC_IMMUTABLE", termEx1.TriggerCode);

            PersistenceConstraintViolationException termEx2 = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.MarkPostedAsync(uow, postedRevId, tRev.AddMinutes(5), tRev.AddMinutes(5)));
            Assert.Equal("DOC_IMMUTABLE", termEx2.TriggerCode);

            await uow.CommitAsync();
        }

        VoucherHeaderRecord? revLoaded = await repo.GetByIdAsync(CompanyIdA, postedRevId);
        Assert.NotNull(revLoaded);
        Assert.Equal(DocumentStatus.Reversed, revLoaded.Status);
        Assert.Equal(tPost, revLoaded.PostedAtUtc);
        Assert.Equal(tRev, revLoaded.ReversedAtUtc);
        Assert.Equal("Wrong party", revLoaded.ReversalReason);

        VoucherHeaderRecord? cancLoaded = await repo.GetByIdAsync(CompanyIdA, postedCancelId);
        Assert.NotNull(cancLoaded);
        Assert.Equal(DocumentStatus.Cancelled, cancLoaded.Status);
        Assert.Equal(tPost, cancLoaded.PostedAtUtc);
    }

    // T-P93C1-08 (DEC-P93C1-PO-03)
    [Fact]
    public async Task T_P93C1_08_Voucher_PostedReversedCancelledImmutabilityAndEmptyReplacementGuard()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        VoucherRepository repo = new(workspace.UnitOfWorkFactory);

        DateTimeOffset t1 = BaseTimestamp.AddHours(1);
        long postedId;
        long reversedId;
        long cancelledId;

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            postedId = await CreateVoucherWithChildrenAsync(repo, uow, seed, "INV-IMM-POST");
            reversedId = await CreateVoucherWithChildrenAsync(repo, uow, seed, "INV-IMM-REV");
            cancelledId = await CreateVoucherWithChildrenAsync(repo, uow, seed, "INV-IMM-CANC");

            await repo.MarkPostedAsync(uow, postedId, t1, t1);
            await repo.MarkPostedAsync(uow, reversedId, t1, t1);
            await repo.MarkPostedAsync(uow, cancelledId, t1, t1);
            await repo.MarkReversedOrCancelledAsync(uow, reversedId, DocumentStatus.Reversed, t1.AddMinutes(5), "Rev", t1.AddMinutes(5));
            await repo.MarkReversedOrCancelledAsync(uow, cancelledId, DocumentStatus.Cancelled, t1.AddMinutes(5), "Canc", t1.AddMinutes(5));

            foreach (long immutableId in new[] { postedId, reversedId, cancelledId })
            {
                VoucherHeaderRecord existing = (await repo.GetByIdAsync(uow, immutableId))!;

                // Header edit & delete hit DOC_IMMUTABLE
                PersistenceConstraintViolationException hdrEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                    () => repo.UpdateDraftHeaderAsync(uow, existing with { PartyNameSnapshot = "Tampered", UpdatedAtUtc = t1.AddMinutes(10) }));
                Assert.Equal("DOC_IMMUTABLE", hdrEx.TriggerCode);

                PersistenceConstraintViolationException delEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                    () => repo.DeleteDraftAsync(uow, immutableId));
                Assert.Equal("DOC_IMMUTABLE", delEx.TriggerCode);

                // Non-empty child replacements hit SQLite DOC_IMMUTABLE triggers
                PersistenceConstraintViolationException lineEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                    () => repo.ReplaceDraftLinesAsync(uow, immutableId, [CreateSampleLine(seed, 1, "Tampered Line")]));
                Assert.Equal("DOC_IMMUTABLE", lineEx.TriggerCode);

                PersistenceConstraintViolationException chargeEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                    () => repo.ReplaceDraftChargesAsync(uow, immutableId, [new VoucherChargeRecord { ChargeName = "Tampered Charge" }]));
                Assert.Equal("DOC_IMMUTABLE", chargeEx.TriggerCode);

                PersistenceConstraintViolationException taxEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                    () => repo.ReplaceDraftTaxBreakupsAsync(uow, immutableId, [
                        new VoucherTaxBreakupRecord
                        {
                            TaxType = GstTaxType.Gst,
                            SupplyClassification = SupplyClassification.IntraState,
                            ItcEligibility = ItcEligibility.EligibleInputs
                        }
                    ]));
                Assert.Equal("DOC_IMMUTABLE", taxEx.TriggerCode);

                // DEC-P93C1-PO-03: Empty replacement lists on Posted, Reversed, and Cancelled parents MUST throw InvalidOperationException
                await Assert.ThrowsAsync<InvalidOperationException>(() => repo.ReplaceDraftLinesAsync(uow, immutableId, []));
                await Assert.ThrowsAsync<InvalidOperationException>(() => repo.ReplaceDraftChargesAsync(uow, immutableId, []));
                await Assert.ThrowsAsync<InvalidOperationException>(() => repo.ReplaceDraftTaxBreakupsAsync(uow, immutableId, []));
            }

            await uow.CommitAsync();
        }

        // Verify original child rows remain 100% intact across all three immutable documents
        foreach (long immutableId in new[] { postedId, reversedId, cancelledId })
        {
            VoucherAggregateRecord? agg = await repo.GetAggregateByIdAsync(CompanyIdA, immutableId);
            Assert.NotNull(agg);
            Assert.Single(agg.Lines);
            Assert.Single(agg.Charges);
            Assert.Single(agg.TaxBreakups);
        }
    }

    // T-P93C1-09
    [Fact]
    public async Task T_P93C1_09_Voucher_InsertFyUniquenessForeignKeyAndEnumGuards()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        VoucherRepository repo = new(workspace.UnitOfWorkFactory);

        await using IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA);
        await uow.BeginImmediateAsync();

        // Insert as Posted -> DOC_INSERT_DRAFT_ONLY
        PersistenceConstraintViolationException draftOnlyEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.CreateDraftAsync(uow, CreateBaseVoucherHeader(seed.FyId, seed.CustomerId, "INV-G-01") with { Status = DocumentStatus.Posted }));
        Assert.Equal("DOC_INSERT_DRAFT_ONLY", draftOnlyEx.TriggerCode);

        // Locked FY -> FY_LOCKED
        PersistenceConstraintViolationException lockedEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.CreateDraftAsync(uow, CreateBaseVoucherHeader(seed.LockedFyId, seed.CustomerId, "INV-G-02") with
            {
                VoucherDate = new DateOnly(2025, 5, 1)
            }));
        Assert.Equal("FY_LOCKED", lockedEx.TriggerCode);

        // Out-of-range date -> FY_DATE_RANGE
        PersistenceConstraintViolationException dateEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.CreateDraftAsync(uow, CreateBaseVoucherHeader(seed.FyId, seed.CustomerId, "INV-G-03") with
            {
                VoucherDate = new DateOnly(2028, 1, 1)
            }));
        Assert.Equal("FY_DATE_RANGE", dateEx.TriggerCode);

        // Duplicate (fy, type, number) -> Unique
        await repo.CreateDraftAsync(uow, CreateBaseVoucherHeader(seed.FyId, seed.CustomerId, "INV-G-DUP"));
        PersistenceConstraintViolationException dupEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.CreateDraftAsync(uow, CreateBaseVoucherHeader(seed.FyId, seed.CustomerId, "INV-G-DUP")));
        Assert.Equal(ConstraintViolationKind.Unique, dupEx.ViolationKind);

        // Invalid FK -> ForeignKey
        PersistenceConstraintViolationException fkEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.CreateDraftAsync(uow, CreateBaseVoucherHeader(seed.FyId, 999_999L, "INV-G-FK")));
        Assert.Equal(ConstraintViolationKind.ForeignKey, fkEx.ViolationKind);

        // Undefined enum -> ArgumentOutOfRangeException
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => repo.CreateDraftAsync(uow, CreateBaseVoucherHeader(seed.FyId, seed.CustomerId, "INV-G-ENUM") with
            {
                VoucherType = (VoucherType)999
            }));

        await uow.RollbackAsync();
    }

    // T-P93C1-10
    [Fact]
    public async Task T_P93C1_10_Payment_PositiveCashCrudAllFourModesAndListByParty()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        PaymentRepository repo = new(workspace.UnitOfWorkFactory);

        PaymentMode[] modes = [PaymentMode.Cash, PaymentMode.BankTransfer, PaymentMode.Upi, PaymentMode.Card];
        long[] ids = new long[modes.Length];

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            for (int i = 0; i < modes.Length; i++)
            {
                ids[i] = await repo.CreateDraftAsync(uow, new PaymentRecord
                {
                    FinancialYearId = seed.FyId,
                    PaymentType = PaymentType.Receipt,
                    PaymentNumber = $"RCP-2026-000{i + 1}",
                    PaymentDate = DefaultDocDate.AddDays(i),
                    PartyId = seed.CustomerId,
                    AccountId = seed.CashAccountId,
                    PaymentMode = modes[i],
                    ReferenceNumber = $"REF-{i + 1}",
                    Amount = Money.FromDecimalExact(500.00m + i * 10m),
                    Discount = Money.FromDecimalExact(5.00m),
                    WriteOff = Money.FromDecimalExact(0.25m),
                    WithholdingTax = Money.FromDecimalExact(10.00m),
                    CachedUnallocated = Money.FromDecimalExact(500.00m + i * 10m),
                    Status = DocumentStatus.Draft,
                    Notes = $"Mode {modes[i]}",
                    CreatedAtUtc = BaseTimestamp,
                    UpdatedAtUtc = BaseTimestamp
                });
            }

            await uow.CommitAsync();
        }

        PaymentRecord? first = await repo.GetByIdAsync(CompanyIdA, ids[0]);
        Assert.NotNull(first);
        Assert.Equal(PaymentType.Receipt, first.PaymentType);
        Assert.Equal("RCP-2026-0001", first.PaymentNumber);
        Assert.Equal(seed.CashAccountId, first.AccountId);
        Assert.Equal(PaymentMode.Cash, first.PaymentMode);
        Assert.Equal("REF-1", first.ReferenceNumber);
        Assert.Equal(Money.FromDecimalExact(500.00m), first.Amount);
        Assert.Equal(Money.FromDecimalExact(5.00m), first.Discount);
        Assert.Equal(Money.FromDecimalExact(0.25m), first.WriteOff);
        Assert.Equal(Money.FromDecimalExact(10.00m), first.WithholdingTax);
        Assert.Equal(Money.FromDecimalExact(500.00m), first.CachedUnallocated);
        Assert.Equal(first, await repo.GetByNumberAsync(CompanyIdA, seed.FyId, PaymentType.Receipt, "RCP-2026-0001"));
        Assert.Equal(4, (await repo.ListByPartyAsync(CompanyIdA, seed.CustomerId)).Count);

        // UpdateDraftAsync preserves created_at; DeleteDraftAsync removes unallocated draft
        DateTimeOffset later = BaseTimestamp.AddHours(3);
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            Assert.True(await repo.UpdateDraftAsync(uow, first with
            {
                Notes = "Updated payment draft",
                CreatedAtUtc = later,
                UpdatedAtUtc = later
            }));

            PaymentRecord? updated = await repo.GetByIdAsync(uow, ids[0]);
            Assert.NotNull(updated);
            Assert.Equal("Updated payment draft", updated.Notes);
            Assert.Equal(BaseTimestamp, updated.CreatedAtUtc);
            Assert.Equal(later, updated.UpdatedAtUtc);

            Assert.True(await repo.DeleteDraftAsync(uow, ids[3]));
            Assert.Null(await repo.GetByIdAsync(uow, ids[3]));
            await uow.CommitAsync();
        }

        Assert.Equal(3, (await repo.ListByPartyAsync(CompanyIdA, seed.CustomerId, PaymentType.Receipt, DocumentStatus.Draft)).Count);
    }

    // T-P93C1-11 (DEC-P9-05 Option A)
    [Fact]
    public async Task T_P93C1_11_Payment_ZeroCashSettlementAdjustmentLifecycle()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        PaymentRepository repo = new(workspace.UnitOfWorkFactory);

        DateTimeOffset tPost = BaseTimestamp.AddHours(1);
        DateTimeOffset tRev = BaseTimestamp.AddHours(2);
        long discountAdjId;
        long writeOffAdjId;

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            discountAdjId = await repo.CreateDraftAsync(uow, new PaymentRecord
            {
                FinancialYearId = seed.FyId,
                PaymentType = PaymentType.Receipt,
                PaymentNumber = "ADJ-DISC-01",
                PaymentDate = DefaultDocDate,
                PartyId = seed.CustomerId,
                AccountId = null,
                PaymentMode = PaymentMode.SettlementAdjustment,
                Amount = Money.Zero,
                Discount = Money.FromDecimalExact(50.00m),
                WriteOff = Money.Zero,
                WithholdingTax = Money.Zero,
                CachedUnallocated = Money.Zero,
                Notes = "Discount-only settlement adjustment",
                CreatedAtUtc = BaseTimestamp,
                UpdatedAtUtc = BaseTimestamp
            });

            writeOffAdjId = await repo.CreateDraftAsync(uow, new PaymentRecord
            {
                FinancialYearId = seed.FyId,
                PaymentType = PaymentType.Receipt,
                PaymentNumber = "ADJ-WO-01",
                PaymentDate = DefaultDocDate,
                PartyId = seed.CustomerId,
                AccountId = null,
                PaymentMode = PaymentMode.SettlementAdjustment,
                Amount = Money.Zero,
                Discount = Money.Zero,
                WriteOff = Money.FromDecimalExact(0.0005m),
                WithholdingTax = Money.Zero,
                CachedUnallocated = Money.Zero,
                Notes = "Dust write-off settlement adjustment",
                CreatedAtUtc = BaseTimestamp,
                UpdatedAtUtc = BaseTimestamp
            });

            Assert.True(await repo.MarkPostedAsync(uow, discountAdjId, tPost, tPost));
            Assert.True(await repo.MarkPostedAsync(uow, writeOffAdjId, tPost, tPost));
            Assert.True(await repo.MarkReversedOrCancelledAsync(uow, discountAdjId, DocumentStatus.Reversed, tRev));

            await uow.CommitAsync();
        }

        PaymentRecord? reversed = await repo.GetByIdAsync(CompanyIdA, discountAdjId);
        Assert.NotNull(reversed);
        Assert.Null(reversed.AccountId);
        Assert.Equal(PaymentMode.SettlementAdjustment, reversed.PaymentMode);
        Assert.Equal(DocumentStatus.Reversed, reversed.Status);
        Assert.Equal(tPost, reversed.PostedAtUtc);

        await AssertZeroPostingSideEffectRowsAsync(workspace, CompanyIdA);
    }

    // T-P93C1-12 (DEC-P9-05 table CHECKs)
    [Fact]
    public async Task T_P93C1_12_Payment_DecP905CheckConstraintViolations()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        PaymentRepository repo = new(workspace.UnitOfWorkFactory);

        PaymentRecord[] invalidPayments =
        [
            // Positive cash with null AccountId
            new PaymentRecord
            {
                FinancialYearId = seed.FyId, PaymentType = PaymentType.Receipt, PaymentNumber = "CHK-1", PaymentDate = DefaultDocDate,
                PartyId = seed.CustomerId, AccountId = null, PaymentMode = PaymentMode.Cash, Amount = Money.FromDecimalExact(100m),
                CreatedAtUtc = BaseTimestamp, UpdatedAtUtc = BaseTimestamp
            },
            // Positive cash with SettlementAdjustment mode
            new PaymentRecord
            {
                FinancialYearId = seed.FyId, PaymentType = PaymentType.Receipt, PaymentNumber = "CHK-2", PaymentDate = DefaultDocDate,
                PartyId = seed.CustomerId, AccountId = seed.CashAccountId, PaymentMode = PaymentMode.SettlementAdjustment, Amount = Money.FromDecimalExact(100m),
                CreatedAtUtc = BaseTimestamp, UpdatedAtUtc = BaseTimestamp
            },
            // Zero cash with non-null AccountId
            new PaymentRecord
            {
                FinancialYearId = seed.FyId, PaymentType = PaymentType.Receipt, PaymentNumber = "CHK-3", PaymentDate = DefaultDocDate,
                PartyId = seed.CustomerId, AccountId = seed.CashAccountId, PaymentMode = PaymentMode.SettlementAdjustment, Amount = Money.Zero,
                Discount = Money.FromDecimalExact(10m), CreatedAtUtc = BaseTimestamp, UpdatedAtUtc = BaseTimestamp
            },
            // Zero cash with non-zero cached_unallocated
            new PaymentRecord
            {
                FinancialYearId = seed.FyId, PaymentType = PaymentType.Receipt, PaymentNumber = "CHK-4", PaymentDate = DefaultDocDate,
                PartyId = seed.CustomerId, AccountId = null, PaymentMode = PaymentMode.SettlementAdjustment, Amount = Money.Zero,
                Discount = Money.FromDecimalExact(10m), CachedUnallocated = Money.FromDecimalExact(1m), CreatedAtUtc = BaseTimestamp, UpdatedAtUtc = BaseTimestamp
            },
            // Zero cash with non-zero withholding_tax
            new PaymentRecord
            {
                FinancialYearId = seed.FyId, PaymentType = PaymentType.Receipt, PaymentNumber = "CHK-5", PaymentDate = DefaultDocDate,
                PartyId = seed.CustomerId, AccountId = null, PaymentMode = PaymentMode.SettlementAdjustment, Amount = Money.Zero,
                Discount = Money.FromDecimalExact(10m), WithholdingTax = Money.FromDecimalExact(1m), CreatedAtUtc = BaseTimestamp, UpdatedAtUtc = BaseTimestamp
            },
            // amount + discount + write_off == 0
            new PaymentRecord
            {
                FinancialYearId = seed.FyId, PaymentType = PaymentType.Receipt, PaymentNumber = "CHK-6", PaymentDate = DefaultDocDate,
                PartyId = seed.CustomerId, AccountId = null, PaymentMode = PaymentMode.SettlementAdjustment, Amount = Money.Zero,
                CreatedAtUtc = BaseTimestamp, UpdatedAtUtc = BaseTimestamp
            }
        ];

        await using IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA);
        await uow.BeginImmediateAsync();

        foreach (PaymentRecord invalid in invalidPayments)
        {
            PersistenceConstraintViolationException checkEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.CreateDraftAsync(uow, invalid));
            Assert.Equal(ConstraintViolationKind.Check, checkEx.ViolationKind);
        }

        await uow.RollbackAsync();
    }

    // T-P93C1-13 (DEC-P93C1-PO-02, DEC-P9-05)
    [Fact]
    public async Task T_P93C1_13_Payment_AllocationsMultiVoucherSettlementAndUpdateCachedUnallocatedStatusMatrix()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        VoucherRepository voucherRepo = new(workspace.UnitOfWorkFactory);
        PaymentRepository paymentRepo = new(workspace.UnitOfWorkFactory);

        DateTimeOffset t1 = BaseTimestamp.AddHours(1);
        long v1Id;
        long v2Id;
        long cashPayId;
        long adjPayId;
        long draftPayId;
        long validatedPayId;
        long reversedPayId;
        long cancelledPayId;

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            v1Id = await voucherRepo.CreateDraftAsync(uow, CreateBaseVoucherHeader(seed.FyId, seed.CustomerId, "INV-AL-01"));
            v2Id = await voucherRepo.CreateDraftAsync(uow, CreateBaseVoucherHeader(seed.FyId, seed.CustomerId, "INV-AL-02"));
            await voucherRepo.MarkPostedAsync(uow, v1Id, t1, t1);
            await voucherRepo.MarkPostedAsync(uow, v2Id, t1, t1);

            cashPayId = await paymentRepo.CreateDraftAsync(uow, CreateBaseCashPayment(seed, "RCP-AL-01", 1500m));
            adjPayId = await paymentRepo.CreateDraftAsync(uow, new PaymentRecord
            {
                FinancialYearId = seed.FyId,
                PaymentType = PaymentType.Receipt,
                PaymentNumber = "ADJ-AL-01",
                PaymentDate = DefaultDocDate,
                PartyId = seed.CustomerId,
                AccountId = null,
                PaymentMode = PaymentMode.SettlementAdjustment,
                Amount = Money.Zero,
                Discount = Money.FromDecimalExact(25m),
                WriteOff = Money.FromDecimalExact(5m),
                CreatedAtUtc = BaseTimestamp,
                UpdatedAtUtc = BaseTimestamp
            });
            draftPayId = await paymentRepo.CreateDraftAsync(uow, CreateBaseCashPayment(seed, "RCP-UNALLOC-DRAFT", 500m));
            validatedPayId = await paymentRepo.CreateDraftAsync(uow, CreateBaseCashPayment(seed, "RCP-UNALLOC-VAL", 500m) with
            {
                Status = DocumentStatus.Validated
            });
            reversedPayId = await paymentRepo.CreateDraftAsync(uow, CreateBaseCashPayment(seed, "RCP-UNALLOC-REV", 500m));
            cancelledPayId = await paymentRepo.CreateDraftAsync(uow, CreateBaseCashPayment(seed, "RCP-UNALLOC-CANC", 500m));

            // DEC-P93C1-PO-02: UpdateCachedUnallocatedAsync rejects Draft and Validated with InvalidOperationException
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => paymentRepo.UpdateCachedUnallocatedAsync(uow, draftPayId, Money.FromDecimalExact(100m), t1));
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => paymentRepo.UpdateCachedUnallocatedAsync(uow, validatedPayId, Money.FromDecimalExact(100m), t1));

            await paymentRepo.MarkPostedAsync(uow, cashPayId, t1, t1);
            await paymentRepo.MarkPostedAsync(uow, adjPayId, t1, t1);
            await paymentRepo.MarkPostedAsync(uow, reversedPayId, t1, t1);
            await paymentRepo.MarkPostedAsync(uow, cancelledPayId, t1, t1);

            // Multi-voucher positive-cash + discount + write-off allocations
            await paymentRepo.AddAllocationAsync(uow, new PaymentAllocationRecord
            {
                PaymentId = cashPayId,
                VoucherId = v1Id,
                AllocatedAmount = Money.FromDecimalExact(900m),
                DiscountAmount = Money.FromDecimalExact(10m),
                WriteOffAmount = Money.FromDecimalExact(0.50m),
                AllocationDate = DefaultDocDate,
                CreatedAtUtc = t1
            });
            await paymentRepo.AddAllocationAsync(uow, new PaymentAllocationRecord
            {
                PaymentId = cashPayId,
                VoucherId = v2Id,
                AllocatedAmount = Money.FromDecimalExact(500m),
                AllocationDate = DefaultDocDate,
                CreatedAtUtc = t1
            });

            // Zero-cash SettlementAdjustment allocation
            await paymentRepo.AddAllocationAsync(uow, new PaymentAllocationRecord
            {
                PaymentId = adjPayId,
                VoucherId = v2Id,
                AllocatedAmount = Money.Zero,
                DiscountAmount = Money.FromDecimalExact(25m),
                WriteOffAmount = Money.FromDecimalExact(5m),
                AllocationDate = DefaultDocDate,
                CreatedAtUtc = t1
            });

            // DEC-P93C1-PO-02: Posted positive-cash update succeeds; zero-cash payment non-zero unallocated fails CHECK
            Assert.True(await paymentRepo.UpdateCachedUnallocatedAsync(uow, cashPayId, Money.FromDecimalExact(100m), t1.AddMinutes(5)));
            PersistenceConstraintViolationException zeroCashCheck = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => paymentRepo.UpdateCachedUnallocatedAsync(uow, adjPayId, Money.FromDecimalExact(10m), t1.AddMinutes(5)));
            Assert.Equal(ConstraintViolationKind.Check, zeroCashCheck.ViolationKind);

            // DEC-P93C1-PO-02: Reversed and Cancelled payments hit SQLite DOC_IMMUTABLE trigger
            await paymentRepo.MarkReversedOrCancelledAsync(uow, reversedPayId, DocumentStatus.Reversed, t1.AddMinutes(10));
            await paymentRepo.MarkReversedOrCancelledAsync(uow, cancelledPayId, DocumentStatus.Cancelled, t1.AddMinutes(10));

            PersistenceConstraintViolationException revEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => paymentRepo.UpdateCachedUnallocatedAsync(uow, reversedPayId, Money.FromDecimalExact(50m), t1.AddMinutes(12)));
            Assert.Equal("DOC_IMMUTABLE", revEx.TriggerCode);

            PersistenceConstraintViolationException cancEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => paymentRepo.UpdateCachedUnallocatedAsync(uow, cancelledPayId, Money.FromDecimalExact(50m), t1.AddMinutes(12)));
            Assert.Equal("DOC_IMMUTABLE", cancEx.TriggerCode);

            Assert.Equal(2, (await paymentRepo.GetAggregateByIdAsync(uow, cashPayId))!.Allocations.Count);
            await uow.CommitAsync();
        }

        PaymentAggregateRecord? cashAgg = await paymentRepo.GetAggregateByIdAsync(CompanyIdA, cashPayId);
        Assert.NotNull(cashAgg);
        Assert.Equal(Money.FromDecimalExact(100m), cashAgg.Payment.CachedUnallocated);
        Assert.Equal(2, cashAgg.Allocations.Count);
        Assert.Equal(2, (await paymentRepo.ListAllocationsByPaymentAsync(CompanyIdA, cashPayId)).Count);
        Assert.Equal(2, (await paymentRepo.ListAllocationsByVoucherAsync(CompanyIdA, v2Id)).Count);
        Assert.Single(await paymentRepo.ListAllocationsByVoucherAsync(CompanyIdA, v1Id));
    }

    // T-P93C1-14
    [Fact]
    public async Task T_P93C1_14_Payment_AllocationTriggerAndImmutabilityGuards()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        VoucherRepository voucherRepo = new(workspace.UnitOfWorkFactory);
        PaymentRepository paymentRepo = new(workspace.UnitOfWorkFactory);
        FinancialYearRepository fyRepo = new(workspace.UnitOfWorkFactory);

        DateTimeOffset t1 = BaseTimestamp.AddHours(1);
        long draftVoucherId;
        long zeroNetVoucherId;
        long postedVoucherId;
        long draftPayWithAllocId;
        long reversedPayId;
        long zeroCashPayId;
        long allocId;

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            draftVoucherId = await voucherRepo.CreateDraftAsync(uow, CreateBaseVoucherHeader(seed.FyId, seed.CustomerId, "INV-AG-DRAFT"));
            zeroNetVoucherId = await voucherRepo.CreateDraftAsync(uow, CreateBaseVoucherHeader(seed.FyId, seed.CustomerId, "INV-AG-ZERO") with
            {
                NetPartyAmount = Money.Zero,
                CachedBalance = Money.Zero
            });
            postedVoucherId = await voucherRepo.CreateDraftAsync(uow, CreateBaseVoucherHeader(seed.FyId, seed.CustomerId, "INV-AG-POST"));
            await voucherRepo.MarkPostedAsync(uow, zeroNetVoucherId, t1, t1);
            await voucherRepo.MarkPostedAsync(uow, postedVoucherId, t1, t1);

            draftPayWithAllocId = await paymentRepo.CreateDraftAsync(uow, CreateBaseCashPayment(seed, "RCP-AG-DRAFT", 500m));
            reversedPayId = await paymentRepo.CreateDraftAsync(uow, CreateBaseCashPayment(seed, "RCP-AG-REV", 500m));
            await paymentRepo.MarkPostedAsync(uow, reversedPayId, t1, t1);
            await paymentRepo.MarkReversedOrCancelledAsync(uow, reversedPayId, DocumentStatus.Reversed, t1.AddMinutes(5));

            zeroCashPayId = await paymentRepo.CreateDraftAsync(uow, new PaymentRecord
            {
                FinancialYearId = seed.FyId,
                PaymentType = PaymentType.Receipt,
                PaymentNumber = "ADJ-AG-01",
                PaymentDate = DefaultDocDate,
                PartyId = seed.CustomerId,
                AccountId = null,
                PaymentMode = PaymentMode.SettlementAdjustment,
                Amount = Money.Zero,
                Discount = Money.FromDecimalExact(20m),
                CreatedAtUtc = BaseTimestamp,
                UpdatedAtUtc = BaseTimestamp
            });

            // Reject non-active allocation payload upfront
            await Assert.ThrowsAsync<ArgumentException>(() => paymentRepo.AddAllocationAsync(uow, new PaymentAllocationRecord
            {
                PaymentId = draftPayWithAllocId,
                VoucherId = postedVoucherId,
                AllocatedAmount = Money.FromDecimalExact(100m),
                AllocationDate = DefaultDocDate,
                IsReversed = true,
                ReversedAtUtc = t1,
                CreatedAtUtc = t1
            }));

            // Draft voucher & zero-net voucher -> ALLOC_INVALID_VOUCHER
            PersistenceConstraintViolationException draftVEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => paymentRepo.AddAllocationAsync(uow, new PaymentAllocationRecord
                {
                    PaymentId = draftPayWithAllocId,
                    VoucherId = draftVoucherId,
                    AllocatedAmount = Money.FromDecimalExact(100m),
                    AllocationDate = DefaultDocDate,
                    CreatedAtUtc = t1
                }));
            Assert.Equal("ALLOC_INVALID_VOUCHER", draftVEx.TriggerCode);

            PersistenceConstraintViolationException zeroVEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => paymentRepo.AddAllocationAsync(uow, new PaymentAllocationRecord
                {
                    PaymentId = draftPayWithAllocId,
                    VoucherId = zeroNetVoucherId,
                    AllocatedAmount = Money.FromDecimalExact(100m),
                    AllocationDate = DefaultDocDate,
                    CreatedAtUtc = t1
                }));
            Assert.Equal("ALLOC_INVALID_VOUCHER", zeroVEx.TriggerCode);

            // Reversed payment -> ALLOC_INVALID_PAYMENT
            PersistenceConstraintViolationException revPEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => paymentRepo.AddAllocationAsync(uow, new PaymentAllocationRecord
                {
                    PaymentId = reversedPayId,
                    VoucherId = postedVoucherId,
                    AllocatedAmount = Money.FromDecimalExact(100m),
                    AllocationDate = DefaultDocDate,
                    CreatedAtUtc = t1
                }));
            Assert.Equal("ALLOC_INVALID_PAYMENT", revPEx.TriggerCode);

            // Positive cash allocation on zero-cash SettlementAdjustment -> ALLOC_ZERO_CASH_PAYMENT
            PersistenceConstraintViolationException zeroPEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => paymentRepo.AddAllocationAsync(uow, new PaymentAllocationRecord
                {
                    PaymentId = zeroCashPayId,
                    VoucherId = postedVoucherId,
                    AllocatedAmount = Money.FromDecimalExact(10m),
                    DiscountAmount = Money.FromDecimalExact(5m),
                    AllocationDate = DefaultDocDate,
                    CreatedAtUtc = t1
                }));
            Assert.Equal("ALLOC_ZERO_CASH_PAYMENT", zeroPEx.TriggerCode);

            // Valid allocation on Draft payment blocks DeleteDraftAsync via ForeignKey
            allocId = await paymentRepo.AddAllocationAsync(uow, new PaymentAllocationRecord
            {
                PaymentId = draftPayWithAllocId,
                VoucherId = postedVoucherId,
                AllocatedAmount = Money.FromDecimalExact(100m),
                AllocationDate = DefaultDocDate,
                CreatedAtUtc = t1
            });

            PersistenceConstraintViolationException fkDelEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => paymentRepo.DeleteDraftAsync(uow, draftPayWithAllocId));
            Assert.Equal(ConstraintViolationKind.ForeignKey, fkDelEx.ViolationKind);

            // Direct SQL DELETE on payment_allocations blocked by DOC_IMMUTABLE trigger
            ISqliteTransactionContext ctx = SqliteTransactionContextAccessor.GetRequiredContext(uow);
            SqliteException sqlEx = await Assert.ThrowsAsync<SqliteException>(
                () => ctx.Connection.ExecuteAsync(
                    "DELETE FROM payment_allocations WHERE allocation_id = @Id;",
                    new { Id = allocId },
                    ctx.Transaction));
            PersistenceConstraintViolationException translated = Assert.IsType<PersistenceConstraintViolationException>(
                SqliteExceptionTranslator.Translate(sqlEx, DatabaseKind.Company, "Test.DeleteAllocation"));
            Assert.Equal("DOC_IMMUTABLE", translated.TriggerCode);

            // Locked FY blocks new allocation -> FY_LOCKED
            await fyRepo.SetStatusAsync(uow, seed.FyId, FinancialYearStatus.Locked, FyEnd, t1.AddMinutes(10));
            PersistenceConstraintViolationException fyLockedEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => paymentRepo.AddAllocationAsync(uow, new PaymentAllocationRecord
                {
                    PaymentId = draftPayWithAllocId,
                    VoucherId = postedVoucherId,
                    AllocatedAmount = Money.FromDecimalExact(50m),
                    AllocationDate = DefaultDocDate,
                    CreatedAtUtc = t1
                }));
            Assert.Equal("FY_LOCKED", fyLockedEx.TriggerCode);

            await uow.RollbackAsync();
        }
    }

    // T-P93C1-15
    [Fact]
    public async Task T_P93C1_15_Payment_AllocationOneWayReversalAndFiltering()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        VoucherRepository voucherRepo = new(workspace.UnitOfWorkFactory);
        PaymentRepository paymentRepo = new(workspace.UnitOfWorkFactory);

        DateTimeOffset t1 = BaseTimestamp.AddHours(1);
        DateTimeOffset tRev = BaseTimestamp.AddHours(2);
        long voucherId;
        long paymentId;
        long alloc1Id;
        long alloc2Id;

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            voucherId = await voucherRepo.CreateDraftAsync(uow, CreateBaseVoucherHeader(seed.FyId, seed.CustomerId, "INV-AR-01"));
            await voucherRepo.MarkPostedAsync(uow, voucherId, t1, t1);

            paymentId = await paymentRepo.CreateDraftAsync(uow, CreateBaseCashPayment(seed, "RCP-AR-01", 800m));
            await paymentRepo.MarkPostedAsync(uow, paymentId, t1, t1);

            alloc1Id = await paymentRepo.AddAllocationAsync(uow, new PaymentAllocationRecord
            {
                PaymentId = paymentId,
                VoucherId = voucherId,
                AllocatedAmount = Money.FromDecimalExact(300m),
                AllocationDate = DefaultDocDate,
                CreatedAtUtc = t1
            });
            alloc2Id = await paymentRepo.AddAllocationAsync(uow, new PaymentAllocationRecord
            {
                PaymentId = paymentId,
                VoucherId = voucherId,
                AllocatedAmount = Money.FromDecimalExact(500m),
                AllocationDate = DefaultDocDate.AddDays(1),
                CreatedAtUtc = t1
            });

            Assert.True(await paymentRepo.ReverseAllocationAsync(uow, alloc1Id, tRev));

            // Repeat reversal fails via DOC_IMMUTABLE
            PersistenceConstraintViolationException repeatEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => paymentRepo.ReverseAllocationAsync(uow, alloc1Id, tRev.AddMinutes(5)));
            Assert.Equal("DOC_IMMUTABLE", repeatEx.TriggerCode);

            await uow.CommitAsync();
        }

        IReadOnlyList<PaymentAllocationRecord> activeByPay = await paymentRepo.ListAllocationsByPaymentAsync(CompanyIdA, paymentId, includeReversed: false);
        IReadOnlyList<PaymentAllocationRecord> allByPay = await paymentRepo.ListAllocationsByPaymentAsync(CompanyIdA, paymentId, includeReversed: true);
        IReadOnlyList<PaymentAllocationRecord> activeByVoucher = await paymentRepo.ListAllocationsByVoucherAsync(CompanyIdA, voucherId, includeReversed: false);
        IReadOnlyList<PaymentAllocationRecord> allByVoucher = await paymentRepo.ListAllocationsByVoucherAsync(CompanyIdA, voucherId, includeReversed: true);

        Assert.Single(activeByPay);
        Assert.Equal(alloc2Id, activeByPay[0].AllocationId);
        Assert.Equal(2, allByPay.Count);
        Assert.True(allByPay.Single(a => a.AllocationId == alloc1Id).IsReversed);
        Assert.Equal(tRev, allByPay.Single(a => a.AllocationId == alloc1Id).ReversedAtUtc);
        Assert.Single(activeByVoucher);
        Assert.Equal(2, allByVoucher.Count);
    }

    // T-P93C1-16 (DEC-P93C1-PO-01, DEC-P93C1-PO-02, Posting-vs-Persistence Boundary §7.6)
    [Fact]
    public async Task T_P93C1_16_Payment_MarkPostedDoublePostZeroSideEffectsAndReversalGuards()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        PaymentRepository repo = new(workspace.UnitOfWorkFactory);

        DateTimeOffset tPost = BaseTimestamp.AddHours(1);
        DateTimeOffset tRev = BaseTimestamp.AddHours(2);
        long draftPayId;
        long postRevPayId;
        long postCancPayId;

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            draftPayId = await repo.CreateDraftAsync(uow, CreateBaseCashPayment(seed, "RCP-LC-01", 400m));
            postRevPayId = await repo.CreateDraftAsync(uow, CreateBaseCashPayment(seed, "RCP-LC-02", 400m));
            postCancPayId = await repo.CreateDraftAsync(uow, CreateBaseCashPayment(seed, "RCP-LC-03", 400m));

            // Draft -> Reversed fails (DOC_INVALID_TRANSITION)
            PersistenceConstraintViolationException draftRevEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.MarkReversedOrCancelledAsync(uow, draftPayId, DocumentStatus.Reversed, tRev));
            Assert.Equal("DOC_INVALID_TRANSITION", draftRevEx.TriggerCode);

            Assert.True(await repo.MarkPostedAsync(uow, postRevPayId, tPost, tPost));
            Assert.True(await repo.MarkPostedAsync(uow, postCancPayId, tPost, tPost));

            // DEC-P93C1-PO-01: Double posting throws InvalidOperationException
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => repo.MarkPostedAsync(uow, postRevPayId, tPost.AddMinutes(1), tPost.AddMinutes(1)));

            // Posted edit & delete blocked by DOC_IMMUTABLE
            PaymentRecord postedRec = (await repo.GetByIdAsync(uow, postRevPayId))!;
            PersistenceConstraintViolationException editEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.UpdateDraftAsync(uow, postedRec with { Amount = Money.FromDecimalExact(999m), UpdatedAtUtc = tRev }));
            Assert.Equal("DOC_IMMUTABLE", editEx.TriggerCode);

            PersistenceConstraintViolationException delEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.DeleteDraftAsync(uow, postRevPayId));
            Assert.Equal("DOC_IMMUTABLE", delEx.TriggerCode);

            // Posted -> Reversed and Posted -> Cancelled preserve posted_at and freeze row
            Assert.True(await repo.MarkReversedOrCancelledAsync(uow, postRevPayId, DocumentStatus.Reversed, tRev));
            Assert.True(await repo.MarkReversedOrCancelledAsync(uow, postCancPayId, DocumentStatus.Cancelled, tRev));

            // Frozen rows reject subsequent status & cache updates via DOC_IMMUTABLE (DEC-P93C1-PO-02)
            PersistenceConstraintViolationException frozenCacheEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.UpdateCachedUnallocatedAsync(uow, postRevPayId, Money.Zero, tRev.AddMinutes(1)));
            Assert.Equal("DOC_IMMUTABLE", frozenCacheEx.TriggerCode);

            PersistenceConstraintViolationException frozenRepostEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.MarkPostedAsync(uow, postCancPayId, tRev.AddMinutes(1), tRev.AddMinutes(1)));
            Assert.Equal("DOC_IMMUTABLE", frozenRepostEx.TriggerCode);

            await uow.CommitAsync();
        }

        PaymentRecord? revLoaded = await repo.GetByIdAsync(CompanyIdA, postRevPayId);
        Assert.NotNull(revLoaded);
        Assert.Equal(DocumentStatus.Reversed, revLoaded.Status);
        Assert.Equal(tPost, revLoaded.PostedAtUtc);

        await AssertZeroPostingSideEffectRowsAsync(workspace, CompanyIdA);
    }

    // T-P93C1-17
    [Fact]
    public async Task T_P93C1_17_VoucherAndPayment_MultiRepositoryAtomicRollback()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        VoucherRepository voucherRepo = new(workspace.UnitOfWorkFactory);
        PaymentRepository paymentRepo = new(workspace.UnitOfWorkFactory);
        AuditLogRepository auditRepo = new(workspace.UnitOfWorkFactory);

        DateTimeOffset t1 = BaseTimestamp.AddHours(1);
        long postedVoucherId;
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            postedVoucherId = await voucherRepo.CreateDraftAsync(uow, CreateBaseVoucherHeader(seed.FyId, seed.CustomerId, "INV-RB-01"));
            await voucherRepo.MarkPostedAsync(uow, postedVoucherId, t1, t1);
            await uow.CommitAsync();
        }

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            long payId = await paymentRepo.CreateDraftAsync(uow, CreateBaseCashPayment(seed, "RCP-RB-01", 600m));
            await paymentRepo.MarkPostedAsync(uow, payId, t1.AddMinutes(5), t1.AddMinutes(5));
            await paymentRepo.AddAllocationAsync(uow, new PaymentAllocationRecord
            {
                PaymentId = payId,
                VoucherId = postedVoucherId,
                AllocatedAmount = Money.FromDecimalExact(600m),
                AllocationDate = DefaultDocDate,
                CreatedAtUtc = t1.AddMinutes(5)
            });
            await voucherRepo.UpdateSettlementCachesAsync(
                uow, postedVoucherId, Money.FromDecimalExact(600m), Money.FromDecimalExact(400m), PaymentSettlementStatus.Partial, t1.AddMinutes(5));
            await auditRepo.AppendAsync(uow, new AuditLogRecord
            {
                EntityType = "Payment",
                EntityId = payId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Operation = "Post",
                OccurredAtUtc = t1.AddMinutes(5)
            });

            // Simulate mid-transaction failure -> RollbackAsync restores everything cleanly
            await uow.RollbackAsync();
        }

        VoucherHeaderRecord? voucherAfter = await voucherRepo.GetByIdAsync(CompanyIdA, postedVoucherId);
        Assert.NotNull(voucherAfter);
        Assert.Equal(Money.Zero, voucherAfter.CachedPaid);
        Assert.Equal(Money.FromDecimalExact(1000m), voucherAfter.CachedBalance);
        Assert.Equal(PaymentSettlementStatus.Unpaid, voucherAfter.CachedPaymentStatus);
        Assert.Empty(await paymentRepo.ListByPartyAsync(CompanyIdA, seed.CustomerId));
        Assert.Empty(await paymentRepo.ListAllocationsByVoucherAsync(CompanyIdA, postedVoucherId, includeReversed: true));
        Assert.Empty(await auditRepo.ListRecentAsync(CompanyIdA, 10));
    }

    // T-P93C1-18
    [Fact]
    public async Task T_P93C1_18_VoucherAndPayment_MissingIdsAndInvalidEnumHandling()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        VoucherRepository voucherRepo = new(workspace.UnitOfWorkFactory);
        PaymentRepository paymentRepo = new(workspace.UnitOfWorkFactory);

        Assert.Null(await voucherRepo.GetByIdAsync(CompanyIdA, 999_999L));
        Assert.Null(await voucherRepo.GetAggregateByIdAsync(CompanyIdA, 999_999L));
        Assert.Null(await voucherRepo.GetByNumberAsync(CompanyIdA, seed.FyId, VoucherType.Sale, "NO-SUCH-VOUCHER"));
        Assert.Null(await paymentRepo.GetByIdAsync(CompanyIdA, 999_999L));
        Assert.Null(await paymentRepo.GetAggregateByIdAsync(CompanyIdA, 999_999L));
        Assert.Null(await paymentRepo.GetByNumberAsync(CompanyIdA, seed.FyId, PaymentType.Receipt, "NO-SUCH-PAYMENT"));

        await using IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA);
        await uow.BeginImmediateAsync();

        Assert.False(await voucherRepo.UpdateDraftHeaderAsync(uow, CreateBaseVoucherHeader(seed.FyId, seed.CustomerId, "M1") with { VoucherId = 0L }));
        Assert.False(await voucherRepo.UpdateDraftHeaderAsync(uow, CreateBaseVoucherHeader(seed.FyId, seed.CustomerId, "M1") with { VoucherId = 999_999L }));
        Assert.False(await voucherRepo.ReplaceDraftLinesAsync(uow, 999_999L, []));
        Assert.False(await voucherRepo.ReplaceDraftChargesAsync(uow, 999_999L, []));
        Assert.False(await voucherRepo.ReplaceDraftTaxBreakupsAsync(uow, 999_999L, []));
        Assert.False(await voucherRepo.DeleteDraftAsync(uow, 999_999L));
        Assert.False(await voucherRepo.MarkPostedAsync(uow, 999_999L, BaseTimestamp, BaseTimestamp));
        Assert.False(await voucherRepo.UpdateSettlementCachesAsync(uow, 999_999L, Money.Zero, Money.Zero, PaymentSettlementStatus.ZeroValue, BaseTimestamp));
        Assert.False(await voucherRepo.MarkReversedOrCancelledAsync(uow, 999_999L, DocumentStatus.Cancelled, BaseTimestamp, "Missing", BaseTimestamp));

        Assert.False(await paymentRepo.UpdateDraftAsync(uow, CreateBaseCashPayment(seed, "M2", 10m) with { PaymentId = 0L }));
        Assert.False(await paymentRepo.UpdateDraftAsync(uow, CreateBaseCashPayment(seed, "M2", 10m) with { PaymentId = 999_999L }));
        Assert.False(await paymentRepo.DeleteDraftAsync(uow, 999_999L));
        Assert.False(await paymentRepo.MarkPostedAsync(uow, 999_999L, BaseTimestamp, BaseTimestamp));
        Assert.False(await paymentRepo.UpdateCachedUnallocatedAsync(uow, 999_999L, Money.Zero, BaseTimestamp));
        Assert.False(await paymentRepo.MarkReversedOrCancelledAsync(uow, 999_999L, DocumentStatus.Cancelled, BaseTimestamp));
        Assert.False(await paymentRepo.ReverseAllocationAsync(uow, 999_999L, BaseTimestamp));

        foreach (DocumentStatus invalidTarget in new[] { DocumentStatus.Draft, DocumentStatus.Validated, DocumentStatus.Posted, (DocumentStatus)99 })
        {
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
                () => voucherRepo.MarkReversedOrCancelledAsync(uow, 1L, invalidTarget, BaseTimestamp, "Bad", BaseTimestamp));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
                () => paymentRepo.MarkReversedOrCancelledAsync(uow, 1L, invalidTarget, BaseTimestamp));
        }

        await uow.RollbackAsync();
    }

    private static VoucherHeaderRecord CreateBaseVoucherHeader(long fyId, long? partyId, string number) => new()
    {
        FinancialYearId = fyId,
        VoucherType = VoucherType.Sale,
        VoucherNumber = number,
        VoucherDate = DefaultDocDate,
        PartyId = partyId,
        PartyNameSnapshot = "Acme Retail Pvt Ltd",
        PlaceOfSupplyCode = "27",
        Subtotal = Money.FromDecimalExact(1000m),
        TaxableTotal = Money.FromDecimalExact(1000m),
        GrandTotal = Money.FromDecimalExact(1000m),
        NetPartyAmount = Money.FromDecimalExact(1000m),
        CachedPaid = Money.Zero,
        CachedBalance = Money.FromDecimalExact(1000m),
        CachedPaymentStatus = PaymentSettlementStatus.Unpaid,
        Status = DocumentStatus.Draft,
        CreatedAtUtc = BaseTimestamp,
        UpdatedAtUtc = BaseTimestamp
    };

    private static VoucherLineRecord CreateSampleLine(
        SeedIds seed,
        int lineNo,
        string description,
        long unitConversionScaled = 10_000L,
        long voucherId = 0L) => new()
    {
        VoucherId = voucherId,
        LineNo = lineNo,
        ItemId = seed.ItemId,
        DescriptionSnapshot = description,
        HsnSacSnapshot = "2201",
        UnitId = seed.UnitId,
        UnitCodeSnapshot = "PCS",
        UnitConversionScaled = unitConversionScaled,
        Quantity = Quantity.FromDecimalExact(2m, 0),
        UnitPrice = Money.FromDecimalExact(500m),
        TaxableAmount = Money.FromDecimalExact(1000m),
        TaxRateId = seed.TaxRateId,
        TaxTypeSnapshot = GstTaxType.Gst,
        GstPercentageSnapshot = PercentageRate.FromPercent(18m),
        LineTotal = Money.FromDecimalExact(1180m)
    };

    private static PaymentRecord CreateBaseCashPayment(SeedIds seed, string number, decimal amount) => new()
    {
        FinancialYearId = seed.FyId,
        PaymentType = PaymentType.Receipt,
        PaymentNumber = number,
        PaymentDate = DefaultDocDate,
        PartyId = seed.CustomerId,
        AccountId = seed.CashAccountId,
        PaymentMode = PaymentMode.Cash,
        Amount = Money.FromDecimalExact(amount),
        CachedUnallocated = Money.FromDecimalExact(amount),
        Status = DocumentStatus.Draft,
        CreatedAtUtc = BaseTimestamp,
        UpdatedAtUtc = BaseTimestamp
    };

    private static async Task<long> CreateVoucherWithChildrenAsync(
        VoucherRepository repo,
        IUnitOfWork uow,
        SeedIds seed,
        string number)
    {
        long id = await repo.CreateDraftAsync(uow, CreateBaseVoucherHeader(seed.FyId, seed.CustomerId, number));
        await repo.ReplaceDraftLinesAsync(uow, id, [CreateSampleLine(seed, 1, "Initial Line")]);
        await repo.ReplaceDraftChargesAsync(uow, id, [new VoucherChargeRecord { ChargeName = "Initial Charge" }]);
        await repo.ReplaceDraftTaxBreakupsAsync(uow, id, [
            new VoucherTaxBreakupRecord
            {
                TaxType = GstTaxType.Gst,
                SupplyClassification = SupplyClassification.IntraState,
                ItcEligibility = ItcEligibility.EligibleInputs
            }
        ]);
        return id;
    }

    private static async Task AssertChildRowCountsZeroAsync(TestCompanyWorkspace workspace, string companyId, long voucherId)
    {
        await using SqliteLockedReadOnlySession ro = await workspace.UnitOfWorkFactory.OpenCompanyReadOnlySessionAsync(companyId);
        Assert.Equal(0L, await ro.Connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM voucher_lines WHERE voucher_id = @Id;", new { Id = voucherId }));
        Assert.Equal(0L, await ro.Connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM voucher_charges WHERE voucher_id = @Id;", new { Id = voucherId }));
        Assert.Equal(0L, await ro.Connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM voucher_tax_breakups WHERE voucher_id = @Id;", new { Id = voucherId }));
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
        ExpenseCategoryRepository expenseRepo = new(workspace.UnitOfWorkFactory);
        PartyRepository partyRepo = new(workspace.UnitOfWorkFactory);
        UnitRepository unitRepo = new(workspace.UnitOfWorkFactory);
        TaxRateRepository taxRepo = new(workspace.UnitOfWorkFactory);
        ItemRepository itemRepo = new(workspace.UnitOfWorkFactory);
        WithholdingTaxRuleRepository whtRepo = new(workspace.UnitOfWorkFactory);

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

        long expAccountId = await accountRepo.CreateAsync(uow, new AccountRecord
        {
            AccountCode = "5010",
            AccountName = "Office Expenses",
            AccountClass = AccountClass.Expense,
            AccountSubType = "IndirectExpense",
            NormalSide = AccountNormalSide.Debit,
            CreatedAtUtc = BaseTimestamp,
            UpdatedAtUtc = BaseTimestamp
        });

        long expenseCategoryId = await expenseRepo.CreateAsync(uow, new ExpenseCategoryRecord
        {
            CategoryName = "General Office Expense",
            AccountId = expAccountId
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
            DecimalPlaces = 0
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

        long tdsRuleId = await whtRepo.CreateAsync(uow, new WithholdingTaxRuleRecord
        {
            RuleCode = "TDS-194C-TEST",
            StatutoryRegime = StatutoryRegime.ItAct1961,
            TaxKind = WithholdingTaxKind.Tds,
            SectionCode = "194C",
            NatureClassification = "Contractor",
            EffectiveFrom = new DateOnly(2025, 4, 1),
            PayerEligibility = WithholdingPayerEligibility.Any,
            PayeeEligibility = WithholdingPayeeEligibility.ResidentOtherThanIndHuf,
            PanCondition = PanCondition.ValidPanFurnished,
            TriggerEventType = WithholdingTriggerEventType.CreditOrPaymentEarlier,
            ThresholdType = WithholdingThresholdType.SingleOrAnnualAggregate,
            ThresholdAggregationPeriod = WithholdingAggregationPeriod.FinancialYear,
            SingleThreshold = Money.FromDecimalExact(30_000m),
            AggregateThreshold = Money.FromDecimalExact(100_000m),
            CalculationBase = WithholdingCalculationBase.PreTaxTaxableValue,
            RatePercentage = PercentageRate.FromPercent(2m),
            RoundingMethod = WithholdingRoundingMethod.NearestRupee,
            SourceUrl = "https://example.invalid/194c",
            SourceReference = "Test Fixture 194C",
            ReviewStatus = WithholdingRuleReviewStatus.ApprovedByCA,
            CreatedAtUtc = BaseTimestamp
        });

        long tcsRuleId = await whtRepo.CreateAsync(uow, new WithholdingTaxRuleRecord
        {
            RuleCode = "TCS-206C1H-TEST",
            StatutoryRegime = StatutoryRegime.ItAct1961,
            TaxKind = WithholdingTaxKind.Tcs,
            SectionCode = "206C(1H)",
            NatureClassification = "SaleOfGoods",
            EffectiveFrom = new DateOnly(2025, 4, 1),
            PayerEligibility = WithholdingPayerEligibility.Any,
            PayeeEligibility = WithholdingPayeeEligibility.Any,
            PanCondition = PanCondition.ValidPanFurnished,
            TriggerEventType = WithholdingTriggerEventType.ReceiptOnly,
            ThresholdType = WithholdingThresholdType.AnnualAggregate,
            ThresholdAggregationPeriod = WithholdingAggregationPeriod.FinancialYear,
            SingleThreshold = Money.Zero,
            AggregateThreshold = Money.FromDecimalExact(5_000_000m),
            CalculationBase = WithholdingCalculationBase.ExcessOverThreshold,
            RatePercentage = PercentageRate.FromPercent(0.10m),
            RoundingMethod = WithholdingRoundingMethod.NearestRupee,
            SourceUrl = "https://example.invalid/206c1h",
            SourceReference = "Test Fixture 206C(1H)",
            ReviewStatus = WithholdingRuleReviewStatus.ApprovedByCA,
            CreatedAtUtc = BaseTimestamp
        });

        await uow.CommitAsync();
        return new SeedIds(fyId, lockedFyId, cashAccountId, expenseCategoryId, customerId, unitId, taxRateId, itemId, tdsRuleId, tcsRuleId);
    }

    private sealed record SeedIds(
        long FyId,
        long LockedFyId,
        long CashAccountId,
        long ExpenseCategoryId,
        long CustomerId,
        long UnitId,
        long TaxRateId,
        long ItemId,
        long TdsRuleId,
        long TcsRuleId);

    private sealed class TestCompanyWorkspace : IDisposable
    {
        private readonly string _rootDirectory;

        private TestCompanyWorkspace(string rootDirectory, SqliteUnitOfWorkFactory unitOfWorkFactory)
        {
            _rootDirectory = rootDirectory;
            UnitOfWorkFactory = unitOfWorkFactory;
        }

        public SqliteUnitOfWorkFactory UnitOfWorkFactory { get; }

        public static async Task<TestCompanyWorkspace> CreateAsync(params string[] companyIds)
        {
            string root = Path.Combine(
                Path.GetTempPath(),
                "LedgerDesk_P93c1_VP_" + Guid.NewGuid().ToString("N"));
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
            return new TestCompanyWorkspace(root, factory);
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

