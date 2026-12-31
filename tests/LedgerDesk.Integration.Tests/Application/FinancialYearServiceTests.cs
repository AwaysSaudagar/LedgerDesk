using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Application.Abstractions.Services;
using LedgerDesk.Application.Services;
using LedgerDesk.DataAccess.Repositories;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Persistence.Concurrency;
using LedgerDesk.Persistence.Configuration;
using LedgerDesk.Persistence.Connections;
using LedgerDesk.Persistence.Migrations;
using LedgerDesk.Persistence.Transactions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace LedgerDesk.Integration.Tests.Application;

public sealed class FinancialYearServiceTests
{
    private const string CompanyIdA = "3fa85f64-5717-4562-b3fc-2c963f66afa6";
    private const string CompanyIdB = "1b9d6bcd-bbfd-4b2d-9b5d-ab8dfbbd4bed";
    private static readonly DateTimeOffset FixedUtcTime = new(2026, 5, 15, 10, 30, 0, TimeSpan.Zero);

    #region Group A — Validation, Lookup Reads, Transactional Helpers & Surface Contracts

    [Fact]
    public async Task P101B_A01_NullRequests_ThrowFyRequestRequired()
    {
        using FyTestHarness harness = await FyTestHarness.CreateAsync();

        ApplicationValidationException exCreate = await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.CreateAsync(null!));
        Assert.Equal("FY_REQUEST_REQUIRED", exCreate.ErrorCode);
        Assert.Equal("Request", exCreate.FieldName);
        Assert.Null(exCreate.InnerException);

