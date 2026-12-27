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
/// Live SQLite integration tests for <see cref="WithholdingEventRepository"/>
/// covering scenarios <c>T-P93C2-21</c> through <c>T-P93C2-30</c> and <c>T-P93C2-33</c>
/// (<c>DEC-P93C-01</c>, <c>DEC-P93C-05</c>, <c>DEC-P93C-06</c>, <c>DEC-P93C2-PO-01</c>,
/// <c>DEC-P93C2-PO-04</c>, <c>TAX-01</c>–<c>TAX-04</c>, <c>TAX-GATE-01</c>).
/// </summary>
public sealed class WithholdingEventRepositoryTests
{
    private const string CompanyIdA = "8fa85f64-5717-4562-b3fc-2c963f66afa8";
    private const string CompanyIdB = "9fa85f64-5717-4562-b3fc-2c963f66afa9";

    private static readonly DateOnly FyStart = new(2026, 4, 1);
    private static readonly DateOnly FyEnd = new(2027, 3, 31);
    private static readonly DateOnly DefaultDate = new(2026, 4, 15);
    private static readonly DateTimeOffset BaseTimestamp = new(2026, 4, 15, 10, 0, 0, TimeSpan.Zero);

    // T-P93C2-21
    [Fact]
    public async Task T_P93C2_21_WithholdingEvent_Full37ColumnDraftCrudAndDedicatedStatusEnum()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        WithholdingEventRepository repo = new(workspace.UnitOfWorkFactory);

        long tdsEventId;
        long tcsEventId;

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            tdsEventId = await repo.CreateDraftAsync(uow, new WithholdingEventRecord
            {
                FinancialYearId = seed.FyId,
                PartyId = seed.PartyId,
                TaxKind = WithholdingTaxKind.Tds,
                EventKind = WithholdingEventKind.Recognition,
                SourceEventKind = WithholdingSourceEventKind.PartialPayment,
                VoucherId = seed.Voucher1Id,
                PaymentId = seed.Payment1Id,
                PaymentAllocationId = seed.Alloc1Id,
                RecognitionIdempotencyKey = "WHT-TDS-FULL-37-COL-001",
                ReversedEventId = null,
                JournalEntryId = seed.Journal1Id,
                DocumentDate = new DateOnly(2026, 4, 10),
                PostingDate = new DateOnly(2026, 4, 15),
                StatutoryCreditOrDebitDate = new DateOnly(2026, 4, 12),
                PaymentOrReceiptDate = new DateOnly(2026, 4, 15),
                WithholdingRecognitionDate = new DateOnly(2026, 4, 12),
                DepositDueDate = new DateOnly(2026, 5, 7),
                WithholdingRuleId = seed.TdsRuleId,
                RuleCodeSnapshot = "TDS-194C-TEST",
                StatutoryRegimeSnapshot = StatutoryRegime.ItAct1961,
                SectionCodeSnapshot = "194C",
                TableItemRefSnapshot = "ITEM-194C-TEST",
                TriggerEventTypeSnapshot = WithholdingTriggerEventType.CreditOrPaymentEarlier,
                PanConditionSnapshot = PanCondition.ValidPanFurnished,
                CalculationBaseSnapshot = WithholdingCalculationBase.PreTaxTaxableValue,
                RoundingMethodSnapshot = WithholdingRoundingMethod.NearestRupee,
                RatePercentageSnapshot = PercentageRate.FromPercent(2m),
                RuleVersionSnapshot = 2,
                GrossEventAmount = Money.FromDecimalExact(59_000m),
                TaxableBase = Money.FromDecimalExact(50_000m),
                AlreadyWithheldBase = Money.FromDecimalExact(10_000m),
                NetWithholdingBase = Money.FromDecimalExact(40_000m),
                WithholdingTax = Money.FromDecimalExact(800m),
                Status = WithholdingEventStatus.Draft,
                CreatedAtUtc = BaseTimestamp,
                PostedAtUtc = null
            });

            tcsEventId = await repo.CreateDraftAsync(uow, CreateBaseTcsEvent(seed, "WHT-TCS-DRAFT-DEL-001", seed.Voucher2Id));

            WithholdingEventRecord? inTx = await repo.GetByIdAsync(uow, tdsEventId);
            Assert.NotNull(inTx);
            Assert.Equal(WithholdingEventStatus.Draft, inTx.Status);
            Assert.Equal("WHT-TDS-FULL-37-COL-001", inTx.RecognitionIdempotencyKey);

            // Delete Draft TCS event cleanly.
            Assert.True(await repo.DeleteDraftAsync(uow, tcsEventId));
            Assert.Null(await repo.GetByIdAsync(uow, tcsEventId));

