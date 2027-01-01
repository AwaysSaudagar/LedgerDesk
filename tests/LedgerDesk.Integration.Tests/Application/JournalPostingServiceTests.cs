using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Application.Abstractions.Services;
using LedgerDesk.Application.Services;
using LedgerDesk.DataAccess.Repositories;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Numeric;
using LedgerDesk.Persistence.Backup;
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

public sealed class JournalPostingServiceTests
{
    private const string CompanyIdA = "3fa85f64-5717-4562-b3fc-2c963f66afa6";
    private const string CompanyIdB = "1b9d6bcd-bbfd-4b2d-9b5d-ab8dfbbd4bed";
    private static readonly DateTimeOffset FixedUtcTime = new(2026, 6, 15, 11, 45, 0, TimeSpan.Zero);

    #region Group A — Pre-Lock Validation, Exact Arithmetic & Held-Lock Repository Safety

    [Fact]
    public async Task P102_A01_PreLockValidationAndExactArithmetic_RejectedWithZeroLockAcquisitions()
    {
        using JournalTestHarness harness = await JournalTestHarness.CreateAsync();
        int initialLocks = harness.CountingLock.AcquireCount;

        // Null requests across all standalone write methods
        Assert.Equal("JRN_REQUEST_REQUIRED", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.PostManualJournalAsync(null!))).ErrorCode);
        Assert.Equal("JRN_REQUEST_REQUIRED", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.ReverseJournalAsync(null!))).ErrorCode);
        Assert.Equal("JRN_REQUEST_REQUIRED", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.CreateDraftManualJournalAsync(null!))).ErrorCode);
        Assert.Equal("JRN_REQUEST_REQUIRED", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.UpdateDraftManualJournalAsync(null!))).ErrorCode);
        Assert.Equal("JRN_REQUEST_REQUIRED", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.DeleteDraftManualJournalAsync(null!))).ErrorCode);
        Assert.Equal("JRN_REQUEST_REQUIRED", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.PostDraftJournalAsync(null!))).ErrorCode);

        // Invalid CompanyId
        Assert.Equal("COMPANY_ID_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.PostManualJournalAsync(
                harness.BuildValidManualRequest("BAD-ID", "key-1", harness.CashAccountId, harness.ExpenseAccountId)))).ErrorCode);

        // < 2 lines
        Assert.Equal("JRN_MIN_LINES_REQUIRED", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.PostManualJournalAsync(
                harness.BuildValidManualRequest(CompanyIdA, "key-min", harness.CashAccountId, harness.ExpenseAccountId) with
                {
                    Lines = [new JournalLineInput(harness.CashAccountId, Money.FromDecimal(100m), Money.Zero)]
                }))).ErrorCode);

        // 0/0, negative, and dual-sided lines
        Assert.Equal("JRN_LINE_AMOUNT_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.PostManualJournalAsync(
                harness.BuildValidManualRequest(CompanyIdA, "key-zero", harness.CashAccountId, harness.ExpenseAccountId) with
                {
                    Lines =
                    [
                        new JournalLineInput(harness.CashAccountId, Money.Zero, Money.Zero),
                        new JournalLineInput(harness.ExpenseAccountId, Money.Zero, Money.FromDecimal(10m))
                    ]
                }))).ErrorCode);

        Assert.Equal("JRN_LINE_AMOUNT_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.PostManualJournalAsync(
                harness.BuildValidManualRequest(CompanyIdA, "key-neg", harness.CashAccountId, harness.ExpenseAccountId) with
                {
                    Lines =
                    [
                        new JournalLineInput(harness.CashAccountId, Money.FromScaled(-1), Money.Zero),
                        new JournalLineInput(harness.ExpenseAccountId, Money.Zero, Money.FromScaled(1))
                    ]
                }))).ErrorCode);

        Assert.Equal("JRN_LINE_AMOUNT_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.PostManualJournalAsync(
                harness.BuildValidManualRequest(CompanyIdA, "key-dual", harness.CashAccountId, harness.ExpenseAccountId) with
                {
                    Lines =
                    [
                        new JournalLineInput(harness.CashAccountId, Money.FromDecimal(10m), Money.FromDecimal(5m)),
                        new JournalLineInput(harness.ExpenseAccountId, Money.Zero, Money.FromDecimal(5m))
                    ]
                }))).ErrorCode);

        // Unbalanced by 1 single storage tick (0.0001)
        Assert.Equal("JRN_UNBALANCED", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.PostManualJournalAsync(
                harness.BuildValidManualRequest(CompanyIdA, "key-tick", harness.CashAccountId, harness.ExpenseAccountId) with
                {
                    Lines =
                    [
                        new JournalLineInput(harness.ExpenseAccountId, Money.FromScaled(10_001), Money.Zero),
                        new JournalLineInput(harness.CashAccountId, Money.Zero, Money.FromScaled(10_000))
                    ]
                }))).ErrorCode);

        // Int64 sum overflow via exact decimal accumulation (long.MaxValue + 1 tick -> JRN_AMOUNT_OVERFLOW)
        Assert.Equal("JRN_AMOUNT_OVERFLOW", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.PostManualJournalAsync(
                harness.BuildValidManualRequest(CompanyIdA, "key-ovf", harness.CashAccountId, harness.ExpenseAccountId) with
                {
                    Lines =
                    [
                        new JournalLineInput(harness.ExpenseAccountId, Money.FromScaled(long.MaxValue), Money.Zero),
                        new JournalLineInput(harness.ExpenseAccountId, Money.FromScaled(1), Money.Zero),
                        new JournalLineInput(harness.CashAccountId, Money.Zero, Money.FromScaled(long.MaxValue)),
                        new JournalLineInput(harness.CashAccountId, Money.Zero, Money.FromScaled(1))
                    ]
                }))).ErrorCode);

        // Invalid IdempotencyKey, blank OperatorId, blank Reason, control-char Narration
        Assert.Equal("JRN_IDEMPOTENCY_KEY_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.PostManualJournalAsync(
                harness.BuildValidManualRequest(CompanyIdA, "bad key with space", harness.CashAccountId, harness.ExpenseAccountId)))).ErrorCode);

        Assert.Equal("JRN_OPERATOR_ID_REQUIRED", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.PostManualJournalAsync(
                harness.BuildValidManualRequest(CompanyIdA, "key-op", harness.CashAccountId, harness.ExpenseAccountId) with
                {
                    OperatorId = "   "
                }))).ErrorCode);

        Assert.Equal("JRN_REASON_REQUIRED", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.PostManualJournalAsync(
                harness.BuildValidManualRequest(CompanyIdA, "key-rsn", harness.CashAccountId, harness.ExpenseAccountId) with
                {
                    Reason = ""
                }))).ErrorCode);

        Assert.Equal("JRN_NARRATION_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.PostManualJournalAsync(
                harness.BuildValidManualRequest(CompanyIdA, "key-ctl", harness.CashAccountId, harness.ExpenseAccountId) with
                {
                    Narration = "bad\ncontrol"
                }))).ErrorCode);

        // Strict pre-lock guarantee: ZERO workspace lock acquisitions occurred across all invalid inputs!
        Assert.Equal(initialLocks, harness.CountingLock.AcquireCount);
    }

    [Fact]
    public async Task P102_A02_CompanyRegistryRepository_HeldLockGetByIdAsync_FailsClosedWhenUnitOfWorkFactoryIsNull()
    {
        using JournalTestHarness harness = await JournalTestHarness.CreateAsync();
        CompanyRegistryRepository legacyRepo = new(harness.ConnectionFactory, unitOfWorkFactory: null);
        IWorkspaceLockHandle fakeHandle = Substitute.For<IWorkspaceLockHandle>();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => legacyRepo.GetByIdAsync(CompanyIdA, fakeHandle));
    }

    #endregion

    #region Group B — Company Readiness (DEC-P102-01), FY, Account Hierarchy & Party Control Guards (DEC-P102-07)

    [Fact]
    public async Task P102_B01_StandaloneWrite_RejectsMissingProvisioningAndInactiveCompanies_WithSingleLockAcquisition()
    {
        using JournalTestHarness harness = await JournalTestHarness.CreateAsync();

        // 1. Missing company
        int beforeMissing = harness.CountingLock.AcquireCount;
        EntityNotFoundException missingEx = await Assert.ThrowsAsync<EntityNotFoundException>(
            () => harness.Service.PostManualJournalAsync(
                harness.BuildValidManualRequest(CompanyIdB, "missing-1", harness.CashAccountId, harness.ExpenseAccountId)));
        Assert.Equal("Company", missingEx.EntityType);
        Assert.Equal(CompanyIdB, missingEx.EntityKey);
        Assert.Null(missingEx.InnerException);
        Assert.Equal(beforeMissing + 1, harness.CountingLock.AcquireCount);

        // 2. Provisioning company (insert Provisioning row in registry.db)
        await harness.InsertRegistryCompanyRowAsync(CompanyIdB, "Provisioning Co", isActive: 0, provisioningState: "Provisioning");
        int beforeProv = harness.CountingLock.AcquireCount;
        BusinessRuleViolationException provEx = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.PostManualJournalAsync(
                harness.BuildValidManualRequest(CompanyIdB, "prov-1", harness.CashAccountId, harness.ExpenseAccountId)));
        Assert.Equal("JRN_COMPANY_NOT_READY", provEx.ErrorCode);
        Assert.Equal(beforeProv + 1, harness.CountingLock.AcquireCount);

        // 3. Inactive Ready company (is_active = 0 on Ready company A)
        await harness.SetRegistryCompanyActiveAsync(CompanyIdA, isActive: 0);
        int beforeInactive = harness.CountingLock.AcquireCount;
        BusinessRuleViolationException inactiveEx = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.PostManualJournalAsync(
                harness.BuildValidManualRequest(CompanyIdA, "inact-1", harness.CashAccountId, harness.ExpenseAccountId)));
        Assert.Equal("JRN_COMPANY_INACTIVE", inactiveEx.ErrorCode);
        Assert.Equal(beforeInactive + 1, harness.CountingLock.AcquireCount);

        // Re-activate company A and verify zero entries were persisted
        await harness.SetRegistryCompanyActiveAsync(CompanyIdA, isActive: 1);
        Assert.Empty(await harness.Service.ListByFinancialYearAsync(CompanyIdA, harness.FinancialYearId));
    }

    [Fact]
    public async Task P102_B02_FinancialYearGuards_RejectMissingLockedAndOutOfRangeDates()
    {
        using JournalTestHarness harness = await JournalTestHarness.CreateAsync();

        // Missing FY
        EntityNotFoundException missingFy = await Assert.ThrowsAsync<EntityNotFoundException>(
            () => harness.Service.PostManualJournalAsync(
                harness.BuildValidManualRequest(CompanyIdA, "fy-miss", harness.CashAccountId, harness.ExpenseAccountId) with
                {
                    FinancialYearId = 99999L
                }));
        Assert.Equal("FinancialYear", missingFy.EntityType);

        // Date outside FY range (FY is 2026-04-01..2027-03-31)
        BusinessRuleViolationException rangeEx = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.PostManualJournalAsync(
                harness.BuildValidManualRequest(CompanyIdA, "fy-range", harness.CashAccountId, harness.ExpenseAccountId) with
                {
                    EntryDate = new DateOnly(2026, 3, 31)
                }));
        Assert.Equal("JRN_DATE_OUT_OF_FY_RANGE", rangeEx.ErrorCode);

        // Locked FY
        await harness.FinancialYearService.LockAsync(
            new LockFinancialYearRequest(CompanyIdA, harness.FinancialYearId, "Year-end lock", "auditor-1"));
        FinancialYearLockedException lockedEx = await Assert.ThrowsAsync<FinancialYearLockedException>(
            () => harness.Service.PostManualJournalAsync(
                harness.BuildValidManualRequest(CompanyIdA, "fy-locked", harness.CashAccountId, harness.ExpenseAccountId)));
        Assert.Equal(harness.FinancialYearId, lockedEx.FinancialYearId);
    }

    [Fact]
    public async Task P102_B03_AccountHierarchyAndControlPartyGuards_DecP10207_EnforcedStrictly()
    {
        using JournalTestHarness harness = await JournalTestHarness.CreateAsync();

        // 1. All 5 COA-IN-V1 ClassHeader roots (1000..5000) rejected
        IReadOnlyList<AccountRecord> allAccounts = await harness.AccountRepository.ListAllAsync(CompanyIdA, includeInactive: true);
        AccountRecord[] headers = allAccounts.Where(SystemChartOfAccountsManifest.IsNonPostableHeader).ToArray();
        Assert.Equal(5, headers.Length);

        foreach (AccountRecord header in headers)
        {
            BusinessRuleViolationException headerEx = await Assert.ThrowsAsync<BusinessRuleViolationException>(
                () => harness.Service.PostManualJournalAsync(
                    harness.BuildValidManualRequest(CompanyIdA, $"hdr-{header.AccountCode}", harness.CashAccountId, header.AccountId)));
            Assert.Equal("JRN_ACCOUNT_HEADER_NOT_POSTABLE", headerEx.ErrorCode);
        }

        // 2. User parent account with an INACTIVE child is still non-leaf and rejected (DEC-P102-07 Option A)
        long parentAcctId = await harness.CreateAccountAsync(CompanyIdA, "5310", "Travel Parent", harness.ExpenseHeaderId, AccountClass.Expense, "OperatingExpense", AccountNormalSide.Debit, isActive: true);
        _ = await harness.CreateAccountAsync(CompanyIdA, "5311", "Domestic Travel", parentAcctId, AccountClass.Expense, "OperatingExpense", AccountNormalSide.Debit, isActive: false);

        BusinessRuleViolationException nonLeafEx = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.PostManualJournalAsync(
                harness.BuildValidManualRequest(CompanyIdA, "nonleaf-1", harness.CashAccountId, parentAcctId)));
        Assert.Equal("JRN_ACCOUNT_NON_LEAF_NOT_POSTABLE", nonLeafEx.ErrorCode);

        // 3. Inactive leaf account rejected
        long inactiveAcctId = await harness.CreateAccountAsync(CompanyIdA, "5399", "Retired Expense", harness.ExpenseHeaderId, AccountClass.Expense, "OperatingExpense", AccountNormalSide.Debit, isActive: false);
        BusinessRuleViolationException inactAcctEx = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.PostManualJournalAsync(
                harness.BuildValidManualRequest(CompanyIdA, "inact-acct", harness.CashAccountId, inactiveAcctId)));
        Assert.Equal("JRN_ACCOUNT_INACTIVE", inactAcctEx.ErrorCode);

        // 4. AR (1200) and AP (2100) require active PartyId
        BusinessRuleViolationException arNoParty = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.PostManualJournalAsync(
                harness.BuildValidManualRequest(CompanyIdA, "ar-noparty", harness.SalesRevenueAccountId, harness.ArAccountId)));
        Assert.Equal("JRN_PARTY_REQUIRED_FOR_CONTROL_ACCOUNT", arNoParty.ErrorCode);

        BusinessRuleViolationException apNoParty = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.PostManualJournalAsync(
                harness.BuildValidManualRequest(CompanyIdA, "ap-noparty", harness.ApAccountId, harness.ExpenseAccountId)));
        Assert.Equal("JRN_PARTY_REQUIRED_FOR_CONTROL_ACCOUNT", apNoParty.ErrorCode);

        // 5. Missing PartyId and Inactive PartyId rejected
        EntityNotFoundException missingParty = await Assert.ThrowsAsync<EntityNotFoundException>(
            () => harness.Service.PostManualJournalAsync(
                harness.BuildValidManualRequest(CompanyIdA, "party-miss", harness.SalesRevenueAccountId, harness.ArAccountId, debitPartyId: 88888L)));
        Assert.Equal("Party", missingParty.EntityType);

        long inactivePartyId = await harness.CreatePartyAsync(CompanyIdA, "Inactive Customer", PartyRole.Customer, isActive: false);
        BusinessRuleViolationException inactParty = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.PostManualJournalAsync(
                harness.BuildValidManualRequest(CompanyIdA, "party-inact", harness.SalesRevenueAccountId, harness.ArAccountId, debitPartyId: inactivePartyId)));
        Assert.Equal("JRN_PARTY_INACTIVE", inactParty.ErrorCode);

        // 6. Active PartyId on AR succeeds cleanly
        long activePartyId = await harness.CreatePartyAsync(CompanyIdA, "Active Customer", PartyRole.Customer, isActive: true);
        JournalPostingResult arOk = await harness.Service.PostManualJournalAsync(
            harness.BuildValidManualRequest(CompanyIdA, "ar-ok", harness.SalesRevenueAccountId, harness.ArAccountId, debitPartyId: activePartyId));
        Assert.Equal(JournalPostingOutcome.Posted, arOk.Outcome);
        Assert.Equal(activePartyId, arOk.JournalEntry.Lines[0].PartyId);
    }

    #endregion

    #region Group C — Happy-Path 11-Step Posting, Atomic Audit & Sanitized Logging

    [Fact]
    public async Task P102_C01_PostManualJournalAsync_MultiLineFractionalTicks_AllocatesJvAndRecordsAtomicSelfAttestedAudit()
    {
        using JournalTestHarness harness = await JournalTestHarness.CreateAsync();
        long partyId = await harness.CreatePartyAsync(CompanyIdA, "Sensitive Party Pvt Ltd", PartyRole.Customer, isActive: true);

        PostManualJournalRequest request = new()
        {
            CompanyId = CompanyIdA,
            IdempotencyKey = "manual-2026-001",
            FinancialYearId = harness.FinancialYearId,
            EntryDate = new DateOnly(2026, 6, 15),
            Narration = "Sensitive secret narration GSTIN 27ABCDE1234F1Z5",
            Lines =
            [
                new JournalLineInput(harness.ArAccountId, Money.FromScaled(125_003), Money.Zero, PartyId: partyId, Narration: "AR line"),
                new JournalLineInput(harness.CashAccountId, Money.FromScaled(74_997), Money.Zero, Narration: "Cash line"),
                new JournalLineInput(harness.SalesRevenueAccountId, Money.Zero, Money.FromScaled(200_000), Narration: "Revenue line")
            ],
            OperatorId = "accountant-01",
            Reason = "Monthly adjustment entry"
        };

        int locksBefore = harness.CountingLock.AcquireCount;
        JournalPostingResult result = await harness.Service.PostManualJournalAsync(request);

        // Single workspace lock acquisition (DEC-P102-01 Option A)
        Assert.Equal(locksBefore + 1, harness.CountingLock.AcquireCount);
        Assert.Equal(JournalPostingOutcome.Posted, result.Outcome);
        Assert.NotNull(result.AuditLogId);
        Assert.Equal("JV-0001", result.JournalEntry.Header.EntryNumber);
        Assert.Equal(JournalStatus.Posted, result.JournalEntry.Header.Status);
        Assert.Equal(FixedUtcTime, result.JournalEntry.Header.CreatedAtUtc);
        Assert.Equal(FixedUtcTime, result.JournalEntry.Header.PostedAtUtc);
        Assert.Equal("ManualJournal:manual-2026-001:Post", result.JournalEntry.Header.PostingKey);
        Assert.Equal(Money.FromScaled(200_000), result.TotalDebit);
        Assert.Equal(Money.FromScaled(200_000), result.TotalCredit);
        Assert.Equal(3, result.JournalEntry.Lines.Count);

        // Verify atomic audit row with truthful SelfAttested provenance & zero PII/raw narration leakage
        IReadOnlyList<AuditLogRecord> audits = await harness.AuditLogRepository.GetByEntityAsync(
            CompanyIdA,
            "JournalEntry",
            result.JournalEntry.Header.JournalEntryId.ToString(CultureInfo.InvariantCulture));
        AuditLogRecord audit = Assert.Single(audits);
        Assert.Equal(result.AuditLogId, audit.AuditLogId);
        Assert.Equal("Post", audit.Operation);
        Assert.Equal("accountant-01", audit.OperatorId);
        Assert.Equal("Monthly adjustment entry", audit.Reason);
        Assert.NotNull(audit.NewStateJson);
        Assert.DoesNotContain("Sensitive Party", audit.NewStateJson, StringComparison.Ordinal);
        Assert.DoesNotContain("27ABCDE1234F1Z5", audit.NewStateJson, StringComparison.Ordinal);

        using JsonDocument doc = JsonDocument.Parse(audit.NewStateJson);
        Assert.Equal("SelfAttested", doc.RootElement.GetProperty("actorIdentitySource").GetString());
        Assert.False(doc.RootElement.GetProperty("authenticationVerified").GetBoolean());
        Assert.Equal(200_000L, doc.RootElement.GetProperty("totalDebitScaled").GetInt64());
        Assert.Equal(200_000L, doc.RootElement.GetProperty("totalCreditScaled").GetInt64());

        // Verify strictly scalar-only logs (zero raw Exception objects, zero narration/party PII)
        Assert.NotEmpty(harness.Logger.Entries);
        foreach (RecordingLogEntry entry in harness.Logger.Entries)
        {
            Assert.Null(entry.Exception);
            Assert.DoesNotContain("Sensitive Party", entry.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("27ABCDE1234F1Z5", entry.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task P102_C02_AuditFailure_RollsBackHeaderLinesAndDocumentSeriesCounterAtomically()
    {
        using JournalTestHarness harness = await JournalTestHarness.CreateAsync();

        IAuditLogRepository failingAuditRepo = Substitute.For<IAuditLogRepository>();
        failingAuditRepo
            .AppendAsync(Arg.Any<IUnitOfWork>(), Arg.Any<AuditLogRecord>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new PersistenceCorruptionException("Simulated storage write failure", DatabaseKind.Company, "AuditLog.Append"));

        JournalPostingService serviceWithFailingAudit = harness.CreateService(auditLogRepositoryOverride: failingAuditRepo);

        ApplicationServiceException ex = await Assert.ThrowsAsync<ApplicationServiceException>(
            () => serviceWithFailingAudit.PostManualJournalAsync(
                harness.BuildValidManualRequest(CompanyIdA, "audit-fail-1", harness.CashAccountId, harness.ExpenseAccountId)));

        Assert.Equal("JRN_STORAGE_IO_FAILED", ex.ErrorCode);
        Assert.Null(ex.InnerException);

        // Zero journal entries persisted AND ManualJournal series next_number remains at 1!
        Assert.Empty(await harness.Service.ListByFinancialYearAsync(CompanyIdA, harness.FinancialYearId));
        DocumentSeriesRecord? jvSeries = await harness.DocumentSeriesService.GetDefaultAsync(
            CompanyIdA,
            harness.FinancialYearId,
            DocumentSeriesType.ManualJournal);
        Assert.NotNull(jvSeries);
        Assert.Equal(1L, jvSeries.NextNumber);
        Assert.Equal(0L, jvSeries.AllocatedCount);
    }

    #endregion

    #region Group D — Manual-Journal Draft Lifecycle (DEC-P102-03 Option A)

    [Fact]
    public async Task P102_D01_ManualDraftLifecycle_CreateUpdatePost_ZeroSequenceGapsAndIdempotentNoOps()
    {
        using JournalTestHarness harness = await JournalTestHarness.CreateAsync();

        CreateDraftManualJournalRequest createReq = new()
        {
            CompanyId = CompanyIdA,
            IdempotencyKey = "draft-001",
            FinancialYearId = harness.FinancialYearId,
            EntryDate = new DateOnly(2026, 6, 10),
            Narration = "Initial draft",
            Lines =
            [
                new JournalLineInput(harness.ExpenseAccountId, Money.FromDecimal(500m), Money.Zero),
                new JournalLineInput(harness.CashAccountId, Money.Zero, Money.FromDecimal(500m))
            ],
            OperatorId = "maker-1",
            Reason = "Prepare monthly accrual draft"
        };

        JournalDraftMutationResult created = await harness.Service.CreateDraftManualJournalAsync(createReq);
        Assert.True(created.Changed);
        Assert.NotNull(created.AuditLogId);
        Assert.Equal(JournalStatus.Draft, created.JournalEntry.Header.Status);
        Assert.Equal("DRAFT-draft-001", created.JournalEntry.Header.EntryNumber);

        // Document series counter MUST NOT have incremented during draft creation!
        DocumentSeriesRecord? seriesAfterDraft = await harness.DocumentSeriesService.GetDefaultAsync(
            CompanyIdA, harness.FinancialYearId, DocumentSeriesType.ManualJournal);
        Assert.Equal(1L, seriesAfterDraft!.NextNumber);

        // Identical CreateDraft retry returns Changed = false, AuditLogId = null
        JournalDraftMutationResult createRetry = await harness.Service.CreateDraftManualJournalAsync(createReq);
        Assert.False(createRetry.Changed);
        Assert.Null(createRetry.AuditLogId);
        Assert.Equal(created.JournalEntry.Header.JournalEntryId, createRetry.JournalEntry.Header.JournalEntryId);

        // UpdateDraft updates amount & narration cleanly, preserving DRAFT placeholder & series counter
        UpdateDraftManualJournalRequest updateReq = new()
        {
            CompanyId = CompanyIdA,
            JournalEntryId = created.JournalEntry.Header.JournalEntryId,
            FinancialYearId = harness.FinancialYearId,
            EntryDate = new DateOnly(2026, 6, 12),
            Narration = "Revised accrual draft",
            Lines =
            [
                new JournalLineInput(harness.ExpenseAccountId, Money.FromDecimal(750m), Money.Zero),
                new JournalLineInput(harness.CashAccountId, Money.Zero, Money.FromDecimal(750m))
            ],
            OperatorId = "maker-1",
            Reason = "Correct accrual figure"
        };

        JournalDraftMutationResult updated = await harness.Service.UpdateDraftManualJournalAsync(updateReq);
        Assert.True(updated.Changed);
        Assert.NotNull(updated.AuditLogId);
        Assert.Equal(Money.FromDecimal(750m), updated.TotalDebit);
        Assert.Equal("DRAFT-draft-001", updated.JournalEntry.Header.EntryNumber);

        // Equal UpdateDraft is an idempotent no-op
        JournalDraftMutationResult updateNoOp = await harness.Service.UpdateDraftManualJournalAsync(updateReq);
        Assert.False(updateNoOp.Changed);
        Assert.Null(updateNoOp.AuditLogId);

        // Series counter STILL untouched before PostDraftJournalAsync
        Assert.Equal(1L, (await harness.DocumentSeriesService.GetDefaultAsync(
            CompanyIdA, harness.FinancialYearId, DocumentSeriesType.ManualJournal))!.NextNumber);

        // PostDraftJournalAsync allocates JV-0001 and transitions Draft -> Posted
        JournalPostingResult posted = await harness.Service.PostDraftJournalAsync(
            new PostDraftJournalRequest
            {
                CompanyId = CompanyIdA,
                JournalEntryId = created.JournalEntry.Header.JournalEntryId,
                OperatorId = "checker-1",
                Reason = "Approve and post accrual"
            });

        Assert.Equal(JournalPostingOutcome.Posted, posted.Outcome);
        Assert.NotNull(posted.AuditLogId);
        Assert.Equal("JV-0001", posted.JournalEntry.Header.EntryNumber);
        Assert.Equal(JournalStatus.Posted, posted.JournalEntry.Header.Status);
        Assert.Equal(Money.FromDecimal(750m), posted.TotalDebit);

        // Retrying PostDraftJournalAsync returns AlreadyPostedIdempotent with zero duplicate audit/sequence
        JournalPostingResult postRetry = await harness.Service.PostDraftJournalAsync(
            new PostDraftJournalRequest
            {
                CompanyId = CompanyIdA,
                JournalEntryId = created.JournalEntry.Header.JournalEntryId,
                OperatorId = "checker-1",
                Reason = "Retry post"
            });
        Assert.Equal(JournalPostingOutcome.AlreadyPostedIdempotent, postRetry.Outcome);
        Assert.Null(postRetry.AuditLogId);
        Assert.Equal(2L, (await harness.DocumentSeriesService.GetDefaultAsync(
            CompanyIdA, harness.FinancialYearId, DocumentSeriesType.ManualJournal))!.NextNumber);
    }

    [Fact]
    public async Task P102_D02_DeleteDraft_ZeroSequenceGap_RevalidatesOnPost_AndRejectsImmutablePostedEntries()
    {
        using JournalTestHarness harness = await JournalTestHarness.CreateAsync();

        JournalDraftMutationResult draft = await harness.Service.CreateDraftManualJournalAsync(
            new CreateDraftManualJournalRequest
            {
                CompanyId = CompanyIdA,
                IdempotencyKey = "draft-del-1",
                FinancialYearId = harness.FinancialYearId,
                EntryDate = new DateOnly(2026, 6, 10),
                Lines =
                [
                    new JournalLineInput(harness.ExpenseAccountId, Money.FromDecimal(200m), Money.Zero),
                    new JournalLineInput(harness.CashAccountId, Money.Zero, Money.FromDecimal(200m))
                ],
                OperatorId = "maker-1",
                Reason = "Create draft to delete"
            });

        JournalDraftDeleteResult deleted = await harness.Service.DeleteDraftManualJournalAsync(
            new DeleteDraftManualJournalRequest
            {
                CompanyId = CompanyIdA,
                JournalEntryId = draft.JournalEntry.Header.JournalEntryId,
                OperatorId = "maker-1",
                Reason = "Abandoned draft"
            });

        Assert.True(deleted.Deleted);
        Assert.NotNull(deleted.AuditLogId);
        Assert.Null(await harness.Service.GetByIdAsync(CompanyIdA, draft.JournalEntry.Header.JournalEntryId));
        Assert.Equal(1L, (await harness.DocumentSeriesService.GetDefaultAsync(
            CompanyIdA, harness.FinancialYearId, DocumentSeriesType.ManualJournal))!.NextNumber);

        // Post a draft whose account is later deactivated -> PostDraftJournalAsync revalidates and fails closed!
        long tempExpenseId = await harness.CreateAccountAsync(CompanyIdA, "5320", "Temp Exp", harness.ExpenseHeaderId, AccountClass.Expense, "OperatingExpense", AccountNormalSide.Debit, isActive: true);
        JournalDraftMutationResult draftToDeactivate = await harness.Service.CreateDraftManualJournalAsync(
            new CreateDraftManualJournalRequest
            {
                CompanyId = CompanyIdA,
                IdempotencyKey = "draft-reval-1",
                FinancialYearId = harness.FinancialYearId,
                EntryDate = new DateOnly(2026, 6, 10),
                Lines =
                [
                    new JournalLineInput(tempExpenseId, Money.FromDecimal(100m), Money.Zero),
                    new JournalLineInput(harness.CashAccountId, Money.Zero, Money.FromDecimal(100m))
                ],
                OperatorId = "maker-1",
                Reason = "Draft before deactivation"
            });

        await harness.SetAccountActiveAsync(CompanyIdA, tempExpenseId, isActive: false);
        BusinessRuleViolationException revalEx = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.PostDraftJournalAsync(
                new PostDraftJournalRequest
                {
                    CompanyId = CompanyIdA,
                    JournalEntryId = draftToDeactivate.JournalEntry.Header.JournalEntryId,
                    OperatorId = "checker-1",
                    Reason = "Attempt post with deactivated account"
                }));
        Assert.Equal("JRN_ACCOUNT_INACTIVE", revalEx.ErrorCode);

        // Posted entries cannot be updated or deleted via draft methods
        JournalPostingResult posted = await harness.Service.PostManualJournalAsync(
            harness.BuildValidManualRequest(CompanyIdA, "posted-immut", harness.CashAccountId, harness.ExpenseAccountId));

        Assert.Equal("JRN_IMMUTABLE", (await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.UpdateDraftManualJournalAsync(
                new UpdateDraftManualJournalRequest
                {
                    CompanyId = CompanyIdA,
                    JournalEntryId = posted.JournalEntry.Header.JournalEntryId,
                    FinancialYearId = harness.FinancialYearId,
                    EntryDate = new DateOnly(2026, 6, 15),
                    Lines =
                    [
                        new JournalLineInput(harness.ExpenseAccountId, Money.FromDecimal(100m), Money.Zero),
                        new JournalLineInput(harness.CashAccountId, Money.Zero, Money.FromDecimal(100m))
                    ],
                    OperatorId = "maker-1",
                    Reason = "Attempt edit posted"
                }))).ErrorCode);

        Assert.Equal("JRN_IMMUTABLE", (await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.DeleteDraftManualJournalAsync(
                new DeleteDraftManualJournalRequest
                {
                    CompanyId = CompanyIdA,
                    JournalEntryId = posted.JournalEntry.Header.JournalEntryId,
                    OperatorId = "maker-1",
                    Reason = "Attempt delete posted"
                }))).ErrorCode);
    }

    #endregion

    #region Group E — Caller-Owned Transactional Overloads & Outer-Orchestrator Readiness (DEC-P102-08, DEC-P102-09)

    [Fact]
    public async Task P102_E01_PostAndReverseInTransactionAsync_SingleHeldLock_ZeroDeadlock_OpeningBalanceAndCallerRollbackAtomicity()
    {
        using JournalTestHarness harness = await JournalTestHarness.CreateAsync();

        // 1. Caller rollback undoes header, lines, document_series, and audit atomically
        int locksBefore = harness.CountingLock.AcquireCount;
        await using (IWorkspaceLockHandle heldLock = await harness.CountingLock.AcquireAsync(TimeSpan.FromSeconds(10)))
        await using (IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA, heldLock))
        {
            await uow.BeginImmediateAsync();

            JournalPostingResult rolledBackPost = await harness.Service.PostInTransactionAsync(
                uow,
                heldLock,
                new PostJournalInTransactionRequest
                {
                    FinancialYearId = harness.FinancialYearId,
                    EntryDate = new DateOnly(2026, 4, 1),
                    SourceType = JournalEntrySourceType.OpeningBalance,
                    SourceId = 10L,
                    Narration = "Opening balance entry",
                    Lines =
                    [
                        new JournalLineInput(harness.CashAccountId, Money.FromDecimal(1000m), Money.Zero),
                        new JournalLineInput(harness.OpeningEquityAccountId, Money.Zero, Money.FromDecimal(1000m))
                    ],
                    OperatorId = "orchestrator-1",
                    Reason = "Seed opening balance"
                });

            Assert.Equal(JournalPostingOutcome.Posted, rolledBackPost.Outcome);
            Assert.Equal("JV-0001", rolledBackPost.JournalEntry.Header.EntryNumber);
            Assert.True(uow.HasActiveTransaction);
            Assert.False(uow.IsCompleted);

            // Service MUST NOT have acquired a second lock!
            Assert.Equal(locksBefore + 1, harness.CountingLock.AcquireCount);

            await uow.RollbackAsync();
        }

        // Verify rollback undid everything including JV- sequence number
        Assert.Empty(await harness.Service.ListByFinancialYearAsync(CompanyIdA, harness.FinancialYearId));
        Assert.Equal(1L, (await harness.DocumentSeriesService.GetDefaultAsync(
            CompanyIdA, harness.FinancialYearId, DocumentSeriesType.ManualJournal))!.NextNumber);

        // 2. Outer orchestrator commits Voucher posting with ExplicitEntryNumber and reversal under ONE held lock
        long committedOriginalId;
        await using (IWorkspaceLockHandle heldLock = await harness.CountingLock.AcquireAsync(TimeSpan.FromSeconds(10)))
        await using (IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA, heldLock))
        {
            await uow.BeginImmediateAsync();

            JournalPostingResult voucherPost = await harness.Service.PostInTransactionAsync(
                uow,
                heldLock,
                new PostJournalInTransactionRequest
                {
                    FinancialYearId = harness.FinancialYearId,
                    EntryDate = new DateOnly(2026, 6, 15),
                    SourceType = JournalEntrySourceType.Voucher,
                    SourceId = 42L,
                    ExplicitEntryNumber = "INV-0042",
                    Narration = "Sales invoice posting",
                    Lines =
                    [
                        new JournalLineInput(harness.CashAccountId, Money.FromDecimal(1180m), Money.Zero),
                        new JournalLineInput(harness.SalesRevenueAccountId, Money.Zero, Money.FromDecimal(1180m))
                    ],
                    OperatorId = "voucher-svc",
                    Reason = "Post voucher 42"
                });

            Assert.Equal("INV-0042", voucherPost.JournalEntry.Header.EntryNumber);
            Assert.Equal("Voucher:42:Post", voucherPost.JournalEntry.Header.PostingKey);
            committedOriginalId = voucherPost.JournalEntry.Header.JournalEntryId;

            JournalReversalResult voucherRev = await harness.Service.ReverseInTransactionAsync(
                uow,
                heldLock,
                new ReverseJournalInTransactionRequest
                {
                    OriginalJournalEntryId = committedOriginalId,
                    ReversalDate = new DateOnly(2026, 6, 16),
                    ExplicitReversalEntryNumber = "INV-0042-REV",
                    OperatorId = "voucher-svc",
                    Reason = "Cancel voucher 42"
                });

            Assert.Equal(JournalPostingOutcome.Reversed, voucherRev.Outcome);
            Assert.Equal("INV-0042-REV", voucherRev.ReversalEntry.Header.EntryNumber);
            Assert.Equal(JournalEntrySourceType.Voucher, voucherRev.ReversalEntry.Header.SourceType);
            Assert.Equal(42L, voucherRev.ReversalEntry.Header.SourceId);
            Assert.Equal("Voucher:42:Reverse", voucherRev.ReversalEntry.Header.PostingKey);

            await uow.CommitAsync();
        }

        JournalEntryRecord? postRow = await harness.Service.GetBySourceActionAsync(
            CompanyIdA, JournalEntrySourceType.Voucher, 42L, JournalPostingAction.Post);
        JournalEntryRecord? revRow = await harness.Service.GetBySourceActionAsync(
            CompanyIdA, JournalEntrySourceType.Voucher, 42L, JournalPostingAction.Reverse);
        Assert.NotNull(postRow);
        Assert.Equal(JournalStatus.Reversed, postRow.Status);
        Assert.NotNull(revRow);
        Assert.Equal(JournalStatus.Posted, revRow.Status);
        Assert.Equal(committedOriginalId, revRow.ReversedEntryId);
    }

    [Fact]
    public async Task P102_E02_CallerOwnedOverloads_DecP10209_RejectMissingProvisioningInactiveCompaniesAndInvalidUowOrLock()
    {
        using JournalTestHarness harness = await JournalTestHarness.CreateAsync();

        // Seed a posted entry on Company A first so we can test ReverseInTransactionAsync too
        JournalPostingResult seeded = await harness.Service.PostManualJournalAsync(
            harness.BuildValidManualRequest(CompanyIdA, "seed-for-tx-rev", harness.CashAccountId, harness.ExpenseAccountId));

        PostJournalInTransactionRequest samplePostReq = new()
        {
            FinancialYearId = harness.FinancialYearId,
            EntryDate = new DateOnly(2026, 6, 15),
            SourceType = JournalEntrySourceType.Payment,
            SourceId = 77L,
            Lines =
            [
                new JournalLineInput(harness.ExpenseAccountId, Money.FromDecimal(100m), Money.Zero),
                new JournalLineInput(harness.CashAccountId, Money.Zero, Money.FromDecimal(100m))
            ],
            OperatorId = "orch-1",
            Reason = "Test"
        };

        ReverseJournalInTransactionRequest sampleRevReq = new()
        {
            OriginalJournalEntryId = seeded.JournalEntry.Header.JournalEntryId,
            OperatorId = "orch-1",
            Reason = "Test reverse"
        };

        // 1. Inactive company rejected directly inside PostInTransactionAsync & ReverseInTransactionAsync!
        await harness.SetRegistryCompanyActiveAsync(CompanyIdA, isActive: 0);
        await using (IWorkspaceLockHandle heldLock = await harness.CountingLock.AcquireAsync(TimeSpan.FromSeconds(10)))
        await using (IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA, heldLock))
        {
            await uow.BeginImmediateAsync();

            Assert.Equal("JRN_COMPANY_INACTIVE", (await Assert.ThrowsAsync<BusinessRuleViolationException>(
                () => harness.Service.PostInTransactionAsync(uow, heldLock, samplePostReq))).ErrorCode);

            Assert.Equal("JRN_COMPANY_INACTIVE", (await Assert.ThrowsAsync<BusinessRuleViolationException>(
                () => harness.Service.ReverseInTransactionAsync(uow, heldLock, sampleRevReq))).ErrorCode);

            await uow.RollbackAsync();
        }
        await harness.SetRegistryCompanyActiveAsync(CompanyIdA, isActive: 1);

        // 2. Provisioning company (with migrated company.db) rejected directly inside PostInTransactionAsync!
        await harness.MigrationRunner.MigrateCompanyAsync(CompanyIdB);
        await harness.InsertRegistryCompanyRowAsync(CompanyIdB, "Still Provisioning", isActive: 0, provisioningState: "Provisioning");
        await using (IWorkspaceLockHandle heldLock = await harness.CountingLock.AcquireAsync(TimeSpan.FromSeconds(10)))
        await using (IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdB, heldLock))
        {
            await uow.BeginImmediateAsync();
            Assert.Equal("JRN_COMPANY_NOT_READY", (await Assert.ThrowsAsync<BusinessRuleViolationException>(
                () => harness.Service.PostInTransactionAsync(uow, heldLock, samplePostReq))).ErrorCode);
            await uow.RollbackAsync();
        }

        // 3. Missing company in registry.db rejected directly inside PostInTransactionAsync!
        const string unregisteredCompanyId = "6ba7b810-9dad-41d1-80b4-00c04fd430c8";
        await harness.MigrationRunner.MigrateCompanyAsync(unregisteredCompanyId);
        await using (IWorkspaceLockHandle heldLock = await harness.CountingLock.AcquireAsync(TimeSpan.FromSeconds(10)))
        await using (IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(unregisteredCompanyId, heldLock))
        {
            await uow.BeginImmediateAsync();
            EntityNotFoundException missingEx = await Assert.ThrowsAsync<EntityNotFoundException>(
                () => harness.Service.PostInTransactionAsync(uow, heldLock, samplePostReq));
            Assert.Equal("Company", missingEx.EntityType);
            await uow.RollbackAsync();
        }

        // 4. Invalid UoW (Registry, inactive, completed) and invalid/unheld/abandoned lock handle rejected
        await using (IWorkspaceLockHandle heldLock = await harness.CountingLock.AcquireAsync(TimeSpan.FromSeconds(10)))
        {
            await using IUnitOfWork regUow = await harness.UnitOfWorkFactory.CreateRegistryUnitOfWorkAsync(heldLock);
            await regUow.BeginImmediateAsync();
            Assert.Equal("JRN_UOW_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
                () => harness.Service.PostInTransactionAsync(regUow, heldLock, samplePostReq))).ErrorCode);
            await regUow.RollbackAsync();

            await using IUnitOfWork inactiveUow = await harness.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA, heldLock);
            Assert.Equal("JRN_UOW_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
                () => harness.Service.PostInTransactionAsync(inactiveUow, heldLock, samplePostReq))).ErrorCode);

            await inactiveUow.BeginImmediateAsync();
            IWorkspaceLockHandle unheldLock = Substitute.For<IWorkspaceLockHandle>();
            unheldLock.IsHeld.Returns(false);
            Assert.Equal("JRN_WORKSPACE_LOCK_REQUIRED", (await Assert.ThrowsAsync<ApplicationValidationException>(
                () => harness.Service.PostInTransactionAsync(inactiveUow, unheldLock, samplePostReq))).ErrorCode);

            IWorkspaceLockHandle abandonedLock = Substitute.For<IWorkspaceLockHandle>();
            abandonedLock.IsHeld.Returns(true);
            abandonedLock.WasAbandoned.Returns(true);
            abandonedLock.IsAbandonedRecoveryCompleted.Returns(false);
            Assert.Equal("JRN_WORKSPACE_LOCK_REQUIRED", (await Assert.ThrowsAsync<ApplicationValidationException>(
                () => harness.Service.ReverseInTransactionAsync(inactiveUow, abandonedLock, sampleRevReq))).ErrorCode);

            await inactiveUow.RollbackAsync();
        }
    }

    #endregion

    #region Group F — Idempotency, Four-Case Source-Identity Semantics (DEC-P102-02) & Concurrency

    [Fact]
    public async Task P102_F01_IdempotencyAndFourCaseSourceIdentity_CasesABCD_AndDraftConflict()
    {
        using JournalTestHarness harness = await JournalTestHarness.CreateAsync();

        // Case A: Exact identical retry on Posted manual journal returns AlreadyPostedIdempotent, zero sequence gap, zero extra audit
        PostManualJournalRequest manualReq = harness.BuildValidManualRequest(CompanyIdA, "idem-1", harness.CashAccountId, harness.ExpenseAccountId);
        JournalPostingResult first = await harness.Service.PostManualJournalAsync(manualReq);
        Assert.Equal(JournalPostingOutcome.Posted, first.Outcome);
        Assert.Equal("JV-0001", first.JournalEntry.Header.EntryNumber);

        JournalPostingResult retry = await harness.Service.PostManualJournalAsync(manualReq);
        Assert.Equal(JournalPostingOutcome.AlreadyPostedIdempotent, retry.Outcome);
        Assert.Null(retry.AuditLogId);
        Assert.Equal(first.JournalEntry.Header.JournalEntryId, retry.JournalEntry.Header.JournalEntryId);
        Assert.Equal("JV-0001", retry.JournalEntry.Header.EntryNumber);
        Assert.Equal(2L, (await harness.DocumentSeriesService.GetDefaultAsync(
            CompanyIdA, harness.FinancialYearId, DocumentSeriesType.ManualJournal))!.NextNumber);

        // Case B (manual): Same key with different payload -> JRN_IDEMPOTENCY_CONFLICT
        BusinessRuleViolationException conflictManual = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.PostManualJournalAsync(manualReq with
            {
                Narration = "Tampered narration"
            }));
        Assert.Equal("JRN_IDEMPOTENCY_CONFLICT", conflictManual.ErrorCode);

        // Draft conflict: existing Draft occupying same posting_key -> JRN_POSTING_KEY_CONFLICT_WITH_DRAFT
        _ = await harness.Service.CreateDraftManualJournalAsync(new CreateDraftManualJournalRequest
        {
            CompanyId = CompanyIdA,
            IdempotencyKey = "draft-conflict-key",
            FinancialYearId = harness.FinancialYearId,
            EntryDate = new DateOnly(2026, 6, 15),
            Lines =
            [
                new JournalLineInput(harness.ExpenseAccountId, Money.FromDecimal(100m), Money.Zero),
                new JournalLineInput(harness.CashAccountId, Money.Zero, Money.FromDecimal(100m))
            ],
            OperatorId = "maker-1",
            Reason = "Draft occupying key"
        });

        Assert.Equal("JRN_POSTING_KEY_CONFLICT_WITH_DRAFT", (await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.PostManualJournalAsync(
                harness.BuildValidManualRequest(CompanyIdA, "draft-conflict-key", harness.CashAccountId, harness.ExpenseAccountId)))).ErrorCode);

        // Source-backed Cases A, B, C, D:
        long voucherJournalId;
        await using (IWorkspaceLockHandle heldLock = await harness.CountingLock.AcquireAsync(TimeSpan.FromSeconds(10)))
        await using (IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA, heldLock))
        {
            await uow.BeginImmediateAsync();
            PostJournalInTransactionRequest vReq = new()
            {
                FinancialYearId = harness.FinancialYearId,
                EntryDate = new DateOnly(2026, 6, 15),
                SourceType = JournalEntrySourceType.Voucher,
                SourceId = 500L,
                ExplicitEntryNumber = "INV-0500",
                Lines =
                [
                    new JournalLineInput(harness.CashAccountId, Money.FromDecimal(250m), Money.Zero),
                    new JournalLineInput(harness.SalesRevenueAccountId, Money.Zero, Money.FromDecimal(250m))
                ],
                OperatorId = "v-svc",
                Reason = "Post voucher 500"
            };

            JournalPostingResult v1 = await harness.Service.PostInTransactionAsync(uow, heldLock, vReq);
            voucherJournalId = v1.JournalEntry.Header.JournalEntryId;

            // Case A (source-backed): identical retry
            JournalPostingResult vRetry = await harness.Service.PostInTransactionAsync(uow, heldLock, vReq);
            Assert.Equal(JournalPostingOutcome.AlreadyPostedIdempotent, vRetry.Outcome);
            Assert.Null(vRetry.AuditLogId);

            // Case B (source-backed): different payload for same (Voucher, 500) -> JRN_IDEMPOTENCY_CONFLICT
            Assert.Equal("JRN_IDEMPOTENCY_CONFLICT", (await Assert.ThrowsAsync<BusinessRuleViolationException>(
                () => harness.Service.PostInTransactionAsync(uow, heldLock, vReq with { ExplicitEntryNumber = "INV-0500-ALT" }))).ErrorCode);

            // Reverse Voucher 500
            _ = await harness.Service.ReverseInTransactionAsync(uow, heldLock, new ReverseJournalInTransactionRequest
            {
                OriginalJournalEntryId = voucherJournalId,
                OperatorId = "v-svc",
                Reason = "Reverse voucher 500"
            });

            // Case C (source-backed): reposting same (Voucher, 500) after Reversed -> JRN_ALREADY_REVERSED
            Assert.Equal("JRN_ALREADY_REVERSED", (await Assert.ThrowsAsync<BusinessRuleViolationException>(
                () => harness.Service.PostInTransactionAsync(uow, heldLock, vReq))).ErrorCode);

            // Case D (source-backed): genuinely NEW source_id (501) succeeds
            JournalPostingResult v501 = await harness.Service.PostInTransactionAsync(
                uow,
                heldLock,
                vReq with { SourceId = 501L, ExplicitEntryNumber = "INV-0501" });
            Assert.Equal(JournalPostingOutcome.Posted, v501.Outcome);

            await uow.CommitAsync();
        }

        // Direct SQL proof of Case B/C: uq_journal_entries_source_action rejects a second Post for (Voucher, 500)
        // even with a completely DIFFERENT posting_key!
        await using (SqliteConnection conn = await harness.ConnectionFactory.OpenExistingCompanyWriteConnectionAsync(CompanyIdA))
        {
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO journal_entries (
                    entry_number, financial_year_id, entry_date, source_type, source_id,
                    posting_action, posting_key, reversed_entry_id, status, narration, created_at, posted_at)
                VALUES (
                    'INV-0500-DUP', @fyId, '2026-06-15', 'Voucher', 500,
                    'Post', 'Voucher:500:Post:DIFFERENT_KEY', NULL, 'Draft', '', '2026-06-15T11:45:00.0000000Z', NULL);
                """;
            cmd.Parameters.AddWithValue("@fyId", harness.FinancialYearId);
            SqliteException sqlEx = await Assert.ThrowsAsync<SqliteException>(() => cmd.ExecuteNonQueryAsync());
            Assert.Equal(19, sqlEx.SqliteErrorCode); // SQLITE_CONSTRAINT (UNIQUE uq_journal_entries_source_action)
        }

        // Case C (manual) + Case D (manual): reverse manual entry, prove same key fails with JRN_ALREADY_REVERSED while new key succeeds
        _ = await harness.Service.ReverseJournalAsync(new ReverseJournalRequest
        {
            CompanyId = CompanyIdA,
            OriginalJournalEntryId = first.JournalEntry.Header.JournalEntryId,
            OperatorId = "owner-1",
            Reason = "Reverse manual entry"
        });

        Assert.Equal("JRN_ALREADY_REVERSED", (await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.PostManualJournalAsync(manualReq))).ErrorCode);

        JournalPostingResult replacementManual = await harness.Service.PostManualJournalAsync(
            manualReq with { IdempotencyKey = "idem-1-replacement" });
        Assert.Equal(JournalPostingOutcome.Posted, replacementManual.Outcome);
    }

    [Fact]
    public async Task P102_F02_Concurrency_ParallelPostsAndReversals_SerializeCleanlyWithSingleCommit()
    {
        using JournalTestHarness harness = await JournalTestHarness.CreateAsync();

        // 4 parallel identical PostManualJournalAsync requests -> strictly 1 Posted + 3 AlreadyPostedIdempotent
        PostManualJournalRequest sharedReq = harness.BuildValidManualRequest(
            CompanyIdA, "conc-same-1", harness.CashAccountId, harness.ExpenseAccountId);

        Task<JournalPostingResult>[] postTasks = Enumerable.Range(0, 4)
            .Select(_ => Task.Run(() => harness.Service.PostManualJournalAsync(sharedReq)))
            .ToArray();
        JournalPostingResult[] postResults = await Task.WhenAll(postTasks);

        Assert.Equal(1, postResults.Count(static r => r.Outcome == JournalPostingOutcome.Posted));
        Assert.Equal(3, postResults.Count(static r => r.Outcome == JournalPostingOutcome.AlreadyPostedIdempotent));
        long winnerId = postResults.Single(static r => r.Outcome == JournalPostingOutcome.Posted).JournalEntry.Header.JournalEntryId;
        Assert.All(postResults, r => Assert.Equal(winnerId, r.JournalEntry.Header.JournalEntryId));
        Assert.Equal(2L, (await harness.DocumentSeriesService.GetDefaultAsync(
            CompanyIdA, harness.FinancialYearId, DocumentSeriesType.ManualJournal))!.NextNumber);

        // 4 parallel identical ReverseJournalAsync requests -> strictly 1 Reversed + 3 AlreadyReversedIdempotent
        ReverseJournalRequest revReq = new()
        {
            CompanyId = CompanyIdA,
            OriginalJournalEntryId = winnerId,
            OperatorId = "owner-1",
            Reason = "Concurrent reversal test"
        };

        Task<JournalReversalResult>[] revTasks = Enumerable.Range(0, 4)
            .Select(_ => Task.Run(() => harness.Service.ReverseJournalAsync(revReq)))
            .ToArray();
        JournalReversalResult[] revResults = await Task.WhenAll(revTasks);

        Assert.Equal(1, revResults.Count(static r => r.Outcome == JournalPostingOutcome.Reversed));
        Assert.Equal(3, revResults.Count(static r => r.Outcome == JournalPostingOutcome.AlreadyReversedIdempotent));
        long revWinnerId = revResults.Single(static r => r.Outcome == JournalPostingOutcome.Reversed).ReversalEntry.Header.JournalEntryId;
        Assert.All(revResults, r => Assert.Equal(revWinnerId, r.ReversalEntry.Header.JournalEntryId));
    }

    #endregion

    #region Group G — Controlled Mirror Reversal & Deactivated Master Data (DEC-P102-04, DEC-P102-06)

    [Fact]
    public async Task P102_G01_ReverseJournalAsync_EnforcesSourceIdentityMirrorLinesAndGuards()
    {
        using JournalTestHarness harness = await JournalTestHarness.CreateAsync();

        // Draft cannot be reversed
        JournalDraftMutationResult draft = await harness.Service.CreateDraftManualJournalAsync(new CreateDraftManualJournalRequest
        {
            CompanyId = CompanyIdA,
            IdempotencyKey = "draft-norev",
            FinancialYearId = harness.FinancialYearId,
            EntryDate = new DateOnly(2026, 6, 15),
            Lines =
            [
                new JournalLineInput(harness.ExpenseAccountId, Money.FromDecimal(100m), Money.Zero),
                new JournalLineInput(harness.CashAccountId, Money.Zero, Money.FromDecimal(100m))
            ],
            OperatorId = "maker-1",
            Reason = "Draft"
        });
        Assert.Equal("JRN_CANNOT_REVERSE_DRAFT", (await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.ReverseJournalAsync(new ReverseJournalRequest
            {
                CompanyId = CompanyIdA,
                OriginalJournalEntryId = draft.JournalEntry.Header.JournalEntryId,
                OperatorId = "maker-1",
                Reason = "Attempt reverse draft"
            }))).ErrorCode);

        // Post manual journal and verify ReversalDate < original.EntryDate rejected
        JournalPostingResult original = await harness.Service.PostManualJournalAsync(
            harness.BuildValidManualRequest(CompanyIdA, "rev-src-1", harness.CashAccountId, harness.ExpenseAccountId));

        Assert.Equal("JRN_REVERSAL_DATE_BEFORE_ORIGINAL", (await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.ReverseJournalAsync(new ReverseJournalRequest
            {
                CompanyId = CompanyIdA,
                OriginalJournalEntryId = original.JournalEntry.Header.JournalEntryId,
                ReversalDate = original.JournalEntry.Header.EntryDate.AddDays(-1),
                OperatorId = "owner-1",
                Reason = "Backdated reversal"
            }))).ErrorCode);

        // Valid reversal of ManualJournal -> SourceType = Reversal, SourceId = originalId, exact Dr/Cr mirror
        JournalReversalResult rev = await harness.Service.ReverseJournalAsync(new ReverseJournalRequest
        {
            CompanyId = CompanyIdA,
            OriginalJournalEntryId = original.JournalEntry.Header.JournalEntryId,
            ReversalDate = original.JournalEntry.Header.EntryDate.AddDays(2),
            OperatorId = "owner-1",
            Reason = "Correct wrong entry"
        });

        Assert.Equal(JournalPostingOutcome.Reversed, rev.Outcome);
        Assert.Equal(JournalStatus.Reversed, rev.OriginalEntry.Header.Status);
        Assert.Equal(original.JournalEntry.Header.PostedAtUtc, rev.OriginalEntry.Header.PostedAtUtc);
        Assert.Equal(JournalEntrySourceType.Reversal, rev.ReversalEntry.Header.SourceType);
        Assert.Equal(original.JournalEntry.Header.JournalEntryId, rev.ReversalEntry.Header.SourceId);
        Assert.Equal($"Reversal:{original.JournalEntry.Header.JournalEntryId}:Reverse", rev.ReversalEntry.Header.PostingKey);
        Assert.Equal(original.JournalEntry.Header.JournalEntryId, rev.ReversalEntry.Header.ReversedEntryId);

        // Exact mirror lines
        Assert.Equal(original.JournalEntry.Lines.Count, rev.ReversalEntry.Lines.Count);
        for (int i = 0; i < original.JournalEntry.Lines.Count; i++)
        {
            Assert.Equal(original.JournalEntry.Lines[i].AccountId, rev.ReversalEntry.Lines[i].AccountId);
            Assert.Equal(original.JournalEntry.Lines[i].PartyId, rev.ReversalEntry.Lines[i].PartyId);
            Assert.Equal(original.JournalEntry.Lines[i].Credit, rev.ReversalEntry.Lines[i].Debit);
            Assert.Equal(original.JournalEntry.Lines[i].Debit, rev.ReversalEntry.Lines[i].Credit);
        }

        // Cannot reverse a reversal entry!
        Assert.Equal("JRN_CANNOT_REVERSE_REVERSAL", (await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.ReverseJournalAsync(new ReverseJournalRequest
            {
                CompanyId = CompanyIdA,
                OriginalJournalEntryId = rev.ReversalEntry.Header.JournalEntryId,
                OperatorId = "owner-1",
                Reason = "Attempt reverse of reversal"
            }))).ErrorCode);

        // Cannot reverse an entry once its FY is Locked
        JournalPostingResult second = await harness.Service.PostManualJournalAsync(
            harness.BuildValidManualRequest(CompanyIdA, "rev-lock-1", harness.CashAccountId, harness.ExpenseAccountId));
        await harness.Service.DeleteDraftManualJournalAsync(new DeleteDraftManualJournalRequest
        {
            CompanyId = CompanyIdA,
            JournalEntryId = draft.JournalEntry.Header.JournalEntryId,
            OperatorId = "owner-1",
            Reason = "Clear draft before FY lock"
        });
        await harness.FinancialYearService.LockAsync(
            new LockFinancialYearRequest(CompanyIdA, harness.FinancialYearId, "Lock FY", "owner-1"));

        FinancialYearLockedException fyLocked = await Assert.ThrowsAsync<FinancialYearLockedException>(
            () => harness.Service.ReverseJournalAsync(new ReverseJournalRequest
            {
                CompanyId = CompanyIdA,
                OriginalJournalEntryId = second.JournalEntry.Header.JournalEntryId,
                OperatorId = "owner-1",
                Reason = "Attempt reverse in locked FY"
            }));
        Assert.Equal(harness.FinancialYearId, fyLocked.FinancialYearId);
    }

    [Fact]
    public async Task P102_G02_DecP10206_ReversalSucceedsAfterAccountAndPartyDeactivated_WhileNewPostingIsRejected()
    {
        using JournalTestHarness harness = await JournalTestHarness.CreateAsync();

        long customRevAcctId = await harness.CreateAccountAsync(
            CompanyIdA, "4190", "Seasonal Revenue", harness.IncomeHeaderId, AccountClass.Income, "OperatingRevenue", AccountNormalSide.Credit, isActive: true);
        long customerId = await harness.CreatePartyAsync(CompanyIdA, "Closed Client", PartyRole.Customer, isActive: true);

        JournalPostingResult original = await harness.Service.PostManualJournalAsync(new PostManualJournalRequest
        {
            CompanyId = CompanyIdA,
            IdempotencyKey = "deact-rev-1",
            FinancialYearId = harness.FinancialYearId,
            EntryDate = new DateOnly(2026, 6, 15),
            Lines =
            [
                new JournalLineInput(harness.ArAccountId, Money.FromDecimal(400m), Money.Zero, PartyId: customerId),
                new JournalLineInput(customRevAcctId, Money.Zero, Money.FromDecimal(400m))
            ],
            OperatorId = "owner-1",
            Reason = "Initial invoice journal"
        });

        // Deactivate BOTH the revenue account and the party AFTER posting
        await harness.SetAccountActiveAsync(CompanyIdA, customRevAcctId, isActive: false);
        await harness.SetPartyActiveAsync(CompanyIdA, customerId, isActive: false);

        // New posting to deactivated account/party MUST STILL FAIL
        Assert.Equal("JRN_ACCOUNT_INACTIVE", (await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.PostManualJournalAsync(
                harness.BuildValidManualRequest(CompanyIdA, "deact-new-acct", customRevAcctId, harness.CashAccountId)))).ErrorCode);

        Assert.Equal("JRN_PARTY_INACTIVE", (await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.PostManualJournalAsync(
                harness.BuildValidManualRequest(CompanyIdA, "deact-new-party", harness.SalesRevenueAccountId, harness.ArAccountId, debitPartyId: customerId)))).ErrorCode);

        // DEC-P102-06 Option A: Reversal MUST SUCCEED preserving exact original AccountId and PartyId (zero silent substitution)
        JournalReversalResult rev = await harness.Service.ReverseJournalAsync(new ReverseJournalRequest
        {
            CompanyId = CompanyIdA,
            OriginalJournalEntryId = original.JournalEntry.Header.JournalEntryId,
            OperatorId = "owner-1",
            Reason = "Reverse historical entry after account and party deactivation"
        });

        Assert.Equal(JournalPostingOutcome.Reversed, rev.Outcome);
        Assert.Equal(harness.ArAccountId, rev.ReversalEntry.Lines[0].AccountId);
        Assert.Equal(customerId, rev.ReversalEntry.Lines[0].PartyId);
        Assert.Equal(Money.FromDecimal(400m), rev.ReversalEntry.Lines[0].Credit);
        Assert.Equal(customRevAcctId, rev.ReversalEntry.Lines[1].AccountId);
        Assert.Equal(Money.FromDecimal(400m), rev.ReversalEntry.Lines[1].Debit);
    }

    #endregion

    #region Group H — All Five Read-Only Query Operations x Both Overloads (10 Methods)

    [Fact]
    public async Task P102_H01_AllTenReadOnlyQueryOverloads_HappyPathMissingNullEmptyAndUncommittedVisibility()
    {
        using JournalTestHarness harness = await JournalTestHarness.CreateAsync();

        // Missing records return null / empty list (never throw EntityNotFoundException)
        Assert.Null(await harness.Service.GetByIdAsync(CompanyIdA, 9999L));
        Assert.Null(await harness.Service.GetAggregateByIdAsync(CompanyIdA, 9999L));
        Assert.Null(await harness.Service.GetByPostingKeyAsync(CompanyIdA, "ManualJournal:missing:Post"));
        Assert.Null(await harness.Service.GetBySourceActionAsync(CompanyIdA, JournalEntrySourceType.Voucher, 9999L, JournalPostingAction.Post));
        Assert.Empty(await harness.Service.ListByFinancialYearAsync(CompanyIdA, harness.FinancialYearId));

        // Seed 2 entries on different dates
        JournalPostingResult p1 = await harness.Service.PostManualJournalAsync(
            harness.BuildValidManualRequest(CompanyIdA, "q-later", harness.CashAccountId, harness.ExpenseAccountId) with
            {
                EntryDate = new DateOnly(2026, 6, 20)
            });
        JournalPostingResult p2 = await harness.Service.PostManualJournalAsync(
            harness.BuildValidManualRequest(CompanyIdA, "q-earlier", harness.CashAccountId, harness.ExpenseAccountId) with
            {
                EntryDate = new DateOnly(2026, 6, 10)
            });

        // Standalone overloads
        Assert.Equal(p1.JournalEntry.Header.EntryNumber, (await harness.Service.GetByIdAsync(CompanyIdA, p1.JournalEntry.Header.JournalEntryId))!.EntryNumber);
        JournalEntryAggregateRecord? agg = await harness.Service.GetAggregateByIdAsync(CompanyIdA, p1.JournalEntry.Header.JournalEntryId);
        Assert.NotNull(agg);
        Assert.Equal(2, agg.Lines.Count);
        Assert.Equal(p1.JournalEntry.Header.JournalEntryId, (await harness.Service.GetByPostingKeyAsync(CompanyIdA, "ManualJournal:q-later:Post"))!.JournalEntryId);

        // Deterministic ordering: entry_date ASC, journal_entry_id ASC
        IReadOnlyList<JournalEntryRecord> listed = await harness.Service.ListByFinancialYearAsync(
            CompanyIdA, harness.FinancialYearId, JournalEntrySourceType.ManualJournal, JournalStatus.Posted);
        Assert.Equal(2, listed.Count);
        Assert.Equal(p2.JournalEntry.Header.JournalEntryId, listed[0].JournalEntryId);
        Assert.Equal(p1.JournalEntry.Header.JournalEntryId, listed[1].JournalEntryId);

        // Caller-owned IUnitOfWork overloads see uncommitted rows inside active BEGIN IMMEDIATE tx with zero deadlock
        await using IWorkspaceLockHandle heldLock = await harness.CountingLock.AcquireAsync(TimeSpan.FromSeconds(10));
        await using IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA, heldLock);
        await uow.BeginImmediateAsync();

        JournalPostingResult uncommitted = await harness.Service.PostInTransactionAsync(
            uow,
            heldLock,
            new PostJournalInTransactionRequest
            {
                FinancialYearId = harness.FinancialYearId,
                EntryDate = new DateOnly(2026, 6, 15),
                SourceType = JournalEntrySourceType.Payment,
                SourceId = 321L,
                ExplicitEntryNumber = "PMT-0321",
                Lines =
                [
                    new JournalLineInput(harness.ExpenseAccountId, Money.FromDecimal(50m), Money.Zero),
                    new JournalLineInput(harness.CashAccountId, Money.Zero, Money.FromDecimal(50m))
                ],
                OperatorId = "pay-svc",
                Reason = "Uncommitted payment post"
            });

        long uncommittedId = uncommitted.JournalEntry.Header.JournalEntryId;
        Assert.NotNull(await harness.Service.GetByIdAsync(uow, uncommittedId));
        Assert.Equal(2, (await harness.Service.GetAggregateByIdAsync(uow, uncommittedId))!.Lines.Count);
        Assert.Equal(uncommittedId, (await harness.Service.GetByPostingKeyAsync(uow, "Payment:321:Post"))!.JournalEntryId);
        Assert.Equal(uncommittedId, (await harness.Service.GetBySourceActionAsync(uow, JournalEntrySourceType.Payment, 321L, JournalPostingAction.Post))!.JournalEntryId);
        IReadOnlyList<JournalEntryRecord> txList = await harness.Service.ListByFinancialYearAsync(
            uow, harness.FinancialYearId, JournalEntrySourceType.Payment, JournalStatus.Posted);
        Assert.Single(txList);

        // Missing on tx overloads
        Assert.Null(await harness.Service.GetByIdAsync(uow, 777777L));
        Assert.Null(await harness.Service.GetAggregateByIdAsync(uow, 777777L));
        Assert.Null(await harness.Service.GetByPostingKeyAsync(uow, "Payment:777777:Post"));
        Assert.Null(await harness.Service.GetBySourceActionAsync(uow, JournalEntrySourceType.Payment, 777777L, JournalPostingAction.Post));
        Assert.Empty(await harness.Service.ListByFinancialYearAsync(uow, harness.FinancialYearId, JournalEntrySourceType.BankTransfer));

        await uow.RollbackAsync();
    }

    [Fact]
    public async Task P102_H02_ReadOnlyQueries_InvalidArgsInvalidUowAndCancellation_FailClosedWithZeroLeaks()
    {
        using JournalTestHarness harness = await JournalTestHarness.CreateAsync();
        int locksBefore = harness.CountingLock.AcquireCount;

        // Invalid standalone args (zero lock acquisitions)
        Assert.Equal("COMPANY_ID_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.GetByIdAsync("bad", 1L))).ErrorCode);
        Assert.Equal("JRN_ID_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.GetByIdAsync(CompanyIdA, 0L))).ErrorCode);
        Assert.Equal("JRN_ID_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.GetAggregateByIdAsync(CompanyIdA, -1L))).ErrorCode);
        Assert.Equal("JRN_POSTING_KEY_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.GetByPostingKeyAsync(CompanyIdA, "   "))).ErrorCode);
        Assert.Equal("JRN_SOURCE_TYPE_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.GetBySourceActionAsync(CompanyIdA, JournalEntrySourceType.ManualJournal, 1L, JournalPostingAction.Post))).ErrorCode);
        Assert.Equal("JRN_SOURCE_ID_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.GetBySourceActionAsync(CompanyIdA, JournalEntrySourceType.Voucher, 0L, JournalPostingAction.Post))).ErrorCode);
        Assert.Equal("JRN_POSTING_ACTION_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.GetBySourceActionAsync(CompanyIdA, JournalEntrySourceType.Voucher, 1L, (JournalPostingAction)99))).ErrorCode);
        Assert.Equal("FY_ID_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.ListByFinancialYearAsync(CompanyIdA, 0L))).ErrorCode);
        Assert.Equal("JRN_STATUS_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.ListByFinancialYearAsync(CompanyIdA, 1L, status: (JournalStatus)99))).ErrorCode);

        Assert.Equal(locksBefore, harness.CountingLock.AcquireCount);

        // Pre-canceled token on standalone query -> sanitized OperationCanceledException
        using CancellationTokenSource cts = new();
        cts.Cancel();
        OperationCanceledException canceledStandalone = await Assert.ThrowsAsync<OperationCanceledException>(
            () => harness.Service.GetByIdAsync(CompanyIdA, 1L, cts.Token));
        Assert.Null(canceledStandalone.InnerException);

        // Invalid UoW on all 5 transactional query overloads
        IUnitOfWork inactiveUow = Substitute.For<IUnitOfWork>();
        inactiveUow.DatabaseKind.Returns(DatabaseKind.Company);
        inactiveUow.CompanyId.Returns(CompanyIdA);
        inactiveUow.HasActiveTransaction.Returns(false);

        Assert.Equal("JRN_UOW_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.GetByIdAsync(inactiveUow, 1L))).ErrorCode);
        Assert.Equal("JRN_UOW_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.GetAggregateByIdAsync(inactiveUow, 1L))).ErrorCode);
        Assert.Equal("JRN_UOW_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.GetByPostingKeyAsync(inactiveUow, "ManualJournal:k:Post"))).ErrorCode);
        Assert.Equal("JRN_UOW_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.GetBySourceActionAsync(inactiveUow, JournalEntrySourceType.Voucher, 1L, JournalPostingAction.Post))).ErrorCode);
        Assert.Equal("JRN_UOW_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.ListByFinancialYearAsync(inactiveUow, 1L))).ErrorCode);
    }

    #endregion

    #region Group I — CommitUncertain (DEC-P101A-06), Post-Commit Failures & Trigger Sanitization

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task P102_I01_CommitUncertain_NeverCallsRollback_ThrowsUnknownOutcome_AndReconcilesCleanly(bool commitActuallyPersisted)
    {
        using JournalTestHarness harness = await JournalTestHarness.CreateAsync();

        FaultInjectingUnitOfWorkFactory faultFactory = new(
            harness.UnitOfWorkFactory,
            throwOnCommit: true,
            actuallyCommitBeforeThrow: commitActuallyPersisted,
            throwOnDispose: false);

        JournalPostingService faultService = harness.CreateService(unitOfWorkFactoryOverride: faultFactory);
        PostManualJournalRequest request = harness.BuildValidManualRequest(
            CompanyIdA, $"uncertain-{commitActuallyPersisted}", harness.CashAccountId, harness.ExpenseAccountId);

        ApplicationServiceException ex = await Assert.ThrowsAsync<ApplicationServiceException>(
            () => faultService.PostManualJournalAsync(request));

        Assert.Equal("JRN_TRANSACTION_OUTCOME_UNKNOWN", ex.ErrorCode);
        Assert.Null(ex.InnerException);
        // CRITICAL DEC-P101A-06 Option B guarantee: ZERO explicit RollbackAsync calls after CommitEntered!
        Assert.Equal(0, faultFactory.LastProxy!.RollbackCallCount);
        Assert.Equal(1, faultFactory.LastProxy.DisposeCallCount);

        // Read-only reconciliation + safe idempotent retry
        string postingKey = $"ManualJournal:{request.IdempotencyKey}:Post";
        JournalEntryRecord? inspected = await harness.Service.GetByPostingKeyAsync(CompanyIdA, postingKey);
        if (commitActuallyPersisted)
        {
            Assert.NotNull(inspected);
            JournalPostingResult reconciled = await harness.Service.PostManualJournalAsync(request);
            Assert.Equal(JournalPostingOutcome.AlreadyPostedIdempotent, reconciled.Outcome);
            Assert.Null(reconciled.AuditLogId);
        }
        else
        {
            Assert.Null(inspected);
            JournalPostingResult retried = await harness.Service.PostManualJournalAsync(request);
            Assert.Equal(JournalPostingOutcome.Posted, retried.Outcome);
            Assert.NotNull(retried.AuditLogId);
        }
    }

    [Fact]
    public async Task P102_I02_PostCommitDisposalAndLockReleaseFailures_SurfaceDedicatedCommittedCodes()
    {
        using JournalTestHarness harness = await JournalTestHarness.CreateAsync();

        // 1. Post-commit UoW disposal failure -> JRN_COMMITTED_DISPOSAL_FAILED
        FaultInjectingUnitOfWorkFactory disposeFaultFactory = new(
            harness.UnitOfWorkFactory,
            throwOnCommit: false,
            actuallyCommitBeforeThrow: false,
            throwOnDispose: true);
        JournalPostingService disposeFaultService = harness.CreateService(unitOfWorkFactoryOverride: disposeFaultFactory);

        ApplicationServiceException disposeEx = await Assert.ThrowsAsync<ApplicationServiceException>(
            () => disposeFaultService.PostManualJournalAsync(
                harness.BuildValidManualRequest(CompanyIdA, "post-commit-dispose", harness.CashAccountId, harness.ExpenseAccountId)));
        Assert.Equal("JRN_COMMITTED_DISPOSAL_FAILED", disposeEx.ErrorCode);
        Assert.Null(disposeEx.InnerException);
        Assert.NotNull(await harness.Service.GetByPostingKeyAsync(CompanyIdA, "ManualJournal:post-commit-dispose:Post"));

        // 2. Post-commit lock release failure -> JRN_COMMITTED_WORKSPACE_LOCK_RELEASE_FAILED
        FaultOnLockDisposeWorkspaceLock faultLock = new(harness.InnerLock);
        SqliteUnitOfWorkFactory faultLockUowFactory = new(
            harness.Options,
            harness.ConnectionFactory,
            faultLock,
            harness.MigrationRunner,
            new NullLoggerFactory());
        CompanyRegistryRepository faultLockRegistryRepo = new(harness.ConnectionFactory, faultLockUowFactory);
        JournalPostingService lockFaultService = harness.CreateService(
            workspaceLockOverride: faultLock,
            companyRegistryRepositoryOverride: faultLockRegistryRepo,
            unitOfWorkFactoryOverride: faultLockUowFactory);

        ApplicationServiceException lockEx = await Assert.ThrowsAsync<ApplicationServiceException>(
            () => lockFaultService.PostManualJournalAsync(
                harness.BuildValidManualRequest(CompanyIdA, "post-commit-lock", harness.CashAccountId, harness.ExpenseAccountId)));
        Assert.Equal("JRN_COMMITTED_WORKSPACE_LOCK_RELEASE_FAILED", lockEx.ErrorCode);
        Assert.Null(lockEx.InnerException);
        Assert.NotNull(await harness.Service.GetByPostingKeyAsync(CompanyIdA, "ManualJournal:post-commit-lock:Post"));
    }

    [Theory]
    [InlineData("FY_DATE_RANGE", "JRN_DATE_OUT_OF_FY_RANGE")]
    [InlineData("JRN_MIN_LINES", "JRN_MIN_LINES_REQUIRED")]
    [InlineData("JRN_UNBALANCED", "JRN_UNBALANCED")]
    [InlineData("JRN_IMMUTABLE", "JRN_IMMUTABLE")]
    [InlineData("AUDIT_IMMUTABLE", "BUSINESS_RULE_VIOLATION")]
    public async Task P102_I03_TriggerTranslation_MapsCanonicalTriggersToSanitizedExceptionsWithNullInner(
        string triggerCode,
        string expectedErrorCode)
    {
        using JournalTestHarness harness = await JournalTestHarness.CreateAsync();

        IJournalEntryRepository triggerRepo = Substitute.For<IJournalEntryRepository>();
        triggerRepo
            .GetByPostingKeyAsync(Arg.Any<IUnitOfWork>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((JournalEntryRecord?)null);
        triggerRepo
            .CreateDraftAsync(Arg.Any<IUnitOfWork>(), Arg.Any<JournalEntryRecord>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new PersistenceConstraintViolationException(
                ConstraintViolationKind.TriggerAbort,
                triggerCode,
                "Raw secret SQLite details that must never leak",
                DatabaseKind.Company,
                "JournalEntry.CreateDraft",
                sqliteErrorCode: 19));

        JournalPostingService svc = harness.CreateService(journalEntryRepositoryOverride: triggerRepo);

        BusinessRuleViolationException ex = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => svc.PostManualJournalAsync(
                harness.BuildValidManualRequest(CompanyIdA, $"trig-{triggerCode}", harness.CashAccountId, harness.ExpenseAccountId)));

        Assert.Equal(expectedErrorCode, ex.ErrorCode);
        Assert.Equal(triggerCode, ex.RuleCode);
        Assert.Null(ex.InnerException);
        Assert.DoesNotContain("Raw secret", ex.Message, StringComparison.Ordinal);
    }

    #endregion

    #region Test Harness & Doubles

    private sealed class JournalTestHarness : IDisposable
    {
        private readonly string _workspaceRoot;

        public SqliteWorkspaceOptions Options { get; }
        public SqliteConnectionFactory ConnectionFactory { get; }
        public WorkspaceMutexLock InnerLock { get; }
        public CountingWorkspaceLock CountingLock { get; }
        public SqliteMigrationRunner MigrationRunner { get; }
        public SqliteUnitOfWorkFactory UnitOfWorkFactory { get; }
        public CompanyRegistryRepository CompanyRegistryRepository { get; }
        public JournalEntryRepository JournalEntryRepository { get; }
        public AccountRepository AccountRepository { get; }
        public PartyRepository PartyRepository { get; }
        public FinancialYearRepository FinancialYearRepository { get; }
        public DocumentSeriesRepository DocumentSeriesRepository { get; }
        public AuditLogRepository AuditLogRepository { get; }
        public FinancialYearService FinancialYearService { get; }
        public DocumentSeriesService DocumentSeriesService { get; }
        public FixedTimeProvider TimeProvider { get; }
        public RecordingLogger<JournalPostingService> Logger { get; }
        public JournalPostingService Service { get; }

        public long FinancialYearId { get; private set; }
        public long CashAccountId { get; private set; }
        public long ArAccountId { get; private set; }
        public long ApAccountId { get; private set; }
        public long OpeningEquityAccountId { get; private set; }
        public long SalesRevenueAccountId { get; private set; }
        public long ExpenseAccountId { get; private set; }
        public long IncomeHeaderId { get; private set; }
        public long ExpenseHeaderId { get; private set; }

        private JournalTestHarness(string workspaceRoot)
        {
            _workspaceRoot = workspaceRoot;
            Options = new SqliteWorkspaceOptions(workspaceRoot);
            ConnectionFactory = new SqliteConnectionFactory(Options);
            InnerLock = new WorkspaceMutexLock(Options);
            CountingLock = new CountingWorkspaceLock(InnerLock);
            MigrationRunner = new SqliteMigrationRunner(Options, ConnectionFactory, CountingLock, "1.0.0-test");
            UnitOfWorkFactory = new SqliteUnitOfWorkFactory(Options, ConnectionFactory, CountingLock, MigrationRunner, new NullLoggerFactory());
            CompanyRegistryRepository = new CompanyRegistryRepository(ConnectionFactory, UnitOfWorkFactory);
            JournalEntryRepository = new JournalEntryRepository(UnitOfWorkFactory);
            AccountRepository = new AccountRepository(UnitOfWorkFactory);
            PartyRepository = new PartyRepository(UnitOfWorkFactory);
            FinancialYearRepository = new FinancialYearRepository(UnitOfWorkFactory);
            DocumentSeriesRepository = new DocumentSeriesRepository(UnitOfWorkFactory);
            AuditLogRepository = new AuditLogRepository(UnitOfWorkFactory);
            TimeProvider = new FixedTimeProvider(FixedUtcTime);

            FinancialYearService = new FinancialYearService(
                UnitOfWorkFactory,
                FinancialYearRepository,
                AuditLogRepository,
                new FailClosedFinancialYearPrivilegePolicy(),
                TimeProvider,
                new RecordingLogger<FinancialYearService>());

            DocumentSeriesService = new DocumentSeriesService(
                UnitOfWorkFactory,
                DocumentSeriesRepository,
                FinancialYearService,
                AuditLogRepository,
                TimeProvider,
                new RecordingLogger<DocumentSeriesService>());

            Logger = new RecordingLogger<JournalPostingService>();
            Service = CreateService();
        }

        public static async Task<JournalTestHarness> CreateAsync()
        {
            string root = Path.Combine(Path.GetTempPath(), $"ld_p102_{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            JournalTestHarness harness = new(root);

            WorkspaceRecoveryService recovery = new(
                harness.Options,
                harness.ConnectionFactory,
                harness.CountingLock,
                harness.MigrationRunner,
                new RecordingLogger<WorkspaceRecoveryService>());

            CompanyProvisioningRegistryStore provisioningStore = new(
                harness.Options,
                harness.ConnectionFactory,
                harness.UnitOfWorkFactory);

            CompanyProvisioningService provisioningService = new(
                harness.CountingLock,
                recovery,
                harness.MigrationRunner,
                harness.UnitOfWorkFactory,
                harness.CompanyRegistryRepository,
                provisioningStore,
                new CompanyProfileRepository(harness.UnitOfWorkFactory),
                harness.AccountRepository,
                harness.FinancialYearRepository,
                harness.DocumentSeriesRepository,
                harness.AuditLogRepository,
                new FailClosedOperatorRecoveryAuthorizationPolicy(),
                harness.TimeProvider,
                new RecordingLogger<CompanyProvisioningService>());

            _ = await provisioningService.ProvisionCompanyAsync(
                new ProvisionCompanyRequest
                {
                    CompanyId = CompanyIdA,
                    CompanyName = "P10.2 Test Company",
                    EntityType = PartyEntityType.Company,
                    GstRegistrationType = GstRegistrationType.Unregistered,
                    AddressLine1 = "1 Test Street",
                    City = "Mumbai",
                    PostalCode = "400001",
                    StateName = "Maharashtra",
                    StateCode = "27",
                    CountryCode = "IN",
                    DefaultCurrencyCode = "INR",
                    InvoiceDisplayJson = "{}",
                    InitialFinancialYearLabel = "FY 2026-27",
                    InitialFinancialYearStartDate = new DateOnly(2026, 4, 1),
                    InitialFinancialYearEndDate = new DateOnly(2027, 3, 31),
                    OperatorId = "provision-owner",
                    Reason = "P10.2 test company provisioning"
                });

            harness.FinancialYearId = (await harness.FinancialYearService.GetDefaultAsync(CompanyIdA))!.FinancialYearId;
            IReadOnlyList<AccountRecord> accounts = await harness.AccountRepository.ListAllAsync(CompanyIdA, includeInactive: true);
            harness.CashAccountId = accounts.Single(static a => a.AccountCode == "1100").AccountId;
            harness.ArAccountId = accounts.Single(static a => a.AccountCode == "1200").AccountId;
            harness.ApAccountId = accounts.Single(static a => a.AccountCode == "2100").AccountId;
            harness.OpeningEquityAccountId = accounts.Single(static a => a.AccountCode == "3100").AccountId;
            harness.SalesRevenueAccountId = accounts.Single(static a => a.AccountCode == "4100").AccountId;
            harness.ExpenseAccountId = accounts.Single(static a => a.AccountCode == "5300").AccountId;
            harness.IncomeHeaderId = accounts.Single(static a => a.AccountCode == "4000").AccountId;
            harness.ExpenseHeaderId = accounts.Single(static a => a.AccountCode == "5000").AccountId;

            return harness;
        }

        public JournalPostingService CreateService(
            IWorkspaceLock? workspaceLockOverride = null,
            ICompanyRegistryRepository? companyRegistryRepositoryOverride = null,
            IUnitOfWorkFactory? unitOfWorkFactoryOverride = null,
            IJournalEntryRepository? journalEntryRepositoryOverride = null,
            IAuditLogRepository? auditLogRepositoryOverride = null) =>
            new(
                workspaceLockOverride ?? CountingLock,
                companyRegistryRepositoryOverride ?? CompanyRegistryRepository,
                unitOfWorkFactoryOverride ?? UnitOfWorkFactory,
                journalEntryRepositoryOverride ?? JournalEntryRepository,
                AccountRepository,
                PartyRepository,
                FinancialYearService,
                DocumentSeriesService,
                auditLogRepositoryOverride ?? AuditLogRepository,
                TimeProvider,
                Logger);

        public PostManualJournalRequest BuildValidManualRequest(
            string companyId,
            string idempotencyKey,
            long creditAccountId,
            long debitAccountId,
            long? debitPartyId = null) =>
            new()
            {
                CompanyId = companyId,
                IdempotencyKey = idempotencyKey,
                FinancialYearId = FinancialYearId,
                EntryDate = new DateOnly(2026, 6, 15),
                Narration = "Standard entry",
                Lines =
                [
                    new JournalLineInput(debitAccountId, Money.FromDecimal(100m), Money.Zero, PartyId: debitPartyId),
                    new JournalLineInput(creditAccountId, Money.Zero, Money.FromDecimal(100m))
                ],
                OperatorId = "owner-local",
                Reason = "Standard manual journal test"
            };

        public async Task<long> CreateAccountAsync(
            string companyId,
            string code,
            string name,
            long? parentId,
            AccountClass accountClass,
            string subType,
            AccountNormalSide normalSide,
            bool isActive)
        {
            await using IUnitOfWork uow = await UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(companyId);
            await uow.BeginImmediateAsync();
            long id = await AccountRepository.CreateAsync(uow, new AccountRecord
            {
                AccountCode = code,
                AccountName = name,
                ParentAccountId = parentId,
                AccountClass = accountClass,
                AccountSubType = subType,
                NormalSide = normalSide,
                IsSystem = false,
                IsActive = isActive,
                CreatedAtUtc = FixedUtcTime,
                UpdatedAtUtc = FixedUtcTime
            });
            await uow.CommitAsync();
            return id;
        }

        public async Task SetAccountActiveAsync(string companyId, long accountId, bool isActive)
        {
            await using IUnitOfWork uow = await UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(companyId);
            await uow.BeginImmediateAsync();
            await AccountRepository.SetActiveAsync(uow, accountId, isActive, FixedUtcTime);
            await uow.CommitAsync();
        }

        public async Task<long> CreatePartyAsync(string companyId, string name, PartyRole role, bool isActive)
        {
            await using IUnitOfWork uow = await UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(companyId);
            await uow.BeginImmediateAsync();
            long id = await PartyRepository.CreateAsync(uow, new PartyRecord
            {
                PartyName = name,
                PartyRole = role,
                IsActive = isActive,
                CreatedAtUtc = FixedUtcTime,
                UpdatedAtUtc = FixedUtcTime
            });
            await uow.CommitAsync();
            return id;
        }

        public async Task SetPartyActiveAsync(string companyId, long partyId, bool isActive)
        {
            await using IUnitOfWork uow = await UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(companyId);
            await uow.BeginImmediateAsync();
            await PartyRepository.SetActiveAsync(uow, partyId, isActive, FixedUtcTime);
            await uow.CommitAsync();
        }

        public async Task InsertRegistryCompanyRowAsync(string companyId, string name, int isActive, string provisioningState)
        {
            await using SqliteConnection conn = await ConnectionFactory.OpenExistingRegistryWriteConnectionAsync();
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO companies (
                    company_id, company_name, database_path, created_at, updated_at,
                    is_active, last_opened_at, provisioning_state)
                VALUES (
                    @id, @name, @dbPath, @ts, @ts, @active, NULL, @state);
                """;
            cmd.Parameters.AddWithValue("@id", companyId);
            cmd.Parameters.AddWithValue("@name", name);
            cmd.Parameters.AddWithValue("@dbPath", $"Companies/{companyId}/company.db");
            cmd.Parameters.AddWithValue("@ts", FixedUtcTime.ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("@active", isActive);
            cmd.Parameters.AddWithValue("@state", provisioningState);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task SetRegistryCompanyActiveAsync(string companyId, int isActive)
        {
            await using SqliteConnection conn = await ConnectionFactory.OpenExistingRegistryWriteConnectionAsync();
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE companies SET is_active = @active WHERE company_id = @id;";
            cmd.Parameters.AddWithValue("@active", isActive);
            cmd.Parameters.AddWithValue("@id", companyId);
            await cmd.ExecuteNonQueryAsync();
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(_workspaceRoot))
            {
                Directory.Delete(_workspaceRoot, recursive: true);
            }
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class CountingWorkspaceLock(IWorkspaceLock inner) : IWorkspaceLock
    {
        private int _acquireCount;
        public int AcquireCount => Volatile.Read(ref _acquireCount);

        public Task<IWorkspaceLockHandle> AcquireAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _acquireCount);
            return inner.AcquireAsync(timeout, cancellationToken);
        }

        public bool OwnsActiveHandle(IWorkspaceLockHandle handle) => inner.OwnsActiveHandle(handle);
    }

    private sealed class FaultOnLockDisposeWorkspaceLock(IWorkspaceLock inner) : IWorkspaceLock
    {
        public async Task<IWorkspaceLockHandle> AcquireAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            IWorkspaceLockHandle realHandle = await inner.AcquireAsync(timeout, cancellationToken).ConfigureAwait(false);
            return new FaultOnDisposeLockHandle(realHandle);
        }

        public bool OwnsActiveHandle(IWorkspaceLockHandle handle) =>
            handle is FaultOnDisposeLockHandle wrapper
                ? inner.OwnsActiveHandle(wrapper.Inner)
                : inner.OwnsActiveHandle(handle);

        private sealed class FaultOnDisposeLockHandle(IWorkspaceLockHandle inner) : IWorkspaceLockHandle
        {
            public IWorkspaceLockHandle Inner => inner;
            public string WorkspaceRootDirectory => inner.WorkspaceRootDirectory;
            public bool WasAbandoned => inner.WasAbandoned;
            public DateTimeOffset AcquiredAtUtc => inner.AcquiredAtUtc;
            public bool IsHeld => inner.IsHeld;
            public bool IsAbandonedRecoveryCompleted => inner.IsAbandonedRecoveryCompleted;

            public void Dispose()
            {
                inner.Dispose();
                throw new InvalidOperationException("Simulated lock release failure");
            }

            public async ValueTask DisposeAsync()
            {
                await inner.DisposeAsync().ConfigureAwait(false);
                throw new InvalidOperationException("Simulated async lock release failure");
            }
        }
    }

    private sealed class FaultInjectingUnitOfWorkFactory(
        IUnitOfWorkFactory inner,
        bool throwOnCommit,
        bool actuallyCommitBeforeThrow,
        bool throwOnDispose) : IUnitOfWorkFactory
    {
        public FaultProxyUnitOfWork? LastProxy { get; private set; }

        public Task<IUnitOfWork> CreateRegistryUnitOfWorkAsync(CancellationToken cancellationToken = default) =>
            inner.CreateRegistryUnitOfWorkAsync(cancellationToken);

        public Task<IUnitOfWork> CreateRegistryUnitOfWorkAsync(IWorkspaceLockHandle heldWorkspaceLock, CancellationToken cancellationToken = default) =>
            inner.CreateRegistryUnitOfWorkAsync(heldWorkspaceLock, cancellationToken);

        public async Task<IUnitOfWork> CreateCompanyUnitOfWorkAsync(string companyId, CancellationToken cancellationToken = default)
        {
            IUnitOfWork real = await inner.CreateCompanyUnitOfWorkAsync(companyId, cancellationToken).ConfigureAwait(false);
            LastProxy = new FaultProxyUnitOfWork(real, throwOnCommit, actuallyCommitBeforeThrow, throwOnDispose);
            return LastProxy;
        }

        public async Task<IUnitOfWork> CreateCompanyUnitOfWorkAsync(string companyId, IWorkspaceLockHandle heldWorkspaceLock, CancellationToken cancellationToken = default)
        {
            IUnitOfWork real = await inner.CreateCompanyUnitOfWorkAsync(companyId, heldWorkspaceLock, cancellationToken).ConfigureAwait(false);
            LastProxy = new FaultProxyUnitOfWork(real, throwOnCommit, actuallyCommitBeforeThrow, throwOnDispose);
            return LastProxy;
        }
    }

    private sealed class FaultProxyUnitOfWork(
        IUnitOfWork inner,
        bool throwOnCommit,
        bool actuallyCommitBeforeThrow,
        bool throwOnDispose) : IUnitOfWork, ISqliteTransactionContext
    {
        private readonly ISqliteTransactionContext _innerContext = (ISqliteTransactionContext)inner;
        private UnitOfWorkTransactionOutcome? _overrideOutcome;

        public int RollbackCallCount { get; private set; }
        public int DisposeCallCount { get; private set; }

        public DatabaseKind DatabaseKind => inner.DatabaseKind;
        public string? CompanyId => inner.CompanyId;
        public bool HasActiveTransaction => inner.HasActiveTransaction;
        public bool IsCompleted => inner.IsCompleted;
        public UnitOfWorkTransactionOutcome LastTransactionOutcome => _overrideOutcome ?? inner.LastTransactionOutcome;

        public SqliteConnection Connection => _innerContext.Connection;
        public SqliteTransaction? Transaction => _innerContext.Transaction;
        public SqliteCommand CreateCommand(string commandText) => _innerContext.CreateCommand(commandText);

        public Task BeginImmediateAsync(CancellationToken cancellationToken = default) =>
            inner.BeginImmediateAsync(cancellationToken);

        public async Task CommitAsync(CancellationToken cancellationToken = default)
        {
            if (throwOnCommit)
            {
                if (actuallyCommitBeforeThrow)
                {
                    await inner.CommitAsync(cancellationToken).ConfigureAwait(false);
                }

                _overrideOutcome = UnitOfWorkTransactionOutcome.CommitUncertain;
                throw new PersistenceException("Simulated commit uncertainty", DatabaseKind.Company, "Commit");
            }

            await inner.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        public Task RollbackAsync(CancellationToken cancellationToken = default)
        {
            RollbackCallCount++;
            return inner.RollbackAsync(cancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            DisposeCallCount++;
            await inner.DisposeAsync().ConfigureAwait(false);
            if (throwOnDispose)
            {
                throw new InvalidOperationException("Simulated post-commit disposal failure");
            }
        }
    }

    private sealed record RecordingLogEntry(LogLevel Level, EventId EventId, string Message, Exception? Exception);

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<RecordingLogEntry> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Enqueue(new RecordingLogEntry(logLevel, eventId, formatter(state, exception), exception));
        }
    }

    private sealed class NullLoggerFactory : ILoggerFactory
    {
        public void AddProvider(ILoggerProvider provider) { }
        public ILogger CreateLogger(string categoryName) => NullLogger.Instance;
        public void Dispose() { }

        private sealed class NullLogger : ILogger
        {
            public static readonly NullLogger Instance = new();
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => false;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { }
        }
    }

    #endregion
}