        ApplicationValidationException exUpdate = await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.UpdateMetadataAsync(null!));
        Assert.Equal("FY_REQUEST_REQUIRED", exUpdate.ErrorCode);

        ApplicationValidationException exDefault = await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.SetDefaultAsync(null!));
        Assert.Equal("FY_REQUEST_REQUIRED", exDefault.ErrorCode);

        ApplicationValidationException exLock = await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.LockAsync(null!));
        Assert.Equal("FY_REQUEST_REQUIRED", exLock.ErrorCode);

        ApplicationValidationException exReopen = await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.ReopenAsync(null!));
        Assert.Equal("FY_REQUEST_REQUIRED", exReopen.ErrorCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("3FA85F64-5717-4562-B3FC-2C963F66AFA6")]
    [InlineData("3fa85f64-5717-1562-b3fc-2c963f66afa6")]
    [InlineData("../escape")]
    public async Task P101B_A02_InvalidCompanyId_RejectedAcrossReadAndWriteOperations(string? badCompanyId)
    {
        using FyTestHarness harness = await FyTestHarness.CreateAsync();

        ApplicationValidationException exGet = await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.GetByIdAsync(badCompanyId!, 1));
        Assert.Equal("COMPANY_ID_INVALID", exGet.ErrorCode);
        Assert.Equal("CompanyId", exGet.FieldName);

        ApplicationValidationException exList = await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.ListAllAsync(badCompanyId!));
        Assert.Equal("COMPANY_ID_INVALID", exList.ErrorCode);

        ApplicationValidationException exSummary = await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.GetActivitySummaryAsync(badCompanyId!, 1));
        Assert.Equal("COMPANY_ID_INVALID", exSummary.ErrorCode);

        ApplicationValidationException exCreate = await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.CreateAsync(new CreateFinancialYearRequest(
                badCompanyId!,
                "FY 2025-26",
                new DateOnly(2025, 4, 1),
                new DateOnly(2026, 3, 31))));
        Assert.Equal("COMPANY_ID_INVALID", exCreate.ErrorCode);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(-999L)]
    public async Task P101B_A03_NonPositiveFinancialYearId_RejectedWithFyIdInvalid(long invalidId)
    {
        using FyTestHarness harness = await FyTestHarness.CreateAsync();

        ApplicationValidationException exGet = await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.GetByIdAsync(CompanyIdA, invalidId));
        Assert.Equal("FY_ID_INVALID", exGet.ErrorCode);
        Assert.Equal("FinancialYearId", exGet.FieldName);

        ApplicationValidationException exSummary = await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.GetActivitySummaryAsync(CompanyIdA, invalidId));
        Assert.Equal("FY_ID_INVALID", exSummary.ErrorCode);

        ApplicationValidationException exUpdate = await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.UpdateMetadataAsync(new UpdateFinancialYearMetadataRequest(
                CompanyIdA, invalidId, "FY 2025-26", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31))));
        Assert.Equal("FY_ID_INVALID", exUpdate.ErrorCode);

        ApplicationValidationException exDefault = await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.SetDefaultAsync(new SetDefaultFinancialYearRequest(CompanyIdA, invalidId)));
        Assert.Equal("FY_ID_INVALID", exDefault.ErrorCode);

        ApplicationValidationException exLock = await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.LockAsync(new LockFinancialYearRequest(CompanyIdA, invalidId, "Close", "op-1")));
        Assert.Equal("FY_ID_INVALID", exLock.ErrorCode);

        ApplicationValidationException exReopen = await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.ReopenAsync(new ReopenFinancialYearRequest(CompanyIdA, invalidId, "Reopen", "op-1")));
        Assert.Equal("FY_ID_INVALID", exReopen.ErrorCode);
    }

    [Fact]
    public async Task P101B_A04_LabelAndDateOrderingValidation_EnforcedStrictly()
    {
        using FyTestHarness harness = await FyTestHarness.CreateAsync();

        // Blank label -> FY_LABEL_REQUIRED
        ApplicationValidationException exBlank = await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.CreateAsync(new CreateFinancialYearRequest(
                CompanyIdA, "   ", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31))));
        Assert.Equal("FY_LABEL_REQUIRED", exBlank.ErrorCode);
        Assert.Equal("Label", exBlank.FieldName);

        // > 64 chars -> FY_LABEL_TOO_LONG
        ApplicationValidationException exTooLong = await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.CreateAsync(new CreateFinancialYearRequest(
                CompanyIdA, new string('A', 65), new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31))));
        Assert.Equal("FY_LABEL_TOO_LONG", exTooLong.ErrorCode);

        // Control char -> FY_LABEL_INVALID
        ApplicationValidationException exCtrl = await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.CreateAsync(new CreateFinancialYearRequest(
                CompanyIdA, "FY\n2025-26", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31))));
        Assert.Equal("FY_LABEL_INVALID", exCtrl.ErrorCode);

        // Unpaired surrogate -> FY_LABEL_INVALID
        ApplicationValidationException exSurrogate = await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.CreateAsync(new CreateFinancialYearRequest(
                CompanyIdA, "FY\uD80025", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31))));
        Assert.Equal("FY_LABEL_INVALID", exSurrogate.ErrorCode);

        // Equal dates & reversed dates -> FY_DATE_RANGE_INVALID
        ApplicationValidationException exSameDate = await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.CreateAsync(new CreateFinancialYearRequest(
                CompanyIdA, "FY Same", new DateOnly(2025, 4, 1), new DateOnly(2025, 4, 1))));
        Assert.Equal("FY_DATE_RANGE_INVALID", exSameDate.ErrorCode);
        Assert.Equal("StartDate", exSameDate.FieldName);

        ApplicationValidationException exReversed = await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.CreateAsync(new CreateFinancialYearRequest(
                CompanyIdA, "FY Reversed", new DateOnly(2026, 3, 31), new DateOnly(2025, 4, 1))));
        Assert.Equal("FY_DATE_RANGE_INVALID", exReversed.ErrorCode);
    }

    [Fact]
    public async Task P101B_A05_ReadsAndInclusiveDateBoundaries_ProduceZeroAuditRows()
    {
        using FyTestHarness harness = await FyTestHarness.CreateAsync();

        FinancialYearMutationResult fy1 = await harness.Service.CreateAsync(new CreateFinancialYearRequest(
            CompanyIdA, "  FY 2025-26  ", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31), SetAsDefault: true));
        FinancialYearMutationResult fy2 = await harness.Service.CreateAsync(new CreateFinancialYearRequest(
            CompanyIdA, "FY 2024-25", new DateOnly(2024, 4, 1), new DateOnly(2025, 3, 31)));

        int auditCountBeforeReads = (await harness.AuditRepository.ListRecentAsync(CompanyIdA, 100)).Count;
        Assert.Equal(2, auditCountBeforeReads);

        // Trimmed label lookup
        FinancialYearRecord? byLabel = await harness.Service.GetByLabelAsync(CompanyIdA, "  FY 2025-26 ");
        Assert.NotNull(byLabel);
        Assert.Equal("FY 2025-26", byLabel.Label);
        Assert.Equal(fy1.FinancialYear.FinancialYearId, byLabel.FinancialYearId);

        // Missing lookups return null
        Assert.Null(await harness.Service.GetByIdAsync(CompanyIdA, 99999));
        Assert.Null(await harness.Service.GetByLabelAsync(CompanyIdA, "FY 1999-00"));

        // Default lookup
        FinancialYearRecord? def = await harness.Service.GetDefaultAsync(CompanyIdA);
        Assert.NotNull(def);
        Assert.Equal(fy1.FinancialYear.FinancialYearId, def.FinancialYearId);

        // Inclusive GetByDate boundaries
        Assert.Null(await harness.Service.GetByDateAsync(CompanyIdA, new DateOnly(2024, 3, 31)));
        Assert.Equal(fy2.FinancialYear.FinancialYearId, (await harness.Service.GetByDateAsync(CompanyIdA, new DateOnly(2024, 4, 1)))?.FinancialYearId);
        Assert.Equal(fy2.FinancialYear.FinancialYearId, (await harness.Service.GetByDateAsync(CompanyIdA, new DateOnly(2025, 3, 31)))?.FinancialYearId);
        Assert.Equal(fy1.FinancialYear.FinancialYearId, (await harness.Service.GetByDateAsync(CompanyIdA, new DateOnly(2025, 4, 1)))?.FinancialYearId);
        Assert.Equal(fy1.FinancialYear.FinancialYearId, (await harness.Service.GetByDateAsync(CompanyIdA, new DateOnly(2026, 3, 31)))?.FinancialYearId);
        Assert.Null(await harness.Service.GetByDateAsync(CompanyIdA, new DateOnly(2026, 4, 1)));

        // ListAll ordered ascending by StartDate
        IReadOnlyList<FinancialYearRecord> all = await harness.Service.ListAllAsync(CompanyIdA);
        Assert.Equal(2, all.Count);
        Assert.Equal("FY 2024-25", all[0].Label);
        Assert.Equal("FY 2025-26", all[1].Label);

        // Zero audit rows written by reads
        int auditCountAfterReads = (await harness.AuditRepository.ListRecentAsync(CompanyIdA, 100)).Count;
        Assert.Equal(auditCountBeforeReads, auditCountAfterReads);
    }

    [Fact]
    public async Task P101B_A06_TransactionalReadHelpers_WorkInsideActiveUnitOfWorkAndEnforceEnsureOpen()
    {
        using FyTestHarness harness = await FyTestHarness.CreateAsync();

        FinancialYearMutationResult openFy = await harness.Service.CreateAsync(new CreateFinancialYearRequest(
            CompanyIdA, "FY 2025-26", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31)));
        FinancialYearMutationResult lockedFy = await harness.Service.CreateAsync(new CreateFinancialYearRequest(
            CompanyIdA, "FY 2024-25", new DateOnly(2024, 4, 1), new DateOnly(2025, 3, 31)));
        await harness.Service.LockAsync(new LockFinancialYearRequest(
            CompanyIdA, lockedFy.FinancialYear.FinancialYearId, "Closed", "op-1"));

        await using IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA);
        await uow.BeginImmediateAsync();

        FinancialYearRecord? txById = await harness.Service.GetByIdAsync(uow, openFy.FinancialYear.FinancialYearId);
        Assert.NotNull(txById);
        Assert.Equal("FY 2025-26", txById.Label);

        FinancialYearRecord? txByDate = await harness.Service.GetByDateAsync(uow, new DateOnly(2025, 10, 15));
        Assert.NotNull(txByDate);
        Assert.Equal(openFy.FinancialYear.FinancialYearId, txByDate.FinancialYearId);

        FinancialYearRecord ensuredOpen = await harness.Service.EnsureOpenAsync(uow, openFy.FinancialYear.FinancialYearId);
        Assert.Equal(FinancialYearStatus.Open, ensuredOpen.Status);

        EntityNotFoundException notFoundEx = await Assert.ThrowsAsync<EntityNotFoundException>(
            () => harness.Service.EnsureOpenAsync(uow, 99999));
        Assert.Equal("FinancialYear", notFoundEx.EntityType);
        Assert.Equal("99999", notFoundEx.EntityKey);

        FinancialYearLockedException lockedEx = await Assert.ThrowsAsync<FinancialYearLockedException>(
            () => harness.Service.EnsureOpenAsync(uow, lockedFy.FinancialYear.FinancialYearId));
        Assert.Equal("FY_LOCKED", lockedEx.ErrorCode);
        Assert.Equal(lockedFy.FinancialYear.FinancialYearId, lockedEx.FinancialYearId);

        await uow.RollbackAsync();
    }

    [Fact]
    public void P101B_A07_ContractsExposeZeroDeleteMethodAndZeroCallerSuppliedLockDate()
    {
        // Historical preservation: neither service nor repository exposes DeleteAsync.
        Assert.DoesNotContain(
            typeof(IFinancialYearService).GetMethods(),
            static m => m.Name.Contains("Delete", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(
            typeof(IFinancialYearRepository).GetMethods(),
            static m => m.Name.Contains("Delete", StringComparison.OrdinalIgnoreCase));

        // DEC-P101B-03 Option A: LockFinancialYearRequest has NO LockDate property.
        Assert.DoesNotContain(
            typeof(LockFinancialYearRequest).GetProperties(),
            static p => p.Name.Contains("LockDate", StringComparison.OrdinalIgnoreCase));
    }

    #endregion

    #region Group B — Deterministic 7-Table GetActivitySummaryAsync Contract

    [Fact]
    public async Task P101B_B01_GetActivitySummary_NonexistentFinancialYear_ReturnsNullAtRepositoryAndThrowsNotFoundAtService()
    {
        using FyTestHarness harness = await FyTestHarness.CreateAsync();

        // Repository standalone read returns null (never conflated with zero-activity existing FY)
        Assert.Null(await harness.FinancialYearRepository.GetActivitySummaryAsync(CompanyIdA, 9999L));
        Assert.Null(await harness.FinancialYearRepository.GetActivitySummaryAsync(CompanyIdA, 0L));
        Assert.Null(await harness.FinancialYearRepository.GetActivitySummaryAsync(CompanyIdA, -7L));

        // Repository transactional read returns null
        await using (IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            Assert.Null(await harness.FinancialYearRepository.GetActivitySummaryAsync(uow, 9999L));
            Assert.Null(await harness.FinancialYearRepository.GetActivitySummaryAsync(uow, 0L));
            await uow.RollbackAsync();
        }

        // Service throws EntityNotFoundException for positive missing ID and FY_ID_INVALID for <= 0
        EntityNotFoundException notFound = await Assert.ThrowsAsync<EntityNotFoundException>(
            () => harness.Service.GetActivitySummaryAsync(CompanyIdA, 9999L));
        Assert.Equal("ENTITY_NOT_FOUND", notFound.ErrorCode);
        Assert.Equal("FinancialYear", notFound.EntityType);
        Assert.Equal("9999", notFound.EntityKey);
        Assert.Null(notFound.InnerException);

        ApplicationValidationException invalidId = await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.GetActivitySummaryAsync(CompanyIdA, 0L));
        Assert.Equal("FY_ID_INVALID", invalidId.ErrorCode);
    }

    [Fact]
    public async Task P101B_B02_GetActivitySummary_ExistingEmptyFinancialYear_ReturnsExactZeroCountSummaryAcrossBothOverloadsAndService()
    {
        using FyTestHarness harness = await FyTestHarness.CreateAsync();
        FinancialYearMutationResult fy = await harness.Service.CreateAsync(new CreateFinancialYearRequest(
            CompanyIdA, "FY 2025-26", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31)));

        FinancialYearActivitySummaryRecord? repoStandalone = await harness.FinancialYearRepository
            .GetActivitySummaryAsync(CompanyIdA, fy.FinancialYear.FinancialYearId);
        Assert.NotNull(repoStandalone);

        FinancialYearActivitySummaryRecord? repoTx;
        await using (IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            repoTx = await harness.FinancialYearRepository.GetActivitySummaryAsync(uow, fy.FinancialYear.FinancialYearId);
            await uow.RollbackAsync();
        }

        FinancialYearActivitySummaryRecord svcSummary = await harness.Service
            .GetActivitySummaryAsync(CompanyIdA, fy.FinancialYear.FinancialYearId);

        foreach (FinancialYearActivitySummaryRecord? summary in new[] { repoStandalone, repoTx, svcSummary })
        {
            Assert.NotNull(summary);
            Assert.Null(summary.EarliestActivityDate);
            Assert.Null(summary.LatestActivityDate);
            Assert.False(summary.HasAnyActivity);
            Assert.Equal(0, summary.UnpostedVoucherCount);
            Assert.Equal(0, summary.UnpostedPaymentCount);
            Assert.Equal(0, summary.UnpostedBankTransferCount);
            Assert.Equal(0, summary.UnpostedStockAdjustmentCount);
            Assert.Equal(0, summary.DraftJournalEntryCount);
            Assert.Equal(0, summary.DraftWithholdingEventCount);
            Assert.Equal(0, summary.TotalUnpostedDocumentCount);
        }
    }

    [Fact]
    public async Task P101B_B03_GetActivitySummary_AggregatesAllSevenTablesAndCountsExactUnpostedStatuses()
    {
        using FyTestHarness harness = await FyTestHarness.CreateAsync();
        FinancialYearMutationResult fy = await harness.Service.CreateAsync(new CreateFinancialYearRequest(
            CompanyIdA, "FY 2025-26", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31)));
        long fyId = fy.FinancialYear.FinancialYearId;

        await harness.SeedMasterFixturesAsync(CompanyIdA);

        // 1. vouchers: Draft (2025-05-01), Validated (2025-05-02), Posted (2025-05-03), Cancelled (2025-04-02 -> earliest date!)
        long vPostedId = await harness.InsertVoucherAsync(CompanyIdA, fyId, "INV-P1", "2025-05-03", "Posted");
        await harness.InsertVoucherAsync(CompanyIdA, fyId, "INV-D1", "2025-05-01", "Draft");
        await harness.InsertVoucherAsync(CompanyIdA, fyId, "INV-V1", "2025-05-02", "Validated");
        await harness.InsertVoucherAsync(CompanyIdA, fyId, "INV-C1", "2025-04-02", "Cancelled");

        // 2. payments: Draft + Validated + Posted
        await harness.InsertPaymentAsync(CompanyIdA, fyId, "PAY-D1", "2025-06-01", "Draft");
        await harness.InsertPaymentAsync(CompanyIdA, fyId, "PAY-V1", "2025-06-02", "Validated");
        await harness.InsertPaymentAsync(CompanyIdA, fyId, "PAY-P1", "2025-06-03", "Posted");

        // 3. bank_transfers: Draft + Posted
        await harness.InsertBankTransferAsync(CompanyIdA, fyId, "TRF-D1", "2025-07-01", "Draft");
        await harness.InsertBankTransferAsync(CompanyIdA, fyId, "TRF-P1", "2025-07-02", "Posted");

        // 4. stock_adjustments: Validated + Posted
        await harness.InsertStockAdjustmentAsync(CompanyIdA, fyId, "ADJ-V1", "2025-08-01", "Validated");
        await harness.InsertStockAdjustmentAsync(CompanyIdA, fyId, "ADJ-P1", "2025-08-02", "Posted");

        // 5. stock_movements (posted-only immutable; contributes to dates, NEVER to unposted counts!)
        await harness.InsertStockMovementAsync(CompanyIdA, fyId, "2026-03-30");

        // 6. journal_entries: Draft + Posted
        await harness.InsertJournalEntryAsync(CompanyIdA, fyId, "JRN-D1", "2025-09-01", "Draft");
        await harness.InsertJournalEntryAsync(CompanyIdA, fyId, "JRN-P1", "2025-09-02", "Posted");

        // 7. withholding_events: Draft (recognition 2025-10-15, posting 2026-03-31, deposit_due 2026-04-07)
        // Per DEC-P101B-06 Option A, LatestActivityDate must remain 2026-03-30 (from stock_movements), NOT 2026-03-31 or 2026-04-07!
        await harness.InsertWithholdingEventAsync(
            CompanyIdA,
            fyId,
            vPostedId,
            recognitionDate: "2025-10-15",
            postingDate: "2026-03-31",
            depositDueDate: "2026-04-07",
            status: "Draft",
            idempotencyKey: "WHT-KEY-B03-DRAFT-01");

        FinancialYearActivitySummaryRecord summary = await harness.Service.GetActivitySummaryAsync(CompanyIdA, fyId);

        Assert.True(summary.HasAnyActivity);
        Assert.Equal(new DateOnly(2025, 4, 2), summary.EarliestActivityDate);
        Assert.Equal(new DateOnly(2026, 3, 30), summary.LatestActivityDate);
        Assert.Equal(2, summary.UnpostedVoucherCount);         // 1 Draft + 1 Validated (Posted & Cancelled excluded)
        Assert.Equal(2, summary.UnpostedPaymentCount);         // 1 Draft + 1 Validated
        Assert.Equal(1, summary.UnpostedBankTransferCount);    // 1 Draft
        Assert.Equal(1, summary.UnpostedStockAdjustmentCount); // 1 Validated
        Assert.Equal(1, summary.DraftJournalEntryCount);       // 1 Draft
        Assert.Equal(1, summary.DraftWithholdingEventCount);   // 1 Draft
        Assert.Equal(8, summary.TotalUnpostedDocumentCount);
    }

    #endregion

    #region Group C — Create, Overlap Prevention & Default Management

    [Fact]
    public async Task P101B_C01_CreateAsync_PersistsOpenFinancialYearWithAtomicAuditAndOptionalDefaultSwitch()
    {
        using FyTestHarness harness = await FyTestHarness.CreateAsync();

        FinancialYearMutationResult first = await harness.Service.CreateAsync(new CreateFinancialYearRequest(
            CompanyIdA,
            "FY 2024-25",
            new DateOnly(2024, 4, 1),
            new DateOnly(2025, 3, 31),
            SetAsDefault: true,
            Reason: "Seed first FY",
            OperatorId: "owner-1"));

        Assert.True(first.Changed);
        Assert.NotNull(first.AuditLogId);
        Assert.Equal(FinancialYearStatus.Open, first.FinancialYear.Status);
        Assert.Null(first.FinancialYear.LockDate);
        Assert.True(first.FinancialYear.IsDefault);
        Assert.Equal(FixedUtcTime, first.FinancialYear.CreatedAtUtc);
        Assert.Equal(FixedUtcTime, first.FinancialYear.UpdatedAtUtc);

        // Create adjacent FY with SetAsDefault=true -> atomically switches default from FY1 to FY2
        harness.TimeProvider.Advance(TimeSpan.FromMinutes(5));
        FinancialYearMutationResult second = await harness.Service.CreateAsync(new CreateFinancialYearRequest(
            CompanyIdA,
            "FY 2025-26",
            new DateOnly(2025, 4, 1),
            new DateOnly(2026, 3, 31),
            SetAsDefault: true,
            Reason: "Rollover to FY 2025-26",
            OperatorId: "owner-1"));

        Assert.True(second.FinancialYear.IsDefault);
        FinancialYearRecord? reloadedFirst = await harness.Service.GetByIdAsync(CompanyIdA, first.FinancialYear.FinancialYearId);
        Assert.NotNull(reloadedFirst);
        Assert.False(reloadedFirst.IsDefault);

        IReadOnlyList<AuditLogRecord> secondAudits = await harness.AuditRepository.GetByEntityAsync(
            CompanyIdA, "FinancialYear", second.FinancialYear.FinancialYearId.ToString(CultureInfo.InvariantCulture));
        AuditLogRecord audit = Assert.Single(secondAudits);
        Assert.Equal("Create", audit.Operation);
        Assert.Null(audit.PreviousStateJson);
        Assert.NotNull(audit.NewStateJson);
        Assert.Equal("Rollover to FY 2025-26", audit.Reason);
        Assert.Equal("owner-1", audit.OperatorId);
        using JsonDocument doc = JsonDocument.Parse(audit.NewStateJson);
        Assert.Equal(first.FinancialYear.FinancialYearId, doc.RootElement.GetProperty("previousDefaultFinancialYearId").GetInt64());
    }

    [Fact]
    public async Task P101B_C02_CreateAsync_DuplicateLabel_RejectedWithZeroWrites()
    {
        using FyTestHarness harness = await FyTestHarness.CreateAsync();
        await harness.Service.CreateAsync(new CreateFinancialYearRequest(
            CompanyIdA, "FY 2025-26", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31)));

        BusinessRuleViolationException ex = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.CreateAsync(new CreateFinancialYearRequest(
                CompanyIdA, "  FY 2025-26  ", new DateOnly(2026, 4, 1), new DateOnly(2027, 3, 31))));

        Assert.Equal("FY_LABEL_DUPLICATE", ex.ErrorCode);
        Assert.Equal("FY_LABEL_DUPLICATE", ex.RuleCode);
        Assert.Single(await harness.Service.ListAllAsync(CompanyIdA));
        Assert.Single(await harness.AuditRepository.ListRecentAsync(CompanyIdA, 50));
    }

    [Theory]
    [InlineData("2025-04-01", "2026-03-31")] // exact overlap
    [InlineData("2025-01-01", "2025-06-30")] // left partial overlap
    [InlineData("2026-01-01", "2026-06-30")] // right partial overlap
    [InlineData("2025-06-01", "2025-12-31")] // enclosed inside existing
    [InlineData("2025-01-01", "2026-12-31")] // enclosing existing
    [InlineData("2024-04-01", "2025-04-01")] // 1-day start boundary overlap
    [InlineData("2026-03-31", "2027-03-31")] // 1-day end boundary overlap
    public async Task P101B_C03_CreateAsync_RejectsAllOverlapShapes(string startIso, string endIso)
    {
        using FyTestHarness harness = await FyTestHarness.CreateAsync();
        await harness.Service.CreateAsync(new CreateFinancialYearRequest(
            CompanyIdA, "FY 2025-26", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31)));

        BusinessRuleViolationException ex = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.CreateAsync(new CreateFinancialYearRequest(
                CompanyIdA,
                "FY Overlap",
                DateOnly.ParseExact(startIso, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                DateOnly.ParseExact(endIso, "yyyy-MM-dd", CultureInfo.InvariantCulture))));

        Assert.Equal("FY_OVERLAP", ex.ErrorCode);
        Assert.Equal("FY_OVERLAP", ex.RuleCode);
        Assert.Null(ex.InnerException);
        Assert.Single(await harness.Service.ListAllAsync(CompanyIdA));
    }

    [Fact]
    public async Task P101B_C04_SqliteFyOverlapTriggerFallback_TranslatesCleanlyToBusinessRuleViolation()
    {
        using FyTestHarness harness = await FyTestHarness.CreateAsync();
        await harness.Service.CreateAsync(new CreateFinancialYearRequest(
            CompanyIdA, "FY 2025-26", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31)));

        // Wrap real repository so ListAllAsync returns empty (simulating bypassed pre-check),
        // proving real SQLite trg_financial_years_no_overlap_insert fallback translates cleanly to FY_OVERLAP.
        IFinancialYearRepository staleListRepo = Substitute.For<IFinancialYearRepository>();
        staleListRepo.ListAllAsync(Arg.Any<IUnitOfWork>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<FinancialYearRecord>>([]));
        staleListRepo.CreateAsync(Arg.Any<IUnitOfWork>(), Arg.Any<FinancialYearRecord>(), Arg.Any<CancellationToken>())
            .Returns(call => harness.FinancialYearRepository.CreateAsync(
                call.Arg<IUnitOfWork>(), call.Arg<FinancialYearRecord>(), call.Arg<CancellationToken>()));

        FinancialYearService fallbackService = new(
            harness.UnitOfWorkFactory,
            staleListRepo,
            harness.AuditRepository,
            new FailClosedFinancialYearPrivilegePolicy(),
            harness.TimeProvider,
            harness.Logger);

        BusinessRuleViolationException ex = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => fallbackService.CreateAsync(new CreateFinancialYearRequest(
                CompanyIdA, "FY Trigger Overlap", new DateOnly(2025, 6, 1), new DateOnly(2026, 6, 30))));

        Assert.Equal("FY_OVERLAP", ex.ErrorCode);
        Assert.Equal("FY_OVERLAP", ex.RuleCode);
        Assert.Null(ex.InnerException);
    }

    [Fact]
    public async Task P101B_C05_SetDefaultAsync_SwitchesAtomically_IsIdempotent_RejectsMissing_AndRejectsLockedPerDecP101b05()
    {
        using FyTestHarness harness = await FyTestHarness.CreateAsync();

        FinancialYearMutationResult fy1 = await harness.Service.CreateAsync(new CreateFinancialYearRequest(
            CompanyIdA, "FY 2024-25", new DateOnly(2024, 4, 1), new DateOnly(2025, 3, 31), SetAsDefault: true));
        FinancialYearMutationResult fy2 = await harness.Service.CreateAsync(new CreateFinancialYearRequest(
            CompanyIdA, "FY 2025-26", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31)));

        // Idempotent no-op on already-default open FY1: Changed=false, AuditLogId=null, 0 new audit rows
        int auditBeforeNoOp = (await harness.AuditRepository.ListRecentAsync(CompanyIdA, 50)).Count;
        FinancialYearMutationResult noOp = await harness.Service.SetDefaultAsync(new SetDefaultFinancialYearRequest(
            CompanyIdA, fy1.FinancialYear.FinancialYearId, "No-op check", "op-1"));
        Assert.False(noOp.Changed);
        Assert.Null(noOp.AuditLogId);
        Assert.Equal(auditBeforeNoOp, (await harness.AuditRepository.ListRecentAsync(CompanyIdA, 50)).Count);

        // Missing FY throws EntityNotFoundException and preserves FY1 as default
        EntityNotFoundException missingEx = await Assert.ThrowsAsync<EntityNotFoundException>(
            () => harness.Service.SetDefaultAsync(new SetDefaultFinancialYearRequest(CompanyIdA, 88888L)));
        Assert.Equal("FinancialYear", missingEx.EntityType);
        Assert.Equal(fy1.FinancialYear.FinancialYearId, (await harness.Service.GetDefaultAsync(CompanyIdA))?.FinancialYearId);

        // Atomic switch FY1 -> FY2 writes SetDefault audit row
        FinancialYearMutationResult switched = await harness.Service.SetDefaultAsync(new SetDefaultFinancialYearRequest(
            CompanyIdA, fy2.FinancialYear.FinancialYearId, "Switch active year", "op-1"));
        Assert.True(switched.Changed);
        Assert.NotNull(switched.AuditLogId);
        Assert.True(switched.FinancialYear.IsDefault);
        Assert.False((await harness.Service.GetByIdAsync(CompanyIdA, fy1.FinancialYear.FinancialYearId))!.IsDefault);
        Assert.Equal(fy2.FinancialYear.FinancialYearId, (await harness.Service.GetDefaultAsync(CompanyIdA))?.FinancialYearId);

        // Lock non-default FY1 -> SetDefaultAsync(FY1) MUST fail with FinancialYearLockedException (DEC-P101B-05 Option A)
        await harness.Service.LockAsync(new LockFinancialYearRequest(
            CompanyIdA, fy1.FinancialYear.FinancialYearId, "Close FY 2024-25", "op-1"));

        FinancialYearLockedException lockedNonDefaultEx = await Assert.ThrowsAsync<FinancialYearLockedException>(
            () => harness.Service.SetDefaultAsync(new SetDefaultFinancialYearRequest(
                CompanyIdA, fy1.FinancialYear.FinancialYearId, "Attempt default locked", "op-1")));
        Assert.Equal("FY_LOCKED", lockedNonDefaultEx.ErrorCode);
        Assert.Equal(fy1.FinancialYear.FinancialYearId, lockedNonDefaultEx.FinancialYearId);
        Assert.Equal(fy2.FinancialYear.FinancialYearId, (await harness.Service.GetDefaultAsync(CompanyIdA))?.FinancialYearId);

        // Lock already-default FY2 -> IsDefault remains true (DEC-P101B-05 Option A), and SetDefaultAsync(FY2) still rejects locked FY
        FinancialYearMutationResult lockedDefault = await harness.Service.LockAsync(new LockFinancialYearRequest(
            CompanyIdA, fy2.FinancialYear.FinancialYearId, "Close FY 2025-26", "op-1"));
        Assert.True(lockedDefault.FinancialYear.IsDefault);
        Assert.Equal(fy2.FinancialYear.FinancialYearId, (await harness.Service.GetDefaultAsync(CompanyIdA))?.FinancialYearId);

        await Assert.ThrowsAsync<FinancialYearLockedException>(
            () => harness.Service.SetDefaultAsync(new SetDefaultFinancialYearRequest(
                CompanyIdA, fy2.FinancialYear.FinancialYearId)));
    }

    #endregion

    #region Group D — Metadata Editing, Locked Immutability & 7-Table Date-Shrink Protection

    [Fact]
    public async Task P101B_D01_UpdateMetadataAsync_ExpandsOpenYearAndWritesAtomicAudit_AndRejectsLockedOrMissingOrOverlap()
    {
        using FyTestHarness harness = await FyTestHarness.CreateAsync();

        FinancialYearMutationResult fy1 = await harness.Service.CreateAsync(new CreateFinancialYearRequest(
            CompanyIdA, "FY 2024-25", new DateOnly(2024, 4, 1), new DateOnly(2025, 3, 31)));
        FinancialYearMutationResult fy2 = await harness.Service.CreateAsync(new CreateFinancialYearRequest(
            CompanyIdA, "FY 2025-26", new DateOnly(2025, 5, 1), new DateOnly(2026, 2, 28)));

        // Expand FY2 range & rename
        FinancialYearMutationResult updated = await harness.Service.UpdateMetadataAsync(new UpdateFinancialYearMetadataRequest(
            CompanyIdA,
            fy2.FinancialYear.FinancialYearId,
            "FY 2025-26 Full",
            new DateOnly(2025, 4, 1),
            new DateOnly(2026, 3, 31),
            Reason: "Correct fiscal boundaries",
            OperatorId: "op-1"));

        Assert.True(updated.Changed);
        Assert.NotNull(updated.AuditLogId);
        Assert.Equal("FY 2025-26 Full", updated.FinancialYear.Label);
        Assert.Equal(new DateOnly(2025, 4, 1), updated.FinancialYear.StartDate);
        Assert.Equal(new DateOnly(2026, 3, 31), updated.FinancialYear.EndDate);

        IReadOnlyList<AuditLogRecord> audits = await harness.AuditRepository.GetByEntityAsync(
            CompanyIdA, "FinancialYear", fy2.FinancialYear.FinancialYearId.ToString(CultureInfo.InvariantCulture));
        Assert.Equal(2, audits.Count);
        Assert.Equal("Update", audits[1].Operation);
        Assert.Contains("FY 2025-26", audits[1].PreviousStateJson!, StringComparison.Ordinal);
        Assert.Contains("FY 2025-26 Full", audits[1].NewStateJson!, StringComparison.Ordinal);

        // Reject missing FY
        await Assert.ThrowsAsync<EntityNotFoundException>(
            () => harness.Service.UpdateMetadataAsync(new UpdateFinancialYearMetadataRequest(
                CompanyIdA, 77777L, "Missing", new DateOnly(2027, 4, 1), new DateOnly(2028, 3, 31))));

        // Reject duplicate label with sibling FY1
        BusinessRuleViolationException dupEx = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.UpdateMetadataAsync(new UpdateFinancialYearMetadataRequest(
                CompanyIdA, fy2.FinancialYear.FinancialYearId, "FY 2024-25", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31))));
        Assert.Equal("FY_LABEL_DUPLICATE", dupEx.ErrorCode);

        // Reject overlap with sibling FY1 (1-day overlap on 2025-03-31)
        BusinessRuleViolationException overlapEx = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.UpdateMetadataAsync(new UpdateFinancialYearMetadataRequest(
                CompanyIdA, fy2.FinancialYear.FinancialYearId, "FY 2025-26 Full", new DateOnly(2025, 3, 31), new DateOnly(2026, 3, 31))));
        Assert.Equal("FY_OVERLAP", overlapEx.ErrorCode);

        // Lock FY2 -> metadata edits rejected with FinancialYearLockedException
        await harness.Service.LockAsync(new LockFinancialYearRequest(
            CompanyIdA, fy2.FinancialYear.FinancialYearId, "Close year", "op-1"));
        FinancialYearLockedException lockedEx = await Assert.ThrowsAsync<FinancialYearLockedException>(
            () => harness.Service.UpdateMetadataAsync(new UpdateFinancialYearMetadataRequest(
                CompanyIdA, fy2.FinancialYear.FinancialYearId, "Renamed Locked", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31))));
        Assert.Equal("FY_LOCKED", lockedEx.ErrorCode);
        Assert.Equal(fy2.FinancialYear.FinancialYearId, lockedEx.FinancialYearId);
    }

    [Theory]
    [InlineData("vouchers_cancelled")]
    [InlineData("payments")]
    [InlineData("bank_transfers")]
    [InlineData("stock_adjustments")]
    [InlineData("stock_movements")]
    [InlineData("journal_entries")]
    [InlineData("withholding_events")]
    public async Task P101B_D02_UpdateMetadataAsync_BlocksDateShrinkPastPersistedActivity_AcrossAllSevenTablesIndividually(string tableCase)
    {
        using FyTestHarness harness = await FyTestHarness.CreateAsync();
        FinancialYearMutationResult fy = await harness.Service.CreateAsync(new CreateFinancialYearRequest(
            CompanyIdA, "FY 2025-26", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31)));
        long fyId = fy.FinancialYear.FinancialYearId;
        await harness.SeedMasterFixturesAsync(CompanyIdA);

        const string activityIso = "2025-10-15";
        switch (tableCase)
        {
            case "vouchers_cancelled":
                await harness.InsertVoucherAsync(CompanyIdA, fyId, "INV-C1", activityIso, "Cancelled");
                break;
            case "payments":
                await harness.InsertPaymentAsync(CompanyIdA, fyId, "PAY-1", activityIso, "Posted");
                break;
            case "bank_transfers":
                await harness.InsertBankTransferAsync(CompanyIdA, fyId, "TRF-1", activityIso, "Posted");
                break;
            case "stock_adjustments":
                await harness.InsertStockAdjustmentAsync(CompanyIdA, fyId, "ADJ-1", activityIso, "Posted");
                break;
            case "stock_movements":
                await harness.InsertStockMovementAsync(CompanyIdA, fyId, activityIso);
                break;
            case "journal_entries":
                await harness.InsertJournalEntryAsync(CompanyIdA, fyId, "JRN-1", activityIso, "Posted");
                break;
            case "withholding_events":
            {
                // Voucher on 2025-10-15 + WHT with recognition=2025-10-15, posting=2025-12-20, deposit_due=2026-04-07
                long vId = await harness.InsertVoucherAsync(CompanyIdA, fyId, "INV-W1", activityIso, "Posted");
                await harness.InsertWithholdingEventAsync(
                    CompanyIdA, fyId, vId,
                    recognitionDate: activityIso,
                    postingDate: "2025-12-20",
                    depositDueDate: "2026-04-07",
                    status: "Posted",
                    idempotencyKey: "WHT-KEY-D02-0001");
                break;
            }
            default:
                throw new InvalidOperationException($"Unknown case: {tableCase}");
        }

        // Shrinking StartDate past 2025-10-15 -> rejected
        BusinessRuleViolationException exStart = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.UpdateMetadataAsync(new UpdateFinancialYearMetadataRequest(
                CompanyIdA, fyId, "FY 2025-26", new DateOnly(2025, 10, 16), new DateOnly(2026, 3, 31))));
        Assert.Equal("FY_DATE_RANGE_SHRINK_FORBIDDEN", exStart.ErrorCode);

        // Shrinking EndDate past 2025-10-15 -> rejected
        BusinessRuleViolationException exEnd = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.UpdateMetadataAsync(new UpdateFinancialYearMetadataRequest(
                CompanyIdA, fyId, "FY 2025-26", new DateOnly(2025, 4, 1), new DateOnly(2025, 10, 14))));
        Assert.Equal("FY_DATE_RANGE_SHRINK_FORBIDDEN", exEnd.ErrorCode);

        // Shrinking cleanly to [2025-10-01..2025-10-31] (which still covers 2025-10-15, AND for
        // withholding_events shrinks past posting_date=2025-12-20 and deposit_due_date=2026-04-07 per DEC-P101B-06 Option A!) -> SUCCEEDS!
        FinancialYearMutationResult validShrink = await harness.Service.UpdateMetadataAsync(new UpdateFinancialYearMetadataRequest(
            CompanyIdA, fyId, "FY 2025-26", new DateOnly(2025, 10, 1), new DateOnly(2025, 10, 31)));
        Assert.Equal(new DateOnly(2025, 10, 1), validShrink.FinancialYear.StartDate);
        Assert.Equal(new DateOnly(2025, 10, 31), validShrink.FinancialYear.EndDate);
    }

    #endregion

    #region Group E — Locking (DEC-P10-05, DEC-P101B-02, DEC-P101B-03, DEC-P101B-05)

    [Fact]
    public async Task P101B_E01_LockAsync_ValidatesMandatoryReasonAndOperatorId_AndRejectsMissingOrAlreadyLocked()
    {
        using FyTestHarness harness = await FyTestHarness.CreateAsync();
        FinancialYearMutationResult fy = await harness.Service.CreateAsync(new CreateFinancialYearRequest(
            CompanyIdA, "FY 2025-26", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31)));

        ApplicationValidationException exNoReason = await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.LockAsync(new LockFinancialYearRequest(CompanyIdA, fy.FinancialYear.FinancialYearId, "   ", "op-1")));
        Assert.Equal("FY_REASON_REQUIRED", exNoReason.ErrorCode);
        Assert.Equal("Reason", exNoReason.FieldName);

        ApplicationValidationException exNoOp = await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.LockAsync(new LockFinancialYearRequest(CompanyIdA, fy.FinancialYear.FinancialYearId, "Close", "")));
        Assert.Equal("FY_OPERATOR_ID_REQUIRED", exNoOp.ErrorCode);
        Assert.Equal("OperatorId", exNoOp.FieldName);

        ApplicationValidationException exBadReason = await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.LockAsync(new LockFinancialYearRequest(CompanyIdA, fy.FinancialYear.FinancialYearId, "Line1\nLine2", "op-1")));
        Assert.Equal("AUDIT_METADATA_INVALID", exBadReason.ErrorCode);

        await Assert.ThrowsAsync<EntityNotFoundException>(
            () => harness.Service.LockAsync(new LockFinancialYearRequest(CompanyIdA, 99999L, "Close", "op-1")));

        // Lock once -> succeeds; second lock -> FY_ALREADY_LOCKED
        await harness.Service.LockAsync(new LockFinancialYearRequest(CompanyIdA, fy.FinancialYear.FinancialYearId, "Close", "op-1"));
        BusinessRuleViolationException exAlready = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.LockAsync(new LockFinancialYearRequest(CompanyIdA, fy.FinancialYear.FinancialYearId, "Close again", "op-1")));
        Assert.Equal("FY_ALREADY_LOCKED", exAlready.ErrorCode);
    }

    [Theory]
    [InlineData("vouchers", "Draft")]
    [InlineData("vouchers", "Validated")]
    [InlineData("payments", "Draft")]
    [InlineData("payments", "Validated")]
    [InlineData("bank_transfers", "Draft")]
    [InlineData("bank_transfers", "Validated")]
    [InlineData("stock_adjustments", "Draft")]
    [InlineData("stock_adjustments", "Validated")]
    [InlineData("journal_entries", "Draft")]
    [InlineData("withholding_events", "Draft")]
    public async Task P101B_E02_LockAsync_BlockedByUnpostedDraftsAcrossAllSixDraftCapableTables_DecP1005OptionA(string table, string status)
    {
        using FyTestHarness harness = await FyTestHarness.CreateAsync();
        FinancialYearMutationResult fy = await harness.Service.CreateAsync(new CreateFinancialYearRequest(
            CompanyIdA, "FY 2025-26", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31)));
        long fyId = fy.FinancialYear.FinancialYearId;
        await harness.SeedMasterFixturesAsync(CompanyIdA);

        switch (table)
        {
            case "vouchers":
                await harness.InsertVoucherAsync(CompanyIdA, fyId, "INV-1", "2025-06-01", status);
                break;
            case "payments":
                await harness.InsertPaymentAsync(CompanyIdA, fyId, "PAY-1", "2025-06-01", status);
                break;
            case "bank_transfers":
                await harness.InsertBankTransferAsync(CompanyIdA, fyId, "TRF-1", "2025-06-01", status);
                break;
            case "stock_adjustments":
                await harness.InsertStockAdjustmentAsync(CompanyIdA, fyId, "ADJ-1", "2025-06-01", status);
                break;
            case "journal_entries":
                await harness.InsertJournalEntryAsync(CompanyIdA, fyId, "JRN-1", "2025-06-01", status);
                break;
            case "withholding_events":
            {
                long vId = await harness.InsertVoucherAsync(CompanyIdA, fyId, "INV-P1", "2025-06-01", "Posted");
                await harness.InsertWithholdingEventAsync(
                    CompanyIdA, fyId, vId, "2025-06-01", "2025-06-01", "2025-07-07", status, "WHT-KEY-E02-0001");
                break;
            }
            default:
                throw new InvalidOperationException($"Unknown table: {table}");
        }

        BusinessRuleViolationException ex = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.LockAsync(new LockFinancialYearRequest(CompanyIdA, fyId, "Close year", "op-1")));
        Assert.Equal("FY_LOCK_UNPOSTED_DRAFTS_EXIST", ex.ErrorCode);
        Assert.Equal("FY_LOCK_UNPOSTED_DRAFTS_EXIST", ex.RuleCode);

        // FY remains Open and zero Lock audit rows exist
        FinancialYearRecord? reloaded = await harness.Service.GetByIdAsync(CompanyIdA, fyId);
        Assert.Equal(FinancialYearStatus.Open, reloaded!.Status);
        Assert.Null(reloaded.LockDate);
    }

    [Fact]
    public async Task P101B_E03_LockAsync_SucceedsWhenOnlyPostedReversedCancelledAndStockMovementsExist_RecordsUtcLockDateAndSelfAttestedAudit_AndEnforcesSqliteFyLocked()
    {
        // Set non-UTC offset (+05:30) at 2026-05-16 01:00+05:30 == 2026-05-15 19:30Z -> UTC date MUST be 2026-05-15 (post-year-end closing!)
        DateTimeOffset istInstant = new(2026, 5, 16, 1, 0, 0, TimeSpan.FromHours(5.5));
        using FyTestHarness harness = await FyTestHarness.CreateAsync(initialTime: istInstant);

        FinancialYearMutationResult fy = await harness.Service.CreateAsync(new CreateFinancialYearRequest(
            CompanyIdA, "FY 2025-26", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31), SetAsDefault: true));
        long fyId = fy.FinancialYear.FinancialYearId;
        await harness.SeedMasterFixturesAsync(CompanyIdA);

        // Seed only Posted/Cancelled rows + immutable stock_movement across all 7 tables
        long vId = await harness.InsertVoucherAsync(CompanyIdA, fyId, "INV-P1", "2025-05-01", "Posted");
        await harness.InsertVoucherAsync(CompanyIdA, fyId, "INV-C1", "2025-05-02", "Cancelled");
        await harness.InsertPaymentAsync(CompanyIdA, fyId, "PAY-P1", "2025-06-01", "Posted");
        await harness.InsertBankTransferAsync(CompanyIdA, fyId, "TRF-P1", "2025-07-01", "Posted");
        await harness.InsertStockAdjustmentAsync(CompanyIdA, fyId, "ADJ-P1", "2025-08-01", "Posted");
        await harness.InsertStockMovementAsync(CompanyIdA, fyId, "2025-09-01");
        await harness.InsertJournalEntryAsync(CompanyIdA, fyId, "JRN-P1", "2025-10-01", "Posted");
        await harness.InsertWithholdingEventAsync(
            CompanyIdA, fyId, vId, "2025-11-01", "2025-11-01", "2025-12-07", "Posted", "WHT-KEY-E03-0001");

        FinancialYearMutationResult locked = await harness.Service.LockAsync(new LockFinancialYearRequest(
            CompanyIdA, fyId, "Statutory audit complete", "ca-local"));

        Assert.True(locked.Changed);
        Assert.NotNull(locked.AuditLogId);
        Assert.Equal(FinancialYearStatus.Locked, locked.FinancialYear.Status);
        // DEC-P101B-03 Option A: exact UTC clock date (2026-05-15, even though local IST is 2026-05-16 and > EndDate 2026-03-31)
        Assert.Equal(new DateOnly(2026, 5, 15), locked.FinancialYear.LockDate);
        // DEC-P101B-05 Option A: locking preserves IsDefault=true
        Assert.True(locked.FinancialYear.IsDefault);

        // DEC-P101B-02 & DEC-P101B-04 Option A: verify self-attested identity metadata in atomic Lock audit row
        IReadOnlyList<AuditLogRecord> audits = await harness.AuditRepository.GetByEntityAsync(
            CompanyIdA, "FinancialYear", fyId.ToString(CultureInfo.InvariantCulture));
        AuditLogRecord lockAudit = Assert.Single(audits, static a => a.Operation == "Lock");
        Assert.Equal("Statutory audit complete", lockAudit.Reason);
        Assert.Equal("ca-local", lockAudit.OperatorId);
        Assert.Equal(istInstant.ToUniversalTime(), lockAudit.OccurredAtUtc);

        using JsonDocument doc = JsonDocument.Parse(lockAudit.NewStateJson!);
        Assert.False(doc.RootElement.GetProperty("authenticationVerified").GetBoolean());
        Assert.Equal("SelfAttested", doc.RootElement.GetProperty("identitySource").GetString());
        Assert.Equal("2026-05-15", doc.RootElement.GetProperty("financialYear").GetProperty("lockDate").GetString());
        Assert.Equal(0, doc.RootElement.GetProperty("activitySummary").GetProperty("totalUnpostedDocumentCount").GetInt32());

        // Verify SQLite FY_LOCKED trigger blocks subsequent writes while historical rows stay untouched
        await using SqliteConnection conn = await harness.ConnectionFactory.OpenCompanyConnectionAsync(CompanyIdA);
        SqliteException lockedWriteEx = await Assert.ThrowsAsync<SqliteException>(() => FyTestHarness.ExecuteNonQueryAsync(conn, $"""
            INSERT INTO vouchers
                (financial_year_id, voucher_type, voucher_number, voucher_date, party_id,
                 subtotal_money_scaled, taxable_total_money_scaled, grand_total_money_scaled,
                 net_party_amount_money_scaled, cached_balance_money_scaled, status, created_at, updated_at)
            VALUES
                ({fyId}, 'Sale', 'INV-BLOCKED', '2025-12-01', 1,
                 10000, 10000, 10000, 10000, 10000, 'Draft', '2026-05-15T19:35:00Z', '2026-05-15T19:35:00Z');
            """));
        Assert.Contains("FY_LOCKED", lockedWriteEx.Message, StringComparison.Ordinal);

        // Historical row count untouched
        long voucherCount = await FyTestHarness.ExecuteScalarInt64Async(conn, $"SELECT COUNT(*) FROM vouchers WHERE financial_year_id = {fyId};");
        Assert.Equal(2L, voucherCount);
    }

    #endregion

    #region Group F — Fail-Closed Reopen & Isolated Test-Only Policy Mechanics (DEC-P101B-01 Option A)

    [Fact]
    public async Task P101B_F01_FailClosedPolicy_RejectsReopenBeforeOpeningUnitOfWorkWithZeroWrites()
    {
        IUnitOfWorkFactory spyUowFactory = Substitute.For<IUnitOfWorkFactory>();
        IFinancialYearRepository spyFyRepo = Substitute.For<IFinancialYearRepository>();
        IAuditLogRepository spyAuditRepo = Substitute.For<IAuditLogRepository>();
        CapturingLogger<FinancialYearService> logger = new();

        FinancialYearService service = new(
            spyUowFactory,
            spyFyRepo,
            spyAuditRepo,
            new FailClosedFinancialYearPrivilegePolicy(),
            new MutableFakeTimeProvider(FixedUtcTime),
            logger);

        BusinessRuleViolationException ex = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => service.ReopenAsync(new ReopenFinancialYearRequest(CompanyIdA, 1L, "Attempt reopen", "op-1")));

        Assert.Equal("FY_REOPEN_AUTHORIZATION_UNAVAILABLE", ex.ErrorCode);
        Assert.Equal("FY_REOPEN_UNAUTHORIZED", ex.RuleCode);
        Assert.Null(ex.InnerException);
        Assert.Empty(ex.Data);

        await spyUowFactory.DidNotReceiveWithAnyArgs().CreateCompanyUnitOfWorkAsync(default!, default);
        await spyFyRepo.DidNotReceiveWithAnyArgs().SetStatusAsync(default!, default, default, default, default, default);
        await spyAuditRepo.DidNotReceiveWithAnyArgs().AppendAsync(default!, default!, default);
    }

    [Fact]
    public async Task P101B_F02_ReopenAsync_RejectsSelfAttestedOrUnverifiedPolicyDecisionEvenIfIsAuthorizedIsTrue()
    {
        using FyTestHarness harness = await FyTestHarness.CreateAsync();
        FinancialYearMutationResult fy = await harness.Service.CreateAsync(new CreateFinancialYearRequest(
            CompanyIdA, "FY 2025-26", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31)));
        await harness.Service.LockAsync(new LockFinancialYearRequest(
            CompanyIdA, fy.FinancialYear.FinancialYearId, "Close", "op-1"));

        // Rogue policy attempting self-attested or unverified authorization MUST still fail closed!
        IFinancialYearPrivilegePolicy[] unsafePolicies =
        [
            new StaticDecisionPrivilegePolicy(FinancialYearPrivilegeDecision.Authorized(authenticationVerified: false, identitySource: "VerifiedIdp")),
            new StaticDecisionPrivilegePolicy(FinancialYearPrivilegeDecision.Authorized(authenticationVerified: true, identitySource: "SelfAttested")),
            new StaticDecisionPrivilegePolicy(FinancialYearPrivilegeDecision.Authorized(authenticationVerified: true, identitySource: "  "))
        ];

        foreach (IFinancialYearPrivilegePolicy unsafePolicy in unsafePolicies)
        {
            FinancialYearService service = new(
                harness.UnitOfWorkFactory,
                harness.FinancialYearRepository,
                harness.AuditRepository,
                unsafePolicy,
                harness.TimeProvider,
                harness.Logger);

            BusinessRuleViolationException ex = await Assert.ThrowsAsync<BusinessRuleViolationException>(
                () => service.ReopenAsync(new ReopenFinancialYearRequest(
                    CompanyIdA, fy.FinancialYear.FinancialYearId, "Attempt unsafe reopen", "op-1")));
            Assert.Equal("FY_REOPEN_AUTHORIZATION_UNAVAILABLE", ex.ErrorCode);
            Assert.Equal("FY_REOPEN_UNAUTHORIZED", ex.RuleCode);
        }

        // FY remains locked with zero Reopen audit rows
        FinancialYearRecord? reloaded = await harness.Service.GetByIdAsync(CompanyIdA, fy.FinancialYear.FinancialYearId);
        Assert.Equal(FinancialYearStatus.Locked, reloaded!.Status);
        IReadOnlyList<AuditLogRecord> audits = await harness.AuditRepository.GetByEntityAsync(
            CompanyIdA, "FinancialYear", fy.FinancialYear.FinancialYearId.ToString(CultureInfo.InvariantCulture));
        Assert.DoesNotContain(audits, static a => a.Operation == "Reopen");
    }

    [Fact]
    public async Task P101B_F03_IsolatedTestOnlyVerifiedPolicy_ExercisesReopenTransitionAtomicAuditAndRestoredWriteability()
    {
        using FyTestHarness harness = await FyTestHarness.CreateAsync();
        FinancialYearMutationResult fy = await harness.Service.CreateAsync(new CreateFinancialYearRequest(
            CompanyIdA, "FY 2025-26", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31)));
        long fyId = fy.FinancialYear.FinancialYearId;
        await harness.SeedMasterFixturesAsync(CompanyIdA);

        await harness.Service.LockAsync(new LockFinancialYearRequest(CompanyIdA, fyId, "Annual close", "op-1"));

        // Isolated test-only verified policy double (strictly outside production DI — 3-way test separation)
        FinancialYearService testAuthorizedService = new(
            harness.UnitOfWorkFactory,
            harness.FinancialYearRepository,
            harness.AuditRepository,
            new StaticDecisionPrivilegePolicy(FinancialYearPrivilegeDecision.Authorized(
                authenticationVerified: true,
                identitySource: "TestVerifiedPolicy")),
            harness.TimeProvider,
            harness.Logger);

        harness.TimeProvider.Advance(TimeSpan.FromHours(2));
        FinancialYearMutationResult reopened = await testAuthorizedService.ReopenAsync(new ReopenFinancialYearRequest(
            CompanyIdA, fyId, "Audit adjustment approved by statutory auditor", "auditor-verified"));

        Assert.True(reopened.Changed);
        Assert.NotNull(reopened.AuditLogId);
        Assert.Equal(FinancialYearStatus.Open, reopened.FinancialYear.Status);
        Assert.Null(reopened.FinancialYear.LockDate);

        // Atomic Reopen audit row persisted
        IReadOnlyList<AuditLogRecord> audits = await harness.AuditRepository.GetByEntityAsync(
            CompanyIdA, "FinancialYear", fyId.ToString(CultureInfo.InvariantCulture));
        AuditLogRecord reopenAudit = Assert.Single(audits, static a => a.Operation == "Reopen");
        Assert.Equal("Audit adjustment approved by statutory auditor", reopenAudit.Reason);
        Assert.Equal("auditor-verified", reopenAudit.OperatorId);
        using JsonDocument doc = JsonDocument.Parse(reopenAudit.NewStateJson!);
        Assert.True(doc.RootElement.GetProperty("authenticationVerified").GetBoolean());
        Assert.Equal("TestVerifiedPolicy", doc.RootElement.GetProperty("identitySource").GetString());
        Assert.Equal("Open", doc.RootElement.GetProperty("financialYear").GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("financialYear").GetProperty("lockDate").ValueKind);

        // Reopening an already-open FY fails with FY_ALREADY_OPEN
        BusinessRuleViolationException alreadyOpenEx = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => testAuthorizedService.ReopenAsync(new ReopenFinancialYearRequest(
                CompanyIdA, fyId, "Second reopen", "auditor-verified")));
        Assert.Equal("FY_ALREADY_OPEN", alreadyOpenEx.ErrorCode);

        // Missing FY fails with EntityNotFoundException
        await Assert.ThrowsAsync<EntityNotFoundException>(
            () => testAuthorizedService.ReopenAsync(new ReopenFinancialYearRequest(
                CompanyIdA, 99999L, "Missing reopen", "auditor-verified")));

        // Mandatory Reason & OperatorId enforced
        await Assert.ThrowsAsync<ApplicationValidationException>(
            () => testAuthorizedService.ReopenAsync(new ReopenFinancialYearRequest(CompanyIdA, fyId, "", "auditor-verified")));
        await Assert.ThrowsAsync<ApplicationValidationException>(
            () => testAuthorizedService.ReopenAsync(new ReopenFinancialYearRequest(CompanyIdA, fyId, "Reason", "")));

        // Writeability restored on real SQLite
        await harness.InsertVoucherAsync(CompanyIdA, fyId, "INV-AFTER-REOPEN", "2025-12-01", "Draft");
    }

    #endregion

    #region Group G — Atomicity, Rollback, Uncertain Commit, Disposal, Sanitization & Concurrency

    [Fact]
    public async Task P101B_G01_AuditAppendFailure_RollsBackFinancialYearMutationAtomically()
    {
        using FyTestHarness harness = await FyTestHarness.CreateAsync();

        IAuditLogRepository failingAudit = Substitute.For<IAuditLogRepository>();
        failingAudit.AppendAsync(Arg.Any<IUnitOfWork>(), Arg.Any<AuditLogRecord>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new PersistenceException("SECRET_SQL_AUDIT_FAIL", DatabaseKind.Company, "AuditLog.Append", 19, 19));

        FinancialYearService faultyService = new(
            harness.UnitOfWorkFactory,
            harness.FinancialYearRepository,
            failingAudit,
            new FailClosedFinancialYearPrivilegePolicy(),
            harness.TimeProvider,
            harness.Logger);

        PersistenceException ex = await Assert.ThrowsAsync<PersistenceException>(
            () => faultyService.CreateAsync(new CreateFinancialYearRequest(
                CompanyIdA, "FY Rollback", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31))));

        Assert.DoesNotContain("SECRET_SQL_AUDIT_FAIL", ex.Message, StringComparison.Ordinal);
        Assert.Null(ex.InnerException);

        // Zero FY rows and zero audit rows persisted
        Assert.Empty(await harness.Service.ListAllAsync(CompanyIdA));
        Assert.Empty(await harness.AuditRepository.ListRecentAsync(CompanyIdA, 50));
    }

    [Fact]
    public async Task P101B_G02_CommitUncertain_ReturnsUnknownOutcomeWithZeroExplicitRollbacksAndZeroRetries()
    {
        IUnitOfWorkFactory mockFactory = Substitute.For<IUnitOfWorkFactory>();
        FakeFaultyUnitOfWork uow = new(
            CompanyIdA,
            onCommitAsync: u =>
            {
                u.SetOutcome(UnitOfWorkTransactionOutcome.CommitUncertain, hasActiveTransaction: false);
                throw new PersistenceException("SECRET_COMMIT_IO_ERR", DatabaseKind.Company, "Commit", 10, 10);
            });
        mockFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IUnitOfWork>(uow));

        IFinancialYearRepository mockFyRepo = Substitute.For<IFinancialYearRepository>();
        mockFyRepo.ListAllAsync(uow, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<FinancialYearRecord>>([]));
        mockFyRepo.CreateAsync(uow, Arg.Any<FinancialYearRecord>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(1L));

        IAuditLogRepository mockAuditRepo = Substitute.For<IAuditLogRepository>();
        mockAuditRepo.AppendAsync(uow, Arg.Any<AuditLogRecord>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(10L));

        CapturingLogger<FinancialYearService> logger = new();
        FinancialYearService service = new(
            mockFactory,
            mockFyRepo,
            mockAuditRepo,
            new FailClosedFinancialYearPrivilegePolicy(),
            new MutableFakeTimeProvider(FixedUtcTime),
            logger);

        ApplicationServiceException ex = await Assert.ThrowsAsync<ApplicationServiceException>(
            () => service.CreateAsync(new CreateFinancialYearRequest(
                CompanyIdA, "FY Uncertain", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31))));

        Assert.Equal("FY_TRANSACTION_OUTCOME_UNKNOWN", ex.ErrorCode);
        Assert.Null(ex.InnerException);
        Assert.DoesNotContain("SECRET_COMMIT_IO_ERR", ex.ToString(), StringComparison.Ordinal);

        // Strictly 0 explicit rollbacks, 0 retries (1 commit attempt), exact-once DisposeAsync
        Assert.Equal(1, uow.CommitCallCount);
        Assert.Equal(0, uow.RollbackCallCount);
        Assert.Equal(1, uow.DisposeCallCount);
        Assert.All(logger.Entries, static entry =>
        {
            Assert.Null(entry.Exception);
            Assert.DoesNotContain("SECRET_COMMIT_IO_ERR", entry.FormattedMessage, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task P101B_G03_PostCommitDisposalAndWorkspaceLockFailures_SurfaceCommittedCodesWithoutSwallowingOrMisclassifyingAsCancel()
    {
        // Case 1: Committed + DisposeAsync throws OperationCanceledException -> FY_COMMITTED_DISPOSAL_FAILED (NOT cancellation!)
        {
            IUnitOfWorkFactory mockFactory = Substitute.For<IUnitOfWorkFactory>();
            FakeFaultyUnitOfWork uow = new(
                CompanyIdA,
                onDisposeAsync: _ => throw new OperationCanceledException("SECRET_POST_COMMIT_DISPOSE_CANCEL"));
            mockFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IUnitOfWork>(uow));

            IFinancialYearRepository mockFyRepo = Substitute.For<IFinancialYearRepository>();
            mockFyRepo.ListAllAsync(uow, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<FinancialYearRecord>>([]));
            mockFyRepo.CreateAsync(uow, Arg.Any<FinancialYearRecord>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(1L));
            IAuditLogRepository mockAuditRepo = Substitute.For<IAuditLogRepository>();
            mockAuditRepo.AppendAsync(uow, Arg.Any<AuditLogRecord>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(10L));

            CapturingLogger<FinancialYearService> logger = new();
            FinancialYearService service = new(
                mockFactory, mockFyRepo, mockAuditRepo, new FailClosedFinancialYearPrivilegePolicy(),
                new MutableFakeTimeProvider(FixedUtcTime), logger);

            ApplicationServiceException ex = await Assert.ThrowsAsync<ApplicationServiceException>(
                () => service.CreateAsync(new CreateFinancialYearRequest(
                    CompanyIdA, "FY PostCommit", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31))));

            Assert.Equal("FY_COMMITTED_DISPOSAL_FAILED", ex.ErrorCode);
            Assert.Null(ex.InnerException);
            Assert.Equal(0, uow.RollbackCallCount);
            Assert.Equal(1, uow.DisposeCallCount);
            Assert.All(logger.Entries, static e => Assert.Null(e.Exception));
        }

        // Case 2: Committed + WorkspaceLockUnavailableException during DisposeAsync -> FY_COMMITTED_WORKSPACE_LOCK_RELEASE_FAILED
        {
            IUnitOfWorkFactory mockFactory = Substitute.For<IUnitOfWorkFactory>();
            FakeFaultyUnitOfWork uow = new(
                CompanyIdA,
                onDisposeAsync: _ => throw new WorkspaceLockUnavailableException("SECRET_LOCK_PATH_C:\\Users\\Private"));
            mockFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IUnitOfWork>(uow));

            IFinancialYearRepository mockFyRepo = Substitute.For<IFinancialYearRepository>();
            mockFyRepo.ListAllAsync(uow, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<FinancialYearRecord>>([]));
            mockFyRepo.CreateAsync(uow, Arg.Any<FinancialYearRecord>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(1L));
            IAuditLogRepository mockAuditRepo = Substitute.For<IAuditLogRepository>();
            mockAuditRepo.AppendAsync(uow, Arg.Any<AuditLogRecord>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(10L));

            CapturingLogger<FinancialYearService> logger = new();
            FinancialYearService service = new(
                mockFactory, mockFyRepo, mockAuditRepo, new FailClosedFinancialYearPrivilegePolicy(),
                new MutableFakeTimeProvider(FixedUtcTime), logger);

            ApplicationServiceException ex = await Assert.ThrowsAsync<ApplicationServiceException>(
                () => service.CreateAsync(new CreateFinancialYearRequest(
                    CompanyIdA, "FY LockFail", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31))));

            Assert.Equal("FY_COMMITTED_WORKSPACE_LOCK_RELEASE_FAILED", ex.ErrorCode);
            Assert.Null(ex.InnerException);
            Assert.DoesNotContain("SECRET_LOCK_PATH", ex.ToString(), StringComparison.Ordinal);
            Assert.All(logger.Entries, static e =>
            {
                Assert.Null(e.Exception);
                Assert.DoesNotContain("SECRET_LOCK_PATH", e.FormattedMessage, StringComparison.Ordinal);
            });
        }
    }

    [Fact]
    public async Task P101B_G04_PreCommitCancellationAndRollbackFailure_PreservesPrimaryExceptionAndNeverLeaksSecrets()
    {
        const string sentinelReason = "SENSITIVE_REASON_TOKEN_XYZ_999";
        const string sentinelError = @"C:\SecretWorkspace\company.db SELECT * FROM secret_table";

        IUnitOfWorkFactory mockFactory = Substitute.For<IUnitOfWorkFactory>();
        FakeFaultyUnitOfWork uow = new(
            CompanyIdA,
            onRollbackAsync: _ => throw new IOException("SECRET_ROLLBACK_IO_" + sentinelError),
            onDisposeAsync: _ => throw new InvalidOperationException("SECRET_DISPOSE_" + sentinelError));
        mockFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IUnitOfWork>(uow));

        IFinancialYearRepository mockFyRepo = Substitute.For<IFinancialYearRepository>();
        mockFyRepo.ListAllAsync(uow, Arg.Any<CancellationToken>())
            .ThrowsAsync(new PersistenceBusyException("RAW_BUSY_" + sentinelError, DatabaseKind.Company, "FinancialYear.ListAll", 5, 5));

        IAuditLogRepository mockAuditRepo = Substitute.For<IAuditLogRepository>();
        CapturingLogger<FinancialYearService> logger = new();

        FinancialYearService service = new(
            mockFactory, mockFyRepo, mockAuditRepo, new FailClosedFinancialYearPrivilegePolicy(),
            new MutableFakeTimeProvider(FixedUtcTime), logger);

        // Primary PersistenceBusyException must be preserved even though BOTH RollbackAsync and DisposeAsync threw!
        PersistenceBusyException ex = await Assert.ThrowsAsync<PersistenceBusyException>(
            () => service.CreateAsync(new CreateFinancialYearRequest(
                CompanyIdA, "FY Sanitize", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31),
                Reason: sentinelReason, OperatorId: "op-secret-777")));

        Assert.Null(ex.InnerException);
        Assert.Empty(ex.Data);
        Assert.DoesNotContain(sentinelError, ex.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(sentinelReason, ex.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, uow.RollbackCallCount);
        Assert.Equal(1, uow.DisposeCallCount);

        // Every captured log entry must have Exception == null and zero sentinel secrets
        Assert.NotEmpty(logger.Entries);
        foreach (CapturedLogEntry entry in logger.Entries)
        {
            Assert.Null(entry.Exception);
            Assert.DoesNotContain(sentinelReason, entry.FormattedMessage, StringComparison.Ordinal);
            Assert.DoesNotContain(sentinelError, entry.FormattedMessage, StringComparison.Ordinal);
            Assert.DoesNotContain("op-secret-777", entry.FormattedMessage, StringComparison.Ordinal);
        }

        // Pre-commit cancellation check right before CommitAsync
        using CancellationTokenSource cts = new();
        FakeFaultyUnitOfWork cancelUow = new(CompanyIdA);
        mockFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IUnitOfWork>(cancelUow));

        IFinancialYearRepository okRepo = Substitute.For<IFinancialYearRepository>();
        okRepo.ListAllAsync(cancelUow, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<FinancialYearRecord>>([]));
        okRepo.CreateAsync(cancelUow, Arg.Any<FinancialYearRecord>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(1L));
        IAuditLogRepository cancelOnAudit = Substitute.For<IAuditLogRepository>();
        cancelOnAudit.AppendAsync(cancelUow, Arg.Any<AuditLogRecord>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                cts.Cancel();
                return Task.FromResult(1L);
            });

        FinancialYearService cancelService = new(
            mockFactory, okRepo, cancelOnAudit, new FailClosedFinancialYearPrivilegePolicy(),
            new MutableFakeTimeProvider(FixedUtcTime), logger);

        OperationCanceledException cancelEx = await Assert.ThrowsAsync<OperationCanceledException>(
            () => cancelService.CreateAsync(
                new CreateFinancialYearRequest(CompanyIdA, "FY Cancel", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31)),
                cts.Token));

        Assert.Equal("The financial year operation was canceled.", cancelEx.Message);
        Assert.Equal(0, cancelUow.CommitCallCount);
        Assert.Equal(1, cancelUow.RollbackCallCount);
        Assert.Equal(1, cancelUow.DisposeCallCount);
    }

    [Fact]
    public async Task P101B_G05_ConcurrentCreatesAndMultiCompanyIsolation_SerializeCleanly()
    {
        using FyTestHarness harness = await FyTestHarness.CreateAsync(migrateCompanyB: true);

        // Concurrent non-overlapping creates on Company A serialize cleanly via IWorkspaceLock + BEGIN IMMEDIATE
        Task<FinancialYearMutationResult>[] tasks =
        [
            harness.Service.CreateAsync(new CreateFinancialYearRequest(CompanyIdA, "FY 2022-23", new DateOnly(2022, 4, 1), new DateOnly(2023, 3, 31))),
            harness.Service.CreateAsync(new CreateFinancialYearRequest(CompanyIdA, "FY 2023-24", new DateOnly(2023, 4, 1), new DateOnly(2024, 3, 31))),
            harness.Service.CreateAsync(new CreateFinancialYearRequest(CompanyIdA, "FY 2024-25", new DateOnly(2024, 4, 1), new DateOnly(2025, 3, 31))),
            harness.Service.CreateAsync(new CreateFinancialYearRequest(CompanyIdA, "FY 2025-26", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31)))
        ];

        FinancialYearMutationResult[] results = await Task.WhenAll(tasks);
        Assert.Equal(4, results.Length);
        Assert.Equal(4, (await harness.Service.ListAllAsync(CompanyIdA)).Count);

        // Company B remains completely isolated (0 financial years) and can independently create FY 2025-26
        Assert.Empty(await harness.Service.ListAllAsync(CompanyIdB));
        FinancialYearMutationResult companyBFy = await harness.Service.CreateAsync(new CreateFinancialYearRequest(
            CompanyIdB, "FY 2025-26", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31), SetAsDefault: true));
        Assert.Single(await harness.Service.ListAllAsync(CompanyIdB));
        Assert.Equal("FY 2025-26", companyBFy.FinancialYear.Label);
    }

    #endregion

    #region Test Doubles & Real-SQLite Harness

    private sealed class FyTestHarness : IDisposable
    {
        private readonly string _root;

        private FyTestHarness(
            string root,
            SqliteConnectionFactory connectionFactory,
            SqliteUnitOfWorkFactory unitOfWorkFactory,
            FinancialYearRepository financialYearRepository,
            AuditLogRepository auditRepository,
            MutableFakeTimeProvider timeProvider,
            CapturingLogger<FinancialYearService> logger,
            FinancialYearService service)
        {
            _root = root;
            ConnectionFactory = connectionFactory;
            UnitOfWorkFactory = unitOfWorkFactory;
            FinancialYearRepository = financialYearRepository;
            AuditRepository = auditRepository;
            TimeProvider = timeProvider;
            Logger = logger;
            Service = service;
        }

        public SqliteConnectionFactory ConnectionFactory { get; }

        public SqliteUnitOfWorkFactory UnitOfWorkFactory { get; }

        public FinancialYearRepository FinancialYearRepository { get; }

        public AuditLogRepository AuditRepository { get; }

        public MutableFakeTimeProvider TimeProvider { get; }

        public CapturingLogger<FinancialYearService> Logger { get; }

        public FinancialYearService Service { get; }

        public static async Task<FyTestHarness> CreateAsync(
            DateTimeOffset? initialTime = null,
            bool migrateCompanyB = false)
        {
            string root = Path.Combine(Path.GetTempPath(), $"ld_p101b_{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);

            SqliteWorkspaceOptions options = new(root);
            SqliteConnectionFactory connectionFactory = new(options);
            WorkspaceMutexLock workspaceLock = new(options);
            SqliteMigrationRunner runner = new(options, connectionFactory, workspaceLock, appVersion: "1.0.0-test");

            await runner.MigrateRegistryAsync();
            await runner.MigrateCompanyAsync(CompanyIdA);
            if (migrateCompanyB)
            {
                await runner.MigrateCompanyAsync(CompanyIdB);
            }

            SqliteUnitOfWorkFactory uowFactory = new(
                options,
                connectionFactory,
                workspaceLock,
                runner,
                Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);

            FinancialYearRepository fyRepo = new(uowFactory);
            AuditLogRepository auditRepo = new(uowFactory);
            MutableFakeTimeProvider timeProvider = new(initialTime ?? FixedUtcTime);
            CapturingLogger<FinancialYearService> logger = new();
            FinancialYearService service = new(
                uowFactory,
                fyRepo,
                auditRepo,
                new FailClosedFinancialYearPrivilegePolicy(),
                timeProvider,
                logger);

            return new FyTestHarness(root, connectionFactory, uowFactory, fyRepo, auditRepo, timeProvider, logger, service);
        }

        public async Task SeedMasterFixturesAsync(string companyId)
        {
            await using SqliteConnection conn = await ConnectionFactory.OpenCompanyConnectionAsync(companyId);
            await ExecuteNonQueryAsync(conn, """
                INSERT INTO accounts (account_code, account_name, account_class, account_sub_type, normal_side, is_system, created_at, updated_at)
                VALUES
                    ('1001', 'Cash In Hand', 'Asset', 'Cash', 'Debit', 1, '2025-04-01T00:00:00Z', '2025-04-01T00:00:00Z'),
                    ('1002', 'HDFC Bank',    'Asset', 'Bank', 'Debit', 1, '2025-04-01T00:00:00Z', '2025-04-01T00:00:00Z');

                INSERT INTO parties (party_role, party_name, created_at, updated_at)
                VALUES ('Customer', 'Alpha Customer', '2025-04-01T00:00:00Z', '2025-04-01T00:00:00Z');

                INSERT INTO units (unit_code, unit_name, gst_uqc, decimal_places, is_active)
                VALUES ('PCS', 'Pieces', 'PCS', 2, 1);

                INSERT INTO items (sku, item_name, item_type, base_unit_id, created_at, updated_at)
                VALUES ('SKU-001', 'Widget', 'Goods', 1, '2025-04-01T00:00:00Z', '2025-04-01T00:00:00Z');

                INSERT INTO withholding_tax_rules (
                    rule_code, statutory_regime, tax_kind, section_code, nature_classification,
                    effective_from, payer_eligibility, payee_eligibility, pan_condition,
                    trigger_event_type, threshold_type, threshold_aggregation_period,
                    calculation_base, rate_percentage_scaled, source_url, source_reference,
                    created_at
                )
                VALUES (
                    'TDS_194C_TEST', 'IT_ACT_1961', 'TDS', '194C', 'Contractor',
                    '2025-04-01', 'Any', 'ResidentAny', 'ValidPanFurnished',
                    'CreditOrPaymentEarlier', 'None', 'None',
                    'PreTaxTaxableValue', 10000, 'https://incometaxindia.gov.in/test', 'Sec 194C',
                    '2025-04-01T00:00:00Z'
                );
                """);
        }

        public async Task<long> InsertVoucherAsync(string companyId, long fyId, string number, string dateIso, string targetStatus)
        {
            await using SqliteConnection conn = await ConnectionFactory.OpenCompanyConnectionAsync(companyId);
            await ExecuteNonQueryAsync(conn, $"""
                INSERT INTO vouchers
                    (financial_year_id, voucher_type, voucher_number, voucher_date, party_id,
                     subtotal_money_scaled, taxable_total_money_scaled, grand_total_money_scaled,
                     net_party_amount_money_scaled, cached_balance_money_scaled, status, created_at, updated_at)
                VALUES
                    ({fyId}, 'Sale', '{number}', '{dateIso}', 1,
                     100000, 100000, 100000, 100000, 100000, 'Draft', '{dateIso}T00:00:00Z', '{dateIso}T00:00:00Z');
                """);
            long id = await ExecuteScalarInt64Async(conn, "SELECT last_insert_rowid();");

            if (!string.Equals(targetStatus, "Draft", StringComparison.Ordinal))
            {
                string postedClause = string.Equals(targetStatus, "Posted", StringComparison.Ordinal)
                    ? $", posted_at = '{dateIso}T00:00:01Z'"
                    : string.Empty;
                await ExecuteNonQueryAsync(conn, $"UPDATE vouchers SET status = '{targetStatus}'{postedClause}, updated_at = '{dateIso}T00:00:02Z' WHERE voucher_id = {id};");
            }

            return id;
        }

        public async Task<long> InsertPaymentAsync(string companyId, long fyId, string number, string dateIso, string targetStatus)
        {
            await using SqliteConnection conn = await ConnectionFactory.OpenCompanyConnectionAsync(companyId);
            await ExecuteNonQueryAsync(conn, $"""
                INSERT INTO payments
                    (financial_year_id, payment_type, payment_number, payment_date, party_id, account_id, payment_mode,
                     amount_money_scaled, status, created_at, updated_at)
                VALUES
                    ({fyId}, 'Receipt', '{number}', '{dateIso}', 1, 1, 'Cash',
                     100000, 'Draft', '{dateIso}T00:00:00Z', '{dateIso}T00:00:00Z');
                """);
            long id = await ExecuteScalarInt64Async(conn, "SELECT last_insert_rowid();");

            if (!string.Equals(targetStatus, "Draft", StringComparison.Ordinal))
            {
                string postedClause = string.Equals(targetStatus, "Posted", StringComparison.Ordinal)
                    ? $", posted_at = '{dateIso}T00:00:01Z'"
                    : string.Empty;
                await ExecuteNonQueryAsync(conn, $"UPDATE payments SET status = '{targetStatus}'{postedClause}, updated_at = '{dateIso}T00:00:02Z' WHERE payment_id = {id};");
            }

            return id;
        }

        public async Task<long> InsertBankTransferAsync(string companyId, long fyId, string number, string dateIso, string targetStatus)
        {
            await using SqliteConnection conn = await ConnectionFactory.OpenCompanyConnectionAsync(companyId);
            await ExecuteNonQueryAsync(conn, $"""
                INSERT INTO bank_transfers
                    (financial_year_id, transfer_number, transfer_date, from_account_id, to_account_id,
                     amount_money_scaled, status, created_at, updated_at)
                VALUES
                    ({fyId}, '{number}', '{dateIso}', 1, 2,
                     50000, 'Draft', '{dateIso}T00:00:00Z', '{dateIso}T00:00:00Z');
                """);
            long id = await ExecuteScalarInt64Async(conn, "SELECT last_insert_rowid();");

            if (!string.Equals(targetStatus, "Draft", StringComparison.Ordinal))
            {
                string postedClause = string.Equals(targetStatus, "Posted", StringComparison.Ordinal)
                    ? $", posted_at = '{dateIso}T00:00:01Z'"
                    : string.Empty;
                await ExecuteNonQueryAsync(conn, $"UPDATE bank_transfers SET status = '{targetStatus}'{postedClause}, updated_at = '{dateIso}T00:00:02Z' WHERE transfer_id = {id};");
            }

            return id;
        }

        public async Task<long> InsertStockAdjustmentAsync(string companyId, long fyId, string number, string dateIso, string targetStatus)
        {
            await using SqliteConnection conn = await ConnectionFactory.OpenCompanyConnectionAsync(companyId);
            await ExecuteNonQueryAsync(conn, $"""
                INSERT INTO stock_adjustments
                    (financial_year_id, adjustment_number, adjustment_date, reason, status, created_at, updated_at)
                VALUES
                    ({fyId}, '{number}', '{dateIso}', 'Cycle count', 'Draft', '{dateIso}T00:00:00Z', '{dateIso}T00:00:00Z');
                """);
            long id = await ExecuteScalarInt64Async(conn, "SELECT last_insert_rowid();");

            if (!string.Equals(targetStatus, "Draft", StringComparison.Ordinal))
            {
                string postedClause = string.Equals(targetStatus, "Posted", StringComparison.Ordinal)
                    ? $", posted_at = '{dateIso}T00:00:01Z'"
                    : string.Empty;
                await ExecuteNonQueryAsync(conn, $"UPDATE stock_adjustments SET status = '{targetStatus}'{postedClause}, updated_at = '{dateIso}T00:00:02Z' WHERE adjustment_id = {id};");
            }

            return id;
        }

        public async Task InsertStockMovementAsync(string companyId, long fyId, string dateIso)
        {
            await using SqliteConnection conn = await ConnectionFactory.OpenCompanyConnectionAsync(companyId);
            await ExecuteNonQueryAsync(conn, $"""
                INSERT INTO stock_movements
                    (financial_year_id, item_id, movement_date, movement_type, source_type, source_id,
                     quantity_delta_scaled, unit_cost_money_scaled, total_cost_money_scaled, created_at)
                VALUES
                    ({fyId}, 1, '{dateIso}', 'Opening', 'ItemOpening', 1,
                     10000, 10000, 10000, '{dateIso}T00:00:00Z');
                """);
        }

        public async Task<long> InsertJournalEntryAsync(string companyId, long fyId, string number, string dateIso, string targetStatus)
        {
            await using SqliteConnection conn = await ConnectionFactory.OpenCompanyConnectionAsync(companyId);
            await ExecuteNonQueryAsync(conn, $"""
                INSERT INTO journal_entries
                    (entry_number, financial_year_id, entry_date, source_type, posting_action, posting_key, status, created_at)
                VALUES
                    ('{number}', {fyId}, '{dateIso}', 'ManualJournal', 'Post', 'PK-{number}-{Guid.NewGuid():N}', 'Draft', '{dateIso}T00:00:00Z');
                """);
            long id = await ExecuteScalarInt64Async(conn, "SELECT last_insert_rowid();");

            if (string.Equals(targetStatus, "Posted", StringComparison.Ordinal))
            {
                // Journal posting requires >= 2 balanced lines per JRN_MIN_LINES / JRN_UNBALANCED triggers.
                await ExecuteNonQueryAsync(conn, $"""
                    INSERT INTO journal_lines (journal_entry_id, account_id, debit_money_scaled, credit_money_scaled)
                    VALUES
                        ({id}, 1, 10000, 0),
                        ({id}, 2, 0, 10000);
                    UPDATE journal_entries SET status = 'Posted', posted_at = '{dateIso}T00:00:01Z' WHERE journal_entry_id = {id};
                    """);
            }

            return id;
        }

        public async Task InsertWithholdingEventAsync(
            string companyId,
            long fyId,
            long voucherId,
            string recognitionDate,
            string postingDate,
            string depositDueDate,
            string status,
            string idempotencyKey)
        {
            await using SqliteConnection conn = await ConnectionFactory.OpenCompanyConnectionAsync(companyId);
            await ExecuteNonQueryAsync(conn, $"""
                INSERT INTO withholding_events (
                    financial_year_id, party_id, tax_kind, event_kind, source_event_kind,
                    voucher_id, recognition_idempotency_key,
                    posting_date, withholding_recognition_date, deposit_due_date,
                    withholding_rule_id, rule_code_snapshot, statutory_regime_snapshot,
                    section_code_snapshot, trigger_event_type_snapshot, pan_condition_snapshot,
                    calculation_base_snapshot, rounding_method_snapshot,
                    rate_percentage_snapshot_scaled, rule_version_snapshot,
                    gross_event_amount_money_scaled, taxable_base_money_scaled,
                    net_withholding_base_money_scaled, withholding_tax_money_scaled,
                    status, created_at
                )
                VALUES (
                    {fyId}, 1, 'TDS', 'Recognition', 'VoucherCredit',
                    {voucherId}, '{idempotencyKey}',
                    '{postingDate}', '{recognitionDate}', '{depositDueDate}',
                    1, 'TDS_194C_TEST', 'IT_ACT_1961',
                    '194C', 'CreditOrPaymentEarlier', 'ValidPanFurnished',
                    'PreTaxTaxableValue', 'NearestRupee',
                    10000, 1,
                    100000, 100000, 100000, 1000,
                    'Draft', '{recognitionDate}T00:00:00Z'
                );
                """);
            long id = await ExecuteScalarInt64Async(conn, "SELECT last_insert_rowid();");

            if (string.Equals(status, "Posted", StringComparison.Ordinal))
            {
                await ExecuteNonQueryAsync(conn, $"UPDATE withholding_events SET status = 'Posted', posted_at = '{recognitionDate}T00:00:01Z' WHERE withholding_event_id = {id};");
            }
        }

        public static async Task ExecuteNonQueryAsync(SqliteConnection conn, string sql)
        {
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync();
        }

        public static async Task<long> ExecuteScalarInt64Async(SqliteConnection conn, string sql)
        {
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
    }

    private sealed class MutableFakeTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _current = initialUtc;

        public override DateTimeOffset GetUtcNow() => _current;

        public void Advance(TimeSpan delta) => _current = _current.Add(delta);
    }

    private sealed class StaticDecisionPrivilegePolicy(FinancialYearPrivilegeDecision decision) : IFinancialYearPrivilegePolicy
    {
        public Task<FinancialYearPrivilegeDecision> AuthorizeReopenAsync(
            string companyId,
            long financialYearId,
            string operatorId,
            string reason,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(decision);
    }

    private sealed class FakeFaultyUnitOfWork(
        string companyId,
        Action<FakeFaultyUnitOfWork>? onCommitAsync = null,
        Action<FakeFaultyUnitOfWork>? onRollbackAsync = null,
        Action<FakeFaultyUnitOfWork>? onDisposeAsync = null) : IUnitOfWork
    {
        public DatabaseKind DatabaseKind => DatabaseKind.Company;

        public string? CompanyId => companyId;

        public bool HasActiveTransaction { get; private set; }

        public bool IsCompleted { get; private set; }

        public UnitOfWorkTransactionOutcome LastTransactionOutcome { get; private set; } = UnitOfWorkTransactionOutcome.NotStarted;

        public int CommitCallCount { get; private set; }

        public int RollbackCallCount { get; private set; }

        public int DisposeCallCount { get; private set; }

        public void SetOutcome(UnitOfWorkTransactionOutcome outcome, bool hasActiveTransaction)
        {
            LastTransactionOutcome = outcome;
            HasActiveTransaction = hasActiveTransaction;
        }

        public Task BeginImmediateAsync(CancellationToken cancellationToken = default)
        {
            HasActiveTransaction = true;
            LastTransactionOutcome = UnitOfWorkTransactionOutcome.Active;
            return Task.CompletedTask;
        }

        public Task CommitAsync(CancellationToken cancellationToken = default)
        {
            CommitCallCount++;
            if (onCommitAsync is not null)
            {
                onCommitAsync(this);
            }

            HasActiveTransaction = false;
            IsCompleted = true;
            LastTransactionOutcome = UnitOfWorkTransactionOutcome.Committed;
            return Task.CompletedTask;
        }

        public Task RollbackAsync(CancellationToken cancellationToken = default)
        {
            RollbackCallCount++;
            if (onRollbackAsync is not null)
            {
                onRollbackAsync(this);
            }

            HasActiveTransaction = false;
            IsCompleted = true;
            LastTransactionOutcome = UnitOfWorkTransactionOutcome.RolledBack;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            DisposeCallCount++;
            IsCompleted = true;
            HasActiveTransaction = false;
            onDisposeAsync?.Invoke(this);
            return ValueTask.CompletedTask;
        }
    }

    private sealed record CapturedLogEntry(LogLevel Level, EventId EventId, Exception? Exception, string FormattedMessage);

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<CapturedLogEntry> _entries = new();

        public IReadOnlyList<CapturedLogEntry> Entries => [.. _entries];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            _entries.Enqueue(new CapturedLogEntry(logLevel, eventId, exception, formatter(state, exception)));
        }
    }

    #endregion
}
