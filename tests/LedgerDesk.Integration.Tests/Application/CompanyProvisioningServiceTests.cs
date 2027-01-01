using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Application.Abstractions.Services;
using LedgerDesk.Application.Services;
using LedgerDesk.DataAccess.Repositories;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Persistence.Backup;
using LedgerDesk.Persistence.Configuration;
using LedgerDesk.Persistence.Connections;
using LedgerDesk.Persistence.Execution;
using LedgerDesk.Persistence.Concurrency;
using LedgerDesk.Persistence.Migrations;
using LedgerDesk.Persistence.Transactions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LedgerDesk.Integration.Tests.Application;

/// <summary>
/// Comprehensive deterministic unit and real-SQLite integration suite for
/// <see cref="CompanyProvisioningService"/>, <see cref="CompanyIdValidator"/>,
/// <see cref="SystemChartOfAccountsManifest"/>, <see cref="SystemChartOfAccountsSeeder"/>,
/// <see cref="CompanyRegistryRepository"/>, and <see cref="CompanyProvisioningRegistryStore"/>
/// covering all locked <c>DEC-P101D-01</c> through <c>DEC-P101D-07</c> (Rev 4) and Phase 10 Rev 11–14 obligations.
/// </summary>
public sealed class CompanyProvisioningServiceTests
{
    private static readonly DateTimeOffset BaseSeedUtc = new(2026, 4, 1, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ProvisionCompanyAsync_FreshWorkspace_BootstrapsRegistryV2_Seeds40AccountsFy10SeriesAudit_AndReusesRegistryForSecondCompany()
    {
        using ProvisioningTestHarness harness = new(BaseSeedUtc);
        Assert.False(File.Exists(harness.Options.RegistryDatabasePath));

        string companyId1 = CompanyIdValidator.CreateNewCompanyId();
        ProvisionCompanyRequest request1 = CreateValidRequest(
            companyId1,
            companyName: "  Acme Ledger Traders Pvt Ltd  ",
            gstin: "27abcde1234f1z5",
            pan: "abcde1234f",
            tan: "muma12345b",
            stateCode: "27",
            countryCode: "in",
            currencyCode: "inr");

        ProvisionCompanyResult result1 = await harness.Service.ProvisionCompanyAsync(request1);

        Assert.False(result1.ResumedFromIncompleteProvisioning);
        Assert.Equal(40, result1.SeededAccountCount);
        Assert.Equal(10, result1.SeededDocumentSeriesCount);
        Assert.True(result1.InitialFinancialYearId > 0);
        Assert.Equal(companyId1, result1.RegistryEntry.CompanyId);
        Assert.Equal("Acme Ledger Traders Pvt Ltd", result1.RegistryEntry.CompanyName);
        Assert.Equal($"Companies/{companyId1}/company.db", result1.RegistryEntry.DatabasePath);
        Assert.Equal(CompanyProvisioningState.Ready, result1.RegistryEntry.ProvisioningState);
        Assert.True(result1.RegistryEntry.IsActive);
        Assert.Null(result1.RegistryEntry.LastOpenedAtUtc);

        // Verify Registry schema bootstrapped to v2.
        SchemaMigrationStatus regStatus = await harness.MigrationRunner.InspectRegistrySchemaAsync();
        Assert.Equal(2, regStatus.CurrentVersion);

        // Verify company_profile singleton (normalized uppercase ASCII identifiers persisted).
        CompanyProfileRecord? profile = await harness.CompanyProfileRepository.GetAsync(companyId1);
        Assert.NotNull(profile);
        Assert.Equal(1L, profile!.ProfileId);
        Assert.Equal("Acme Ledger Traders Pvt Ltd", profile.CompanyName);
        Assert.Equal("27ABCDE1234F1Z5", profile.Gstin);
        Assert.Equal("ABCDE1234F", profile.Pan);
        Assert.Equal("MUMA12345B", profile.Tan);
        Assert.Equal("27", profile.StateCode);
        Assert.Equal("IN", profile.CountryCode);
        Assert.Equal("INR", profile.DefaultCurrencyCode);

        // Verify exact 40-account hierarchical COA-IN-V1 (DEC-P101D-01 Option A).
        IReadOnlyList<AccountRecord> accounts = await harness.AccountRepository.ListAllAsync(companyId1, includeInactive: true);
        Assert.Equal(40, accounts.Count);
        Assert.Equal(5, SystemChartOfAccountsManifest.NonPostableHeaderAccountCodes.Count);

        List<AccountRecord> headers = accounts.Where(SystemChartOfAccountsManifest.IsNonPostableHeader).ToList();
        List<AccountRecord> leaves = accounts.Where(static a => !SystemChartOfAccountsManifest.IsNonPostableHeader(a)).ToList();
        Assert.Equal(5, headers.Count);
        Assert.Equal(35, leaves.Count);

        foreach (AccountRecord header in headers)
        {
            Assert.Null(header.ParentAccountId);
            Assert.Equal(SystemChartOfAccountsManifest.ClassHeaderSubType, header.AccountSubType);
            Assert.True(header.IsSystem);
            Assert.True(header.IsActive);
        }

        Dictionary<long, AccountRecord> byId = accounts.ToDictionary(static a => a.AccountId);
        foreach (AccountRecord leaf in leaves)
        {
            Assert.NotNull(leaf.ParentAccountId);
            Assert.True(byId.ContainsKey(leaf.ParentAccountId!.Value));
            Assert.True(leaf.IsSystem);
            Assert.True(leaf.IsActive);
            Assert.DoesNotContain("Cheque", leaf.AccountName, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Cheque", leaf.AccountSubType ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        // Verify 1 open default financial year.
        IReadOnlyList<FinancialYearRecord> fys = await harness.FinancialYearRepository.ListAllAsync(companyId1);
        FinancialYearRecord fy = Assert.Single(fys);
        Assert.Equal(result1.InitialFinancialYearId, fy.FinancialYearId);
        Assert.Equal("FY 2026-27", fy.Label);
        Assert.Equal(new DateOnly(2026, 4, 1), fy.StartDate);
        Assert.Equal(new DateOnly(2027, 3, 31), fy.EndDate);
        Assert.Equal(FinancialYearStatus.Open, fy.Status);
        Assert.True(fy.IsDefault);
        Assert.Null(fy.LockDate);

        // Verify exact 10 compiled technical default document series (DEC-P101D-02 Option A).
        IReadOnlyList<DocumentSeriesRecord> series = await harness.DocumentSeriesRepository.ListByFinancialYearAsync(
            companyId1,
            fy.FinancialYearId,
            includeRetired: true);
        Assert.Equal(10, series.Count);
        Assert.Equal(
            SystemChartOfAccountsManifest.DefaultDocumentSeries.Select(static s => (s.DocumentType, s.Prefix)).OrderBy(static x => x.DocumentType),
            series.Select(static s => (s.DocumentType, s.Prefix)).OrderBy(static x => x.DocumentType));
        foreach (DocumentSeriesRecord s in series)
        {
            Assert.Equal(1L, s.NextNumber);
            Assert.Equal(4, s.PaddingLength);
            Assert.Equal(DocumentSeriesResetPolicy.PerFinancialYear, s.ResetPolicy);
            Assert.True(s.IsDefault);
            Assert.True(s.IsActive);
            Assert.Equal(0L, s.AllocatedCount);
            Assert.Equal(fy.CreatedAtUtc, s.CreatedAtUtc);
            Assert.Equal(fy.UpdatedAtUtc, s.UpdatedAtUtc);
        }

        // Verify 1 non-PII ProvisionSeeded audit log row (DEC-P101D-03 & DEC-P101D-04 Option A).
        IReadOnlyList<AuditLogRecord> audits = await harness.AuditLogRepository.GetByEntityAsync(companyId1, "CompanyProvisioning", companyId1);
        AuditLogRecord seedAudit = Assert.Single(audits);
        Assert.Equal("ProvisionSeeded", seedAudit.Operation);
        Assert.Null(seedAudit.PreviousStateJson);
        Assert.NotNull(seedAudit.NewStateJson);
        Assert.Equal("owner-local", seedAudit.OperatorId);
        Assert.Equal("InitialCompanyProvisioning", seedAudit.Reason);

        using (JsonDocument auditDoc = JsonDocument.Parse(seedAudit.NewStateJson!))
        {
            JsonElement root = auditDoc.RootElement;
            Assert.Equal("SelfAttested", root.GetProperty("actorIdentitySource").GetString());
            Assert.False(root.GetProperty("authenticationVerified").GetBoolean());
            Assert.Equal(SystemChartOfAccountsManifest.ManifestVersion, root.GetProperty("systemCoaManifestVersion").GetString());
            Assert.Equal(SystemChartOfAccountsManifest.DefaultDocumentSeriesManifestVersion, root.GetProperty("defaultDocumentSeriesManifestVersion").GetString());
            Assert.Equal(40, root.GetProperty("systemAccountCount").GetInt32());
            Assert.Equal(10, root.GetProperty("defaultDocumentSeriesCount").GetInt32());
            Assert.Equal(2, root.GetProperty("companySchemaVersion").GetInt32());
            Assert.Equal(1, root.GetProperty("manifestFormatVersion").GetInt32());
        }

        // Zero PII leakage in audit payload or logs.
        Assert.DoesNotContain("27ABCDE1234F1Z5", seedAudit.NewStateJson!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ABCDE1234F", seedAudit.NewStateJson!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("MUMA12345B", seedAudit.NewStateJson!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Acme Ledger Traders", seedAudit.NewStateJson!, StringComparison.OrdinalIgnoreCase);
        foreach (string log in harness.LoggerFactory.Entries)
        {
            Assert.DoesNotContain("27ABCDE1234F1Z5", log, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ABCDE1234F", log, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("MUMA12345B", log, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Acme Ledger Traders", log, StringComparison.OrdinalIgnoreCase);
        }

        // Verify zero tax_rates, zero withholding_tax_rules (TAX-GATE-01 OPEN), and all 24 Category 3 tables empty.
        await using (SqliteConnection compRo = await harness.ConnectionFactory.OpenCompanyReadOnlyConnectionAsync(companyId1))
        {
            Assert.Equal(0L, await ExecuteScalarInt64Async(compRo, "SELECT COUNT(1) FROM tax_rates;"));
            Assert.Equal(0L, await ExecuteScalarInt64Async(compRo, "SELECT COUNT(1) FROM withholding_tax_rules;"));
            Assert.Equal(0L, await ExecuteScalarInt64Async(compRo, "SELECT COUNT(1) FROM company_settings;"));
            Assert.Equal(0L, await ExecuteScalarInt64Async(compRo, "SELECT COUNT(1) FROM parties;"));
            Assert.Equal(0L, await ExecuteScalarInt64Async(compRo, "SELECT COUNT(1) FROM vouchers;"));
            Assert.Equal(0L, await ExecuteScalarInt64Async(compRo, "SELECT COUNT(1) FROM journal_entries;"));
        }

        // Second company reuses existing Registry cleanly without wiping company 1.
        string companyId2 = CompanyIdValidator.CreateNewCompanyId();
        ProvisionCompanyResult result2 = await harness.Service.ProvisionCompanyAsync(
            CreateValidRequest(companyId2, companyName: "Beta Hardware Works"));

        Assert.Equal(CompanyProvisioningState.Ready, result2.RegistryEntry.ProvisioningState);
        IReadOnlyList<CompanyRegistryRecord> listed = await harness.Service.ListCompaniesAsync(includeInactive: false);
        Assert.Equal(2, listed.Count);
        Assert.Equal([companyId1, companyId2], listed.Select(static c => c.CompanyId).ToArray());
    }

    [Fact]
    public async Task ProvisionCompanyAsync_DuplicateActiveReady_DuplicateInactiveReady_OrphanCompanyDb_AndConflictingProvisioning_AllFailClosed()
    {
        using ProvisioningTestHarness harness = new(BaseSeedUtc);

        // 1. Duplicate active Ready company -> PROVISIONING_COMPANY_ALREADY_EXISTS.
        string activeId = CompanyIdValidator.CreateNewCompanyId();
        await harness.Service.ProvisionCompanyAsync(CreateValidRequest(activeId, companyName: "Active Co"));

        BusinessRuleViolationException dupActiveEx = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.ProvisionCompanyAsync(CreateValidRequest(activeId, companyName: "Active Co")));
        Assert.Equal("PROVISIONING_COMPANY_ALREADY_EXISTS", dupActiveEx.ErrorCode);

        // 2. Duplicate INACTIVE Ready company (is_active = 0) -> PROVISIONING_COMPANY_ALREADY_EXISTS (never overwritten).
        string inactiveId = CompanyIdValidator.CreateNewCompanyId();
        await harness.Service.ProvisionCompanyAsync(CreateValidRequest(inactiveId, companyName: "Deactivated Co"));
        await harness.MarkCompanyInactiveInRegistryAsync(inactiveId);

        BusinessRuleViolationException dupInactiveEx = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.ProvisionCompanyAsync(CreateValidRequest(inactiveId, companyName: "Deactivated Co")));
        Assert.Equal("PROVISIONING_COMPANY_ALREADY_EXISTS", dupInactiveEx.ErrorCode);

        // 3. Orphan company.db on disk without Registry row -> PROVISIONING_ORPHAN_COMPANY_DATABASE (untouched).
        string orphanId = CompanyIdValidator.CreateNewCompanyId();
        string orphanDbPath = harness.Options.PathGuard.GetCompanyDatabasePath(orphanId);
        Directory.CreateDirectory(Path.GetDirectoryName(orphanDbPath)!);
        byte[] sentinelBytes = "ORPHAN_DB_SENTINEL"u8.ToArray();
        await File.WriteAllBytesAsync(orphanDbPath, sentinelBytes);

        BusinessRuleViolationException orphanEx = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.ProvisionCompanyAsync(CreateValidRequest(orphanId, companyName: "Orphan Co")));
        Assert.Equal("PROVISIONING_ORPHAN_COMPANY_DATABASE", orphanEx.ErrorCode);
        Assert.Equal(sentinelBytes, await File.ReadAllBytesAsync(orphanDbPath));
        Assert.Null(await harness.Service.GetCompanyByIdAsync(orphanId));

        // 4. Conflicting Provisioning row (different CompanyName) -> PROVISIONING_CONFLICTING_INCOMPLETE_STATE.
        string conflictId = CompanyIdValidator.CreateNewCompanyId();
        await harness.InsertRawProvisioningRowAsync(conflictId, "Original Pending Co");

        BusinessRuleViolationException conflictEx = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.ProvisionCompanyAsync(CreateValidRequest(conflictId, companyName: "Different Name Co")));
        Assert.Equal("PROVISIONING_CONFLICTING_INCOMPLETE_STATE", conflictEx.ErrorCode);
    }

    [Fact]
    public async Task ProvisionCompanyAsync_Rev4StrictAsciiPipeline_RejectsNonAsciiBeforeUppercaseAcrossAll6Fields_PreLock_AndEnforcesProfileRules()
    {
        using ProvisioningTestHarness harness = new(BaseSeedUtc);

        // U+0131 ('ı' -> 'I') and U+017F ('ſ' -> 'S') MUST be rejected BEFORE ToUpperInvariant() across ALL 6 fields,
        // pre-lock (zero registry.db creation and zero lock acquisitions)!
        (string FieldName, string ExpectedErrorCode, Func<string, ProvisionCompanyRequest> BuildRequest)[] nonAsciiCases =
        [
            ("Gstin", "PROVISIONING_GSTIN_INVALID", id => CreateValidRequest(id, gstin: "27ABCDE1234F1Z\u017F", gstType: GstRegistrationType.Regular)),
            ("Gstin", "PROVISIONING_GSTIN_INVALID", id => CreateValidRequest(id, gstin: "27\u0131BCDE1234F1Z5", gstType: GstRegistrationType.Regular)),
            ("Gstin", "PROVISIONING_GSTIN_INVALID", id => CreateValidRequest(id, gstin: "\u0662\u0667ABCDE1234F1Z5", gstType: GstRegistrationType.Regular)),
            ("Pan", "PROVISIONING_PAN_INVALID", id => CreateValidRequest(id, pan: "ABCD\u01311234F")),
            ("Pan", "PROVISIONING_PAN_INVALID", id => CreateValidRequest(id, pan: "ABCD\u017F1234F")),
            ("Pan", "PROVISIONING_PAN_INVALID", id => CreateValidRequest(id, pan: "ABCDE\u0967234F")),
            ("Tan", "PROVISIONING_TAN_INVALID", id => CreateValidRequest(id, tan: "MUM\u013112345B")),
            ("Tan", "PROVISIONING_TAN_INVALID", id => CreateValidRequest(id, tan: "MUM\u017F12345B")),
            ("Tan", "PROVISIONING_TAN_INVALID", id => CreateValidRequest(id, tan: "MUMA\u06612345B")),
            ("StateCode", "PROVISIONING_STATE_CODE_INVALID", id => CreateValidRequest(id, stateCode: "\u0662\u0667")),
            ("StateCode", "PROVISIONING_STATE_CODE_INVALID", id => CreateValidRequest(id, stateCode: "2\u0131")),
            ("StateCode", "PROVISIONING_STATE_CODE_INVALID", id => CreateValidRequest(id, stateCode: "2\u017F")),
            ("CountryCode", "PROVISIONING_COUNTRY_CODE_INVALID", id => CreateValidRequest(id, countryCode: "\u0131N")),
            ("CountryCode", "PROVISIONING_COUNTRY_CODE_INVALID", id => CreateValidRequest(id, countryCode: "I\u017F")),
            ("DefaultCurrencyCode", "PROVISIONING_CURRENCY_CODE_INVALID", id => CreateValidRequest(id, currencyCode: "\u0131NR")),
            ("DefaultCurrencyCode", "PROVISIONING_CURRENCY_CODE_INVALID", id => CreateValidRequest(id, currencyCode: "IN\u017F")),
        ];

        foreach ((string fieldName, string expectedCode, Func<string, ProvisionCompanyRequest> builder) in nonAsciiCases)
        {
            string id = CompanyIdValidator.CreateNewCompanyId();
            ProvisionCompanyRequest req = builder(id);

            ApplicationValidationException ex = await Assert.ThrowsAsync<ApplicationValidationException>(
                () => harness.Service.ProvisionCompanyAsync(req));
            Assert.Equal(expectedCode, ex.ErrorCode);
            Assert.Equal(fieldName, ex.FieldName);
            Assert.Null(ex.InnerException);
            Assert.Empty(ex.Data);
            Assert.False(File.Exists(harness.Options.RegistryDatabasePath));
        }

        // GstRegistrationType.Uin rejected pre-lock.
        ApplicationValidationException uinEx = await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.ProvisionCompanyAsync(
                CreateValidRequest(CompanyIdValidator.CreateNewCompanyId(), gstType: GstRegistrationType.Uin, gstin: null)));
        Assert.Equal("PROVISIONING_GST_REGISTRATION_TYPE_INVALID", uinEx.ErrorCode);

        // Unregistered + non-null Gstin rejected pre-lock.
        ApplicationValidationException unregGstinEx = await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.ProvisionCompanyAsync(
                CreateValidRequest(CompanyIdValidator.CreateNewCompanyId(), gstType: GstRegistrationType.Unregistered, gstin: "27ABCDE1234F1Z5")));
        Assert.Equal("PROVISIONING_GSTIN_NOT_ALLOWED_FOR_UNREGISTERED", unregGstinEx.ErrorCode);

        // Non-object or malformed InvoiceDisplayJson rejected pre-lock.
        foreach (string badJson in new[] { "[]", "\"str\"", "123", "{bad" })
        {
            ApplicationValidationException jsonEx = await Assert.ThrowsAsync<ApplicationValidationException>(
                () => harness.Service.ProvisionCompanyAsync(
                    CreateValidRequest(CompanyIdValidator.CreateNewCompanyId(), invoiceDisplayJson: badJson)));
            Assert.Equal("PROVISIONING_INVOICE_DISPLAY_JSON_INVALID", jsonEx.ErrorCode);
        }

        Assert.False(File.Exists(harness.Options.RegistryDatabasePath));

        // Synthetic regex-valid GSTIN WITHOUT Mod-36 checksum & WITHOUT matching StateCode/PAN + stub 90-day FY -> ACCEPTED!
        string syntheticId = CompanyIdValidator.CreateNewCompanyId();
        ProvisionCompanyResult syntheticResult = await harness.Service.ProvisionCompanyAsync(
            CreateValidRequest(
                syntheticId,
                companyName: "Synthetic Validation Co",
                gstType: GstRegistrationType.Regular,
                gstin: "09zzzzz9999z1z0", // deliberately different state (09 vs 27), different PAN, arbitrary checksum digit
                pan: "abcde1234f",
                stateCode: "27",
                fyStart: new DateOnly(2026, 1, 1),
                fyEnd: new DateOnly(2026, 3, 31)));

        Assert.Equal(CompanyProvisioningState.Ready, syntheticResult.RegistryEntry.ProvisioningState);
        CompanyProfileRecord? syntheticProfile = await harness.CompanyProfileRepository.GetAsync(syntheticId);
        Assert.NotNull(syntheticProfile);
        Assert.Equal("09ZZZZZ9999Z1Z0", syntheticProfile!.Gstin);
        Assert.Equal("ABCDE1234F", syntheticProfile.Pan);
        Assert.Equal("27", syntheticProfile.StateCode);
    }

    [Fact]
    public async Task ProvisionCompanyAsync_MandatoryCompanyId_PureGenerator_AndP101bP101cValidationParity()
    {
        // F0: CompanyIdValidator.CreateNewCompanyId() is pure & produces valid lowercase v4 UUIDs.
        HashSet<string> generated = new(StringComparer.Ordinal);
        for (int i = 0; i < 10; i++)
        {
            string id = CompanyIdValidator.CreateNewCompanyId();
            Assert.True(CompanyIdValidator.IsValid(id));
            Assert.Equal(id.ToLowerInvariant(), id);
            Assert.True(generated.Add(id));
        }

        using ProvisioningTestHarness harness = new(BaseSeedUtc);

        // Invalid CompanyId values rejected pre-lock (zero registry.db created).
        foreach (string badId in new[] { "", "   ", "3FA85F64-5717-4562-B3FC-2C963F66AFA6", "not-a-uuid", "11111111-1111-1111-8111-111111111111" })
        {
            ApplicationValidationException ex = await Assert.ThrowsAsync<ApplicationValidationException>(
                () => harness.Service.ProvisionCompanyAsync(CreateValidRequest(badId)));
            Assert.Equal("COMPANY_ID_INVALID", ex.ErrorCode);
        }

        // P10.1b FY validation parity: EndDate <= StartDate, blank label, too-long label rejected pre-lock.
        await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.ProvisionCompanyAsync(
                CreateValidRequest(
                    CompanyIdValidator.CreateNewCompanyId(),
                    fyStart: new DateOnly(2026, 4, 1),
                    fyEnd: new DateOnly(2026, 4, 1))));
        await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.ProvisionCompanyAsync(
                CreateValidRequest(
                    CompanyIdValidator.CreateNewCompanyId(),
                    fyStart: new DateOnly(2026, 4, 2),
                    fyEnd: new DateOnly(2026, 4, 1))));
        await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.ProvisionCompanyAsync(
                CreateValidRequest(
                    CompanyIdValidator.CreateNewCompanyId(),
                    fyLabel: "   ")));
        await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.ProvisionCompanyAsync(
                CreateValidRequest(
                    CompanyIdValidator.CreateNewCompanyId(),
                    fyLabel: new string('A', 65))));

        // Invalid OperatorId / Reason (null, empty, whitespace-only, control char, or over-length) rejected pre-lock.
        await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.ProvisionCompanyAsync(
                CreateValidRequest(CompanyIdValidator.CreateNewCompanyId(), operatorId: "   ")));

        foreach (string badReason in new string[] { null!, "", "   ", " \t " })
        {
            ApplicationValidationException reasonEx = await Assert.ThrowsAsync<ApplicationValidationException>(
                () => harness.Service.ProvisionCompanyAsync(
                    CreateValidRequest(CompanyIdValidator.CreateNewCompanyId(), reason: badReason)));
            Assert.Equal("PROVISIONING_REASON_REQUIRED", reasonEx.ErrorCode);
            Assert.Equal("Reason", reasonEx.FieldName);
            Assert.Null(reasonEx.InnerException);
            Assert.Empty(reasonEx.Data);
        }

        ApplicationValidationException ctrlReasonEx = await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.ProvisionCompanyAsync(
                CreateValidRequest(CompanyIdValidator.CreateNewCompanyId(), reason: "bad\u0007reason")));
        Assert.Equal("AUDIT_METADATA_INVALID", ctrlReasonEx.ErrorCode);
        Assert.Equal("Reason", ctrlReasonEx.FieldName);

        ApplicationValidationException longReasonEx = await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.ProvisionCompanyAsync(
                CreateValidRequest(CompanyIdValidator.CreateNewCompanyId(), reason: new string('R', 501))));
        Assert.Equal("AUDIT_METADATA_INVALID", longReasonEx.ErrorCode);
        Assert.Equal("Reason", longReasonEx.FieldName);

        Assert.False(File.Exists(harness.Options.RegistryDatabasePath));

        // P10.1c document-series default prefix hygiene parity check on compiled manifest.
        Assert.Equal(10, SystemChartOfAccountsManifest.DefaultDocumentSeries.Count);
        Assert.Equal(
            Enum.GetValues<DocumentSeriesType>().Length,
            SystemChartOfAccountsManifest.DefaultDocumentSeries.Select(static s => s.DocumentType).Distinct().Count());
        foreach (DefaultDocumentSeriesDefinition def in SystemChartOfAccountsManifest.DefaultDocumentSeries)
        {
            Assert.False(string.IsNullOrWhiteSpace(def.Prefix));
            Assert.Equal(def.Prefix.Trim(), def.Prefix);
            Assert.True(def.Prefix.Length <= 32);
            Assert.All(def.Prefix, ch => Assert.False(char.IsControl(ch)));
        }
    }

    [Fact]
    public async Task ProvisionCompanyAsync_FreshWorkspaceFaultSafety_CaseB1EmptyRegistry_AndManualRecoveryRequired_FailClosed()
    {
        // Case B1: Existing empty 0-table registry.db fails closed without auto-migrating or acknowledging abandoned lock.
        using (ProvisioningTestHarness b1 = new(BaseSeedUtc))
        {
            await using (SqliteConnection raw = new($"Data Source={b1.Options.RegistryDatabasePath};Mode=ReadWriteCreate;Pooling=False"))
            {
                await raw.OpenAsync();
            }

            long sizeBefore = new FileInfo(b1.Options.RegistryDatabasePath).Length;

            Exception ex = await Assert.ThrowsAnyAsync<Exception>(
                () => b1.Service.ProvisionCompanyAsync(CreateValidRequest(CompanyIdValidator.CreateNewCompanyId())));
            Assert.NotNull(ex);
            Assert.Equal(sizeBefore, new FileInfo(b1.Options.RegistryDatabasePath).Length);
        }

        // Active ManualRecoveryRequired operation in workspace_operations_log blocks provisioning fail-closed.
        using (ProvisioningTestHarness mrr = new(BaseSeedUtc))
        {
            string existingId = CompanyIdValidator.CreateNewCompanyId();
            await mrr.Service.ProvisionCompanyAsync(CreateValidRequest(existingId, companyName: "Existing Co"));

            string opUuid = CompanyIdValidator.CreateNewCompanyId();
            await using (SqliteConnection reg = await mrr.ConnectionFactory.OpenExistingRegistryWriteConnectionAsync())
            {
                string now = WorkspaceOperationsJournal.FormatUtcTimestamp(BaseSeedUtc);
                await ExecuteNonQueryAsync(
                    reg,
                    """
                    INSERT INTO workspace_operations_log (
                        operation_uuid, company_id, target_company_id, operation_type, state,
                        archive_sha256, staging_rel_path, pre_restore_rel_path, destination_archive_path,
                        details_json, started_at, updated_at
                    )
                    VALUES (@Op, @Cid, @Cid, 'Restore', 'Staged', @Sha, @Stg, @Pre, NULL, '{}', @Now, @Now);
                    UPDATE workspace_operations_log SET state = 'Quiesced', updated_at = @Now WHERE operation_uuid = @Op;
                    UPDATE workspace_operations_log SET state = 'LiveBackedUp', updated_at = @Now WHERE operation_uuid = @Op;
                    UPDATE workspace_operations_log SET state = 'TargetReplaced', updated_at = @Now WHERE operation_uuid = @Op;
                    UPDATE workspace_operations_log SET state = 'RollbackInProgress', updated_at = @Now WHERE operation_uuid = @Op;
                    UPDATE workspace_operations_log SET state = 'ManualRecoveryRequired', updated_at = @Now WHERE operation_uuid = @Op;
                    """,
                    ("@Op", opUuid),
                    ("@Cid", existingId),
                    ("@Sha", new string('a', 64)),
                    ("@Stg", $".staging/{opUuid}"),
                    ("@Pre", $".pre-restore/{opUuid}"),
                    ("@Now", now));
            }

            string newId = CompanyIdValidator.CreateNewCompanyId();
            BusinessRuleViolationException ex = await Assert.ThrowsAsync<BusinessRuleViolationException>(
                () => mrr.Service.ProvisionCompanyAsync(CreateValidRequest(newId, companyName: "Blocked Co")));
            Assert.Equal("PROVISIONING_BLOCKED_BY_MANUAL_RECOVERY", ex.ErrorCode);
            Assert.Null(await mrr.Service.GetCompanyByIdAsync(newId));
        }
    }

    [Fact]
    public async Task ProvisionCompanyAsync_MidTx2Failure_RollsBackAtomicallyToS0_AndCallerRetryCompletesCleanly()
    {
        string companyId = CompanyIdValidator.CreateNewCompanyId();
        ProvisionCompanyRequest request = CreateValidRequest(companyId, companyName: "Atomic Rollback Co");

        bool injected = false;
        using ProvisioningTestHarness harness = new(
            BaseSeedUtc,
            faultHook: (stage, cid) =>
            {
                if (!injected && stage == ProvisioningFaultStage.DuringCompanyTx2AfterCoa && cid == companyId)
                {
                    injected = true;
                    throw new IOException("Simulated crash mid-Company Tx #2 after 40 COA rows inserted.");
                }
            });

        await Assert.ThrowsAnyAsync<Exception>(() => harness.Service.ProvisionCompanyAsync(request));
        Assert.True(injected);

        // Verify Registry row stayed Provisioning (is_active = 0) and Company DB rolled back atomically to S0 (0 rows in all 5 seed tables).
        CompanyRegistryRecord? pending = await harness.Service.GetCompanyByIdAsync(companyId);
        Assert.NotNull(pending);
        Assert.Equal(CompanyProvisioningState.Provisioning, pending!.ProvisioningState);
        Assert.False(pending.IsActive);

        await using (SqliteConnection compRo = await harness.ConnectionFactory.OpenCompanyReadOnlyConnectionAsync(companyId))
        {
            Assert.Equal(0L, await ExecuteScalarInt64Async(compRo, "SELECT COUNT(1) FROM company_profile;"));
            Assert.Equal(0L, await ExecuteScalarInt64Async(compRo, "SELECT COUNT(1) FROM accounts;"));
            Assert.Equal(0L, await ExecuteScalarInt64Async(compRo, "SELECT COUNT(1) FROM financial_years;"));
            Assert.Equal(0L, await ExecuteScalarInt64Async(compRo, "SELECT COUNT(1) FROM document_series;"));
            Assert.Equal(0L, await ExecuteScalarInt64Async(compRo, "SELECT COUNT(1) FROM audit_logs;"));
        }

        // Caller retries with exact same (CompanyId, canonicalRequest) -> resumes from P2/S0 and succeeds!
        ProvisionCompanyResult retried = await harness.Service.ProvisionCompanyAsync(request);
        Assert.True(retried.ResumedFromIncompleteProvisioning);
        Assert.Equal(CompanyProvisioningState.Ready, retried.RegistryEntry.ProvisioningState);
        Assert.True(retried.RegistryEntry.IsActive);
        Assert.Equal(40, retried.SeededAccountCount);
        Assert.Equal(10, retried.SeededDocumentSeriesCount);
    }

    [Fact]
    public async Task ProvisionCompanyAsync_CrashRecoveryMatrix_P0_P1_P2_P3_S2Tamper_AndCommitUncertainF4cF8F10()
    {
        // --- P0: Registry Provisioning, no company.db yet -> caller retry completes ---
        using (ProvisioningTestHarness p0 = new(BaseSeedUtc))
        {
            string cid = CompanyIdValidator.CreateNewCompanyId();
            ProvisionCompanyRequest req = CreateValidRequest(cid, companyName: "Resume P0 Co");
            bool faulted = false;
            CompanyProvisioningService faultingSvc = p0.CreateService(faultHook: (stage, id) =>
            {
                if (!faulted && stage == ProvisioningFaultStage.AfterRegistryTx1BeforeMigrate && id == cid)
                {
                    faulted = true;
                    throw new IOException("Crash at P0 after Registry Tx #1.");
                }
            });

            await Assert.ThrowsAnyAsync<Exception>(() => faultingSvc.ProvisionCompanyAsync(req));
            Assert.True(faulted);
            Assert.False(File.Exists(p0.Options.PathGuard.GetCompanyDatabasePath(cid)));

            CompanyRegistryRecord? pending = await p0.Service.GetCompanyByIdAsync(cid);
            Assert.NotNull(pending);
            Assert.Equal(CompanyProvisioningState.Provisioning, pending!.ProvisioningState);

            ProvisionCompanyResult resumed = await p0.Service.ProvisionCompanyAsync(req);
            Assert.True(resumed.ResumedFromIncompleteProvisioning);
            Assert.Equal(CompanyProvisioningState.Ready, resumed.RegistryEntry.ProvisioningState);
        }

        // --- P1: Registry Provisioning, empty 0-table company.db -> caller retry migrates, seeds, activates ---
        using (ProvisioningTestHarness p1 = new(BaseSeedUtc))
        {
            await p1.MigrationRunner.MigrateRegistryAsync();
            string cid = CompanyIdValidator.CreateNewCompanyId();
            ProvisionCompanyRequest req = CreateValidRequest(cid, companyName: "Resume P1 Co");
            await p1.InsertRawProvisioningRowAsync(cid, req.CompanyName);

            string dbPath = p1.Options.PathGuard.GetCompanyDatabasePath(cid);
            Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
            await using (SqliteConnection empty = new($"Data Source={dbPath};Mode=ReadWriteCreate;Pooling=False"))
            {
                await empty.OpenAsync();
            }

            ProvisionCompanyResult resumed = await p1.Service.ProvisionCompanyAsync(req);
            Assert.True(resumed.ResumedFromIncompleteProvisioning);
            Assert.Equal(CompanyProvisioningState.Ready, resumed.RegistryEntry.ProvisioningState);
        }

        // --- P3: Registry Provisioning + verified S1 company.db -> matching retry activates; mismatched retry fails closed ---
        using (ProvisioningTestHarness p3 = new(BaseSeedUtc))
        {
            string cid = CompanyIdValidator.CreateNewCompanyId();
            ProvisionCompanyRequest req = CreateValidRequest(cid, companyName: "Resume P3 Co");
            bool faulted = false;
            CompanyProvisioningService faultingSvc = p3.CreateService(faultHook: (stage, id) =>
            {
                if (!faulted && stage == ProvisioningFaultStage.AfterCompanyTx2BeforeRegistryTx3 && id == cid)
                {
                    faulted = true;
                    throw new IOException("Crash at P3 after Company Tx #2 before Registry Tx #3.");
                }
            });

            await Assert.ThrowsAnyAsync<Exception>(() => faultingSvc.ProvisionCompanyAsync(req));
            Assert.True(faulted);

            // Tampered/mismatched request against S1 fails closed without activating!
            ProvisionCompanyRequest tamperedReq = req with { StateCode = "29" };
            BusinessRuleViolationException mismatchEx = await Assert.ThrowsAsync<BusinessRuleViolationException>(
                () => p3.Service.ProvisionCompanyAsync(tamperedReq));
            Assert.Equal("PROVISIONING_UNVERIFIED_COMPANY_STATE", mismatchEx.ErrorCode);
            Assert.Equal(CompanyProvisioningState.Provisioning, (await p3.Service.GetCompanyByIdAsync(cid))!.ProvisioningState);

            // Exact matching canonical request verifies S1 and activates Ready (without duplicating seed rows)!
            ProvisionCompanyResult resumed = await p3.Service.ProvisionCompanyAsync(req);
            Assert.True(resumed.ResumedFromIncompleteProvisioning);
            Assert.Equal(CompanyProvisioningState.Ready, resumed.RegistryEntry.ProvisioningState);
            Assert.Single(await p3.AuditLogRepository.GetByEntityAsync(cid, "CompanyProvisioning", cid));
        }

        // --- S2 Tamper: Missing seed account or unexpected operational row fails closed ---
        using (ProvisioningTestHarness s2 = new(BaseSeedUtc))
        {
            string cid = CompanyIdValidator.CreateNewCompanyId();
            ProvisionCompanyRequest req = CreateValidRequest(cid, companyName: "Tampered S2 Co");
            CompanyProvisioningService stopAtP3 = s2.CreateService(faultHook: (stage, id) =>
            {
                if (stage == ProvisioningFaultStage.AfterCompanyTx2BeforeRegistryTx3 && id == cid)
                {
                    throw new IOException("Stop at P3.");
                }
            });
            await Assert.ThrowsAnyAsync<Exception>(() => stopAtP3.ProvisionCompanyAsync(req));

            // Insert an unexpected Category 3 operational row (parties) turning S1 into S2.
            await using (SqliteConnection compRw = await s2.ConnectionFactory.OpenExistingCompanyWriteConnectionAsync(cid))
            {
                await ExecuteNonQueryAsync(
                    compRw,
                    """
                    INSERT INTO parties (party_code, party_name, party_role, gst_registration_type, state_code, is_active, created_at, updated_at)
                    VALUES ('S2-001', 'Stray Party', 'Customer', 'Unregistered', '27', 1, '2026-04-01T10:00:00Z', '2026-04-01T10:00:00Z');
                    """);
            }

            BusinessRuleViolationException s2Ex = await Assert.ThrowsAsync<BusinessRuleViolationException>(
                () => s2.Service.ProvisionCompanyAsync(req));
            Assert.Equal("PROVISIONING_UNVERIFIED_COMPANY_STATE", s2Ex.ErrorCode);
            Assert.Equal(CompanyProvisioningState.Provisioning, (await s2.Service.GetCompanyByIdAsync(cid))!.ProvisioningState);
        }

        // --- F4c / F8 / F10 CommitUncertain: zero explicit RollbackAsync called on CommitUncertain, returns PROVISIONING_TRANSACTION_OUTCOME_UNKNOWN ---
        using (ProvisioningTestHarness f4c = new(BaseSeedUtc))
        {
            await f4c.MigrationRunner.MigrateRegistryAsync();
            string cid = CompanyIdValidator.CreateNewCompanyId();
            ProvisionCompanyRequest req = CreateValidRequest(cid, companyName: "CommitUncertain F4c Co");

            // F4c committed: inner CommitAsync succeeds on DB then wrapper throws CommitUncertain.
            CommitUncertainInjectingUowFactory uncertainFactory = new(
                f4c.UnitOfWorkFactory,
                triggerOnWriteCallNumber: 1,
                commitBeforeThrowing: true);
            CompanyProvisioningService svc = f4c.CreateService(uowFactoryOverride: uncertainFactory);

            ApplicationServiceException ex = await Assert.ThrowsAsync<ApplicationServiceException>(
                () => svc.ProvisionCompanyAsync(req));
            Assert.Equal("PROVISIONING_TRANSACTION_OUTCOME_UNKNOWN", ex.ErrorCode);
            Assert.Equal(0, uncertainFactory.RollbackCallsOnTriggeredUow);

            // Inspect read-only: row DID commit as Provisioning; caller retry completes cleanly from P0!
            CompanyRegistryRecord? observed = await f4c.Service.GetCompanyByIdAsync(cid);
            Assert.NotNull(observed);
            Assert.Equal(CompanyProvisioningState.Provisioning, observed!.ProvisioningState);

            ProvisionCompanyResult completed = await f4c.Service.ProvisionCompanyAsync(req);
            Assert.True(completed.ResumedFromIncompleteProvisioning);
            Assert.Equal(CompanyProvisioningState.Ready, completed.RegistryEntry.ProvisioningState);
        }

        using (ProvisioningTestHarness f8 = new(BaseSeedUtc))
        {
            await f8.MigrationRunner.MigrateRegistryAsync();
            string cid = CompanyIdValidator.CreateNewCompanyId();
            ProvisionCompanyRequest req = CreateValidRequest(cid, companyName: "CommitUncertain F8 Co");

            // F8 committed (write call #2 = Company Tx #2): commits S1 then reports CommitUncertain.
            CommitUncertainInjectingUowFactory uncertainFactory = new(
                f8.UnitOfWorkFactory,
                triggerOnWriteCallNumber: 2,
                commitBeforeThrowing: true);
            CompanyProvisioningService svc = f8.CreateService(uowFactoryOverride: uncertainFactory);

            ApplicationServiceException ex = await Assert.ThrowsAsync<ApplicationServiceException>(
                () => svc.ProvisionCompanyAsync(req));
            Assert.Equal("PROVISIONING_TRANSACTION_OUTCOME_UNKNOWN", ex.ErrorCode);
            Assert.Equal(0, uncertainFactory.RollbackCallsOnTriggeredUow);

            // Caller retry inspects S1, skips re-seeding, executes Tx #3, and activates Ready!
            ProvisionCompanyResult completed = await f8.Service.ProvisionCompanyAsync(req);
            Assert.True(completed.ResumedFromIncompleteProvisioning);
            Assert.Equal(CompanyProvisioningState.Ready, completed.RegistryEntry.ProvisioningState);
            Assert.Single(await f8.AuditLogRepository.GetByEntityAsync(cid, "CompanyProvisioning", cid));
        }

        using (ProvisioningTestHarness f10 = new(BaseSeedUtc))
        {
            await f10.MigrationRunner.MigrateRegistryAsync();
            string cid = CompanyIdValidator.CreateNewCompanyId();
            ProvisionCompanyRequest req = CreateValidRequest(cid, companyName: "CommitUncertain F10 Co");

            // F10 committed (write call #3 = Registry Tx #3): commits Ready then reports CommitUncertain.
            CommitUncertainInjectingUowFactory uncertainFactory = new(
                f10.UnitOfWorkFactory,
                triggerOnWriteCallNumber: 3,
                commitBeforeThrowing: true);
            CompanyProvisioningService svc = f10.CreateService(uowFactoryOverride: uncertainFactory);

            ApplicationServiceException ex = await Assert.ThrowsAsync<ApplicationServiceException>(
                () => svc.ProvisionCompanyAsync(req));
            Assert.Equal("PROVISIONING_TRANSACTION_OUTCOME_UNKNOWN", ex.ErrorCode);
            Assert.Equal(0, uncertainFactory.RollbackCallsOnTriggeredUow);

            // Read-only inspection confirms Ready already committed!
            CompanyRegistryRecord? observed = await f10.Service.GetCompanyByIdAsync(cid);
            Assert.NotNull(observed);
            Assert.Equal(CompanyProvisioningState.Ready, observed!.ProvisioningState);
            Assert.True(observed.IsActive);
        }
    }

    [Fact]
    public async Task TouchCompanyLastOpenedAsync_AndInactiveReadyRegressionSuite()
    {
        FakeTimeProvider clock = new(BaseSeedUtc);
        using ProvisioningTestHarness harness = new(clock);

        // Missing company on uninitialized workspace -> false (and never creates registry.db).
        string missingId = CompanyIdValidator.CreateNewCompanyId();
        Assert.False(await harness.Service.TouchCompanyLastOpenedAsync(missingId));
        Assert.False(File.Exists(harness.Options.RegistryDatabasePath));

        // Provision active Ready company.
        string activeId = CompanyIdValidator.CreateNewCompanyId();
        await harness.Service.ProvisionCompanyAsync(CreateValidRequest(activeId, companyName: "Active Ready Co"));

        // Provision second company and mark it inactive Ready (is_active = 0).
        string inactiveId = CompanyIdValidator.CreateNewCompanyId();
        await harness.Service.ProvisionCompanyAsync(CreateValidRequest(inactiveId, companyName: "Inactive Ready Co"));
        await harness.MarkCompanyInactiveInRegistryAsync(inactiveId);

        // Insert a Provisioning row (is_active = 0).
        string pendingId = CompanyIdValidator.CreateNewCompanyId();
        await harness.InsertRawProvisioningRowAsync(pendingId, "Still Provisioning Co");

        // Advance clock deterministically.
        DateTimeOffset openedAt = BaseSeedUtc.AddHours(3);
        clock.SetUtcNow(openedAt);

        Assert.False(await harness.Service.TouchCompanyLastOpenedAsync(missingId));
        Assert.False(await harness.Service.TouchCompanyLastOpenedAsync(pendingId));
        Assert.False(await harness.Service.TouchCompanyLastOpenedAsync(inactiveId));
        Assert.True(await harness.Service.TouchCompanyLastOpenedAsync(activeId));

        // Verify timestamps updated ONLY on active Ready company.
        CompanyRegistryRecord? activeRow = await harness.Service.GetCompanyByIdAsync(activeId);
        Assert.NotNull(activeRow);
        Assert.Equal(openedAt, activeRow!.LastOpenedAtUtc);
        Assert.Equal(openedAt, activeRow.UpdatedAtUtc);

        CompanyRegistryRecord? inactiveRow = await harness.Service.GetCompanyByIdAsync(inactiveId);
        Assert.NotNull(inactiveRow);
        Assert.Equal(CompanyProvisioningState.Ready, inactiveRow!.ProvisioningState);
        Assert.False(inactiveRow.IsActive);
        Assert.Null(inactiveRow.LastOpenedAtUtc);

        CompanyRegistryRecord? pendingRow = await harness.Service.GetCompanyByIdAsync(pendingId);
        Assert.NotNull(pendingRow);
        Assert.Equal(CompanyProvisioningState.Provisioning, pendingRow!.ProvisioningState);
        Assert.False(pendingRow.IsActive);
        Assert.Null(pendingRow.LastOpenedAtUtc);

        // ListCompaniesAsync: includeInactive=false returns only active Ready; includeInactive=true includes inactive Ready and STILL excludes Provisioning!
        IReadOnlyList<CompanyRegistryRecord> activeOnly = await harness.Service.ListCompaniesAsync(includeInactive: false);
        Assert.Equal([activeId], activeOnly.Select(static c => c.CompanyId).ToArray());

        IReadOnlyList<CompanyRegistryRecord> allReady = await harness.Service.ListCompaniesAsync(includeInactive: true);
        Assert.Equal(2, allReady.Count);
        Assert.Contains(allReady, c => c.CompanyId == activeId && c.IsActive);
        Assert.Contains(allReady, c => c.CompanyId == inactiveId && !c.IsActive);
        Assert.DoesNotContain(allReady, c => c.CompanyId == pendingId);
    }

    [Fact]
    public async Task P3OperatorRecovery_Phase1AndPhase2_ShapeA_ShapeB_Continuation_AndSeparateLockLifetimes()
    {
        FakeTimeProvider clock = new(BaseSeedUtc);
        TestRecoveryAuthorizationPolicy authPolicy = new();
        using ProvisioningTestHarness harness = new(clock, recoveryPolicy: authPolicy);

        // Create a company stuck at P3 (Registry = Provisioning, Company DB = verified S1 Shape A).
        string cid = CompanyIdValidator.CreateNewCompanyId();
        ProvisionCompanyRequest req = CreateValidRequest(cid, companyName: "P3 Recovery Co");
        CompanyProvisioningService stopAtP3 = harness.CreateService(faultHook: (stage, id) =>
        {
            if (stage == ProvisioningFaultStage.AfterCompanyTx2BeforeRegistryTx3 && id == cid)
            {
                throw new IOException("Stop at P3 Shape A.");
            }
        });
        await Assert.ThrowsAnyAsync<Exception>(() => stopAtP3.ProvisionCompanyAsync(req));

        // Phase 1: InspectP3RecoveryCandidateAsync acquires lock #1, inspects read-only, and releases lock #1 before returning.
        P3RecoveryReviewSummary phase1ShapeA = await harness.Service.InspectP3RecoveryCandidateAsync(cid);
        Assert.Equal(cid, phase1ShapeA.CompanyId);
        Assert.Equal("P3 Recovery Co", phase1ShapeA.CompanyName);
        Assert.Equal(CompanyProvisioningState.Provisioning, phase1ShapeA.RegistryProvisioningState);
        Assert.False(phase1ShapeA.RegistryIsActive);
        Assert.Equal(40, phase1ShapeA.SystemAccountCount);
        Assert.Equal(10, phase1ShapeA.DocumentSeriesCount);
        Assert.False(phase1ShapeA.HasExistingRepairAuthorization);
        Assert.False(string.IsNullOrWhiteSpace(phase1ShapeA.OriginalSeedReviewFingerprint));

        // Prove lock #1 was released before Phase 1 returned.
        await using (IWorkspaceLockHandle probeLock = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(2)))
        {
            Assert.True(probeLock.IsHeld);
        }

        OperatorRecoveryActor actorA = new("admin-verified", AuditActorIdentitySource.AuthenticatedUser);

        // Rejects ConfirmActivation=false, ConfirmedCompanyId mismatch, and stale fingerprint.
        await Assert.ThrowsAsync<ApplicationValidationException>(
            () => harness.Service.ConfirmP3RecoveryActivationAsync(new ConfirmP3RecoveryActivationRequest
            {
                CompanyId = cid,
                ConfirmedCompanyId = cid,
                ConfirmActivation = false,
                ExpectedReviewStateFingerprint = phase1ShapeA.OriginalSeedReviewFingerprint,
                Actor = actorA,
                Reason = "Missing confirmation"
            }));

        await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.ConfirmP3RecoveryActivationAsync(new ConfirmP3RecoveryActivationRequest
            {
                CompanyId = cid,
                ConfirmedCompanyId = cid,
                ConfirmActivation = true,
                ExpectedReviewStateFingerprint = new string('0', 64),
                Actor = actorA,
                Reason = "Stale fingerprint"
            }));

        // Phase 2 Shape A: Inject crash right after Company Tx A commits ProvisionRepairAuthorized (before Registry Tx B)!
        clock.SetUtcNow(BaseSeedUtc.AddMinutes(5));
        CompanyProvisioningService stopAfterTxA = harness.CreateService(
            recoveryPolicy: authPolicy,
            faultHook: (stage, id) =>
            {
                if (stage == ProvisioningFaultStage.AfterP3TxABeforeRegistryTxB && id == cid)
                {
                    throw new IOException("Crash between P3 Company Tx A and Registry Tx B.");
                }
            });

        await Assert.ThrowsAnyAsync<Exception>(
            () => stopAfterTxA.ConfirmP3RecoveryActivationAsync(new ConfirmP3RecoveryActivationRequest
            {
                CompanyId = cid,
                ConfirmedCompanyId = cid,
                ConfirmActivation = true,
                ExpectedReviewStateFingerprint = phase1ShapeA.OriginalSeedReviewFingerprint,
                Actor = actorA,
                Reason = "Authorized P3 recovery activation"
            }));

        // Company DB is now Shape B (2 audit rows: ProvisionSeeded + ProvisionRepairAuthorized), Registry still Provisioning.
        Assert.Equal(CompanyProvisioningState.Provisioning, (await harness.Service.GetCompanyByIdAsync(cid))!.ProvisioningState);
        IReadOnlyList<AuditLogRecord> shapeBAudits = await harness.AuditLogRepository.GetByEntityAsync(cid, "CompanyProvisioning", cid);
        Assert.Equal(2, shapeBAudits.Count);
        Assert.Equal("ProvisionRepairAuthorized", shapeBAudits[1].Operation);

        // Phase 1 on Shape B: OriginalSeedReviewFingerprint MUST be 100% INVARIANT across Shape A -> Shape B!
        P3RecoveryReviewSummary phase1ShapeB = await harness.Service.InspectP3RecoveryCandidateAsync(cid);
        Assert.True(phase1ShapeB.HasExistingRepairAuthorization);
        Assert.Equal(phase1ShapeA.OriginalSeedReviewFingerprint, phase1ShapeB.OriginalSeedReviewFingerprint);

        // DEC-P10-07.6 Option A: Different actor OR different identity source on Shape B retry fails closed with P3_SHAPE_B_ACTOR_MISMATCH!
        BusinessRuleViolationException actorMismatch = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.ConfirmP3RecoveryActivationAsync(new ConfirmP3RecoveryActivationRequest
            {
                CompanyId = cid,
                ConfirmedCompanyId = cid,
                ConfirmActivation = true,
                ExpectedReviewStateFingerprint = phase1ShapeB.OriginalSeedReviewFingerprint,
                Actor = new OperatorRecoveryActor("other-admin", AuditActorIdentitySource.AuthenticatedUser),
                Reason = "Wrong retry actor"
            }));
        Assert.Equal("P3_SHAPE_B_ACTOR_MISMATCH", actorMismatch.ErrorCode);

        // DEC-P10-07.8 / DEC-P10-07.9 Option A: Transient continuation denial fails closed with ZERO extra audit rows!
        authPolicy.AllowContinuation = false;
        BusinessRuleViolationException contDenied = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.ConfirmP3RecoveryActivationAsync(new ConfirmP3RecoveryActivationRequest
            {
                CompanyId = cid,
                ConfirmedCompanyId = cid,
                ConfirmActivation = true,
                ExpectedReviewStateFingerprint = phase1ShapeB.OriginalSeedReviewFingerprint,
                Actor = actorA,
                Reason = "Continuation denied"
            }));
        Assert.Equal("P3_CONTINUATION_POLICY_REJECTED", contDenied.ErrorCode);
        Assert.Equal(2, (await harness.AuditLogRepository.GetByEntityAsync(cid, "CompanyProvisioning", cid)).Count);

        // Valid same-actor Shape B retry completes Registry Tx B WITHOUT appending a 3rd audit row!
        authPolicy.AllowContinuation = true;
        clock.SetUtcNow(BaseSeedUtc.AddMinutes(10));
        P3RecoveryActivationResult retryResult = await harness.Service.ConfirmP3RecoveryActivationAsync(
            new ConfirmP3RecoveryActivationRequest
            {
                CompanyId = cid,
                ConfirmedCompanyId = cid,
                ConfirmActivation = true,
                ExpectedReviewStateFingerprint = phase1ShapeB.OriginalSeedReviewFingerprint,
                Actor = actorA,
                Reason = "Authorized Shape B retry"
            });

        Assert.Equal(P3RecoveryActivationStatus.ActivatedFromShapeBRetry, retryResult.Status);
        Assert.Equal(CompanyProvisioningState.Ready, retryResult.RegistryEntry.ProvisioningState);
        Assert.True(retryResult.RegistryEntry.IsActive);
        Assert.Equal(shapeBAudits[1].AuditLogId, retryResult.AuthorizationAuditLogId);
        Assert.Equal(2, (await harness.AuditLogRepository.GetByEntityAsync(cid, "CompanyProvisioning", cid)).Count);

        // AUDIT_IMMUTABLE trigger still forbids mutating ProvisionRepairAuthorized.
        await using SqliteConnection compRw = await harness.ConnectionFactory.OpenExistingCompanyWriteConnectionAsync(cid);
        SqliteException immEx = await Assert.ThrowsAsync<SqliteException>(
            () => ExecuteNonQueryAsync(
                compRw,
                "UPDATE audit_logs SET reason = 'tampered' WHERE audit_log_id = @Id;",
                ("@Id", shapeBAudits[1].AuditLogId)));
        Assert.Contains("AUDIT_IMMUTABLE", immEx.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task P3OperatorRecovery_Branch2AlreadyReadyReconciliation_AndFailClosedProductionPolicy()
    {
        FakeTimeProvider clock = new(BaseSeedUtc);
        TestRecoveryAuthorizationPolicy authPolicy = new();
        using ProvisioningTestHarness harness = new(clock, recoveryPolicy: authPolicy);

        // Activate a company through P3 (so it has Ready + is_active = 1 + valid Shape B ProvisionRepairAuthorized audit).
        string cid = CompanyIdValidator.CreateNewCompanyId();
        ProvisionCompanyRequest req = CreateValidRequest(cid, companyName: "Branch2 Reconciliation Co");
        CompanyProvisioningService stopAtP3 = harness.CreateService(faultHook: (stage, id) =>
        {
            if (stage == ProvisioningFaultStage.AfterCompanyTx2BeforeRegistryTx3 && id == cid)
            {
                throw new IOException("Stop at P3.");
            }
        });
        await Assert.ThrowsAnyAsync<Exception>(() => stopAtP3.ProvisionCompanyAsync(req));

        OperatorRecoveryActor actorA = new("admin-verified", AuditActorIdentitySource.AuthenticatedUser);
        P3RecoveryReviewSummary summaryBefore = await harness.Service.InspectP3RecoveryCandidateAsync(cid);
        P3RecoveryActivationResult activated = await harness.Service.ConfirmP3RecoveryActivationAsync(
            new ConfirmP3RecoveryActivationRequest
            {
                CompanyId = cid,
                ConfirmedCompanyId = cid,
                ConfirmActivation = true,
                ExpectedReviewStateFingerprint = summaryBefore.OriginalSeedReviewFingerprint,
                Actor = actorA,
                Reason = "Initial P3 activation"
            });
        Assert.Equal(P3RecoveryActivationStatus.ActivatedFromShapeA, activated.Status);

        // --- Branch 2 Happy Path (isolated test-only policy): strictly P3-read-only ReconciledAlreadyReady ---
        P3RecoveryReviewSummary summaryAfterReady = await harness.Service.InspectP3RecoveryCandidateAsync(cid);
        Assert.Equal(CompanyProvisioningState.Ready, summaryAfterReady.RegistryProvisioningState);
        Assert.Equal(summaryBefore.OriginalSeedReviewFingerprint, summaryAfterReady.OriginalSeedReviewFingerprint);

        P3RecoveryActivationResult reconciled = await harness.Service.ConfirmP3RecoveryActivationAsync(
            new ConfirmP3RecoveryActivationRequest
            {
                CompanyId = cid,
                ConfirmedCompanyId = cid,
                ConfirmActivation = true,
                ExpectedReviewStateFingerprint = summaryAfterReady.OriginalSeedReviewFingerprint,
                Actor = actorA,
                Reason = "Post-F10 Already-Ready reconciliation"
            });
        Assert.Equal(P3RecoveryActivationStatus.ReconciledAlreadyReady, reconciled.Status);
        Assert.Equal(activated.AuthorizationAuditLogId, reconciled.AuthorizationAuditLogId);
        Assert.Equal(2, (await harness.AuditLogRepository.GetByEntityAsync(cid, "CompanyProvisioning", cid)).Count);

        // --- Real production FailClosedOperatorRecoveryAuthorizationPolicy rejects Branch 2 with ZERO writes ---
        CompanyProvisioningService productionFailClosedSvc = harness.CreateService(
            recoveryPolicy: new FailClosedOperatorRecoveryAuthorizationPolicy());
        BusinessRuleViolationException prodDeniedBranch2 = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => productionFailClosedSvc.ConfirmP3RecoveryActivationAsync(
                new ConfirmP3RecoveryActivationRequest
                {
                    CompanyId = cid,
                    ConfirmedCompanyId = cid,
                    ConfirmActivation = true,
                    ExpectedReviewStateFingerprint = summaryAfterReady.OriginalSeedReviewFingerprint,
                    Actor = actorA,
                    Reason = "Production v1 unauthenticated Branch 2"
                }));
        Assert.Equal("P3_CONTINUATION_POLICY_REJECTED", prodDeniedBranch2.ErrorCode);

        // --- Branch 2 Case 8: Inactive Ready company (is_active = 0) fails closed ---
        await harness.MarkCompanyInactiveInRegistryAsync(cid);
        BusinessRuleViolationException inactiveEx = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.ConfirmP3RecoveryActivationAsync(
                new ConfirmP3RecoveryActivationRequest
                {
                    CompanyId = cid,
                    ConfirmedCompanyId = cid,
                    ConfirmActivation = true,
                    ExpectedReviewStateFingerprint = summaryAfterReady.OriginalSeedReviewFingerprint,
                    Actor = actorA,
                    Reason = "Attempting P3 on inactive Ready company"
                }));
        Assert.Equal("P3_REGISTRY_INTENTIONALLY_DEACTIVATED_OR_INCONSISTENT", inactiveEx.ErrorCode);

        // --- Missing Registry row -> P3_REGISTRY_ROW_MISSING ---
        string missingId = CompanyIdValidator.CreateNewCompanyId();
        BusinessRuleViolationException missingEx = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.InspectP3RecoveryCandidateAsync(missingId));
        Assert.Equal("P3_REGISTRY_ROW_MISSING", missingEx.ErrorCode);

        // --- Normal Ready company (Shape A only, no ProvisionRepairAuthorized) -> P3_ALREADY_READY_MISSING_AUTHORIZATION_AUDIT right in Phase 1 ---
        string normalReadyId = CompanyIdValidator.CreateNewCompanyId();
        await harness.Service.ProvisionCompanyAsync(CreateValidRequest(normalReadyId, companyName: "Normal Ready Co"));

        BusinessRuleViolationException missingRepairAuditPhase1 = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => harness.Service.InspectP3RecoveryCandidateAsync(normalReadyId));
        Assert.Equal("P3_ALREADY_READY_MISSING_AUTHORIZATION_AUDIT", missingRepairAuditPhase1.ErrorCode);

        // --- Real production FailClosedOperatorRecoveryAuthorizationPolicy rejects Shape A Provisioning with ZERO writes ---
        string shapeAId = CompanyIdValidator.CreateNewCompanyId();
        CompanyProvisioningService stopShapeA = harness.CreateService(faultHook: (stage, id) =>
        {
            if (stage == ProvisioningFaultStage.AfterCompanyTx2BeforeRegistryTx3 && id == shapeAId)
            {
                throw new IOException("Stop at P3 Shape A.");
            }
        });
        await Assert.ThrowsAnyAsync<Exception>(() => stopShapeA.ProvisionCompanyAsync(CreateValidRequest(shapeAId, companyName: "Prod FailClosed Shape A Co")));
        P3RecoveryReviewSummary shapeASummary = await productionFailClosedSvc.InspectP3RecoveryCandidateAsync(shapeAId);

        BusinessRuleViolationException prodDeniedShapeA = await Assert.ThrowsAsync<BusinessRuleViolationException>(
            () => productionFailClosedSvc.ConfirmP3RecoveryActivationAsync(
                new ConfirmP3RecoveryActivationRequest
                {
                    CompanyId = shapeAId,
                    ConfirmedCompanyId = shapeAId,
                    ConfirmActivation = true,
                    ExpectedReviewStateFingerprint = shapeASummary.OriginalSeedReviewFingerprint,
                    Actor = actorA,
                    Reason = "Production v1 unauthenticated Shape A"
                }));
        Assert.Equal("P3_OPERATOR_AUTHORIZATION_DENIED", prodDeniedShapeA.ErrorCode);
        Assert.Equal(CompanyProvisioningState.Provisioning, (await harness.Service.GetCompanyByIdAsync(shapeAId))!.ProvisioningState);
        Assert.Single(await harness.AuditLogRepository.GetByEntityAsync(shapeAId, "CompanyProvisioning", shapeAId));
    }

    [Fact]
    public async Task ProvisionCompanyAsync_MandatoryReason_RejectsNullEmptyAndWhitespaceBeforeLock_AndPreservesExplicitNormalizedReasonInProvisionSeededAudit()
    {
        using ProvisioningTestHarness harness = new(BaseSeedUtc);
        CountingWorkspaceLock spyLock = new(harness.WorkspaceLock);
        CompanyProvisioningService serviceWithSpyLock = harness.CreateService(workspaceLockOverride: spyLock);

        // 1. Null, empty, and whitespace-only reasons MUST fail closed BEFORE acquiring IWorkspaceLock or creating any DB files.
        string[] blankReasons = [null!, "", "   ", "  \t  "];
        foreach (string blankReason in blankReasons)
        {
            string rejectedId = CompanyIdValidator.CreateNewCompanyId();
            ProvisionCompanyRequest invalidReq = CreateValidRequest(rejectedId, reason: blankReason);

            ApplicationValidationException ex = await Assert.ThrowsAsync<ApplicationValidationException>(
                () => serviceWithSpyLock.ProvisionCompanyAsync(invalidReq));

            Assert.Equal("PROVISIONING_REASON_REQUIRED", ex.ErrorCode);
            Assert.Equal("Reason", ex.FieldName);
            Assert.Null(ex.InnerException);
            Assert.Empty(ex.Data);
            Assert.Equal(0, spyLock.AcquireCallCount);
            Assert.False(File.Exists(harness.Options.RegistryDatabasePath));
            Assert.False(File.Exists(harness.Options.PathGuard.GetCompanyDatabasePath(rejectedId)));
        }

        // 2. Control characters and over-length reasons MUST also fail closed BEFORE lock acquisition.
        ApplicationValidationException controlEx = await Assert.ThrowsAsync<ApplicationValidationException>(
            () => serviceWithSpyLock.ProvisionCompanyAsync(
                CreateValidRequest(CompanyIdValidator.CreateNewCompanyId(), reason: "Line1\nLine2")));
        Assert.Equal("AUDIT_METADATA_INVALID", controlEx.ErrorCode);
        Assert.Equal("Reason", controlEx.FieldName);
        Assert.Equal(0, spyLock.AcquireCallCount);

        ApplicationValidationException tooLongEx = await Assert.ThrowsAsync<ApplicationValidationException>(
            () => serviceWithSpyLock.ProvisionCompanyAsync(
                CreateValidRequest(CompanyIdValidator.CreateNewCompanyId(), reason: new string('X', 501))));
        Assert.Equal("AUDIT_METADATA_INVALID", tooLongEx.ErrorCode);
        Assert.Equal("Reason", tooLongEx.FieldName);
        Assert.Equal(0, spyLock.AcquireCallCount);
        Assert.False(File.Exists(harness.Options.RegistryDatabasePath));

        // 3. Valid explicit caller-supplied reason (with surrounding spaces and decomposed Unicode e + U+0301)
        //    is trimmed + NFC-normalized and preserved verbatim in the ProvisionSeeded audit record.
        string validCompanyId = CompanyIdValidator.CreateNewCompanyId();
        const string rawExplicitReason = "  Initial onboarding for Cafe\u0301 Books FY26  ";
        const string expectedNormalizedReason = "Initial onboarding for Caf\u00E9 Books FY26";

        ProvisionCompanyResult provisioned = await serviceWithSpyLock.ProvisionCompanyAsync(
            CreateValidRequest(validCompanyId, companyName: "Cafe Books Pvt Ltd", reason: rawExplicitReason));

        Assert.Equal(CompanyProvisioningState.Ready, provisioned.RegistryEntry.ProvisioningState);
        Assert.True(spyLock.AcquireCallCount >= 1);

        IReadOnlyList<AuditLogRecord> audits = await harness.AuditLogRepository.GetByEntityAsync(
            validCompanyId,
            "CompanyProvisioning",
            validCompanyId);
        AuditLogRecord seedAudit = Assert.Single(audits);
        Assert.Equal("ProvisionSeeded", seedAudit.Operation);
        Assert.Equal(expectedNormalizedReason, seedAudit.Reason);
        Assert.Equal("owner-local", seedAudit.OperatorId);
    }

    private static ProvisionCompanyRequest CreateValidRequest(
        string companyId,
        string companyName = "Test Enterprise Pvt Ltd",
        PartyEntityType entityType = PartyEntityType.Company,
        GstRegistrationType gstType = GstRegistrationType.Regular,
        string? gstin = null,
        string? pan = null,
        string? tan = null,
        string stateCode = "27",
        string countryCode = "IN",
        string currencyCode = "INR",
        string invoiceDisplayJson = "{}",
        string fyLabel = "FY 2026-27",
        DateOnly? fyStart = null,
        DateOnly? fyEnd = null,
        string operatorId = "owner-local",
        string reason = "InitialCompanyProvisioning") =>
        new()
        {
            CompanyId = companyId,
            CompanyName = companyName,
            TradeName = companyName,
            EntityType = entityType,
            GstRegistrationType = gstType,
            Gstin = gstin,
            Pan = pan,
            Tan = tan,
            StateCode = stateCode,
            CountryCode = countryCode,
            DefaultCurrencyCode = currencyCode,
            InvoiceDisplayJson = invoiceDisplayJson,
            InitialFinancialYearLabel = fyLabel,
            InitialFinancialYearStartDate = fyStart ?? new DateOnly(2026, 4, 1),
            InitialFinancialYearEndDate = fyEnd ?? new DateOnly(2027, 3, 31),
            OperatorId = operatorId,
            Reason = reason
        };

    private static async Task<long> ExecuteScalarInt64Async(SqliteConnection conn, string sql)
    {
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static async Task ExecuteNonQueryAsync(
        SqliteConnection conn,
        string sql,
        params (string Name, object? Value)[] parameters)
    {
        await using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach ((string name, object? value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        await cmd.ExecuteNonQueryAsync();
    }

    private sealed class FakeTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;

        public void SetUtcNow(DateTimeOffset utcNow) => _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;
    }

    private sealed class TestRecoveryAuthorizationPolicy : IOperatorRecoveryAuthorizationPolicy
    {
        public bool AllowInitial { get; set; } = true;

        public bool AllowContinuation { get; set; } = true;

        public Task<OperatorRecoveryAuthorizationDecision> AuthorizeInitialActivationAsync(
            OperatorRecoveryActivationAuthorizationContext context,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(AllowInitial
                ? OperatorRecoveryAuthorizationDecision.Authorized(
                    authenticationVerified: context.Actor.IdentitySource == AuditActorIdentitySource.AuthenticatedUser,
                    authorizationMechanism: "TestOnlyVerifiedRecoveryPolicy")
                : OperatorRecoveryAuthorizationDecision.Denied("P3_OPERATOR_AUTHORIZATION_DENIED", "TestOnlyVerifiedRecoveryPolicy"));

        public Task<OperatorRecoveryAuthorizationDecision> EvaluateRetryContinuationAsync(
            OperatorRecoveryContinuationContext context,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(AllowContinuation
                ? OperatorRecoveryAuthorizationDecision.Authorized(
                    authenticationVerified: context.RetryActor.IdentitySource == AuditActorIdentitySource.AuthenticatedUser,
                    authorizationMechanism: "TestOnlyVerifiedRecoveryPolicy")
                : OperatorRecoveryAuthorizationDecision.Denied("P3_CONTINUATION_POLICY_REJECTED", "TestOnlyVerifiedRecoveryPolicy"));
    }

    private sealed class CountingWorkspaceLock(IWorkspaceLock inner) : IWorkspaceLock
    {
        private int _acquireCallCount;

        public int AcquireCallCount => Volatile.Read(ref _acquireCallCount);

        public bool OwnsActiveHandle(IWorkspaceLockHandle handle) => inner.OwnsActiveHandle(handle);

        public Task<IWorkspaceLockHandle> AcquireAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _acquireCallCount);
            return inner.AcquireAsync(timeout, cancellationToken);
        }
    }

    private sealed class CommitUncertainInjectingUowFactory(
        IUnitOfWorkFactory inner,
        int triggerOnWriteCallNumber,
        bool commitBeforeThrowing) : IUnitOfWorkFactory
    {
        private int _writeCallCount;

        public int RollbackCallsOnTriggeredUow { get; private set; }

        public Task<IUnitOfWork> CreateRegistryUnitOfWorkAsync(CancellationToken cancellationToken = default) =>
            WrapAsync(inner.CreateRegistryUnitOfWorkAsync(cancellationToken));

        public Task<IUnitOfWork> CreateRegistryUnitOfWorkAsync(IWorkspaceLockHandle heldLockHandle, CancellationToken cancellationToken = default) =>
            WrapAsync(inner.CreateRegistryUnitOfWorkAsync(heldLockHandle, cancellationToken));

        public Task<IUnitOfWork> CreateCompanyUnitOfWorkAsync(string companyId, CancellationToken cancellationToken = default) =>
            WrapAsync(inner.CreateCompanyUnitOfWorkAsync(companyId, cancellationToken));

        public Task<IUnitOfWork> CreateCompanyUnitOfWorkAsync(string companyId, IWorkspaceLockHandle heldLockHandle, CancellationToken cancellationToken = default) =>
            WrapAsync(inner.CreateCompanyUnitOfWorkAsync(companyId, heldLockHandle, cancellationToken));

        private async Task<IUnitOfWork> WrapAsync(Task<IUnitOfWork> innerTask)
        {
            IUnitOfWork real = await innerTask.ConfigureAwait(false);
            int callNo = Interlocked.Increment(ref _writeCallCount);
            if (callNo == triggerOnWriteCallNumber)
            {
                return new CommitUncertainProxyUnitOfWork(
                    real,
                    commitBeforeThrowing,
                    onRollback: () => RollbackCallsOnTriggeredUow++);
            }

            return real;
        }
    }

    private sealed class CommitUncertainProxyUnitOfWork(
        IUnitOfWork inner,
        bool commitBeforeThrowing,
        Action onRollback) : IUnitOfWork, ISqliteTransactionContext
    {
        private readonly ISqliteTransactionContext _innerContext = SqliteTransactionContextAccessor.GetRequiredContext(inner);
        private UnitOfWorkTransactionOutcome? _outcomeOverride;

        public DatabaseKind DatabaseKind => inner.DatabaseKind;

        public string? CompanyId => inner.CompanyId;

        public bool HasActiveTransaction => inner.HasActiveTransaction;

        public bool IsCompleted => inner.IsCompleted;

        public UnitOfWorkTransactionOutcome LastTransactionOutcome =>
            _outcomeOverride ?? inner.LastTransactionOutcome;

        public SqliteConnection Connection => _innerContext.Connection;

        public SqliteTransaction? Transaction => _innerContext.Transaction;

        public SqliteCommand CreateCommand(string commandText) => _innerContext.CreateCommand(commandText);

        public Task BeginImmediateAsync(CancellationToken cancellationToken = default) =>
            inner.BeginImmediateAsync(cancellationToken);

        public async Task CommitAsync(CancellationToken cancellationToken = default)
        {
            if (commitBeforeThrowing)
            {
                await inner.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await inner.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }

            _outcomeOverride = UnitOfWorkTransactionOutcome.CommitUncertain;
            throw new PersistenceException(
                "Simulated uncertain commit fault.",
                inner.DatabaseKind,
                "CommitAsync",
                sqliteErrorCode: 10);
        }

        public Task RollbackAsync(CancellationToken cancellationToken = default)
        {
            onRollback();
            return inner.RollbackAsync(cancellationToken);
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class InMemoryLoggerFactory : ILoggerFactory
    {
        private readonly List<string> _entries = [];

        public IReadOnlyList<string> Entries => _entries;

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public ILogger CreateLogger(string categoryName) => new ListLogger(_entries);

        public void Dispose()
        {
        }

        private sealed class ListLogger(List<string> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                entries.Add(formatter(state, exception));
            }
        }
    }

    private sealed class ProvisioningTestHarness : IDisposable
    {
        private readonly string _root;

        public ProvisioningTestHarness(
            DateTimeOffset initialUtc,
            IOperatorRecoveryAuthorizationPolicy? recoveryPolicy = null,
            ProvisioningFaultHook? faultHook = null)
            : this(new FakeTimeProvider(initialUtc), recoveryPolicy, faultHook)
        {
        }

        public ProvisioningTestHarness(
            TimeProvider timeProvider,
            IOperatorRecoveryAuthorizationPolicy? recoveryPolicy = null,
            ProvisioningFaultHook? faultHook = null)
        {
            _root = Path.Combine(Path.GetTempPath(), $"ld_p101d_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_root);

            TimeProvider = timeProvider;
            LoggerFactory = new InMemoryLoggerFactory();
            Options = new SqliteWorkspaceOptions(_root);
            ConnectionFactory = new SqliteConnectionFactory(Options);
            WorkspaceLock = new WorkspaceMutexLock(Options);
            MigrationRunner = new SqliteMigrationRunner(Options, ConnectionFactory, WorkspaceLock, appVersion: "1.0.0-test");
            RecoveryService = new WorkspaceRecoveryService(Options, ConnectionFactory, WorkspaceLock, MigrationRunner);
            UnitOfWorkFactory = new SqliteUnitOfWorkFactory(Options, ConnectionFactory, WorkspaceLock, MigrationRunner);
            CompanyRegistryRepository = new CompanyRegistryRepository(ConnectionFactory, UnitOfWorkFactory);
            ProvisioningStore = new CompanyProvisioningRegistryStore(Options, ConnectionFactory, UnitOfWorkFactory);
            CompanyProfileRepository = new CompanyProfileRepository(UnitOfWorkFactory);
            AccountRepository = new AccountRepository(UnitOfWorkFactory);
            FinancialYearRepository = new FinancialYearRepository(UnitOfWorkFactory);
            DocumentSeriesRepository = new DocumentSeriesRepository(UnitOfWorkFactory);
            AuditLogRepository = new AuditLogRepository(UnitOfWorkFactory);
            Service = CreateService(recoveryPolicy, faultHook);
        }

        public TimeProvider TimeProvider { get; }

        public InMemoryLoggerFactory LoggerFactory { get; }

        public SqliteWorkspaceOptions Options { get; }

        public SqliteConnectionFactory ConnectionFactory { get; }

        public WorkspaceMutexLock WorkspaceLock { get; }

        public SqliteMigrationRunner MigrationRunner { get; }

        public WorkspaceRecoveryService RecoveryService { get; }

        public SqliteUnitOfWorkFactory UnitOfWorkFactory { get; }

        public CompanyRegistryRepository CompanyRegistryRepository { get; }

        internal CompanyProvisioningRegistryStore ProvisioningStore { get; }

        public CompanyProfileRepository CompanyProfileRepository { get; }

        public AccountRepository AccountRepository { get; }

        public FinancialYearRepository FinancialYearRepository { get; }

        public DocumentSeriesRepository DocumentSeriesRepository { get; }

        public AuditLogRepository AuditLogRepository { get; }

        public CompanyProvisioningService Service { get; }

        internal CompanyProvisioningService CreateService(
            IOperatorRecoveryAuthorizationPolicy? recoveryPolicy = null,
            ProvisioningFaultHook? faultHook = null,
            IUnitOfWorkFactory? uowFactoryOverride = null,
            IWorkspaceLock? workspaceLockOverride = null) =>
            new(
                workspaceLockOverride ?? WorkspaceLock,
                RecoveryService,
                MigrationRunner,
                uowFactoryOverride ?? UnitOfWorkFactory,
                CompanyRegistryRepository,
                ProvisioningStore,
                CompanyProfileRepository,
                AccountRepository,
                FinancialYearRepository,
                DocumentSeriesRepository,
                AuditLogRepository,
                recoveryPolicy ?? new FailClosedOperatorRecoveryAuthorizationPolicy(),
                TimeProvider,
                LoggerFactory.CreateLogger<CompanyProvisioningService>(),
                faultHook: faultHook);

        public async Task InsertRawProvisioningRowAsync(string companyId, string companyName)
        {
            await using SqliteConnection reg = await ConnectionFactory.OpenExistingRegistryWriteConnectionAsync();
            string now = WorkspaceOperationsJournal.FormatUtcTimestamp(TimeProvider.GetUtcNow());
            await ExecuteNonQueryAsync(
                reg,
                """
                INSERT INTO companies (
                    company_id, company_name, database_path, provisioning_state, is_active,
                    created_at, updated_at
                )
                VALUES (@Id, @Name, @Path, 'Provisioning', 0, @Now, @Now);
                """,
                ("@Id", companyId),
                ("@Name", companyName),
                ("@Path", $"Companies/{companyId}/company.db"),
                ("@Now", now));
        }

        public async Task MarkCompanyInactiveInRegistryAsync(string companyId)
        {
            await using SqliteConnection reg = await ConnectionFactory.OpenExistingRegistryWriteConnectionAsync();
            string now = WorkspaceOperationsJournal.FormatUtcTimestamp(TimeProvider.GetUtcNow());
            await ExecuteNonQueryAsync(
                reg,
                "UPDATE companies SET is_active = 0, updated_at = @Now WHERE company_id = @Id;",
                ("@Now", now),
                ("@Id", companyId));
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            LoggerFactory.Dispose();
            try
            {
                if (Directory.Exists(_root))
                {
                    Directory.Delete(_root, recursive: true);
                }
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }
}
