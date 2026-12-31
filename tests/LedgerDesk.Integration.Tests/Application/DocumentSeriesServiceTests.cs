using System.Collections.Concurrent;
using System.Globalization;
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

public sealed class DocumentSeriesServiceTests
{
    private const string CompanyIdA = "3fa85f64-5717-4562-b3fc-2c963f66afa6";
    private const string CompanyIdB = "1b9d6bcd-bbfd-4b2d-9b5d-ab8dfbbd4bed";
    private static readonly DateTimeOffset FixedUtcTime = new(2026, 5, 15, 10, 30, 0, TimeSpan.Zero);

    #region Group A — Validation, Prefix Hygiene (DEC-P101C-02), Reads, Isolation & Surface Contracts

    [Fact]
    public async Task P101C_A01_NullRequests_ThrowDocSeriesRequestRequired()
    {
        using DsTestHarness harness = await DsTestHarness.CreateAsync();

        ApplicationValidationException exCreate = await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.CreateAsync(null!));
        Assert.Equal("DOC_SERIES_REQUEST_REQUIRED", exCreate.ErrorCode);
        Assert.Equal("Request", exCreate.FieldName);
        Assert.Null(exCreate.InnerException);

        Assert.Equal("DOC_SERIES_REQUEST_REQUIRED", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.UpdateMetadataAsync(null!))).ErrorCode);
        Assert.Equal("DOC_SERIES_REQUEST_REQUIRED", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.AdvanceNextNumberAsync(null!))).ErrorCode);
        Assert.Equal("DOC_SERIES_REQUEST_REQUIRED", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.SetDefaultAsync(null!))).ErrorCode);
        Assert.Equal("DOC_SERIES_REQUEST_REQUIRED", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.RetireAsync(null!))).ErrorCode);
        Assert.Equal("DOC_SERIES_REQUEST_REQUIRED", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.DeleteIfUnusedAsync(null!))).ErrorCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("3FA85F64-5717-4562-B3FC-2C963F66AFA6")]
    [InlineData("../escape")]
    public async Task P101C_A02_InvalidCompanyId_RejectedAcrossReadAndWriteOperations(string? badCompanyId)
    {
        using DsTestHarness harness = await DsTestHarness.CreateAsync();

        Assert.Equal("COMPANY_ID_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.GetByIdAsync(badCompanyId!, 1L))).ErrorCode);
        Assert.Equal("COMPANY_ID_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.GetDefaultAsync(badCompanyId!, 1L, DocumentSeriesType.Sale))).ErrorCode);
        Assert.Equal("COMPANY_ID_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.ListByFinancialYearAsync(badCompanyId!, 1L))).ErrorCode);
        Assert.Equal("COMPANY_ID_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.GetNextContinuousSequenceAsync(badCompanyId!, DocumentSeriesType.Sale))).ErrorCode);
        Assert.Equal("COMPANY_ID_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.GetUsageSummaryAsync(badCompanyId!, 1L))).ErrorCode);
        Assert.Equal("COMPANY_ID_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.CreateAsync(new CreateDocumentSeriesRequest(badCompanyId!, 1L, DocumentSeriesType.Sale, "INV-")))).ErrorCode);
    }

    [Fact]
    public async Task P101C_A03_InvalidIdsEnumsPaddingAndNextNumber_RejectedWithFixedCatalogCodes()
    {
        using DsTestHarness harness = await DsTestHarness.CreateAsync();
        long fyId = await harness.SeedFinancialYearAsync(CompanyIdA, "FY 2025-26", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31));

        Assert.Equal("DOC_SERIES_ID_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.GetByIdAsync(CompanyIdA, 0L))).ErrorCode);
        Assert.Equal("DOC_SERIES_ID_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.GetUsageSummaryAsync(CompanyIdA, -1L))).ErrorCode);
        Assert.Equal("FY_ID_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.ListByFinancialYearAsync(CompanyIdA, 0L))).ErrorCode);
        Assert.Equal("DOC_SERIES_TYPE_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.CreateAsync(new CreateDocumentSeriesRequest(CompanyIdA, fyId, (DocumentSeriesType)99, "INV-")))).ErrorCode);
        Assert.Equal("DOC_SERIES_RESET_POLICY_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.CreateAsync(new CreateDocumentSeriesRequest(CompanyIdA, fyId, DocumentSeriesType.Sale, "INV-", ResetPolicy: (DocumentSeriesResetPolicy)99)))).ErrorCode);
        Assert.Equal("DOC_SERIES_PADDING_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.CreateAsync(new CreateDocumentSeriesRequest(CompanyIdA, fyId, DocumentSeriesType.Sale, "INV-", PaddingLength: -1)))).ErrorCode);
        Assert.Equal("DOC_SERIES_PADDING_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.CreateAsync(new CreateDocumentSeriesRequest(CompanyIdA, fyId, DocumentSeriesType.Sale, "INV-", PaddingLength: 13)))).ErrorCode);
        Assert.Equal("DOC_SERIES_NEXT_NUMBER_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.CreateAsync(new CreateDocumentSeriesRequest(CompanyIdA, fyId, DocumentSeriesType.Sale, "INV-", InitialNextNumber: 0L)))).ErrorCode);
        Assert.Equal("DOC_SERIES_NEXT_NUMBER_INVALID", (await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.AdvanceNextNumberAsync(new AdvanceDocumentSeriesNextNumberRequest(CompanyIdA, 1L, 0L)))).ErrorCode);
    }

    [Fact]
    public async Task P101C_A04_PrefixHygiene_DecP101c02OptionA_PreservesEmptyAndCase_RejectsWhitespaceControlSurrogatesAndOversized()
    {
        using DsTestHarness harness = await DsTestHarness.CreateAsync();
        long fyId = await harness.SeedFinancialYearAsync(CompanyIdA, "FY 2025-26", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31));

        // Invalid prefixes: null, leading/trailing whitespace (no silent trimming!), control chars, unpaired surrogate
        string?[] badPrefixes = [null, " INV-", "INV- ", " ", "INV\n1", "INV\t1", "INV\0", "INV\uD800X"];
        foreach (string? bad in badPrefixes)
        {
            ApplicationValidationException ex = await Assert.ThrowsAsync<ApplicationValidationException>(
                () => harness.Service.CreateAsync(new CreateDocumentSeriesRequest(CompanyIdA, fyId, DocumentSeriesType.Sale, bad!)));
            Assert.Equal("DOC_SERIES_PREFIX_INVALID", ex.ErrorCode);
            Assert.Equal("Prefix", ex.FieldName);
        }

        // > 32 chars rejected with DOC_SERIES_PREFIX_TOO_LONG
        ApplicationValidationException tooLongEx = await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.CreateAsync(new CreateDocumentSeriesRequest(CompanyIdA, fyId, DocumentSeriesType.Sale, new string('P', 33))));
        Assert.Equal("DOC_SERIES_PREFIX_TOO_LONG", tooLongEx.ErrorCode);

        // Empty prefix "", exact 32-char prefix, and distinct-case prefixes "Inv-" vs "INV-" ALL succeed with exact case preserved
        DocumentSeriesMutationResult emptyRes = await harness.Service.CreateAsync(
            new CreateDocumentSeriesRequest(CompanyIdA, fyId, DocumentSeriesType.Sale, "", PaddingLength: 0));
        DocumentSeriesMutationResult maxLenRes = await harness.Service.CreateAsync(
            new CreateDocumentSeriesRequest(CompanyIdA, fyId, DocumentSeriesType.Sale, new string('P', 32), PaddingLength: 12));
        DocumentSeriesMutationResult lowerRes = await harness.Service.CreateAsync(
            new CreateDocumentSeriesRequest(CompanyIdA, fyId, DocumentSeriesType.Sale, "Inv-"));
        DocumentSeriesMutationResult upperRes = await harness.Service.CreateAsync(
            new CreateDocumentSeriesRequest(CompanyIdA, fyId, DocumentSeriesType.Sale, "INV-"));

        Assert.Equal(string.Empty, emptyRes.Series.Prefix);
        Assert.Equal(32, maxLenRes.Series.Prefix.Length);
        Assert.Equal("Inv-", lowerRes.Series.Prefix);
        Assert.Equal("INV-", upperRes.Series.Prefix);
    }

    [Fact]
    public async Task P101C_A05_ReadsWorkOnOpenAndLockedFinancialYears_ProduceZeroAuditRows_AndIsolateCompanies()
    {
        using DsTestHarness harness = await DsTestHarness.CreateAsync(migrateCompanyB: true);
        long fyA = await harness.SeedFinancialYearAsync(CompanyIdA, "FY 2025-26", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31));
        long fyB = await harness.SeedFinancialYearAsync(CompanyIdB, "FY 2025-26", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31));

        DocumentSeriesMutationResult createdA = await harness.Service.CreateAsync(
            new CreateDocumentSeriesRequest(CompanyIdA, fyA, DocumentSeriesType.Sale, "INV-A-", ResetPolicy: DocumentSeriesResetPolicy.Never, SetAsDefault: true));

        // Lock FY in Company A -> reads MUST still succeed cleanly on closed FY!
        await harness.FinancialYearService.LockAsync(new LockFinancialYearRequest(CompanyIdA, fyA, "Close FY", "op-1"));

        int auditBeforeReads = (await harness.AuditRepository.ListRecentAsync(CompanyIdA, 100)).Count;

        Assert.Equal("INV-A-", (await harness.Service.GetByIdAsync(CompanyIdA, createdA.Series.SeriesId))?.Prefix);
        Assert.Equal(createdA.Series.SeriesId, (await harness.Service.GetDefaultAsync(CompanyIdA, fyA, DocumentSeriesType.Sale))?.SeriesId);
        Assert.Single(await harness.Service.ListByFinancialYearAsync(CompanyIdA, fyA));
        Assert.Equal(1L, await harness.Service.GetNextContinuousSequenceAsync(CompanyIdA, DocumentSeriesType.Sale));
        DocumentSeriesUsageSummaryRecord summary = await harness.Service.GetUsageSummaryAsync(CompanyIdA, createdA.Series.SeriesId);
        Assert.Equal(createdA.Series.SeriesId, summary.SeriesId);

        // Transactional read helpers inside caller UoW
        await using (IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            Assert.Equal("INV-A-", (await harness.Service.GetByIdAsync(uow, createdA.Series.SeriesId))?.Prefix);
            Assert.Equal(createdA.Series.SeriesId, (await harness.Service.GetDefaultAsync(uow, fyA, DocumentSeriesType.Sale))?.SeriesId);
            Assert.Equal(1L, await harness.Service.GetNextContinuousSequenceAsync(uow, DocumentSeriesType.Sale));
            await uow.RollbackAsync();
        }

        // Zero audit rows written by reads
        Assert.Equal(auditBeforeReads, (await harness.AuditRepository.ListRecentAsync(CompanyIdA, 100)).Count);

        // Strict Company A / Company B isolation
        Assert.Empty(await harness.Service.ListByFinancialYearAsync(CompanyIdB, fyB));
        Assert.Null(await harness.Service.GetDefaultAsync(CompanyIdB, fyB, DocumentSeriesType.Sale));
    }

    [Fact]
    public void P101C_A06_LockedContractsEnforceOneWayRetirementCallerOwnedAllocationAndFactualUsageSummary()
    {
        // DEC-P101C-04 Option A: Zero reactivation methods on service or repository
        Assert.DoesNotContain(typeof(IDocumentSeriesService).GetMethods(), static m => m.Name.Contains("Reactivate", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(typeof(IDocumentSeriesRepository).GetMethods(), static m => m.Name.Contains("Reactivate", StringComparison.OrdinalIgnoreCase));

        // DEC-P101C-01 Option A: Every allocation method on IDocumentSeriesService requires IUnitOfWork as first parameter
        System.Reflection.MethodInfo[] allocMethods = typeof(IDocumentSeriesService)
            .GetMethods()
            .Where(static m => m.Name.StartsWith("Allocate", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(2, allocMethods.Length);
        Assert.All(allocMethods, static m => Assert.Equal(typeof(IUnitOfWork), m.GetParameters()[0].ParameterType));

        // Revision 1 Correction 1: DocumentSeriesUsageSummaryRecord never exposes CanPhysicallyDeleteOrChangeResetPolicy
        Assert.Null(typeof(DocumentSeriesUsageSummaryRecord).GetProperty("CanPhysicallyDeleteOrChangeResetPolicy"));
        Assert.NotNull(typeof(DocumentSeriesUsageSummaryRecord).GetProperty(nameof(DocumentSeriesUsageSummaryRecord.MeetsUnusedPhysicalDeletionGuards)));
    }

    #endregion

    #region Group B — Usage Summary Diagnostics & Independent Deletion vs. Policy-Change Evaluation (DEC-P101C-05 A)

    [Fact]
    public async Task P101C_B01_GetUsageSummary_NonexistentSeriesReturnsNullAtRepositoryAndThrowsNotFoundAtService()
    {
        using DsTestHarness harness = await DsTestHarness.CreateAsync();

        Assert.Null(await harness.SeriesRepository.GetUsageSummaryAsync(CompanyIdA, 99999L));
        await using (IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            Assert.Null(await harness.SeriesRepository.GetUsageSummaryAsync(uow, 99999L));
            await uow.RollbackAsync();
        }

        EntityNotFoundException ex = await Assert.ThrowsAsync<EntityNotFoundException>(
            () => harness.Service.GetUsageSummaryAsync(CompanyIdA, 99999L));
        Assert.Equal("DocumentSeries", ex.EntityType);
        Assert.Equal("99999", ex.EntityKey);
        Assert.Null(ex.InnerException);
    }

    [Fact]
    public async Task P101C_B02_GetUsageSummary_ReportsExactFactualEvidence_AndIndependentPolicyChangeStillChecksTargetCollision()
    {
        using DsTestHarness harness = await DsTestHarness.CreateAsync();
        long fy1 = await harness.SeedFinancialYearAsync(CompanyIdA, "FY 2025-26", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31));
        long fy2 = await harness.SeedFinancialYearAsync(CompanyIdA, "FY 2026-27", new DateOnly(2026, 4, 1), new DateOnly(2027, 3, 31));
        await harness.SeedMasterFixturesAsync(CompanyIdA);

        // Unused PerFinancialYear series in FY2 with prefix "SAL-"
        DocumentSeriesMutationResult seriesFy2 = await harness.Service.CreateAsync(
            new CreateDocumentSeriesRequest(CompanyIdA, fy2, DocumentSeriesType.Sale, "SAL-", InitialNextNumber: 1L, PaddingLength: 4, ResetPolicy: DocumentSeriesResetPolicy.PerFinancialYear));

        // Seed an issued voucher "SAL-0001" in FY1 (NOT FY2!).
        // For FY2 PerFinancialYear series: zero usage, zero FY2 collision -> MeetsUnusedPhysicalDeletionGuards == true, HasEffectiveCandidateCollision == false!
        await harness.InsertIssuedDocumentAsync(CompanyIdA, fy1, DocumentSeriesType.Sale, "SAL-0001", "2025-06-01");

        DocumentSeriesUsageSummaryRecord summary = await harness.Service.GetUsageSummaryAsync(CompanyIdA, seriesFy2.Series.SeriesId);
        Assert.Equal(0L, summary.AllocatedCount);
        Assert.False(summary.HasHistoricalOrIndeterminateUsage);
        Assert.False(summary.HasNeverReservationAboveSiblings);
        Assert.Equal(1L, summary.EffectiveNextCandidate);
        Assert.Equal("SAL-0001", summary.EffectiveNextFormattedNumber);
        Assert.False(summary.HasEffectiveCandidateCollision);
        Assert.True(summary.MeetsUnusedPhysicalDeletionGuards);

        // Revision 1 Correction 1 proof: Even though MeetsUnusedPhysicalDeletionGuards == true AND
        // current-config HasEffectiveCandidateCollision == false, switching FY2's series to ResetPolicy=Never
        // expands collision scope across ALL FYs -> target "SAL-0001" collides with FY1's voucher -> MUST reject with DOC_SERIES_COLLISION!
        BusinessRuleViolationException ex = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.UpdateMetadataAsync(new UpdateDocumentSeriesMetadataRequest(
                CompanyIdA,
                seriesFy2.Series.SeriesId,
                "SAL-",
                4,
                DocumentSeriesResetPolicy.Never)));
        Assert.Equal("DOC_SERIES_COLLISION", ex.ErrorCode);

        // Meanwhile physical deletion of that unused FY2 series STILL succeeds independently!
        DocumentSeriesDeleteResult deleted = await harness.Service.DeleteIfUnusedAsync(
            new DeleteDocumentSeriesRequest(CompanyIdA, seriesFy2.Series.SeriesId, "Clean up unused", "op-1"));
        Assert.True(deleted.Deleted);
        Assert.NotNull(deleted.AuditLogId);
    }

    #endregion

    #region Group C — All 6 Audited Admin Lifecycle Mutations & Idempotency (DEC-P10-08 A, DEC-P101C-03/04 A)

    [Fact]
    public async Task P101C_C01_CreateAsync_SupportsAllTenTypes_AtomicDefaultSwitch_DuplicatePrefixInclRetired_AndAudit()
    {
        using DsTestHarness harness = await DsTestHarness.CreateAsync();
        long fyId = await harness.SeedFinancialYearAsync(CompanyIdA, "FY 2025-26", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31));

        foreach (DocumentSeriesType docType in Enum.GetValues<DocumentSeriesType>())
        {
            DocumentSeriesMutationResult res = await harness.Service.CreateAsync(new CreateDocumentSeriesRequest(
                CompanyIdA,
                fyId,
                docType,
                $"{docType.ToString()[..3].ToUpperInvariant()}-",
                SetAsDefault: true,
                Reason: "Initial series",
                OperatorId: "owner-1"));

            Assert.True(res.Changed);
            Assert.NotNull(res.AuditLogId);
            Assert.True(res.Series.IsDefault);
            Assert.True(res.Series.IsActive);
            Assert.Equal(0L, res.Series.AllocatedCount);
        }

        // Creating a second Sale series with SetAsDefault=true atomically replaces previous default and audits previousDefaultSeriesId
        DocumentSeriesRecord? prevDefault = await harness.Service.GetDefaultAsync(CompanyIdA, fyId, DocumentSeriesType.Sale);
        Assert.NotNull(prevDefault);

        DocumentSeriesMutationResult replacement = await harness.Service.CreateAsync(new CreateDocumentSeriesRequest(
            CompanyIdA, fyId, DocumentSeriesType.Sale, "ALT-", SetAsDefault: true, Reason: "New default", OperatorId: "owner-1"));

        Assert.True(replacement.Series.IsDefault);
        Assert.False((await harness.Service.GetByIdAsync(CompanyIdA, prevDefault.SeriesId))!.IsDefault);
        IReadOnlyList<AuditLogRecord> replacementAudits = await harness.AuditRepository.GetByEntityAsync(
            CompanyIdA, "DocumentSeries", replacement.Series.SeriesId.ToString(CultureInfo.InvariantCulture));
        AuditLogRecord createAudit = Assert.Single(replacementAudits);
        Assert.Equal("Create", createAudit.Operation);
        using (JsonDocument doc = JsonDocument.Parse(createAudit.NewStateJson!))
        {
            Assert.Equal(prevDefault.SeriesId, doc.RootElement.GetProperty("previousDefaultSeriesId").GetInt64());
        }

        // Retire ALT- -> attempting to create another series with retired prefix "ALT-" still fails DOC_SERIES_DUPLICATE_PREFIX!
        await harness.Service.RetireAsync(new RetireDocumentSeriesRequest(CompanyIdA, replacement.Series.SeriesId, "Retire", "owner-1"));
        BusinessRuleViolationException dupEx = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.CreateAsync(new CreateDocumentSeriesRequest(CompanyIdA, fyId, DocumentSeriesType.Sale, "ALT-")));
        Assert.Equal("DOC_SERIES_DUPLICATE_PREFIX", dupEx.ErrorCode);
    }

    [Fact]
    public async Task P101C_C02_UpdateMetadata_AdvanceNextNumber_SetDefault_Retire_Delete_AuditAndIdempotency()
    {
        using DsTestHarness harness = await DsTestHarness.CreateAsync();
        long fyId = await harness.SeedFinancialYearAsync(CompanyIdA, "FY 2025-26", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31));
        await harness.SeedMasterFixturesAsync(CompanyIdA);

        DocumentSeriesMutationResult s1 = await harness.Service.CreateAsync(new CreateDocumentSeriesRequest(
            CompanyIdA, fyId, DocumentSeriesType.Sale, "INV-", SetAsDefault: true));
        DocumentSeriesMutationResult s2 = await harness.Service.CreateAsync(new CreateDocumentSeriesRequest(
            CompanyIdA, fyId, DocumentSeriesType.Sale, "POS-", SetAsDefault: false));

        // 1. SetDefaultAsync idempotent no-op when already default -> Changed=false, AuditLogId=null, 0 extra audits
        int auditBefore = (await harness.AuditRepository.ListRecentAsync(CompanyIdA, 100)).Count;
        DocumentSeriesMutationResult defaultNoOp = await harness.Service.SetDefaultAsync(new SetDefaultDocumentSeriesRequest(CompanyIdA, s1.Series.SeriesId));
        Assert.False(defaultNoOp.Changed);
        Assert.Null(defaultNoOp.AuditLogId);
        Assert.Equal(auditBefore, (await harness.AuditRepository.ListRecentAsync(CompanyIdA, 100)).Count);

        // Switch default s1 -> s2 writes SetDefault audit
        DocumentSeriesMutationResult switched = await harness.Service.SetDefaultAsync(new SetDefaultDocumentSeriesRequest(
            CompanyIdA, s2.Series.SeriesId, "Switch to POS", "op-1"));
        Assert.True(switched.Changed);
        Assert.NotNull(switched.AuditLogId);
        Assert.Equal(s2.Series.SeriesId, (await harness.Service.GetDefaultAsync(CompanyIdA, fyId, DocumentSeriesType.Sale))?.SeriesId);

        // 2. Allocate once from s1 (INV-0001) and insert historical voucher -> prefix edit on s1 affects future numbers only!
        await using (IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            AllocatedDocumentNumberRecord alloc = await harness.Service.AllocateNextNumberAsync(uow, s1.Series.SeriesId);
            Assert.Equal("INV-0001", alloc.FormattedNumber);
            await uow.CommitAsync();
        }

        await harness.InsertIssuedDocumentAsync(CompanyIdA, fyId, DocumentSeriesType.Sale, "INV-0001", "2025-05-01");

        // Idempotent no-op UpdateMetadata
        DocumentSeriesMutationResult updateNoOp = await harness.Service.UpdateMetadataAsync(new UpdateDocumentSeriesMetadataRequest(
            CompanyIdA, s1.Series.SeriesId, "INV-", 4, DocumentSeriesResetPolicy.PerFinancialYear));
        Assert.False(updateNoOp.Changed);
        Assert.Null(updateNoOp.AuditLogId);

        // Valid prefix edit on used series: future numbers become INV2-0002; historical INV-0001 untouched; next_number & allocated_count preserved
        DocumentSeriesMutationResult updated = await harness.Service.UpdateMetadataAsync(new UpdateDocumentSeriesMetadataRequest(
            CompanyIdA, s1.Series.SeriesId, "INV2-", 4, DocumentSeriesResetPolicy.PerFinancialYear, "Rebrand", "op-1"));
        Assert.True(updated.Changed);
        Assert.NotNull(updated.AuditLogId);
        Assert.Equal(2L, updated.Series.NextNumber);
        Assert.Equal(1L, updated.Series.AllocatedCount);

        await using (IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            AllocatedDocumentNumberRecord nextAlloc = await harness.Service.AllocateNextNumberAsync(uow, s1.Series.SeriesId);
            Assert.Equal("INV2-0002", nextAlloc.FormattedNumber);
            await uow.CommitAsync();
        }

        // Used series rejects reset-policy change and physical deletion with DOC_SERIES_IN_USE_RETIRE_REQUIRED
        Assert.Equal("DOC_SERIES_IN_USE_RETIRE_REQUIRED", (await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.UpdateMetadataAsync(new UpdateDocumentSeriesMetadataRequest(
                CompanyIdA, s1.Series.SeriesId, "INV2-", 4, DocumentSeriesResetPolicy.Never)))).ErrorCode);
        Assert.Equal("DOC_SERIES_IN_USE_RETIRE_REQUIRED", (await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.DeleteIfUnusedAsync(new DeleteDocumentSeriesRequest(CompanyIdA, s1.Series.SeriesId)))).ErrorCode);

        // 3. AdvanceNextNumberAsync: forward works + audit, equal is idempotent no-op, decrease rejected, collision rejected
        DocumentSeriesMutationResult adv = await harness.Service.AdvanceNextNumberAsync(new AdvanceDocumentSeriesNextNumberRequest(
            CompanyIdA, s1.Series.SeriesId, 10L, "Skip reserved range", "op-1"));
        Assert.True(adv.Changed);
        Assert.NotNull(adv.AuditLogId);
        Assert.Equal(10L, adv.Series.NextNumber);
        Assert.Equal(2L, adv.Series.AllocatedCount); // unchanged

        DocumentSeriesMutationResult advNoOp = await harness.Service.AdvanceNextNumberAsync(new AdvanceDocumentSeriesNextNumberRequest(
            CompanyIdA, s1.Series.SeriesId, 10L));
        Assert.False(advNoOp.Changed);
        Assert.Null(advNoOp.AuditLogId);

        Assert.Equal("DOC_SERIES_NEXT_NUMBER_DECREASE_FORBIDDEN", (await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.AdvanceNextNumberAsync(new AdvanceDocumentSeriesNextNumberRequest(CompanyIdA, s1.Series.SeriesId, 9L)))).ErrorCode);

        await harness.InsertIssuedDocumentAsync(CompanyIdA, fyId, DocumentSeriesType.Sale, "INV2-0020", "2025-05-05");
        Assert.Equal("DOC_SERIES_COLLISION", (await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.AdvanceNextNumberAsync(new AdvanceDocumentSeriesNextNumberRequest(CompanyIdA, s1.Series.SeriesId, 20L)))).ErrorCode);

        // 4. RetireAsync: one-way, idempotent when already retired, retired blocks Edit/Advance/SetDefault/Allocate
        DocumentSeriesMutationResult retired = await harness.Service.RetireAsync(new RetireDocumentSeriesRequest(
            CompanyIdA, s1.Series.SeriesId, "End of life", "op-1"));
        Assert.True(retired.Changed);
        Assert.NotNull(retired.AuditLogId);
        Assert.False(retired.Series.IsActive);
        Assert.False(retired.Series.IsDefault);
        Assert.Equal(10L, retired.Series.NextNumber);
        Assert.Equal(2L, retired.Series.AllocatedCount);

        DocumentSeriesMutationResult retireNoOp = await harness.Service.RetireAsync(new RetireDocumentSeriesRequest(CompanyIdA, s1.Series.SeriesId));
        Assert.False(retireNoOp.Changed);
        Assert.Null(retireNoOp.AuditLogId);

        Assert.Equal("DOC_SERIES_RETIRED", (await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.UpdateMetadataAsync(new UpdateDocumentSeriesMetadataRequest(CompanyIdA, s1.Series.SeriesId, "INV3-", 4, DocumentSeriesResetPolicy.PerFinancialYear)))).ErrorCode);
        Assert.Equal("DOC_SERIES_RETIRED", (await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.AdvanceNextNumberAsync(new AdvanceDocumentSeriesNextNumberRequest(CompanyIdA, s1.Series.SeriesId, 30L)))).ErrorCode);
        Assert.Equal("DOC_SERIES_RETIRED", (await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.SetDefaultAsync(new SetDefaultDocumentSeriesRequest(CompanyIdA, s1.Series.SeriesId)))).ErrorCode);

        await using (IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            Assert.Equal("DOC_SERIES_RETIRED", (await Assert.ThrowsAsync<BusinessRuleViolationException>(
                () => harness.Service.AllocateNextNumberAsync(uow, s1.Series.SeriesId))).ErrorCode);
            await uow.RollbackAsync();
        }

        // Verify all 6 distinct audit operation names exist across lifecycle (Create, Update, AdvanceNextNumber, SetDefault, Retire, Delete)
        DocumentSeriesDeleteResult delS2 = await harness.Service.DeleteIfUnusedAsync(
            new DeleteDocumentSeriesRequest(CompanyIdA, s2.Series.SeriesId, "Unused delete", "op-1"));
        Assert.True(delS2.Deleted);
        Assert.NotNull(delS2.AuditLogId);

        IReadOnlyList<AuditLogRecord> allAudits = await harness.AuditRepository.ListRecentAsync(CompanyIdA, 100);
        HashSet<string> ops = allAudits.Where(static a => a.EntityType == "DocumentSeries").Select(static a => a.Operation).ToHashSet(StringComparer.Ordinal);
        Assert.Superset(new HashSet<string>(["Create", "Update", "AdvanceNextNumber", "SetDefault", "Retire", "Delete"], StringComparer.Ordinal), ops);
    }

    #endregion

    #region Group D — Never Continuity, Locked FY1 -> Open FY2, Floor Advance (DEC-P101C-03 A) & UQ-P93B3-03 Option 2

    [Fact]
    public async Task P101C_D01_NeverContinuity_SpansLockedFy1ToOpenFy2AndPrefixes_AndEnforcesNeverFloorOnAdvance()
    {
        using DsTestHarness harness = await DsTestHarness.CreateAsync();
        long fy1 = await harness.SeedFinancialYearAsync(CompanyIdA, "FY 2025-26", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31));
        long fy2 = await harness.SeedFinancialYearAsync(CompanyIdA, "FY 2026-27", new DateOnly(2026, 4, 1), new DateOnly(2027, 3, 31));

        DocumentSeriesMutationResult s1 = await harness.Service.CreateAsync(new CreateDocumentSeriesRequest(
            CompanyIdA, fy1, DocumentSeriesType.Sale, "INV25-", ResetPolicy: DocumentSeriesResetPolicy.Never, SetAsDefault: true));
        DocumentSeriesMutationResult s2 = await harness.Service.CreateAsync(new CreateDocumentSeriesRequest(
            CompanyIdA, fy2, DocumentSeriesType.Sale, "INV26-", ResetPolicy: DocumentSeriesResetPolicy.Never, SetAsDefault: true));
        // High PerFinancialYear series must NEVER pollute Never continuity
        await harness.Service.CreateAsync(new CreateDocumentSeriesRequest(
            CompanyIdA, fy1, DocumentSeriesType.Sale, "PFY-", InitialNextNumber: 5000L, ResetPolicy: DocumentSeriesResetPolicy.PerFinancialYear));

        // Allocate 1, 2, 3 in FY1
        await using (IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            Assert.Equal("INV25-0001", (await harness.Service.AllocateNextNumberAsync(uow, s1.Series.SeriesId)).FormattedNumber);
            Assert.Equal("INV25-0002", (await harness.Service.AllocateNextNumberAsync(uow, s1.Series.SeriesId)).FormattedNumber);
            Assert.Equal("INV25-0003", (await harness.Service.AllocateNextNumberAsync(uow, s1.Series.SeriesId)).FormattedNumber);
            await uow.CommitAsync();
        }

        // Lock FY1 -> FY1 allocation MUST fail FY_LOCKED, while FY2 Never allocation MUST read FY1 high-water (4) without mutating locked FY1!
        await harness.FinancialYearService.LockAsync(new LockFinancialYearRequest(CompanyIdA, fy1, "Close FY1", "op-1"));

        // DEC-P101C-03 Option A: Attempting to advance s2 (currently at 1) to 3 (< group floor 4) MUST fail DOC_SERIES_NEVER_BELOW_CONTINUOUS_FLOOR!
        BusinessRuleViolationException floorEx = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.AdvanceNextNumberAsync(new AdvanceDocumentSeriesNextNumberRequest(CompanyIdA, s2.Series.SeriesId, 3L)));
        Assert.Equal("DOC_SERIES_NEVER_BELOW_CONTINUOUS_FLOOR", floorEx.ErrorCode);

        await using (IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            await Assert.ThrowsAsync<FinancialYearLockedException>(() => harness.Service.AllocateNextNumberAsync(uow, s1.Series.SeriesId));
            AllocatedDocumentNumberRecord fy2Alloc = await harness.Service.AllocateNextDefaultNumberAsync(uow, fy2, DocumentSeriesType.Sale);
            Assert.Equal(4L, fy2Alloc.SequenceNumber);
            Assert.Equal("INV26-0004", fy2Alloc.FormattedNumber);
            await uow.CommitAsync();
        }

        // Locked FY1 series remained completely untouched (NextNumber=4, AllocatedCount=3)
        DocumentSeriesRecord? s1After = await harness.Service.GetByIdAsync(CompanyIdA, s1.Series.SeriesId);
        Assert.Equal(4L, s1After!.NextNumber);
        Assert.Equal(3L, s1After.AllocatedCount);
    }

    [Fact]
    public async Task P101C_D02_ApprovedUqP93b303Option2_PreservesManuallyAdvancedUnusedNeverReservationThroughRetire()
    {
        using DsTestHarness harness = await DsTestHarness.CreateAsync();
        long fy1 = await harness.SeedFinancialYearAsync(CompanyIdA, "FY 2025-26", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31));
        long fy2 = await harness.SeedFinancialYearAsync(CompanyIdA, "FY 2026-27", new DateOnly(2026, 4, 1), new DateOnly(2027, 3, 31));

        DocumentSeriesMutationResult seriesA = await harness.Service.CreateAsync(new CreateDocumentSeriesRequest(
            CompanyIdA, fy1, DocumentSeriesType.Sale, "SA-", InitialNextNumber: 1L, ResetPolicy: DocumentSeriesResetPolicy.Never, SetAsDefault: true));
        DocumentSeriesMutationResult seriesB = await harness.Service.CreateAsync(new CreateDocumentSeriesRequest(
            CompanyIdA, fy2, DocumentSeriesType.Sale, "SB-", InitialNextNumber: 1L, ResetPolicy: DocumentSeriesResetPolicy.Never, SetAsDefault: true));

        // Manually advance unused Never series B to 101
        await harness.Service.AdvanceNextNumberAsync(new AdvanceDocumentSeriesNextNumberRequest(
            CompanyIdA, seriesB.Series.SeriesId, 101L, "Reserve external range", "op-1"));

        DocumentSeriesUsageSummaryRecord summaryB = await harness.Service.GetUsageSummaryAsync(CompanyIdA, seriesB.Series.SeriesId);
        Assert.True(summaryB.HasNeverReservationAboveSiblings);
        Assert.False(summaryB.MeetsUnusedPhysicalDeletionGuards);

        // Both physical deletion and Never -> PerFinancialYear MUST fail with DOC_SERIES_NEVER_RESERVATION_RETIRE_REQUIRED
        Assert.Equal("DOC_SERIES_NEVER_RESERVATION_RETIRE_REQUIRED", (await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.DeleteIfUnusedAsync(new DeleteDocumentSeriesRequest(CompanyIdA, seriesB.Series.SeriesId)))).ErrorCode);
        Assert.Equal("DOC_SERIES_NEVER_RESERVATION_RETIRE_REQUIRED", (await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.UpdateMetadataAsync(new UpdateDocumentSeriesMetadataRequest(
                CompanyIdA, seriesB.Series.SeriesId, "SB-", 4, DocumentSeriesResetPolicy.PerFinancialYear)))).ErrorCode);

        // Retire B succeeds -> retired B keeps next_number=101 and anchors active A to allocate 101 (NOT 1)!
        await harness.Service.RetireAsync(new RetireDocumentSeriesRequest(CompanyIdA, seriesB.Series.SeriesId, "Retire reserved", "op-1"));
        Assert.Equal(101L, await harness.Service.GetNextContinuousSequenceAsync(CompanyIdA, DocumentSeriesType.Sale));

        await using (IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            AllocatedDocumentNumberRecord allocA = await harness.Service.AllocateNextNumberAsync(uow, seriesA.Series.SeriesId);
            Assert.Equal(101L, allocA.SequenceNumber);
            Assert.Equal("SA-0101", allocA.FormattedNumber);
            await uow.CommitAsync();
        }

        // Non-generalization boundary: unused Never series at next_number=1 (or <= sibling floor 102) deletes cleanly
        DocumentSeriesMutationResult belowFloor = await harness.Service.CreateAsync(new CreateDocumentSeriesRequest(
            CompanyIdA, fy2, DocumentSeriesType.Sale, "SL-", InitialNextNumber: 50L, ResetPolicy: DocumentSeriesResetPolicy.Never));
        DocumentSeriesDeleteResult delBelow = await harness.Service.DeleteIfUnusedAsync(
            new DeleteDocumentSeriesRequest(CompanyIdA, belowFloor.Series.SeriesId));
        Assert.True(delBelow.Deleted);
    }

    #endregion

    #region Group E — Fail-Closed Historical Usage & Collisions Across All 5 Issued-Document Tables

    [Theory]
    [InlineData(DocumentSeriesType.Sale, "SAL-")]
    [InlineData(DocumentSeriesType.Payment, "PAY-")]
    [InlineData(DocumentSeriesType.ContraTransfer, "TRF-")]
    [InlineData(DocumentSeriesType.StockAdjustment, "ADJ-")]
    [InlineData(DocumentSeriesType.ManualJournal, "JRN-")]
    public async Task P101C_E01_AllFiveIssuedDocumentTables_EnforceFailClosedHistoricalUsageAndCollisionGuards(
        DocumentSeriesType docType,
        string prefix)
    {
        using DsTestHarness harness = await DsTestHarness.CreateAsync();
        long fyId = await harness.SeedFinancialYearAsync(CompanyIdA, "FY 2025-26", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31));
        await harness.SeedMasterFixturesAsync(CompanyIdA);

        DocumentSeriesMutationResult series = await harness.Service.CreateAsync(new CreateDocumentSeriesRequest(
            CompanyIdA, fyId, docType, prefix, InitialNextNumber: 1L, PaddingLength: 4, ResetPolicy: DocumentSeriesResetPolicy.PerFinancialYear));

        // Seed existing issued document matching exact prefix + formatted number (for ManualJournal, seed non-ManualJournal source_type='OpeningBalance'!)
        await harness.InsertIssuedDocumentAsync(CompanyIdA, fyId, docType, $"{prefix}0001", "2025-06-01");

        // Usage summary detects historical usage + collision
        DocumentSeriesUsageSummaryRecord summary = await harness.Service.GetUsageSummaryAsync(CompanyIdA, series.Series.SeriesId);
        Assert.True(summary.HasHistoricalOrIndeterminateUsage);
        Assert.True(summary.HasEffectiveCandidateCollision);
        Assert.False(summary.MeetsUnusedPhysicalDeletionGuards);

        // Deletion & policy change fail closed with DOC_SERIES_HISTORICAL_USAGE_RETIRE_REQUIRED
        Assert.Equal("DOC_SERIES_HISTORICAL_USAGE_RETIRE_REQUIRED", (await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.DeleteIfUnusedAsync(new DeleteDocumentSeriesRequest(CompanyIdA, series.Series.SeriesId)))).ErrorCode);
        Assert.Equal("DOC_SERIES_HISTORICAL_USAGE_RETIRE_REQUIRED", (await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.UpdateMetadataAsync(new UpdateDocumentSeriesMetadataRequest(
                CompanyIdA, series.Series.SeriesId, prefix, 4, DocumentSeriesResetPolicy.Never)))).ErrorCode);

        // Allocation fails closed with DOC_SERIES_COLLISION leaving next_number=1 and allocated_count=0 untouched
        await using (IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            Assert.Equal("DOC_SERIES_COLLISION", (await Assert.ThrowsAsync<BusinessRuleViolationException>(
                () => harness.Service.AllocateNextNumberAsync(uow, series.Series.SeriesId))).ErrorCode);
            await uow.RollbackAsync();
        }

        DocumentSeriesRecord? untouched = await harness.Service.GetByIdAsync(CompanyIdA, series.Series.SeriesId);
        Assert.Equal(1L, untouched!.NextNumber);
        Assert.Equal(0L, untouched.AllocatedCount);
    }

    [Fact]
    public async Task P101C_E02_EmptyPrefixFailsClosedWhenAnyDocumentExistsInScope_AndCollisionScopeMatchesResetPolicy()
    {
        using DsTestHarness harness = await DsTestHarness.CreateAsync();
        long fy1 = await harness.SeedFinancialYearAsync(CompanyIdA, "FY 2025-26", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31));
        long fy2 = await harness.SeedFinancialYearAsync(CompanyIdA, "FY 2026-27", new DateOnly(2026, 4, 1), new DateOnly(2027, 3, 31));
        await harness.SeedMasterFixturesAsync(CompanyIdA);

        DocumentSeriesMutationResult emptySeries = await harness.Service.CreateAsync(new CreateDocumentSeriesRequest(
            CompanyIdA, fy1, DocumentSeriesType.Sale, "", InitialNextNumber: 1L, PaddingLength: 4, ResetPolicy: DocumentSeriesResetPolicy.PerFinancialYear));

        // Unrelated prefix voucher in FY1 still makes empty-prefix provenance indeterminate -> fail closed!
        await harness.InsertIssuedDocumentAsync(CompanyIdA, fy1, DocumentSeriesType.Sale, "UNRELATED-999", "2025-06-01");

        Assert.Equal("DOC_SERIES_HISTORICAL_USAGE_RETIRE_REQUIRED", (await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.DeleteIfUnusedAsync(new DeleteDocumentSeriesRequest(CompanyIdA, emptySeries.Series.SeriesId)))).ErrorCode);

        // Collision scope check: FY1 has "INV-0001"; FY2 PerFinancialYear series "INV-" MUST NOT collide with FY1!
        await harness.InsertIssuedDocumentAsync(CompanyIdA, fy1, DocumentSeriesType.Sale, "INV-0001", "2025-06-01");
        DocumentSeriesMutationResult fy2Pfy = await harness.Service.CreateAsync(new CreateDocumentSeriesRequest(
            CompanyIdA, fy2, DocumentSeriesType.Sale, "INV-", InitialNextNumber: 1L, PaddingLength: 4, ResetPolicy: DocumentSeriesResetPolicy.PerFinancialYear));

        await using (IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            AllocatedDocumentNumberRecord alloc = await harness.Service.AllocateNextNumberAsync(uow, fy2Pfy.Series.SeriesId);
            Assert.Equal("INV-0001", alloc.FormattedNumber);
            await uow.CommitAsync();
        }
    }

    #endregion

    #region Group F — Caller-Owned Transaction Allocation (DEC-P101C-01 A), Overflow & Concurrency

    [Fact]
    public async Task P101C_F01_AllocationNeverBeginsCommitsRollsBackOrDisposesCallerUnitOfWork_AndRollbackRestoresCounter()
    {
        using DsTestHarness harness = await DsTestHarness.CreateAsync();
        long fyId = await harness.SeedFinancialYearAsync(CompanyIdA, "FY 2025-26", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31));
        DocumentSeriesMutationResult s = await harness.Service.CreateAsync(new CreateDocumentSeriesRequest(
            CompanyIdA, fyId, DocumentSeriesType.Sale, "INV-", SetAsDefault: true));

        // 1. Caller rollback restores next_number and allocated_count atomically
        await using (IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            AllocatedDocumentNumberRecord alloc = await harness.Service.AllocateNextNumberAsync(uow, s.Series.SeriesId);
            Assert.Equal("INV-0001", alloc.FormattedNumber);
            await uow.RollbackAsync();
        }

        DocumentSeriesRecord? afterRollback = await harness.Service.GetByIdAsync(CompanyIdA, s.Series.SeriesId);
        Assert.Equal(1L, afterRollback!.NextNumber);
        Assert.Equal(0L, afterRollback.AllocatedCount);

        // 2. Spy IUnitOfWork proves service NEVER calls BeginImmediate, Commit, Rollback, or Dispose on caller's UoW
        IUnitOfWork spyUow = Substitute.For<IUnitOfWork>();
        spyUow.DatabaseKind.Returns(DatabaseKind.Company);
        spyUow.CompanyId.Returns(CompanyIdA);
        spyUow.HasActiveTransaction.Returns(true);

        IFinancialYearService mockFySvc = Substitute.For<IFinancialYearService>();
        mockFySvc.EnsureOpenAsync(spyUow, fyId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new FinancialYearRecord
            {
                FinancialYearId = fyId,
                Label = "FY 2025-26",
                StartDate = new DateOnly(2025, 4, 1),
                EndDate = new DateOnly(2026, 3, 31),
                Status = FinancialYearStatus.Open,
                CreatedAtUtc = FixedUtcTime,
                UpdatedAtUtc = FixedUtcTime
            }));

        IDocumentSeriesRepository mockRepo = Substitute.For<IDocumentSeriesRepository>();
        mockRepo.GetByIdAsync(spyUow, s.Series.SeriesId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<DocumentSeriesRecord?>(s.Series));
        mockRepo.HasIssuedDocumentCollisionAsync(spyUow, DocumentSeriesType.Sale, fyId, DocumentSeriesResetPolicy.PerFinancialYear, "INV-0001", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(false));
        mockRepo.AllocateNextNumberAsync(spyUow, s.Series.SeriesId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<AllocatedDocumentNumberRecord?>(new AllocatedDocumentNumberRecord(s.Series.SeriesId, 1L, "INV-0001")));

        DocumentSeriesService spyService = new(
            Substitute.For<IUnitOfWorkFactory>(),
            mockRepo,
            mockFySvc,
            Substitute.For<IAuditLogRepository>(),
            harness.TimeProvider,
            harness.Logger);

        AllocatedDocumentNumberRecord spyResult = await spyService.AllocateNextNumberAsync(spyUow, s.Series.SeriesId);
        Assert.Equal("INV-0001", spyResult.FormattedNumber);
        await spyUow.DidNotReceiveWithAnyArgs().BeginImmediateAsync(default);
        await spyUow.DidNotReceiveWithAnyArgs().CommitAsync(default);
        await spyUow.DidNotReceiveWithAnyArgs().RollbackAsync(default);
        await spyUow.DidNotReceive().DisposeAsync();

        // Missing default series throws DOC_SERIES_DEFAULT_NOT_FOUND
        await using (IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            BusinessRuleViolationException noDef = await Assert.ThrowsAsync<BusinessRuleViolationException>(
                () => harness.Service.AllocateNextDefaultNumberAsync(uow, fyId, DocumentSeriesType.Expense));
            Assert.Equal("DOC_SERIES_DEFAULT_NOT_FOUND", noDef.ErrorCode);
            await uow.RollbackAsync();
        }
    }

    [Fact]
    public async Task P101C_F02_OverflowAtInt64MaxValue_FailsClosedLeavingRowsUntouched()
    {
        using DsTestHarness harness = await DsTestHarness.CreateAsync();
        long fyId = await harness.SeedFinancialYearAsync(CompanyIdA, "FY 2025-26", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31));

        DocumentSeriesMutationResult nearMax = await harness.Service.CreateAsync(new CreateDocumentSeriesRequest(
            CompanyIdA, fyId, DocumentSeriesType.Receipt, "RM-", InitialNextNumber: long.MaxValue - 1L, ResetPolicy: DocumentSeriesResetPolicy.PerFinancialYear));

        // long.MaxValue - 1 allocates cleanly, advancing next_number to long.MaxValue
        await using (IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            AllocatedDocumentNumberRecord maxSafe = await harness.Service.AllocateNextNumberAsync(uow, nearMax.Series.SeriesId);
            Assert.Equal(long.MaxValue - 1L, maxSafe.SequenceNumber);
            await uow.CommitAsync();
        }

        // Next allocation at long.MaxValue MUST fail closed with DOC_SERIES_OVERFLOW leaving counter untouched
        await using (IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            BusinessRuleViolationException overflowEx = await Assert.ThrowsAsync<BusinessRuleViolationException>(
                () => harness.Service.AllocateNextNumberAsync(uow, nearMax.Series.SeriesId));
            Assert.Equal("DOC_SERIES_OVERFLOW", overflowEx.ErrorCode);
            await uow.RollbackAsync();
        }

        DocumentSeriesRecord? afterOverflow = await harness.Service.GetByIdAsync(CompanyIdA, nearMax.Series.SeriesId);
        Assert.Equal(long.MaxValue, afterOverflow!.NextNumber);
        Assert.Equal(1L, afterOverflow.AllocatedCount);
    }

    [Fact]
    public async Task P101C_F03_ConcurrentMultiWorkerAllocations_ProduceStrictlyUniqueContiguousNumbers()
    {
        using DsTestHarness harness = await DsTestHarness.CreateAsync();
        long fy1 = await harness.SeedFinancialYearAsync(CompanyIdA, "FY 2025-26", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31));
        long fy2 = await harness.SeedFinancialYearAsync(CompanyIdA, "FY 2026-27", new DateOnly(2026, 4, 1), new DateOnly(2027, 3, 31));

        DocumentSeriesMutationResult neverA = await harness.Service.CreateAsync(new CreateDocumentSeriesRequest(
            CompanyIdA, fy1, DocumentSeriesType.Sale, "CA-", ResetPolicy: DocumentSeriesResetPolicy.Never, SetAsDefault: true));
        DocumentSeriesMutationResult neverB = await harness.Service.CreateAsync(new CreateDocumentSeriesRequest(
            CompanyIdA, fy2, DocumentSeriesType.Sale, "CB-", ResetPolicy: DocumentSeriesResetPolicy.Never, SetAsDefault: true));
        DocumentSeriesMutationResult pfy = await harness.Service.CreateAsync(new CreateDocumentSeriesRequest(
            CompanyIdA, fy1, DocumentSeriesType.Purchase, "PUR-", ResetPolicy: DocumentSeriesResetPolicy.PerFinancialYear, SetAsDefault: true));

        const int workers = 16;

        // 16 concurrent multi-series Never allocations
        Task<AllocatedDocumentNumberRecord>[] neverTasks = Enumerable.Range(0, workers)
            .Select(i => Task.Run(async () =>
            {
                long targetId = i % 2 == 0 ? neverA.Series.SeriesId : neverB.Series.SeriesId;
                await using IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA);
                await uow.BeginImmediateAsync();
                AllocatedDocumentNumberRecord alloc = await harness.Service.AllocateNextNumberAsync(uow, targetId);
                await uow.CommitAsync();
                return alloc;
            }))
            .ToArray();

        AllocatedDocumentNumberRecord[] neverResults = await Task.WhenAll(neverTasks);
        Assert.Equal(Enumerable.Range(1, workers).Select(static n => (long)n), neverResults.Select(static r => r.SequenceNumber).OrderBy(static n => n));
        Assert.Equal(workers, neverResults.Select(static r => r.FormattedNumber).Distinct(StringComparer.Ordinal).Count());

        // 16 concurrent PerFinancialYear allocations
        Task<AllocatedDocumentNumberRecord>[] pfyTasks = Enumerable.Range(0, workers)
            .Select(_ => Task.Run(async () =>
            {
                await using IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA);
                await uow.BeginImmediateAsync();
                AllocatedDocumentNumberRecord alloc = await harness.Service.AllocateNextDefaultNumberAsync(uow, fy1, DocumentSeriesType.Purchase);
                await uow.CommitAsync();
                return alloc;
            }))
            .ToArray();

        AllocatedDocumentNumberRecord[] pfyResults = await Task.WhenAll(pfyTasks);
        Assert.Equal(Enumerable.Range(1, workers).Select(static n => (long)n), pfyResults.Select(static r => r.SequenceNumber).OrderBy(static n => n));
        Assert.Equal(workers + 1L, (await harness.Service.GetByIdAsync(CompanyIdA, pfy.Series.SeriesId))!.NextNumber);
    }

    #endregion

    #region Group G — Locked Financial Year Enforcement, Audit Atomicity, CommitUncertain & Sanitization

    [Fact]
    public async Task P101C_G01_LockedFinancialYear_BlocksAllSixAdminMutationsAndBothAllocationsWithZeroWrites()
    {
        using DsTestHarness harness = await DsTestHarness.CreateAsync();
        long fyId = await harness.SeedFinancialYearAsync(CompanyIdA, "FY 2025-26", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31));

        DocumentSeriesMutationResult s1 = await harness.Service.CreateAsync(new CreateDocumentSeriesRequest(
            CompanyIdA, fyId, DocumentSeriesType.Sale, "INV-", SetAsDefault: true));
        DocumentSeriesMutationResult s2 = await harness.Service.CreateAsync(new CreateDocumentSeriesRequest(
            CompanyIdA, fyId, DocumentSeriesType.Sale, "ALT-", SetAsDefault: false));

        await harness.FinancialYearService.LockAsync(new LockFinancialYearRequest(CompanyIdA, fyId, "Annual close", "op-1"));
        int auditsBefore = (await harness.AuditRepository.ListRecentAsync(CompanyIdA, 100)).Count;

        // All 6 admin lifecycle mutations rejected with FinancialYearLockedException
        Assert.Equal(fyId, (await Assert.ThrowsAsync<FinancialYearLockedException>(
            () => harness.Service.CreateAsync(new CreateDocumentSeriesRequest(CompanyIdA, fyId, DocumentSeriesType.Sale, "NEW-")))).FinancialYearId);
        Assert.Equal(fyId, (await Assert.ThrowsAsync<FinancialYearLockedException>(
            () => harness.Service.UpdateMetadataAsync(new UpdateDocumentSeriesMetadataRequest(CompanyIdA, s1.Series.SeriesId, "INV2-", 4, DocumentSeriesResetPolicy.PerFinancialYear)))).FinancialYearId);
        Assert.Equal(fyId, (await Assert.ThrowsAsync<FinancialYearLockedException>(
            () => harness.Service.AdvanceNextNumberAsync(new AdvanceDocumentSeriesNextNumberRequest(CompanyIdA, s1.Series.SeriesId, 10L)))).FinancialYearId);
        Assert.Equal(fyId, (await Assert.ThrowsAsync<FinancialYearLockedException>(
            () => harness.Service.SetDefaultAsync(new SetDefaultDocumentSeriesRequest(CompanyIdA, s2.Series.SeriesId)))).FinancialYearId);
        Assert.Equal(fyId, (await Assert.ThrowsAsync<FinancialYearLockedException>(
            () => harness.Service.RetireAsync(new RetireDocumentSeriesRequest(CompanyIdA, s2.Series.SeriesId)))).FinancialYearId);
        Assert.Equal(fyId, (await Assert.ThrowsAsync<FinancialYearLockedException>(
            () => harness.Service.DeleteIfUnusedAsync(new DeleteDocumentSeriesRequest(CompanyIdA, s2.Series.SeriesId)))).FinancialYearId);

        // Both allocation methods rejected with FinancialYearLockedException
        await using (IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            Assert.Equal(fyId, (await Assert.ThrowsAsync<FinancialYearLockedException>(
                () => harness.Service.AllocateNextNumberAsync(uow, s1.Series.SeriesId))).FinancialYearId);
            Assert.Equal(fyId, (await Assert.ThrowsAsync<FinancialYearLockedException>(
                () => harness.Service.AllocateNextDefaultNumberAsync(uow, fyId, DocumentSeriesType.Sale))).FinancialYearId);
            await uow.RollbackAsync();
        }

        // Zero DB mutations and zero new audit rows
        Assert.Equal(auditsBefore, (await harness.AuditRepository.ListRecentAsync(CompanyIdA, 100)).Count);
        Assert.Equal(1L, (await harness.Service.GetByIdAsync(CompanyIdA, s1.Series.SeriesId))!.NextNumber);
        Assert.True((await harness.Service.GetByIdAsync(CompanyIdA, s2.Series.SeriesId))!.IsActive);
    }

    [Fact]
    public async Task P101C_G02_AuditAppendFailure_RollsBackAdminMutationAtomically()
    {
        using DsTestHarness harness = await DsTestHarness.CreateAsync();
        long fyId = await harness.SeedFinancialYearAsync(CompanyIdA, "FY 2025-26", new DateOnly(2025, 4, 1), new DateOnly(2026, 3, 31));

        IAuditLogRepository failingAudit = Substitute.For<IAuditLogRepository>();
        failingAudit.AppendAsync(Arg.Any<IUnitOfWork>(), Arg.Any<AuditLogRecord>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new PersistenceException("SECRET_AUDIT_SQL_FAIL", DatabaseKind.Company, "AuditLog.Append", 19, 19));

        DocumentSeriesService faultyService = new(
            harness.UnitOfWorkFactory,
            harness.SeriesRepository,
            harness.FinancialYearService,
            failingAudit,
            harness.TimeProvider,
            harness.Logger);

        PersistenceException ex = await Assert.ThrowsAsync<PersistenceException>(
            () => faultyService.CreateAsync(new CreateDocumentSeriesRequest(CompanyIdA, fyId, DocumentSeriesType.Sale, "ROLL-")));

        Assert.DoesNotContain("SECRET_AUDIT_SQL_FAIL", ex.Message, StringComparison.Ordinal);
        Assert.Null(ex.InnerException);
        Assert.Empty(await harness.Service.ListByFinancialYearAsync(CompanyIdA, fyId, includeRetired: true));
    }

    [Fact]
    public async Task P101C_G03_CommitUncertain_AndPostCommitDisposalLockFailures_AndZeroSecretLeakage()
    {
        const string sentinelReason = "SENSITIVE_DS_REASON_999";
        const string sentinelSecret = @"C:\PrivateWorkspace\company.db RAW_SQL_TOKEN";

        // 1. CommitUncertain -> DOC_SERIES_TRANSACTION_OUTCOME_UNKNOWN, 0 rollbacks, 0 retries, 1 DisposeAsync
        {
            IUnitOfWorkFactory mockFactory = Substitute.For<IUnitOfWorkFactory>();
            FakeFaultyUnitOfWork uow = new(
                CompanyIdA,
                onCommitAsync: u =>
                {
                    u.SetOutcome(UnitOfWorkTransactionOutcome.CommitUncertain, hasActiveTransaction: false);
                    throw new PersistenceException("RAW_" + sentinelSecret, DatabaseKind.Company, "Commit", 10, 10);
                });
            mockFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IUnitOfWork>(uow));

            CapturingLogger<DocumentSeriesService> logger = new();
            DocumentSeriesService service = CreateMockedServiceForCreate(mockFactory, uow, logger);

            ApplicationServiceException ex = await Assert.ThrowsAsync<ApplicationServiceException>(
                () => service.CreateAsync(new CreateDocumentSeriesRequest(
                    CompanyIdA, 1L, DocumentSeriesType.Sale, "UNC-", Reason: sentinelReason, OperatorId: "op-secret")));

            Assert.Equal("DOC_SERIES_TRANSACTION_OUTCOME_UNKNOWN", ex.ErrorCode);
            Assert.Null(ex.InnerException);
            Assert.Empty(ex.Data);
            Assert.Equal(1, uow.CommitCallCount);
            Assert.Equal(0, uow.RollbackCallCount);
            Assert.Equal(1, uow.DisposeCallCount);
            Assert.DoesNotContain(sentinelSecret, ex.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(sentinelReason, ex.ToString(), StringComparison.Ordinal);
            Assert.All(logger.Entries, static e =>
            {
                Assert.Null(e.Exception);
                Assert.DoesNotContain(sentinelSecret, e.FormattedMessage, StringComparison.Ordinal);
                Assert.DoesNotContain(sentinelReason, e.FormattedMessage, StringComparison.Ordinal);
                Assert.DoesNotContain("op-secret", e.FormattedMessage, StringComparison.Ordinal);
            });
        }

        // 2. Post-commit DisposeAsync OperationCanceledException -> DOC_SERIES_COMMITTED_DISPOSAL_FAILED (not canceled!)
        {
            IUnitOfWorkFactory mockFactory = Substitute.For<IUnitOfWorkFactory>();
            FakeFaultyUnitOfWork uow = new(
                CompanyIdA,
                onDisposeAsync: _ => throw new OperationCanceledException("POST_COMMIT_CANCEL"));
            mockFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IUnitOfWork>(uow));

            CapturingLogger<DocumentSeriesService> logger = new();
            DocumentSeriesService service = CreateMockedServiceForCreate(mockFactory, uow, logger);

            ApplicationServiceException ex = await Assert.ThrowsAsync<ApplicationServiceException>(
                () => service.CreateAsync(new CreateDocumentSeriesRequest(CompanyIdA, 1L, DocumentSeriesType.Sale, "DIS-")));
            Assert.Equal("DOC_SERIES_COMMITTED_DISPOSAL_FAILED", ex.ErrorCode);
            Assert.Equal(0, uow.RollbackCallCount);
            Assert.Equal(1, uow.DisposeCallCount);
            Assert.All(logger.Entries, static e => Assert.Null(e.Exception));
        }

        // 3. Post-commit WorkspaceLockUnavailableException -> DOC_SERIES_COMMITTED_WORKSPACE_LOCK_RELEASE_FAILED
        {
            IUnitOfWorkFactory mockFactory = Substitute.For<IUnitOfWorkFactory>();
            FakeFaultyUnitOfWork uow = new(
                CompanyIdA,
                onDisposeAsync: _ => throw new WorkspaceLockUnavailableException("LOCK_" + sentinelSecret));
            mockFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IUnitOfWork>(uow));

            CapturingLogger<DocumentSeriesService> logger = new();
            DocumentSeriesService service = CreateMockedServiceForCreate(mockFactory, uow, logger);

            ApplicationServiceException ex = await Assert.ThrowsAsync<ApplicationServiceException>(
                () => service.CreateAsync(new CreateDocumentSeriesRequest(CompanyIdA, 1L, DocumentSeriesType.Sale, "LCK-")));
            Assert.Equal("DOC_SERIES_COMMITTED_WORKSPACE_LOCK_RELEASE_FAILED", ex.ErrorCode);
            Assert.DoesNotContain(sentinelSecret, ex.ToString(), StringComparison.Ordinal);
            Assert.All(logger.Entries, static e =>
            {
                Assert.Null(e.Exception);
                Assert.DoesNotContain(sentinelSecret, e.FormattedMessage, StringComparison.Ordinal);
            });
        }
    }

    private static DocumentSeriesService CreateMockedServiceForCreate(
        IUnitOfWorkFactory mockFactory,
        FakeFaultyUnitOfWork uow,
        CapturingLogger<DocumentSeriesService> logger)
    {
        IFinancialYearService mockFy = Substitute.For<IFinancialYearService>();
        mockFy.EnsureOpenAsync(uow, 1L, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new FinancialYearRecord
            {
                FinancialYearId = 1L,
                Label = "FY 2025-26",
                StartDate = new DateOnly(2025, 4, 1),
                EndDate = new DateOnly(2026, 3, 31),
                Status = FinancialYearStatus.Open,
                CreatedAtUtc = FixedUtcTime,
                UpdatedAtUtc = FixedUtcTime
            }));

        IDocumentSeriesRepository mockRepo = Substitute.For<IDocumentSeriesRepository>();
        mockRepo.ListByFinancialYearAsync(uow, 1L, DocumentSeriesType.Sale, true, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<DocumentSeriesRecord>>([]));
        mockRepo.CreateAsync(uow, Arg.Any<DocumentSeriesRecord>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(1L));

        IAuditLogRepository mockAudit = Substitute.For<IAuditLogRepository>();
        mockAudit.AppendAsync(uow, Arg.Any<AuditLogRecord>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(10L));

        return new DocumentSeriesService(
            mockFactory,
            mockRepo,
            mockFy,
            mockAudit,
            new MutableFakeTimeProvider(FixedUtcTime),
            logger);
    }

    #endregion

    #region Test Doubles & Real-SQLite Harness

    private sealed class DsTestHarness : IDisposable
    {
        private readonly string _root;

        private DsTestHarness(
            string root,
            SqliteConnectionFactory connectionFactory,
            SqliteUnitOfWorkFactory unitOfWorkFactory,
            DocumentSeriesRepository seriesRepository,
            FinancialYearService financialYearService,
            AuditLogRepository auditRepository,
            MutableFakeTimeProvider timeProvider,
            CapturingLogger<DocumentSeriesService> logger,
            DocumentSeriesService service)
        {
            _root = root;
            ConnectionFactory = connectionFactory;
            UnitOfWorkFactory = unitOfWorkFactory;
            SeriesRepository = seriesRepository;
            FinancialYearService = financialYearService;
            AuditRepository = auditRepository;
            TimeProvider = timeProvider;
            Logger = logger;
            Service = service;
        }

        public SqliteConnectionFactory ConnectionFactory { get; }

        public SqliteUnitOfWorkFactory UnitOfWorkFactory { get; }

        public DocumentSeriesRepository SeriesRepository { get; }

        public FinancialYearService FinancialYearService { get; }

        public AuditLogRepository AuditRepository { get; }

        public MutableFakeTimeProvider TimeProvider { get; }

        public CapturingLogger<DocumentSeriesService> Logger { get; }

        public DocumentSeriesService Service { get; }

        public static async Task<DsTestHarness> CreateAsync(bool migrateCompanyB = false)
        {
            string root = Path.Combine(Path.GetTempPath(), $"ld_p101c_{Guid.NewGuid():N}");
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
            DocumentSeriesRepository seriesRepo = new(uowFactory);
            AuditLogRepository auditRepo = new(uowFactory);
            MutableFakeTimeProvider timeProvider = new(FixedUtcTime);

            FinancialYearService fyService = new(
                uowFactory,
                fyRepo,
                auditRepo,
                new FailClosedFinancialYearPrivilegePolicy(),
                timeProvider,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<FinancialYearService>.Instance);

            CapturingLogger<DocumentSeriesService> logger = new();
            DocumentSeriesService dsService = new(
                uowFactory,
                seriesRepo,
                fyService,
                auditRepo,
                timeProvider,
                logger);

            return new DsTestHarness(root, connectionFactory, uowFactory, seriesRepo, fyService, auditRepo, timeProvider, logger, dsService);
        }

        public async Task<long> SeedFinancialYearAsync(string companyId, string label, DateOnly start, DateOnly end)
        {
            FinancialYearMutationResult created = await FinancialYearService.CreateAsync(
                new CreateFinancialYearRequest(companyId, label, start, end));
            return created.FinancialYear.FinancialYearId;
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
                """);
        }

        public async Task InsertIssuedDocumentAsync(
            string companyId,
            long fyId,
            DocumentSeriesType docType,
            string formattedNumber,
            string dateIso)
        {
            await using SqliteConnection conn = await ConnectionFactory.OpenCompanyConnectionAsync(companyId);
            string sql = docType switch
            {
                DocumentSeriesType.Sale or DocumentSeriesType.Purchase or DocumentSeriesType.SalesReturn
                    or DocumentSeriesType.PurchaseReturn or DocumentSeriesType.Expense => $"""
                    INSERT INTO vouchers
                        (financial_year_id, voucher_type, voucher_number, voucher_date, party_id,
                         subtotal_money_scaled, taxable_total_money_scaled, grand_total_money_scaled,
                         net_party_amount_money_scaled, cached_balance_money_scaled, status, created_at, updated_at)
                    VALUES
                        ({fyId}, '{docType}', '{formattedNumber}', '{dateIso}', 1,
                         10000, 10000, 10000, 10000, 10000, 'Draft', '{dateIso}T00:00:00Z', '{dateIso}T00:00:00Z');
                    """,

                DocumentSeriesType.Receipt or DocumentSeriesType.Payment => $"""
                    INSERT INTO payments
                        (financial_year_id, payment_type, payment_number, payment_date, party_id, account_id, payment_mode,
                         amount_money_scaled, status, created_at, updated_at)
                    VALUES
                        ({fyId}, '{docType}', '{formattedNumber}', '{dateIso}', 1, 1, 'Cash',
                         10000, 'Draft', '{dateIso}T00:00:00Z', '{dateIso}T00:00:00Z');
                    """,

                DocumentSeriesType.ContraTransfer => $"""
                    INSERT INTO bank_transfers
                        (financial_year_id, transfer_number, transfer_date, from_account_id, to_account_id,
                         amount_money_scaled, status, created_at, updated_at)
                    VALUES
                        ({fyId}, '{formattedNumber}', '{dateIso}', 1, 2,
                         10000, 'Draft', '{dateIso}T00:00:00Z', '{dateIso}T00:00:00Z');
                    """,

                DocumentSeriesType.StockAdjustment => $"""
                    INSERT INTO stock_adjustments
                        (financial_year_id, adjustment_number, adjustment_date, reason, status, created_at, updated_at)
                    VALUES
                        ({fyId}, '{formattedNumber}', '{dateIso}', 'Audit test', 'Draft', '{dateIso}T00:00:00Z', '{dateIso}T00:00:00Z');
                    """,

                // Non-ManualJournal source_type proves ManualJournal checks ALL journal_entries rows regardless of source_type!
                DocumentSeriesType.ManualJournal => $"""
                    INSERT INTO journal_entries
                        (entry_number, financial_year_id, entry_date, source_type, source_id, posting_action, posting_key, status, created_at)
                    VALUES
                        ('{formattedNumber}', {fyId}, '{dateIso}', 'OpeningBalance', 1, 'Post', 'PK-{Guid.NewGuid():N}', 'Draft', '{dateIso}T00:00:00Z');
                    """,

                _ => throw new ArgumentOutOfRangeException(nameof(docType), docType, null)
            };

            await ExecuteNonQueryAsync(conn, sql);
        }

        private static async Task ExecuteNonQueryAsync(SqliteConnection conn, string sql)
        {
            await using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync();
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
            onCommitAsync?.Invoke(this);
            HasActiveTransaction = false;
            IsCompleted = true;
            LastTransactionOutcome = UnitOfWorkTransactionOutcome.Committed;
            return Task.CompletedTask;
        }

        public Task RollbackAsync(CancellationToken cancellationToken = default)
        {
            RollbackCallCount++;
            onRollbackAsync?.Invoke(this);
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