            await uow.CommitAsync();
        }

        // Verify all 37 columns via standalone read-only session.
        WithholdingEventRecord? ro = await repo.GetByIdAsync(CompanyIdA, tdsEventId);
        Assert.NotNull(ro);
        Assert.Equal(tdsEventId, ro.WithholdingEventId);
        Assert.Equal(seed.FyId, ro.FinancialYearId);
        Assert.Equal(seed.PartyId, ro.PartyId);
        Assert.Equal(WithholdingTaxKind.Tds, ro.TaxKind);
        Assert.Equal(WithholdingEventKind.Recognition, ro.EventKind);
        Assert.Equal(WithholdingSourceEventKind.PartialPayment, ro.SourceEventKind);
        Assert.Equal(seed.Voucher1Id, ro.VoucherId);
        Assert.Equal(seed.Payment1Id, ro.PaymentId);
        Assert.Equal(seed.Alloc1Id, ro.PaymentAllocationId);
        Assert.Equal("WHT-TDS-FULL-37-COL-001", ro.RecognitionIdempotencyKey);
        Assert.Null(ro.ReversedEventId);
        Assert.Equal(seed.Journal1Id, ro.JournalEntryId);
        Assert.Equal(new DateOnly(2026, 4, 10), ro.DocumentDate);
        Assert.Equal(new DateOnly(2026, 4, 15), ro.PostingDate);
        Assert.Equal(new DateOnly(2026, 4, 12), ro.StatutoryCreditOrDebitDate);
        Assert.Equal(new DateOnly(2026, 4, 15), ro.PaymentOrReceiptDate);
        Assert.Equal(new DateOnly(2026, 4, 12), ro.WithholdingRecognitionDate);
        Assert.Equal(new DateOnly(2026, 5, 7), ro.DepositDueDate);
        Assert.Equal(seed.TdsRuleId, ro.WithholdingRuleId);
        Assert.Equal("TDS-194C-TEST", ro.RuleCodeSnapshot);
        Assert.Equal(StatutoryRegime.ItAct1961, ro.StatutoryRegimeSnapshot);
        Assert.Equal("194C", ro.SectionCodeSnapshot);
        Assert.Equal("ITEM-194C-TEST", ro.TableItemRefSnapshot);
        Assert.Equal(WithholdingTriggerEventType.CreditOrPaymentEarlier, ro.TriggerEventTypeSnapshot);
        Assert.Equal(PanCondition.ValidPanFurnished, ro.PanConditionSnapshot);
        Assert.Equal(WithholdingCalculationBase.PreTaxTaxableValue, ro.CalculationBaseSnapshot);
        Assert.Equal(WithholdingRoundingMethod.NearestRupee, ro.RoundingMethodSnapshot);
        Assert.Equal(PercentageRate.FromPercent(2m), ro.RatePercentageSnapshot);
        Assert.Equal(2, ro.RuleVersionSnapshot);
        Assert.Equal(Money.FromDecimalExact(59_000m), ro.GrossEventAmount);
        Assert.Equal(Money.FromDecimalExact(50_000m), ro.TaxableBase);
        Assert.Equal(Money.FromDecimalExact(10_000m), ro.AlreadyWithheldBase);
        Assert.Equal(Money.FromDecimalExact(40_000m), ro.NetWithholdingBase);
        Assert.Equal(Money.FromDecimalExact(800m), ro.WithholdingTax);
        Assert.Equal(WithholdingEventStatus.Draft, ro.Status);
        Assert.Equal(BaseTimestamp, ro.CreatedAtUtc);
        Assert.Null(ro.PostedAtUtc);
    }

    // T-P93C2-22 (Clarified Rev 3)
    [Fact]
    public async Task T_P93C2_22_WithholdingEvent_JournalLinkageAndMarkPostedDoublePostZeroSideEffects()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        JournalEntryRepository journalRepo = new(workspace.UnitOfWorkFactory);
        WithholdingEventRepository whtRepo = new(workspace.UnitOfWorkFactory);

        DateTimeOffset postedAt = BaseTimestamp.AddHours(1);
        long existingJournalId;
        long beforeJournalCount;
        long eventId;

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            // Step 1: Create an existing Draft journal entry via JournalEntryRepository.
            existingJournalId = await journalRepo.CreateDraftAsync(uow, new JournalEntryRecord
            {
                EntryNumber = "JV-WHT-LINK-01",
                FinancialYearId = seed.FyId,
                EntryDate = DefaultDate,
                SourceType = JournalEntrySourceType.Voucher,
                SourceId = seed.Voucher1Id,
                PostingKey = "VOUCHER:LINK:WHT:01",
                Narration = "Pre-existing journal for WHT linkage",
                CreatedAtUtc = BaseTimestamp
            });

            // Step 2: Record exact pre-operation journal_entries row count.
            ISqliteTransactionContext ctx = SqliteTransactionContextAccessor.GetRequiredContext(uow);
            beforeJournalCount = await ctx.Connection.ExecuteScalarAsync<long>(
                "SELECT COUNT(*) FROM journal_entries;",
                transaction: ctx.Transaction);

            // Step 3: Create Draft withholding event (journal_entry_id initially null) and attach existing journal.
            eventId = await whtRepo.CreateDraftAsync(uow, CreateBaseTdsVoucherEvent(seed, "WHT-LINK-POST-001", seed.Voucher1Id));
            Assert.True(await whtRepo.AttachJournalEntryToDraftAsync(uow, eventId, existingJournalId));

            // Step 4: Verify journal_entries row count is unchanged and withholding event references existingJournalId.
            long afterAttachCount = await ctx.Connection.ExecuteScalarAsync<long>(
                "SELECT COUNT(*) FROM journal_entries;",
                transaction: ctx.Transaction);
            Assert.Equal(beforeJournalCount, afterAttachCount);
            Assert.Equal(existingJournalId, (await whtRepo.GetByIdAsync(uow, eventId))!.JournalEntryId);

            // Step 5: Post via MarkPostedAsync -> journal_entries count still unchanged; zero stock/audit side effects.
            Assert.True(await whtRepo.MarkPostedAsync(uow, eventId, postedAt));
            long afterPostCount = await ctx.Connection.ExecuteScalarAsync<long>(
                "SELECT COUNT(*) FROM journal_entries;",
                transaction: ctx.Transaction);
            Assert.Equal(beforeJournalCount, afterPostCount);

            // Step 6: Double-post throws InvalidOperationException (DEC-P93C2-PO-01).
            await Assert.ThrowsAsync<InvalidOperationException>(() => whtRepo.MarkPostedAsync(uow, eventId, postedAt.AddMinutes(1)));

            // Step 7: Link remains frozen (TAX-03) after posting.
            PersistenceConstraintViolationException frozenLink = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => whtRepo.AttachJournalEntryToDraftAsync(uow, eventId, seed.Journal1Id));
            Assert.Equal("WHT_IMMUTABLE", frozenLink.TriggerCode);

            await uow.CommitAsync();
        }

        WithholdingEventRecord? posted = await whtRepo.GetByIdAsync(CompanyIdA, eventId);
        Assert.NotNull(posted);
        Assert.Equal(WithholdingEventStatus.Posted, posted.Status);
        Assert.Equal(postedAt, posted.PostedAtUtc);
        Assert.Equal(existingJournalId, posted.JournalEntryId);

        await using SqliteLockedReadOnlySession ro = await workspace.UnitOfWorkFactory.OpenCompanyReadOnlySessionAsync(CompanyIdA);
        Assert.Equal(beforeJournalCount, await ro.Connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM journal_entries;"));
        Assert.Equal(0L, await ro.Connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM stock_movements;"));
        Assert.Equal(0L, await ro.Connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM audit_logs;"));
    }

    // T-P93C2-23
    [Fact]
    public async Task T_P93C2_23_WithholdingEvent_Tax03Full36ColumnImmutabilityAndReversal()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        WithholdingEventRepository repo = new(workspace.UnitOfWorkFactory);

        DateTimeOffset postedAt = BaseTimestamp.AddMinutes(45);
        long postedEventId;
        long offsettingEventId;

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            postedEventId = await repo.CreateDraftAsync(uow, CreateBaseTdsVoucherEvent(seed, "WHT-IMM-0001", seed.Voucher1Id));

            // Draft -> Reversed rejected by WHT_INVALID_TRANSITION.
            PersistenceConstraintViolationException draftToRev = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.MarkReversedAsync(uow, postedEventId));
            Assert.Equal("WHT_INVALID_TRANSITION", draftToRev.TriggerCode);

            Assert.True(await repo.MarkPostedAsync(uow, postedEventId, postedAt));

            // Direct SQL edit of any historical column & DeleteDraftAsync fail with WHT_IMMUTABLE on Posted.
            ISqliteTransactionContext ctx = SqliteTransactionContextAccessor.GetRequiredContext(uow);
            SqliteException editRate = await Assert.ThrowsAsync<SqliteException>(() =>
                ctx.Connection.ExecuteAsync(
                    "UPDATE withholding_events SET rate_percentage_snapshot_scaled = 50000 WHERE withholding_event_id = @Id;",
                    new { Id = postedEventId },
                    ctx.Transaction));
            Assert.Contains("WHT_IMMUTABLE", editRate.Message, StringComparison.Ordinal);

            SqliteException editTax = await Assert.ThrowsAsync<SqliteException>(() =>
                ctx.Connection.ExecuteAsync(
                    "UPDATE withholding_events SET withholding_tax_money_scaled = 9990000 WHERE withholding_event_id = @Id;",
                    new { Id = postedEventId },
                    ctx.Transaction));
            Assert.Contains("WHT_IMMUTABLE", editTax.Message, StringComparison.Ordinal);

            PersistenceConstraintViolationException delPosted = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.DeleteDraftAsync(uow, postedEventId));
            Assert.Equal("WHT_IMMUTABLE", delPosted.TriggerCode);

            // Posted -> Reversed succeeds and freezes all 36 non-status columns.
            WithholdingEventRecord beforeReverse = (await repo.GetByIdAsync(uow, postedEventId))!;
            Assert.True(await repo.MarkReversedAsync(uow, postedEventId));
            WithholdingEventRecord afterReverse = (await repo.GetByIdAsync(uow, postedEventId))!;
            Assert.Equal(beforeReverse with { Status = WithholdingEventStatus.Reversed }, afterReverse);

            // Reversed row rejects DeleteDraft, repeat MarkReversed, Reversed -> Posted, and SQL edits (WHT_IMMUTABLE).
            PersistenceConstraintViolationException delRev = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.DeleteDraftAsync(uow, postedEventId));
            Assert.Equal("WHT_IMMUTABLE", delRev.TriggerCode);

            PersistenceConstraintViolationException repeatRev = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.MarkReversedAsync(uow, postedEventId));
            Assert.Equal("WHT_IMMUTABLE", repeatRev.TriggerCode);

            PersistenceConstraintViolationException revToPost = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.MarkPostedAsync(uow, postedEventId, postedAt.AddHours(1)));
            Assert.Equal("WHT_IMMUTABLE", revToPost.TriggerCode);

            // Offsetting EventKind.Reversal row referencing reversed_event_id succeeds.
            offsettingEventId = await repo.CreateDraftAsync(uow, CreateBaseTdsVoucherEvent(seed, "WHT-IMM-REV-0001", seed.Voucher1Id) with
            {
                EventKind = WithholdingEventKind.Reversal,
                SourceEventKind = WithholdingSourceEventKind.Reversal,
                ReversedEventId = postedEventId
            });
            Assert.True(await repo.MarkPostedAsync(uow, offsettingEventId, postedAt.AddMinutes(5)));

            await uow.CommitAsync();
        }

        WithholdingEventRecord? revRow = await repo.GetByIdAsync(CompanyIdA, offsettingEventId);
        Assert.NotNull(revRow);
        Assert.Equal(WithholdingEventKind.Reversal, revRow.EventKind);
        Assert.Equal(postedEventId, revRow.ReversedEventId);
        Assert.Equal(WithholdingEventStatus.Posted, revRow.Status);
    }

    // T-P93C2-24
    [Fact]
    public async Task T_P93C2_24_WithholdingEvent_Tax04MultiAllocationUniquenessAndReprocessingAfterReversal()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        WithholdingEventRepository repo = new(workspace.UnitOfWorkFactory);

        await using IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA);
        await uow.BeginImmediateAsync();

        // 1 payment spanning 2 distinct invoice allocations MUST succeed (TST-WHT-MULTI-ALLOC).
        long allocEvent1 = await repo.CreateDraftAsync(uow, CreatePaymentAllocTdsEvent(seed, "WHT-MULTI-ALLOC-01", seed.Voucher1Id, seed.Alloc1Id));
        long allocEvent2 = await repo.CreateDraftAsync(uow, CreatePaymentAllocTdsEvent(seed, "WHT-MULTI-ALLOC-02", seed.Voucher2Id, seed.Alloc2Id));
        Assert.True(allocEvent1 > 0L && allocEvent2 > 0L);

        // Index 1: uq_wht_event_active_idempotency_key.
        PersistenceConstraintViolationException dupKey = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.CreateDraftAsync(uow, CreateBaseTdsVoucherEvent(seed, "WHT-MULTI-ALLOC-01", seed.Voucher2Id)));
        Assert.Equal(ConstraintViolationKind.Unique, dupKey.ViolationKind);

        // Index 2: uq_wht_event_voucher_rule_recognition.
        long voucherEventId = await repo.CreateDraftAsync(uow, CreateBaseTdsVoucherEvent(seed, "WHT-VCH-UNIQ-01", seed.Voucher1Id));
        PersistenceConstraintViolationException dupVoucher = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.CreateDraftAsync(uow, CreateBaseTdsVoucherEvent(seed, "WHT-VCH-UNIQ-02", seed.Voucher1Id)));
        Assert.Equal(ConstraintViolationKind.Unique, dupVoucher.ViolationKind);

        // Index 3: uq_wht_event_payment_alloc_rule_recognition.
        PersistenceConstraintViolationException dupPayAlloc = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.CreateDraftAsync(uow, CreatePaymentAllocTdsEvent(seed, "WHT-MULTI-ALLOC-DUP", seed.Voucher1Id, seed.Alloc1Id)));
        Assert.Equal(ConstraintViolationKind.Unique, dupPayAlloc.ViolationKind);

        // Index 4: uq_wht_event_unalloc_advance_rule_recognition.
        long advanceEventId = await repo.CreateDraftAsync(uow, CreateAdvanceTdsEvent(seed, "WHT-ADV-UNIQ-01"));
        Assert.True(advanceEventId > 0L);
        PersistenceConstraintViolationException dupAdvance = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.CreateDraftAsync(uow, CreateAdvanceTdsEvent(seed, "WHT-ADV-UNIQ-02")));
        Assert.Equal(ConstraintViolationKind.Unique, dupAdvance.ViolationKind);

        // Reversal frees active partial unique index so re-recognition with SAME key and tuple succeeds!
        Assert.True(await repo.MarkPostedAsync(uow, voucherEventId, BaseTimestamp));
        Assert.True(await repo.MarkReversedAsync(uow, voucherEventId));

        long reprocessedId = await repo.CreateDraftAsync(uow, CreateBaseTdsVoucherEvent(seed, "WHT-VCH-UNIQ-01", seed.Voucher1Id));
        Assert.True(reprocessedId > voucherEventId);

        await uow.CommitAsync();
    }

    // T-P93C2-25
    [Fact]
    public async Task T_P93C2_25_WithholdingEvent_InsertTriggerRuleEffectiveDateAndAllocMismatchGuards()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        PaymentRepository paymentRepo = new(workspace.UnitOfWorkFactory);
        WithholdingEventRepository repo = new(workspace.UnitOfWorkFactory);

        await using IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA);
        await uow.BeginImmediateAsync();

        // 1. WHT_INSERT_DRAFT_ONLY.
        foreach (WithholdingEventStatus badStatus in new[] { WithholdingEventStatus.Posted, WithholdingEventStatus.Reversed })
        {
            PersistenceConstraintViolationException draftOnly = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.CreateDraftAsync(uow, CreateBaseTdsVoucherEvent(seed, "WHT-ND-" + badStatus, seed.Voucher1Id) with
                {
                    Status = badStatus
                }));
            Assert.Equal("WHT_INSERT_DRAFT_ONLY", draftOnly.TriggerCode);
        }

        // 2. FY_LOCKED.
        PersistenceConstraintViolationException lockedFy = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.CreateDraftAsync(uow, CreateBaseTdsVoucherEvent(seed, "WHT-LOCKED-FY-01", seed.Voucher1Id) with
            {
                FinancialYearId = seed.LockedFyId,
                PostingDate = new DateOnly(2025, 5, 1),
                WithholdingRecognitionDate = new DateOnly(2025, 5, 1)
            }));
        Assert.Equal("FY_LOCKED", lockedFy.TriggerCode);

        // 3. FY_DATE_RANGE.
        PersistenceConstraintViolationException dateRange = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.CreateDraftAsync(uow, CreateBaseTdsVoucherEvent(seed, "WHT-DATE-RANGE-01", seed.Voucher1Id) with
            {
                WithholdingRecognitionDate = new DateOnly(2027, 4, 1)
            }));
        Assert.Equal("FY_DATE_RANGE", dateRange.TriggerCode);

        // 4. WHT_RULE_EFFECTIVE_DATE_MISMATCH (rule expired before recognition date OR tax_kind mismatch).
        PersistenceConstraintViolationException expiredRule = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.CreateDraftAsync(uow, CreateBaseTdsVoucherEvent(seed, "WHT-RULE-EXP-01", seed.Voucher1Id) with
            {
                WithholdingRuleId = seed.ExpiredTdsRuleId,
                WithholdingRecognitionDate = new DateOnly(2026, 6, 1)
            }));
        Assert.Equal("WHT_RULE_EFFECTIVE_DATE_MISMATCH", expiredRule.TriggerCode);

        PersistenceConstraintViolationException taxKindMismatch = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.CreateDraftAsync(uow, CreateBaseTdsVoucherEvent(seed, "WHT-RULE-KIND-01", seed.Voucher1Id) with
            {
                TaxKind = WithholdingTaxKind.Tcs,
                WithholdingRuleId = seed.TdsRuleId
            }));
        Assert.Equal("WHT_RULE_EFFECTIVE_DATE_MISMATCH", taxKindMismatch.TriggerCode);

        // 5. WHT_ALLOC_MISMATCH (voucher/payment mismatch AND reversed allocation).
        PersistenceConstraintViolationException wrongVoucherAlloc = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.CreateDraftAsync(uow, CreatePaymentAllocTdsEvent(seed, "WHT-ALLOC-MIS-01", seed.Voucher2Id, seed.Alloc1Id)));
        Assert.Equal("WHT_ALLOC_MISMATCH", wrongVoucherAlloc.TriggerCode);

        Assert.True(await paymentRepo.ReverseAllocationAsync(uow, seed.Alloc2Id, BaseTimestamp));
        PersistenceConstraintViolationException reversedAlloc = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
            () => repo.CreateDraftAsync(uow, CreatePaymentAllocTdsEvent(seed, "WHT-ALLOC-REV-01", seed.Voucher2Id, seed.Alloc2Id)));
        Assert.Equal("WHT_ALLOC_MISMATCH", reversedAlloc.TriggerCode);

        await uow.RollbackAsync();
    }

    // T-P93C2-26
    [Fact]
    public async Task T_P93C2_26_WithholdingEvent_CheckConstraintsAndInvalidEnumRejection()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        WithholdingEventRepository repo = new(workspace.UnitOfWorkFactory);

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            // Short idempotency key (< 8) -> Check.
            PersistenceConstraintViolationException shortKey = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.CreateDraftAsync(uow, CreateBaseTdsVoucherEvent(seed, "SHORT", seed.Voucher1Id)));
            Assert.Equal(ConstraintViolationKind.Check, shortKey.ViolationKind);

            // Missing both voucher_id and payment_id -> Check.
            PersistenceConstraintViolationException noSource = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.CreateDraftAsync(uow, CreateBaseTdsVoucherEvent(seed, "WHT-NOSRC-0001", seed.Voucher1Id) with
                {
                    VoucherId = null,
                    PaymentId = null
                }));
            Assert.Equal(ConstraintViolationKind.Check, noSource.ViolationKind);

            // payment_allocation_id present without both payment_id and voucher_id:
            // SQLite BEFORE INSERT trigger trg_wht_events_insert_guard runs before table CHECK constraints
            // and rejects the unmatched allocation with WHT_ALLOC_MISMATCH (TriggerAbort).
            PersistenceConstraintViolationException allocWithoutPay = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.CreateDraftAsync(uow, CreateBaseTdsVoucherEvent(seed, "WHT-ALLOC-CHK-01", seed.Voucher1Id) with
                {
                    PaymentId = null,
                    PaymentAllocationId = seed.Alloc1Id
                }));
            Assert.Equal(ConstraintViolationKind.TriggerAbort, allocWithoutPay.ViolationKind);
            Assert.Equal("WHT_ALLOC_MISMATCH", allocWithoutPay.TriggerCode);

            // EventKind.Reversal without reversed_event_id -> Check.
            PersistenceConstraintViolationException revWithoutRef = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => repo.CreateDraftAsync(uow, CreateBaseTdsVoucherEvent(seed, "WHT-REV-CHK-01", seed.Voucher1Id) with
                {
                    EventKind = WithholdingEventKind.Reversal,
                    ReversedEventId = null
                }));
            Assert.Equal(ConstraintViolationKind.Check, revWithoutRef.ViolationKind);

            // Undefined enum casts on all 9 enums throw ArgumentOutOfRangeException.
            WithholdingEventRecord valid = CreateBaseTdsVoucherEvent(seed, "WHT-ENUM-VALID-01", seed.Voucher1Id);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repo.CreateDraftAsync(uow, valid with { TaxKind = (WithholdingTaxKind)999 }));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repo.CreateDraftAsync(uow, valid with { EventKind = (WithholdingEventKind)999 }));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repo.CreateDraftAsync(uow, valid with { SourceEventKind = (WithholdingSourceEventKind)999 }));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repo.CreateDraftAsync(uow, valid with { StatutoryRegimeSnapshot = (StatutoryRegime)999 }));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repo.CreateDraftAsync(uow, valid with { TriggerEventTypeSnapshot = (WithholdingTriggerEventType)999 }));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repo.CreateDraftAsync(uow, valid with { PanConditionSnapshot = (PanCondition)999 }));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repo.CreateDraftAsync(uow, valid with { CalculationBaseSnapshot = (WithholdingCalculationBase)999 }));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repo.CreateDraftAsync(uow, valid with { RoundingMethodSnapshot = (WithholdingRoundingMethod)999 }));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repo.CreateDraftAsync(uow, valid with { Status = (WithholdingEventStatus)999 }));

            // Missing IDs return false.
            Assert.False(await repo.DeleteDraftAsync(uow, 0L));
            Assert.False(await repo.DeleteDraftAsync(uow, 999_999L));
            Assert.False(await repo.MarkPostedAsync(uow, 999_999L, BaseTimestamp));
            Assert.False(await repo.MarkReversedAsync(uow, 999_999L));

            await uow.RollbackAsync();
        }

        Assert.Null(await repo.GetByIdAsync(CompanyIdA, 999_999L));
        Assert.Null(await repo.GetActiveByIdempotencyKeyAsync(CompanyIdA, "WHT-MISSING-KEY-001"));
    }

    // T-P93C2-27
    [Fact]
    public async Task T_P93C2_27_WithholdingEvent_PartyFinancialYearQueriesAndReversedFiltering()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        WithholdingEventRepository repo = new(workspace.UnitOfWorkFactory);

        long tdsVoucherId;
        long tdsPaymentId;
        long tcsVoucherId;

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            // Create in non-chronological recognition-date order to verify sorting.
            tcsVoucherId = await repo.CreateDraftAsync(uow, CreateBaseTcsEvent(seed, "WHT-QRY-TCS-01", seed.Voucher2Id) with
            {
                WithholdingRecognitionDate = new DateOnly(2026, 4, 20)
            });
            tdsVoucherId = await repo.CreateDraftAsync(uow, CreateBaseTdsVoucherEvent(seed, "WHT-QRY-TDS-01", seed.Voucher1Id) with
            {
                WithholdingRecognitionDate = new DateOnly(2026, 4, 10)
            });
            tdsPaymentId = await repo.CreateDraftAsync(uow, CreatePaymentAllocTdsEvent(seed, "WHT-QRY-TDS-PAY-01", seed.Voucher1Id, seed.Alloc1Id) with
            {
                WithholdingRecognitionDate = new DateOnly(2026, 4, 15)
            });

            Assert.Equal(tdsVoucherId, (await repo.GetActiveByIdempotencyKeyAsync(uow, "WHT-QRY-TDS-01"))?.WithholdingEventId);

            // Post & reverse tdsVoucherId.
            Assert.True(await repo.MarkPostedAsync(uow, tdsVoucherId, BaseTimestamp));
            Assert.True(await repo.MarkReversedAsync(uow, tdsVoucherId));

            // In-tx queries verify reversed filtering.
            Assert.Null(await repo.GetActiveByIdempotencyKeyAsync(uow, "WHT-QRY-TDS-01"));
            Assert.Equal([tdsPaymentId, tcsVoucherId], (await repo.ListByPartyAndFinancialYearAsync(uow, seed.PartyId, seed.FyId)).Select(e => e.WithholdingEventId));
            Assert.Equal([tdsVoucherId, tdsPaymentId, tcsVoucherId], (await repo.ListByPartyAndFinancialYearAsync(uow, seed.PartyId, seed.FyId, includeReversed: true)).Select(e => e.WithholdingEventId));
            Assert.Single(await repo.ListByVoucherAsync(uow, seed.Voucher1Id, includeReversed: false));
            Assert.Equal(2, (await repo.ListByVoucherAsync(uow, seed.Voucher1Id, includeReversed: true)).Count);
            Assert.Single(await repo.ListByPaymentAsync(uow, seed.Payment1Id, includeReversed: false));

            await uow.CommitAsync();
        }

        // Standalone read-only queries verify exact filtering & ordering.
        Assert.Null(await repo.GetActiveByIdempotencyKeyAsync(CompanyIdA, "WHT-QRY-TDS-01"));
        Assert.Equal(tdsPaymentId, (await repo.GetActiveByIdempotencyKeyAsync(CompanyIdA, "WHT-QRY-TDS-PAY-01"))?.WithholdingEventId);

        Assert.Equal([tdsPaymentId, tcsVoucherId], (await repo.ListByPartyAndFinancialYearAsync(CompanyIdA, seed.PartyId, seed.FyId)).Select(e => e.WithholdingEventId));
        Assert.Equal([tdsPaymentId], (await repo.ListByPartyAndFinancialYearAsync(CompanyIdA, seed.PartyId, seed.FyId, taxKind: WithholdingTaxKind.Tds)).Select(e => e.WithholdingEventId));
        Assert.Equal([tcsVoucherId], (await repo.ListByPartyAndFinancialYearAsync(CompanyIdA, seed.PartyId, seed.FyId, taxKind: WithholdingTaxKind.Tcs)).Select(e => e.WithholdingEventId));
        Assert.Equal([tdsVoucherId, tdsPaymentId, tcsVoucherId], (await repo.ListByPartyAndFinancialYearAsync(CompanyIdA, seed.PartyId, seed.FyId, includeReversed: true)).Select(e => e.WithholdingEventId));

        Assert.Single(await repo.ListByVoucherAsync(CompanyIdA, seed.Voucher1Id, includeReversed: false));
        Assert.Equal(2, (await repo.ListByVoucherAsync(CompanyIdA, seed.Voucher1Id, includeReversed: true)).Count);
        Assert.Single(await repo.ListByPaymentAsync(CompanyIdA, seed.Payment1Id, includeReversed: false));
    }

    // T-P93C2-28
    [Fact]
    public async Task T_P93C2_28_WithholdingEvent_AtomicRollbackAndTransactionOwnership()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        VoucherRepository voucherRepo = new(workspace.UnitOfWorkFactory);
        JournalEntryRepository journalRepo = new(workspace.UnitOfWorkFactory);
        WithholdingEventRepository whtRepo = new(workspace.UnitOfWorkFactory);

        // Multi-repo atomic rollback.
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            long vId = await voucherRepo.CreateDraftAsync(uow, CreateVoucherHeader(seed.FyId, seed.PartyId, "INV-RB-WHT"));
            long jId = await journalRepo.CreateDraftAsync(uow, new JournalEntryRecord
            {
                EntryNumber = "JV-RB-WHT",
                FinancialYearId = seed.FyId,
                EntryDate = DefaultDate,
                SourceType = JournalEntrySourceType.Voucher,
                SourceId = vId,
                PostingKey = "VOUCHER:RB:WHT",
                CreatedAtUtc = BaseTimestamp
            });
            long eId = await whtRepo.CreateDraftAsync(uow, CreateBaseTdsVoucherEvent(seed, "WHT-RB-ATOMIC-01", vId));
            Assert.True(await whtRepo.AttachJournalEntryToDraftAsync(uow, eId, jId));
            Assert.True(await whtRepo.MarkPostedAsync(uow, eId, BaseTimestamp));

            await uow.RollbackAsync();
        }

        Assert.Null(await whtRepo.GetActiveByIdempotencyKeyAsync(CompanyIdA, "WHT-RB-ATOMIC-01"));
        Assert.Null(await journalRepo.GetByPostingKeyAsync(CompanyIdA, "VOUCHER:RB:WHT"));
        Assert.Null(await voucherRepo.GetByNumberAsync(CompanyIdA, seed.FyId, VoucherType.Purchase, "INV-RB-WHT"));

        // Writes without active tx rejected.
        await using (IUnitOfWork noTxUow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => whtRepo.CreateDraftAsync(noTxUow, CreateBaseTdsVoucherEvent(seed, "WHT-NOTX-0001", seed.Voucher1Id)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => whtRepo.AttachJournalEntryToDraftAsync(noTxUow, 1L, seed.Journal1Id));
            await Assert.ThrowsAsync<InvalidOperationException>(() => whtRepo.MarkPostedAsync(noTxUow, 1L, BaseTimestamp));
        }

        // Registry UoW rejected.
        await using (IUnitOfWork regUow = await workspace.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync())
        {
            await regUow.BeginImmediateAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => whtRepo.MarkPostedAsync(regUow, 1L, BaseTimestamp));
            await Assert.ThrowsAsync<InvalidOperationException>(() => whtRepo.GetByIdAsync(regUow, 1L));
            await regUow.RollbackAsync();
        }
    }

    // T-P93C2-29
    [Fact]
    public async Task T_P93C2_29_WithholdingEvent_CompanyIsolationAndLockedReadOnlyCoordination()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA, CompanyIdB);
        SeedIds seedA = await SeedMasterDataAsync(workspace, CompanyIdA);
        SeedIds seedB = await SeedMasterDataAsync(workspace, CompanyIdB);
        WithholdingEventRepository repo = new(workspace.UnitOfWorkFactory);

        long eventAId;
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            eventAId = await repo.CreateDraftAsync(uow, CreateBaseTdsVoucherEvent(seedA, "WHT-ISO-COMP-A-01", seedA.Voucher1Id));
            await uow.CommitAsync();
        }

        // Zero cross-company leakage.
        Assert.Null(await repo.GetActiveByIdempotencyKeyAsync(CompanyIdB, "WHT-ISO-COMP-A-01"));
        Assert.Empty(await repo.ListByPartyAndFinancialYearAsync(CompanyIdB, seedB.PartyId, seedB.FyId));

        // Exclusive IWorkspaceLock blocks standalone read-only session until canceled or released.
        await using (IWorkspaceLockHandle exclusiveLock = await workspace.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5)))
        {
            using CancellationTokenSource cts = new(TimeSpan.FromMilliseconds(200));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => repo.GetByIdAsync(CompanyIdA, eventAId, cts.Token));
        }

        Assert.NotNull(await repo.GetByIdAsync(CompanyIdA, eventAId));
    }

    // T-P93C2-30
    [Fact]
    public async Task T_P93C2_30_WithholdingEvent_ConcurrentMultiTaskWriteSerialization()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA);
        SeedIds seed = await SeedMasterDataAsync(workspace, CompanyIdA);
        VoucherRepository voucherRepo = new(workspace.UnitOfWorkFactory);
        WithholdingEventRepository whtRepo = new(workspace.UnitOfWorkFactory);

        const int workers = 8;
        Task[] tasks = Enumerable.Range(1, workers).Select(async index =>
        {
            await using IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA);
            await uow.BeginImmediateAsync();

            long voucherId = await voucherRepo.CreateDraftAsync(uow, CreateVoucherHeader(seed.FyId, seed.PartyId, $"PINV-CONC-{index:00}"));
            long eventId = await whtRepo.CreateDraftAsync(uow, CreateBaseTdsVoucherEvent(seed, $"WHT-CONC-KEY-{index:00}", voucherId));
            Assert.True(await whtRepo.MarkPostedAsync(uow, eventId, BaseTimestamp));

            await uow.CommitAsync();
        }).ToArray();

        await Task.WhenAll(tasks);

        Assert.Equal(workers, (await whtRepo.ListByPartyAndFinancialYearAsync(CompanyIdA, seed.PartyId, seed.FyId)).Count);
    }

    // T-P93C2-33 (Clarified Rev 3)
    [Fact]
    public async Task T_P93C2_33_WithholdingEvent_AttachJournalEntryDraftOnlyOwnershipFyAndCompanyScopedGuards()
    {
        using TestCompanyWorkspace workspace = await TestCompanyWorkspace.CreateAsync(CompanyIdA, CompanyIdB);
        SeedIds seedA = await SeedMasterDataAsync(workspace, CompanyIdA);
        SeedIds seedB = await SeedMasterDataAsync(workspace, CompanyIdB);
        FinancialYearRepository fyRepo = new(workspace.UnitOfWorkFactory);
        JournalEntryRepository journalRepo = new(workspace.UnitOfWorkFactory);
        WithholdingEventRepository whtRepo = new(workspace.UnitOfWorkFactory);

        // Construct a Company B journal ID guaranteed NOT to exist in Company A's database
        // (Company A has 1 seeded journal; create 3 journals in Company B so companyBOnlyJournalId > max Company A ID).
        // Explicit bare-long numeric-ID collision limitation (DEC-P93C2-PO-04 Rev 3):
        // because journalEntryId is a bare Int64 without company provenance metadata, a foreign company's numeric ID
        // that coincidentally equals a valid local journal ID in Company A is indistinguishable from that local ID.
        long companyBOnlyJournalId = 0L;
        await using (IUnitOfWork uowB = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdB))
        {
            await uowB.BeginImmediateAsync();
            for (int i = 1; i <= 5; i++)
            {
                companyBOnlyJournalId = await journalRepo.CreateDraftAsync(uowB, new JournalEntryRecord
                {
                    EntryNumber = $"JV-B-ISO-{i:00}",
                    FinancialYearId = seedB.FyId,
                    EntryDate = DefaultDate,
                    SourceType = JournalEntrySourceType.ManualJournal,
                    PostingKey = $"B:ISO:{i:00}",
                    CreatedAtUtc = BaseTimestamp
                });
            }
            await uowB.CommitAsync();
        }
        Assert.Null(await journalRepo.GetByIdAsync(CompanyIdA, companyBOnlyJournalId));

        long secondFyId;
        long secondFyJournalId;
        long eventA1Id;
        long eventA2Id;
        long eventA2OwnedJournalId;
        long lockedFyEventId;
        long lockedFyJournalId;

        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();

            // Create a second open FY in Company A with its own journal.
            secondFyId = await fyRepo.CreateAsync(uow, new FinancialYearRecord
            {
                Label = "FY 2027-28",
                StartDate = new DateOnly(2027, 4, 1),
                EndDate = new DateOnly(2028, 3, 31),
                Status = FinancialYearStatus.Open,
                IsDefault = false,
                CreatedAtUtc = BaseTimestamp,
                UpdatedAtUtc = BaseTimestamp
            });

            secondFyJournalId = await journalRepo.CreateDraftAsync(uow, new JournalEntryRecord
            {
                EntryNumber = "JV-FY2-01",
                FinancialYearId = secondFyId,
                EntryDate = new DateOnly(2027, 4, 10),
                SourceType = JournalEntrySourceType.ManualJournal,
                PostingKey = "FY2:JRN:01",
                CreatedAtUtc = BaseTimestamp
            });

            eventA1Id = await whtRepo.CreateDraftAsync(uow, CreateBaseTdsVoucherEvent(seedA, "WHT-GUARD-A1-001", seedA.Voucher1Id));
            eventA2Id = await whtRepo.CreateDraftAsync(uow, CreateBaseTdsVoucherEvent(seedA, "WHT-GUARD-A2-002", seedA.Voucher2Id));

            // Create a WithholdingEvent-sourced journal explicitly owned by eventA2Id.
            eventA2OwnedJournalId = await journalRepo.CreateDraftAsync(uow, new JournalEntryRecord
            {
                EntryNumber = "JV-WHT-OWN-A2",
                FinancialYearId = seedA.FyId,
                EntryDate = DefaultDate,
                SourceType = JournalEntrySourceType.WithholdingEvent,
                SourceId = eventA2Id,
                PostingKey = $"WHT:{eventA2Id}:POST",
                CreatedAtUtc = BaseTimestamp
            });

            // Create a Draft withholding event + journal in a third FY, then lock that FY to test FY_LOCKED guard.
            long fyToLockId = await fyRepo.CreateAsync(uow, new FinancialYearRecord
            {
                Label = "FY 2024-25",
                StartDate = new DateOnly(2024, 4, 1),
                EndDate = new DateOnly(2025, 3, 31),
                Status = FinancialYearStatus.Open,
                IsDefault = false,
                CreatedAtUtc = BaseTimestamp,
                UpdatedAtUtc = BaseTimestamp
            });
            lockedFyJournalId = await journalRepo.CreateDraftAsync(uow, new JournalEntryRecord
            {
                EntryNumber = "JV-FY24-LOCK",
                FinancialYearId = fyToLockId,
                EntryDate = new DateOnly(2025, 3, 20),
                SourceType = JournalEntrySourceType.ManualJournal,
                PostingKey = "FY24:LOCK:01",
                CreatedAtUtc = BaseTimestamp
            });
            lockedFyEventId = await whtRepo.CreateDraftAsync(uow, CreateBaseTdsVoucherEvent(seedA, "WHT-FY24-LOCK-01", seedA.Voucher1Id) with
            {
                FinancialYearId = fyToLockId,
                PostingDate = new DateOnly(2025, 3, 20),
                WithholdingRecognitionDate = new DateOnly(2025, 3, 20),
                DepositDueDate = new DateOnly(2025, 4, 7),
                WithholdingRuleId = seedA.ExpiredTdsRuleId
            });
            Assert.True(await fyRepo.SetStatusAsync(uow, fyToLockId, FinancialYearStatus.Locked, new DateOnly(2025, 3, 31), BaseTimestamp));

            // Guard 6a: journalEntryId <= 0 throws ArgumentOutOfRangeException; missing event returns false.
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => whtRepo.AttachJournalEntryToDraftAsync(uow, eventA1Id, 0L));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => whtRepo.AttachJournalEntryToDraftAsync(uow, eventA1Id, -5L));
            Assert.False(await whtRepo.AttachJournalEntryToDraftAsync(uow, 0L, seedA.Journal1Id));
            Assert.False(await whtRepo.AttachJournalEntryToDraftAsync(uow, 999_999L, seedA.Journal1Id));

            // Guard 3: Different-FY local journal rejected with InvalidOperationException; event unchanged.
            await Assert.ThrowsAsync<InvalidOperationException>(() => whtRepo.AttachJournalEntryToDraftAsync(uow, eventA1Id, secondFyJournalId));
            Assert.Null((await whtRepo.GetByIdAsync(uow, eventA1Id))!.JournalEntryId);

            // Guard 4: WithholdingEvent-sourced local journal belonging to another event rejected; event unchanged.
            await Assert.ThrowsAsync<InvalidOperationException>(() => whtRepo.AttachJournalEntryToDraftAsync(uow, eventA1Id, eventA2OwnedJournalId));
            Assert.Null((await whtRepo.GetByIdAsync(uow, eventA1Id))!.JournalEntryId);

            // Guard 5: Missing local journal ID (999_999L) AND non-existent foreign-company ID (Company B)
            // both fail with PersistenceConstraintViolationException(ForeignKey) leaving event unchanged.
            PersistenceConstraintViolationException missingLocalFk = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => whtRepo.AttachJournalEntryToDraftAsync(uow, eventA1Id, 999_999L));
            Assert.Equal(ConstraintViolationKind.ForeignKey, missingLocalFk.ViolationKind);
            Assert.Null((await whtRepo.GetByIdAsync(uow, eventA1Id))!.JournalEntryId);

            PersistenceConstraintViolationException foreignCompanyFk = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => whtRepo.AttachJournalEntryToDraftAsync(uow, eventA1Id, companyBOnlyJournalId));
            Assert.Equal(ConstraintViolationKind.ForeignKey, foreignCompanyFk.ViolationKind);
            Assert.Null((await whtRepo.GetByIdAsync(uow, eventA1Id))!.JournalEntryId);

            // Guard 6b: Locked FY rejects attachment to Draft event with FY_LOCKED.
            PersistenceConstraintViolationException lockedEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => whtRepo.AttachJournalEntryToDraftAsync(uow, lockedFyEventId, lockedFyJournalId));
            Assert.Equal("FY_LOCKED", lockedEx.TriggerCode);
            Assert.Null((await whtRepo.GetByIdAsync(uow, lockedFyEventId))!.JournalEntryId);

            // Guard 1: Valid same-FY attachment succeeds (both matching WithholdingEvent journal and composite journal).
            Assert.True(await whtRepo.AttachJournalEntryToDraftAsync(uow, eventA2Id, eventA2OwnedJournalId));
            Assert.Equal(eventA2OwnedJournalId, (await whtRepo.GetByIdAsync(uow, eventA2Id))!.JournalEntryId);

            // Guard 2: Posted & Reversed events reject AttachJournalEntryToDraftAsync with WHT_IMMUTABLE, leaving link unchanged.
            Assert.True(await whtRepo.MarkPostedAsync(uow, eventA2Id, BaseTimestamp));
            PersistenceConstraintViolationException postedAttachEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => whtRepo.AttachJournalEntryToDraftAsync(uow, eventA2Id, seedA.Journal1Id));
            Assert.Equal("WHT_IMMUTABLE", postedAttachEx.TriggerCode);
            Assert.Equal(eventA2OwnedJournalId, (await whtRepo.GetByIdAsync(uow, eventA2Id))!.JournalEntryId);

            Assert.True(await whtRepo.MarkReversedAsync(uow, eventA2Id));
            PersistenceConstraintViolationException reversedAttachEx = await Assert.ThrowsAsync<PersistenceConstraintViolationException>(
                () => whtRepo.AttachJournalEntryToDraftAsync(uow, eventA2Id, seedA.Journal1Id));
            Assert.Equal("WHT_IMMUTABLE", reversedAttachEx.TriggerCode);
            Assert.Equal(eventA2OwnedJournalId, (await whtRepo.GetByIdAsync(uow, eventA2Id))!.JournalEntryId);

            await uow.CommitAsync();
        }

        // Guard 7: Uncommitted attachment followed by RollbackAsync leaves journal_entry_id = null.
        await using (IUnitOfWork uow = await workspace.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            Assert.True(await whtRepo.AttachJournalEntryToDraftAsync(uow, eventA1Id, seedA.Journal1Id));
            Assert.Equal(seedA.Journal1Id, (await whtRepo.GetByIdAsync(uow, eventA1Id))!.JournalEntryId);
            await uow.RollbackAsync();
        }

        Assert.Null((await whtRepo.GetByIdAsync(CompanyIdA, eventA1Id))!.JournalEntryId);
    }

    private static WithholdingEventRecord CreateBaseTdsVoucherEvent(
        SeedIds seed,
        string idempotencyKey,
        long voucherId) => new()
    {
        FinancialYearId = seed.FyId,
        PartyId = seed.PartyId,
        TaxKind = WithholdingTaxKind.Tds,
        EventKind = WithholdingEventKind.Recognition,
        SourceEventKind = WithholdingSourceEventKind.VoucherCredit,
        VoucherId = voucherId,
        PaymentId = null,
        PaymentAllocationId = null,
        RecognitionIdempotencyKey = idempotencyKey,
        DocumentDate = DefaultDate,
        PostingDate = DefaultDate,
        StatutoryCreditOrDebitDate = DefaultDate,
        WithholdingRecognitionDate = DefaultDate,
        DepositDueDate = new DateOnly(2026, 5, 7),
        WithholdingRuleId = seed.TdsRuleId,
        RuleCodeSnapshot = "TDS-194C-TEST",
        StatutoryRegimeSnapshot = StatutoryRegime.ItAct1961,
        SectionCodeSnapshot = "194C",
        TriggerEventTypeSnapshot = WithholdingTriggerEventType.CreditOrPaymentEarlier,
        PanConditionSnapshot = PanCondition.ValidPanFurnished,
        CalculationBaseSnapshot = WithholdingCalculationBase.PreTaxTaxableValue,
        RoundingMethodSnapshot = WithholdingRoundingMethod.NearestRupee,
        RatePercentageSnapshot = PercentageRate.FromPercent(2m),
        RuleVersionSnapshot = 1,
        GrossEventAmount = Money.FromDecimalExact(50_000m),
        TaxableBase = Money.FromDecimalExact(50_000m),
        AlreadyWithheldBase = Money.Zero,
        NetWithholdingBase = Money.FromDecimalExact(50_000m),
        WithholdingTax = Money.FromDecimalExact(1_000m),
        Status = WithholdingEventStatus.Draft,
        CreatedAtUtc = BaseTimestamp
    };

    private static WithholdingEventRecord CreateBaseTcsEvent(
        SeedIds seed,
        string idempotencyKey,
        long voucherId) => new()
    {
        FinancialYearId = seed.FyId,
        PartyId = seed.PartyId,
        TaxKind = WithholdingTaxKind.Tcs,
        EventKind = WithholdingEventKind.Recognition,
        SourceEventKind = WithholdingSourceEventKind.VoucherDebit,
        VoucherId = voucherId,
        RecognitionIdempotencyKey = idempotencyKey,
        DocumentDate = DefaultDate,
        PostingDate = DefaultDate,
        WithholdingRecognitionDate = DefaultDate,
        DepositDueDate = new DateOnly(2026, 5, 7),
        WithholdingRuleId = seed.TcsRuleId,
        RuleCodeSnapshot = "TCS-206C1H-TEST",
        StatutoryRegimeSnapshot = StatutoryRegime.ItAct1961,
        SectionCodeSnapshot = "206C(1H)",
        TriggerEventTypeSnapshot = WithholdingTriggerEventType.ReceiptOnly,
        PanConditionSnapshot = PanCondition.ValidPanFurnished,
        CalculationBaseSnapshot = WithholdingCalculationBase.ExcessOverThreshold,
        RoundingMethodSnapshot = WithholdingRoundingMethod.NearestRupee,
        RatePercentageSnapshot = PercentageRate.FromPercent(0.10m),
        RuleVersionSnapshot = 1,
        GrossEventAmount = Money.FromDecimalExact(100_000m),
        TaxableBase = Money.FromDecimalExact(100_000m),
        AlreadyWithheldBase = Money.Zero,
        NetWithholdingBase = Money.FromDecimalExact(100_000m),
        WithholdingTax = Money.FromDecimalExact(100m),
        Status = WithholdingEventStatus.Draft,
        CreatedAtUtc = BaseTimestamp
    };

    private static WithholdingEventRecord CreatePaymentAllocTdsEvent(
        SeedIds seed,
        string idempotencyKey,
        long voucherId,
        long allocId) => CreateBaseTdsVoucherEvent(seed, idempotencyKey, voucherId) with
    {
        SourceEventKind = WithholdingSourceEventKind.PartialPayment,
        PaymentId = seed.Payment1Id,
        PaymentAllocationId = allocId,
        PaymentOrReceiptDate = DefaultDate
    };

    private static WithholdingEventRecord CreateAdvanceTdsEvent(
        SeedIds seed,
        string idempotencyKey) => CreateBaseTdsVoucherEvent(seed, idempotencyKey, seed.Voucher1Id) with
    {
        SourceEventKind = WithholdingSourceEventKind.AdvancePayment,
        VoucherId = null,
        PaymentId = seed.Payment1Id,
        PaymentAllocationId = null,
        PaymentOrReceiptDate = DefaultDate
    };

    private static VoucherHeaderRecord CreateVoucherHeader(long fyId, long partyId, string number) => new()
    {
        FinancialYearId = fyId,
        VoucherType = VoucherType.Purchase,
        VoucherNumber = number,
        VoucherDate = DefaultDate,
        PartyId = partyId,
        PartyNameSnapshot = "Acme Contractor Pvt Ltd",
        PlaceOfSupplyCode = "27",
        GrandTotal = Money.FromDecimalExact(50_000m),
        NetPartyAmount = Money.FromDecimalExact(50_000m),
        CachedBalance = Money.FromDecimalExact(50_000m),
        Status = DocumentStatus.Draft,
        CreatedAtUtc = BaseTimestamp,
        UpdatedAtUtc = BaseTimestamp
    };

    private static async Task<SeedIds> SeedMasterDataAsync(TestCompanyWorkspace workspace, string companyId)
    {
        FinancialYearRepository fyRepo = new(workspace.UnitOfWorkFactory);
        AccountRepository accountRepo = new(workspace.UnitOfWorkFactory);
        PartyRepository partyRepo = new(workspace.UnitOfWorkFactory);
        WithholdingTaxRuleRepository ruleRepo = new(workspace.UnitOfWorkFactory);
        VoucherRepository voucherRepo = new(workspace.UnitOfWorkFactory);
        PaymentRepository paymentRepo = new(workspace.UnitOfWorkFactory);
        JournalEntryRepository journalRepo = new(workspace.UnitOfWorkFactory);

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

        long partyId = await partyRepo.CreateAsync(uow, new PartyRecord
        {
            PartyCode = "SUPP-01",
            PartyName = "Acme Contractor Pvt Ltd",
            PartyRole = PartyRole.Both,
            StateName = "Maharashtra",
            StateCode = "27",
            CreatedAtUtc = BaseTimestamp,
            UpdatedAtUtc = BaseTimestamp
        });

        // Synthetic test-only withholding rules (TAX-GATE-01).
        long tdsRuleId = await ruleRepo.CreateAsync(uow, new WithholdingTaxRuleRecord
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
            SourceUrl = "https://example.invalid/tds-194c-test",
            SourceReference = "Synthetic Test Fixture 194C",
            ReviewStatus = WithholdingRuleReviewStatus.ApprovedByCA,
            CreatedAtUtc = BaseTimestamp
        });

        long expiredTdsRuleId = await ruleRepo.CreateAsync(uow, new WithholdingTaxRuleRecord
        {
            RuleCode = "TDS-194C-OLD-TEST",
            StatutoryRegime = StatutoryRegime.ItAct1961,
            TaxKind = WithholdingTaxKind.Tds,
            SectionCode = "194C",
            NatureClassification = "ContractorExpired",
            EffectiveFrom = new DateOnly(2024, 4, 1),
            EffectiveTo = new DateOnly(2026, 3, 31),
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
            SourceUrl = "https://example.invalid/tds-194c-old-test",
            SourceReference = "Synthetic Expired Test Fixture",
            ReviewStatus = WithholdingRuleReviewStatus.ApprovedByCA,
            CreatedAtUtc = BaseTimestamp
        });

        long tcsRuleId = await ruleRepo.CreateAsync(uow, new WithholdingTaxRuleRecord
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
            SourceUrl = "https://example.invalid/tcs-206c1h-test",
            SourceReference = "Synthetic Test Fixture 206C(1H)",
            ReviewStatus = WithholdingRuleReviewStatus.ApprovedByCA,
            CreatedAtUtc = BaseTimestamp
        });

        long voucher1Id = await voucherRepo.CreateDraftAsync(uow, CreateVoucherHeader(fyId, partyId, "PINV-0001"));
        Assert.True(await voucherRepo.MarkPostedAsync(uow, voucher1Id, BaseTimestamp, BaseTimestamp));

        long voucher2Id = await voucherRepo.CreateDraftAsync(uow, CreateVoucherHeader(fyId, partyId, "PINV-0002"));
        Assert.True(await voucherRepo.MarkPostedAsync(uow, voucher2Id, BaseTimestamp, BaseTimestamp));

        long payment1Id = await paymentRepo.CreateDraftAsync(uow, new PaymentRecord
        {
            FinancialYearId = fyId,
            PaymentType = PaymentType.Payment,
            PaymentNumber = "PAY-0001",
            PaymentDate = DefaultDate,
            PartyId = partyId,
            AccountId = cashAccountId,
            PaymentMode = PaymentMode.Cash,
            Amount = Money.FromDecimalExact(80_000m),
            CachedUnallocated = Money.FromDecimalExact(80_000m),
            Status = DocumentStatus.Draft,
            CreatedAtUtc = BaseTimestamp,
            UpdatedAtUtc = BaseTimestamp
        });
        Assert.True(await paymentRepo.MarkPostedAsync(uow, payment1Id, BaseTimestamp, BaseTimestamp));

        long alloc1Id = await paymentRepo.AddAllocationAsync(uow, new PaymentAllocationRecord
        {
            PaymentId = payment1Id,
            VoucherId = voucher1Id,
            AllocatedAmount = Money.FromDecimalExact(40_000m),
            AllocationDate = DefaultDate,
            CreatedAtUtc = BaseTimestamp
        });

        long alloc2Id = await paymentRepo.AddAllocationAsync(uow, new PaymentAllocationRecord
        {
            PaymentId = payment1Id,
            VoucherId = voucher2Id,
            AllocatedAmount = Money.FromDecimalExact(40_000m),
            AllocationDate = DefaultDate,
            CreatedAtUtc = BaseTimestamp
        });

        long journal1Id = await journalRepo.CreateDraftAsync(uow, new JournalEntryRecord
        {
            EntryNumber = "JV-SEED-0001",
            FinancialYearId = fyId,
            EntryDate = DefaultDate,
            SourceType = JournalEntrySourceType.ManualJournal,
            PostingKey = "SEED:JRN:0001",
            CreatedAtUtc = BaseTimestamp
        });

        await uow.CommitAsync();
        return new SeedIds(fyId, lockedFyId, partyId, tdsRuleId, expiredTdsRuleId, tcsRuleId, voucher1Id, voucher2Id, payment1Id, alloc1Id, alloc2Id, journal1Id);
    }

    private sealed record SeedIds(
        long FyId,
        long LockedFyId,
        long PartyId,
        long TdsRuleId,
        long ExpiredTdsRuleId,
        long TcsRuleId,
        long Voucher1Id,
        long Voucher2Id,
        long Payment1Id,
        long Alloc1Id,
        long Alloc2Id,
        long Journal1Id);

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
                "LedgerDesk_P93c2_WHT_" + Guid.NewGuid().ToString("N"));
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

