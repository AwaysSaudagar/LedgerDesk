using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Application.Abstractions.Services;
using LedgerDesk.Application.Services;
using LedgerDesk.DataAccess.Repositories;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Numeric;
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

public sealed class CompanySettingsServiceTests
{
    private const string CompanyIdA = "3fa85f64-5717-4562-b3fc-2c963f66afa6";
    private const string CompanyIdB = "1b9d6bcd-bbfd-4b2d-9b5d-ab8dfbbd4bed";
    private static readonly DateTimeOffset FixedUtcTime = new(2026, 6, 15, 10, 30, 0, TimeSpan.Zero);

    #region Group A — ApplicationExceptions & Sanitization (P101A_A01..A13)

    [Fact]
    public void P101A_A01_FromCode_ReturnsFixedCatalogMessage_WithMatchingErrorCodeAndEmptyData()
    {
        ApplicationServiceException ex = ApplicationServiceException.FromCode("SETTINGS_TRANSACTION_OUTCOME_UNKNOWN");
        Assert.Equal("SETTINGS_TRANSACTION_OUTCOME_UNKNOWN", ex.ErrorCode);
        Assert.Contains("Do not automatically retry", ex.Message, StringComparison.Ordinal);
        Assert.Null(ex.InnerException);
        Assert.Empty(ex.Data);
        Assert.True(ApplicationServiceException.IsKnownErrorCode("SETTINGS_OPERATION_FAILED"));
        Assert.False(ApplicationServiceException.IsKnownErrorCode("UNLISTED_CODE"));
    }

    [Fact]
    public void P101A_A02_UnknownOrNullErrorCode_ThrowsArgumentOutOfRangeException()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ApplicationServiceException.FromCode("NOT_IN_CATALOG"));
        Assert.Throws<ArgumentOutOfRangeException>(() => ApplicationServiceException.FromCode(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => ApplicationValidationException.Create("NOT_IN_CATALOG"));
        Assert.Throws<ArgumentOutOfRangeException>(() => BusinessRuleViolationException.Create("NOT_IN_CATALOG"));
    }

    [Fact]
    public void P101A_A03_ApplicationValidationException_EnforcesIdentifierOnlyFieldName()
    {
        ApplicationValidationException valid = ApplicationValidationException.Create("SETTING_VALUE_INVALID", "SettingValue");
        Assert.Equal("SETTING_VALUE_INVALID", valid.ErrorCode);
        Assert.Equal("SettingValue", valid.FieldName);
        Assert.Null(valid.InnerException);

        Assert.Throws<ArgumentException>(() => ApplicationValidationException.Create("SETTING_VALUE_INVALID", "SettingValue; DROP TABLE"));
        Assert.Throws<ArgumentException>(() => ApplicationValidationException.Create("SETTING_VALUE_INVALID", "123Invalid"));
        Assert.Throws<ArgumentException>(() => ApplicationValidationException.Create("SETTING_VALUE_INVALID", "field with spaces"));
    }

    [Fact]
    public void P101A_A04_BusinessRuleViolationException_EnforcesUppercaseRuleCode()
    {
        BusinessRuleViolationException valid = BusinessRuleViolationException.Create("BUSINESS_RULE_VIOLATION", "RULE_01_LOCKED");
        Assert.Equal("BUSINESS_RULE_VIOLATION", valid.ErrorCode);
        Assert.Equal("RULE_01_LOCKED", valid.RuleCode);
        Assert.Null(valid.InnerException);

        Assert.Throws<ArgumentException>(() => BusinessRuleViolationException.Create("BUSINESS_RULE_VIOLATION", "lowercase_rule"));
        Assert.Throws<ArgumentException>(() => BusinessRuleViolationException.Create("BUSINESS_RULE_VIOLATION", "RULE WITH SPACE"));
    }

    [Fact]
    public void P101A_A05_EntityNotFoundException_EnforcesPascalEntityTypeAndSafeEntityKey_NeverInterpolatesKey()
    {
        string token = CompanySettingRedactionPolicy.FormatPseudonymizedKey("invoice.prefix");
        EntityNotFoundException numeric = EntityNotFoundException.Create("Voucher", "42");
        EntityNotFoundException uuid = EntityNotFoundException.Create("Company", CompanyIdA);
        EntityNotFoundException hashed = EntityNotFoundException.Create("CompanySetting", token);

        Assert.Equal("ENTITY_NOT_FOUND", numeric.ErrorCode);
        Assert.Equal("Voucher", numeric.EntityType);
        Assert.Equal("42", numeric.EntityKey);
        Assert.DoesNotContain("42", numeric.Message, StringComparison.Ordinal);
        Assert.Equal(CompanyIdA, uuid.EntityKey);
        Assert.DoesNotContain(CompanyIdA, uuid.Message, StringComparison.Ordinal);
        Assert.Equal(token, hashed.EntityKey);
        Assert.DoesNotContain(token, hashed.Message, StringComparison.Ordinal);

        Assert.Throws<ArgumentException>(() => EntityNotFoundException.Create("lowercaseType", "1"));
        Assert.Throws<ArgumentException>(() => EntityNotFoundException.Create("CompanySetting", "raw.secret.key"));
    }

    [Fact]
    public void P101A_A06_FinancialYearLockedException_EnforcesPositiveIdAndFixedCatalogMessage()
    {
        FinancialYearLockedException ex = FinancialYearLockedException.Create(7);
        Assert.Equal("FY_LOCKED", ex.ErrorCode);
        Assert.Equal(7L, ex.FinancialYearId);
        Assert.Null(ex.InnerException);
        Assert.DoesNotContain("7", ex.Message, StringComparison.Ordinal);

        Assert.Throws<ArgumentOutOfRangeException>(() => FinancialYearLockedException.Create(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => FinancialYearLockedException.Create(-5));
    }

    [Fact]
    public void P101A_A07_PublicFactories_DiscardAllCallerSuppliedInnerExceptions_IncludingPersistenceAndAppTypes()
    {
        IOException rawIo = new(@"C:\SecretPath\company.db");
        SqliteException rawSqlite = new("SQLite Error 1: 'SECRET_SQL_A07'", 1, 1);
        AggregateException rawAggregate = new(new InvalidOperationException("SECRET_AGG_A07"));
        PersistenceException persistence = new("Safe persistence message.", DatabaseKind.Company, "TestOp", 5, 5, isTransient: true);
        ApplicationServiceException existingApp = ApplicationServiceException.FromCode("SETTINGS_STORAGE_IO_FAILED");

        Exception[] callerInners = [rawIo, rawSqlite, rawAggregate, persistence, existingApp];

        foreach (Exception inner in callerInners)
        {
            ApplicationServiceException fromCode = ApplicationServiceException.FromCode("SETTINGS_OPERATION_FAILED", inner);
            Assert.Equal("SETTINGS_OPERATION_FAILED", fromCode.ErrorCode);
            Assert.Null(fromCode.InnerException);
            Assert.Empty(fromCode.Data);

            BusinessRuleViolationException businessRule = BusinessRuleViolationException.Create("BUSINESS_RULE_VIOLATION", "RULE_A07", inner);
            Assert.Equal("BUSINESS_RULE_VIOLATION", businessRule.ErrorCode);
            Assert.Equal("RULE_A07", businessRule.RuleCode);
            Assert.Null(businessRule.InnerException);
            Assert.Empty(businessRule.Data);
        }

        ApplicationServiceException strippedIo = ApplicationServiceException.FromCode("SETTINGS_OPERATION_FAILED", rawIo);
        Assert.DoesNotContain("SecretPath", strippedIo.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void P101A_A08_Reflection_NoApplicationExceptionExposesPublicArbitraryMessageConstructor()
    {
        Type[] exceptionTypes =
        [
            typeof(ApplicationServiceException),
            typeof(ApplicationValidationException),
            typeof(BusinessRuleViolationException),
            typeof(EntityNotFoundException),
            typeof(FinancialYearLockedException)
        ];

        foreach (Type type in exceptionTypes)
        {
            ConstructorInfo[] publicCtors = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
            Assert.Empty(publicCtors);
        }
    }

    [Fact]
    public void P101A_A09_AllSealedApplicationExceptions_ExposeEmptyDataAndNullInnerByDefault()
    {
        ApplicationServiceException[] instances =
        [
            ApplicationServiceException.FromCode("SETTINGS_STORAGE_IO_FAILED"),
            ApplicationValidationException.Create("SETTING_VALUE_INVALID", "SettingValue"),
            BusinessRuleViolationException.Create("BUSINESS_RULE_VIOLATION", "RULE_TEST"),
            EntityNotFoundException.Create("Company", CompanyIdA),
            FinancialYearLockedException.Create(1)
        ];

        foreach (ApplicationServiceException ex in instances)
        {
            Assert.Null(ex.InnerException);
            Assert.Empty(ex.Data);
            Assert.False(string.IsNullOrWhiteSpace(ex.ErrorCode));
            Assert.False(string.IsNullOrWhiteSpace(ex.Message));
        }
    }

    [Fact]
    public void P101A_A10_ToString_ContainsNoSqlPathsOrSecretsWhenUnsafeInnerPassed()
    {
        const string secretSql = "SELECT secret_key FROM company_settings WHERE setting_value = 'TOP_SECRET'";
        const string secretPath = @"C:\PrivateTenant\company.db";
        InvalidOperationException raw = new($"{secretSql} | {secretPath}");

        BusinessRuleViolationException ex = BusinessRuleViolationException.Create("BUSINESS_RULE_VIOLATION", "NO_LEAK", raw);
        string rendered = ex.ToString();

        Assert.Null(ex.InnerException);
        Assert.DoesNotContain(secretSql, rendered, StringComparison.Ordinal);
        Assert.DoesNotContain(secretPath, rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("TOP_SECRET", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public void P101A_A11_PublicFactories_PersistenceExceptionWithUntrustedMessageAndUnsafeNestedInner_CannotEscape()
    {
        const string untrustedPersistenceMessage = "UNTRUSTED_PERSISTENCE_SQL_SELECT_PAN_ABCDE1234F";
        const string nestedSecretPath = @"C:\SecretTenant\Nested\company.db";
        const string nestedSecretToken = "NESTED_PROVIDER_SECRET_TOKEN_999";

        IOException nestedUnsafeInner = new($"Failed I/O at {nestedSecretPath} ({nestedSecretToken})");
        PersistenceBusyException untrustedPersistence = new(
            untrustedPersistenceMessage,
            DatabaseKind.Company,
            "UnsafeOp",
            5,
            5,
            nestedUnsafeInner);

        ApplicationServiceException fromCode = ApplicationServiceException.FromCode("SETTINGS_OPERATION_FAILED", untrustedPersistence);
        Assert.Equal("SETTINGS_OPERATION_FAILED", fromCode.ErrorCode);
        Assert.Null(fromCode.InnerException);
        Assert.Empty(fromCode.Data);
        AssertNoSentinels(fromCode.Message, [untrustedPersistenceMessage, nestedSecretPath, nestedSecretToken]);
        AssertNoSentinels(fromCode.ToString(), [untrustedPersistenceMessage, nestedSecretPath, nestedSecretToken]);

        BusinessRuleViolationException businessRule = BusinessRuleViolationException.Create(
            "BUSINESS_RULE_VIOLATION",
            "RULE_NO_PERSISTENCE_LEAK",
            untrustedPersistence);
        Assert.Equal("BUSINESS_RULE_VIOLATION", businessRule.ErrorCode);
        Assert.Equal("RULE_NO_PERSISTENCE_LEAK", businessRule.RuleCode);
        Assert.Null(businessRule.InnerException);
        Assert.Empty(businessRule.Data);
        AssertNoSentinels(businessRule.Message, [untrustedPersistenceMessage, nestedSecretPath, nestedSecretToken]);
        AssertNoSentinels(businessRule.ToString(), [untrustedPersistenceMessage, nestedSecretPath, nestedSecretToken]);
    }

    [Fact]
    public void P101A_A12_PublicFactories_NestedApplicationServiceExceptionChainWithUntrustedInner_CannotEscape_AndExternalSubclassingClosed()
    {
        const string untrustedSql = "SELECT secret_value FROM company_settings WHERE key='smtp.api_key'";
        const string untrustedPath = @"C:\SecretTenant\Chain\registry.db";

        PersistenceCorruptionException deepPersistence = new(
            untrustedSql,
            DatabaseKind.Registry,
            "ChainOp",
            11,
            11,
            new IOException(untrustedPath));

        ApplicationServiceException innerApp = ApplicationServiceException.FromCode("SETTINGS_STORAGE_IO_FAILED", deepPersistence);
        ApplicationServiceException outerApp = ApplicationServiceException.FromCode("SETTINGS_OPERATION_FAILED", innerApp);
        BusinessRuleViolationException outerRule = BusinessRuleViolationException.Create("BUSINESS_RULE_VIOLATION", "RULE_CHAIN", outerApp);

        Assert.Null(innerApp.InnerException);
        Assert.Null(outerApp.InnerException);
        Assert.Null(outerRule.InnerException);

        foreach (ApplicationServiceException ex in new[] { innerApp, outerApp, outerRule })
        {
            AssertNoSentinels(ex.Message, [untrustedSql, untrustedPath]);
            AssertNoSentinels(ex.ToString(), [untrustedSql, untrustedPath]);
        }

        // Reflection check: ApplicationServiceException hierarchy exposes zero public or externally derivable protected constructors.
        Type[] exceptionTypes =
        [
            typeof(ApplicationServiceException),
            typeof(ApplicationValidationException),
            typeof(BusinessRuleViolationException),
            typeof(EntityNotFoundException),
            typeof(FinancialYearLockedException)
        ];

        foreach (Type type in exceptionTypes)
        {
            ConstructorInfo[] allCtors = type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            foreach (ConstructorInfo ctor in allCtors)
            {
                Assert.False(ctor.IsPublic, $"{type.Name} must not expose public constructors.");
                Assert.False(ctor.IsFamily, $"{type.Name} must not expose externally derivable protected constructors.");
                Assert.False(ctor.IsFamilyOrAssembly, $"{type.Name} must not expose protected internal constructors.");
            }
        }
    }

    [Fact]
    public async Task P101A_A13_CompanySettingsService_PreservesSafeBehaviorWhenNestedOrDataTaintedApplicationExceptionsAreThrown()
    {
        const string secretSql = "SELECT secret_col FROM company_settings WHERE token='SECRET_A13'";
        const string secretPath = @"C:\SecretTenant\A13\company.db";
        const string secretDataVal = "SECRET_EXCEPTION_DATA_PAYLOAD_A13";
        string[] sentinels = [secretSql, secretPath, secretDataVal, "smtp.secret_a13", "VAL_A13"];

        // 1. BusinessRuleViolationException constructed with untrusted PersistenceException + nested IOException
        PersistenceBusyException untrustedInner = new(secretSql, DatabaseKind.Company, "Op", 5, 5, new IOException(secretPath));
        BusinessRuleViolationException ruleWithUntrustedInner = BusinessRuleViolationException.Create("BUSINESS_RULE_VIOLATION", "RULE_A13", untrustedInner);
        ruleWithUntrustedInner.Data["leaked"] = secretDataVal;

        (CompanySettingsService svc1, IUnitOfWork uow1, CapturingLogger<CompanySettingsService> log1) = CreateMockedMutationService(
            onSettingsUpsert: _ => throw ruleWithUntrustedInner);

        BusinessRuleViolationException thrown1 = await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            svc1.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "smtp.secret_a13", "VAL_A13", CompanySettingValueType.String)));

        Assert.Equal("BUSINESS_RULE_VIOLATION", thrown1.ErrorCode);
        Assert.Equal("RULE_A13", thrown1.RuleCode);
        Assert.Null(thrown1.InnerException);
        Assert.Empty(thrown1.Data);
        AssertNoSentinels(thrown1.Message, sentinels);
        AssertNoSentinels(thrown1.ToString(), sentinels);
        await uow1.Received(1).RollbackAsync(CancellationToken.None);
        await uow1.Received(1).DisposeAsync();
        AssertLogsClean(log1, sentinels);

        // 2. Base ApplicationServiceException constructed with untrusted inner + tainted Data
        ApplicationServiceException appWithUntrustedInner = ApplicationServiceException.FromCode("SETTINGS_STORAGE_IO_FAILED", untrustedInner);
        appWithUntrustedInner.Data["leaked"] = secretDataVal;

        (CompanySettingsService svc2, IUnitOfWork uow2, CapturingLogger<CompanySettingsService> log2) = CreateMockedMutationService(
            onSettingsUpsert: _ => throw appWithUntrustedInner);

        ApplicationServiceException thrown2 = await Assert.ThrowsAsync<ApplicationServiceException>(() =>
            svc2.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "smtp.secret_a13", "VAL_A13", CompanySettingValueType.String)));

        Assert.Equal("SETTINGS_STORAGE_IO_FAILED", thrown2.ErrorCode);
        Assert.Null(thrown2.InnerException);
        Assert.Empty(thrown2.Data);
        AssertNoSentinels(thrown2.Message, sentinels);
        AssertNoSentinels(thrown2.ToString(), sentinels);
        await uow2.Received(1).RollbackAsync(CancellationToken.None);
        await uow2.Received(1).DisposeAsync();
        AssertLogsClean(log2, sentinels);
    }

    #endregion

    #region Group B — AuditPayloadSerializer (P101A_B01..B18)

    [Fact]
    public void P101A_B01_RecursiveOrdinalPropertySorting_IsDeterministic()
    {
        string raw = """{"z":1,"A":2,"a":{"d":4,"B":3,"a":2},"_k":5}""";
        string canonical = AuditPayloadSerializer.CanonicalizeJson(raw);
        // Ordinal order: 'A'(65) < '_'(95) < 'a'(97) < 'z'(122); nested: 'B'(66) < 'a'(97) < 'd'(100)
        Assert.Equal("""{"A":2,"_k":5,"a":{"B":3,"a":2,"d":4},"z":1}""", canonical);
    }

    [Fact]
    public void P101A_B02_ArrayElementOrderIsPreserved_WhileNestedObjectsAreSorted()
    {
        string raw = """[{"b":2,"a":1},{"y":9,"x":8},3,true,null]""";
        string canonical = AuditPayloadSerializer.CanonicalizeJson(raw);
        Assert.Equal("""[{"a":1,"b":2},{"x":8,"y":9},3,true,null]""", canonical);
    }

    [Fact]
    public void P101A_B03_NullEmptyDateOnlyDateTimeOffsetEnumAndDomainNumerics_SerializeDeterministically()
    {
        Dictionary<string, object?> payload = new()
        {
            ["nullVal"] = null,
            ["emptyStr"] = string.Empty,
            ["date"] = new DateOnly(2026, 4, 1),
            ["ts"] = new DateTimeOffset(2026, 4, 1, 5, 30, 0, TimeSpan.FromHours(5.5)),
            ["enumVal"] = CompanySettingValueType.Json,
            ["money"] = Money.FromDecimal(123.40m),
            ["qty"] = Quantity.FromDecimal(5.5000m),
            ["rate"] = PercentageRate.FromPercentExact(18.0000m),
            ["tax"] = TaxAmount.ForIntraState(Money.FromDecimal(9.00m), Money.FromDecimal(9.00m))
        };

        string canonical = AuditPayloadSerializer.Serialize(payload);
        Assert.Equal(
            """{"date":"2026-04-01","emptyStr":"","enumVal":"Json","money":123.4,"nullVal":null,"qty":5.5,"rate":18,"tax":{"additionalCess":0,"cess":0,"cgst":9,"igst":0,"sgst":9},"ts":"2026-04-01T00:00:00.0000000Z"}""",
            canonical);
    }

    [Fact]
    public void P101A_B04_DuplicateObjectKeys_AreRejectedAtRootAndNestedLevels()
    {
        ApplicationValidationException rootDup = Assert.Throws<ApplicationValidationException>(
            () => AuditPayloadSerializer.CanonicalizeJson("""{"a":1,"a":2}"""));
        Assert.Equal("AUDIT_JSON_DUPLICATE_PROPERTY", rootDup.ErrorCode);

        ApplicationValidationException nestedDup = Assert.Throws<ApplicationValidationException>(
            () => AuditPayloadSerializer.CanonicalizeJson("""{"outer":{"k":1,"k":2}}"""));
        Assert.Equal("AUDIT_JSON_DUPLICATE_PROPERTY", nestedDup.ErrorCode);
    }

    [Fact]
    public void P101A_B05_ValidUnicodeAccepted_AndUnpairedSurrogatesRejected()
    {
        string valid = AuditPayloadSerializer.Serialize(new Dictionary<string, object?> { ["text"] = "Hello \u20B9 \U0001F4D2" });
        Assert.Contains("Hello", valid, StringComparison.Ordinal);

        string unpairedHigh = "abc\uD800def";
        ApplicationValidationException ex1 = Assert.Throws<ApplicationValidationException>(
            () => AuditPayloadSerializer.Serialize(new Dictionary<string, object?> { ["bad"] = unpairedHigh }));
        Assert.Equal("AUDIT_JSON_INVALID_UNICODE", ex1.ErrorCode);

        string unpairedLow = "abc\uDC00def";
        ApplicationValidationException ex2 = Assert.Throws<ApplicationValidationException>(
            () => AuditPayloadSerializer.CanonicalizeJson("{\"bad\":\"" + unpairedLow + "\"}"));
        Assert.Equal("AUDIT_JSON_INVALID_UNICODE", ex2.ErrorCode);
    }

    [Fact]
    public void P101A_B06_ExactDecimalScaleInvariance_MatchesAcrossRepresentations()
    {
        string a = AuditPayloadSerializer.Serialize(new Dictionary<string, object?> { ["v"] = 10.5000m });
        string b = AuditPayloadSerializer.Serialize(new Dictionary<string, object?> { ["v"] = 10.5m });
        string c = AuditPayloadSerializer.CanonicalizeJson("""{"v":10.5000000}""");
        Assert.Equal("""{"v":10.5}""", a);
        Assert.Equal(a, b);
        Assert.Equal(a, c);
    }

    [Fact]
    public void P101A_B07_NegativeZeroNormalizesToCanonicalZero()
    {
        Assert.Equal("""{"v":0}""", AuditPayloadSerializer.Serialize(new Dictionary<string, object?> { ["v"] = -0.000m }));
        Assert.Equal("""{"v":0}""", AuditPayloadSerializer.CanonicalizeJson("""{"v":-0.0}"""));
        Assert.Equal("""{"v":0}""", AuditPayloadSerializer.CanonicalizeJson("""{"v":-0e-5}"""));
    }

    [Fact]
    public void P101A_B08_IntegerAndWholeDecimalProduceIdenticalCanonicalToken()
    {
        string fromInt = AuditPayloadSerializer.Serialize(new Dictionary<string, object?> { ["n"] = 42 });
        string fromLong = AuditPayloadSerializer.Serialize(new Dictionary<string, object?> { ["n"] = 42L });
        string fromDec = AuditPayloadSerializer.Serialize(new Dictionary<string, object?> { ["n"] = 42.0000m });
        string fromJson = AuditPayloadSerializer.CanonicalizeJson("""{"n":4.2e1}""");

        Assert.Equal("""{"n":42}""", fromInt);
        Assert.Equal(fromInt, fromLong);
        Assert.Equal(fromInt, fromDec);
        Assert.Equal(fromInt, fromJson);
    }

    [Fact]
    public void P101A_B09_ScientificExponentsNormalizeEquivalently_Including10eMinus29And1eMinus28()
    {
        string a = AuditPayloadSerializer.CanonicalizeJson("""{"v":10e-29}""");
        string b = AuditPayloadSerializer.CanonicalizeJson("""{"v":1e-28}""");
        string c = AuditPayloadSerializer.Serialize(new Dictionary<string, object?> { ["v"] = 0.0000000000000000000000000001m });
        Assert.Equal("""{"v":0.0000000000000000000000000001}""", a);
        Assert.Equal(a, b);
        Assert.Equal(a, c);
    }

    [Fact]
    public void P101A_B10_DecimalMinAndMaxBoundaries_SerializeExactlyWithoutRounding()
    {
        string maxJson = AuditPayloadSerializer.Serialize(new Dictionary<string, object?> { ["max"] = decimal.MaxValue });
        string minJson = AuditPayloadSerializer.Serialize(new Dictionary<string, object?> { ["min"] = decimal.MinValue });
        Assert.Equal("""{"max":79228162514264337593543950335}""", maxJson);
        Assert.Equal("""{"min":-79228162514264337593543950335}""", minJson);
        Assert.Equal(maxJson, AuditPayloadSerializer.CanonicalizeJson(maxJson));
        Assert.Equal(minJson, AuditPayloadSerializer.CanonicalizeJson(minJson));
    }

    [Fact]
    public void P101A_B11_NumericOutOfRangeAndExcessiveExponentMagnitude_AreRejected()
    {
        ApplicationValidationException hugeExp = Assert.Throws<ApplicationValidationException>(
            () => AuditPayloadSerializer.CanonicalizeJson("""{"v":1e1001}"""));
        Assert.Equal("AUDIT_JSON_NUMERIC_OUT_OF_RANGE", hugeExp.ErrorCode);

        ApplicationValidationException tinyExp = Assert.Throws<ApplicationValidationException>(
            () => AuditPayloadSerializer.CanonicalizeJson("""{"v":1e-1001}"""));
        Assert.Equal("AUDIT_JSON_NUMERIC_OUT_OF_RANGE", tinyExp.ErrorCode);

        ApplicationValidationException beyondMax = Assert.Throws<ApplicationValidationException>(
            () => AuditPayloadSerializer.CanonicalizeJson("""{"v":79228162514264337593543950336}"""));
        Assert.Equal("AUDIT_JSON_NUMERIC_OUT_OF_RANGE", beyondMax.ErrorCode);

        ApplicationValidationException subScale = Assert.Throws<ApplicationValidationException>(
            () => AuditPayloadSerializer.CanonicalizeJson("""{"v":1e-29}"""));
        Assert.Equal("AUDIT_JSON_NUMERIC_OUT_OF_RANGE", subScale.ErrorCode);
    }

    [Fact]
    public void P101A_B12_FloatAndDoubleTypes_AndNonFiniteValues_AreRejected()
    {
        ApplicationValidationException fEx = Assert.Throws<ApplicationValidationException>(
            () => AuditPayloadSerializer.Serialize(new Dictionary<string, object?> { ["f"] = 1.5f }));
        Assert.Equal("AUDIT_JSON_UNSUPPORTED_NUMERIC_TYPE", fEx.ErrorCode);

        ApplicationValidationException dEx = Assert.Throws<ApplicationValidationException>(
            () => AuditPayloadSerializer.Serialize(new Dictionary<string, object?> { ["d"] = 1.5d }));
        Assert.Equal("AUDIT_JSON_UNSUPPORTED_NUMERIC_TYPE", dEx.ErrorCode);

        ApplicationValidationException nanEx = Assert.Throws<ApplicationValidationException>(
            () => AuditPayloadSerializer.Serialize(new Dictionary<string, object?> { ["n"] = double.NaN }));
        Assert.Equal("AUDIT_JSON_NON_FINITE_NUMBER", nanEx.ErrorCode);

        ApplicationValidationException infEx = Assert.Throws<ApplicationValidationException>(
            () => AuditPayloadSerializer.Serialize(new Dictionary<string, object?> { ["i"] = float.PositiveInfinity }));
        Assert.Equal("AUDIT_JSON_NON_FINITE_NUMBER", infEx.ErrorCode);
    }

    [Fact]
    public void P101A_B13_UnsupportedTypesUndefinedEnumsAndReferenceCycles_AreRejected()
    {
        ApplicationValidationException dtEx = Assert.Throws<ApplicationValidationException>(
            () => AuditPayloadSerializer.Serialize(new Dictionary<string, object?> { ["dt"] = DateTime.UtcNow }));
        Assert.Equal("AUDIT_JSON_UNSUPPORTED_TYPE", dtEx.ErrorCode);

        ApplicationValidationException enumEx = Assert.Throws<ApplicationValidationException>(
            () => AuditPayloadSerializer.Serialize(new Dictionary<string, object?> { ["e"] = (CompanySettingValueType)999 }));
        Assert.Equal("AUDIT_JSON_INVALID_ENUM", enumEx.ErrorCode);

        Dictionary<string, object?> cyclic = [];
        cyclic["self"] = cyclic;
        ApplicationValidationException cycleEx = Assert.Throws<ApplicationValidationException>(
            () => AuditPayloadSerializer.Serialize(cyclic));
        Assert.Equal("AUDIT_JSON_CYCLE_DETECTED", cycleEx.ErrorCode);
    }

    [Fact]
    public void P101A_B14_CultureInvariance_ProducesIdenticalBytesAcrossEnUsDeDeFrFrTrTr()
    {
        string[] cultures = ["en-US", "de-DE", "fr-FR", "tr-TR"];
        CultureInfo originalCulture = CultureInfo.CurrentCulture;
        CultureInfo originalUiCulture = CultureInfo.CurrentUICulture;

        try
        {
            List<string> outputs = [];
            foreach (string name in cultures)
            {
                CultureInfo ci = CultureInfo.GetCultureInfo(name);
                CultureInfo.CurrentCulture = ci;
                CultureInfo.CurrentUICulture = ci;

                string json = AuditPayloadSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["Index"] = 1234.560m,
                    ["invoice"] = new DateOnly(2026, 12, 31),
                    ["at"] = FixedUtcTime
                });
                outputs.Add(json);
            }

            Assert.Single(outputs.Distinct(StringComparer.Ordinal));
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    [Fact]
    public void P101A_B15_NestingDepth32Accepted_AndDepth33Rejected()
    {
        string depth32 = BuildNestedJsonObject(32);
        string canonical32 = AuditPayloadSerializer.CanonicalizeJson(depth32);
        Assert.StartsWith("{\"a\":", canonical32, StringComparison.Ordinal);

        string depth33 = BuildNestedJsonObject(33);
        ApplicationValidationException ex = Assert.Throws<ApplicationValidationException>(
            () => AuditPayloadSerializer.CanonicalizeJson(depth33));
        Assert.Equal("AUDIT_JSON_MAX_DEPTH_EXCEEDED", ex.ErrorCode);
    }

    [Fact]
    public void P101A_B16_PayloadSizeCap256KiB_EnforcedOnInputAndOutput()
    {
        string exactWithin = "{\"a\":\"" + new string('x', AuditPayloadSerializer.MaxOutputBytes - 16) + "\"}";
        using JsonDocument doc = JsonDocument.Parse(exactWithin);
        byte[] utf8 = AuditPayloadSerializer.SerializeToUtf8Bytes(doc.RootElement);
        Assert.True(utf8.Length <= AuditPayloadSerializer.MaxOutputBytes);

        string overLimit = "{\"a\":\"" + new string('x', AuditPayloadSerializer.MaxInputBytes + 1) + "\"}";
        ApplicationValidationException ex = Assert.Throws<ApplicationValidationException>(
            () => AuditPayloadSerializer.CanonicalizeJson(overLimit));
        Assert.Equal("AUDIT_JSON_PAYLOAD_TOO_LARGE", ex.ErrorCode);
    }

    [Fact]
    public void P101A_B17_MalformedJson_RejectsCleanlyWithoutLeakingSecretContent()
    {
        const string secret = "TOP_SECRET_MALFORMED_TOKEN_987654";
        ApplicationValidationException ex = Assert.Throws<ApplicationValidationException>(
            () => AuditPayloadSerializer.CanonicalizeJson("{\"k\": " + secret));

        Assert.Equal("AUDIT_JSON_MALFORMED", ex.ErrorCode);
        Assert.Null(ex.InnerException);
        Assert.DoesNotContain(secret, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, ex.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void P101A_B18_TrailingContentCommentsAndTrailingCommas_AreStrictlyRejected()
    {
        Assert.Throws<ApplicationValidationException>(() => AuditPayloadSerializer.CanonicalizeJson("""{"a":1,}"""));
        Assert.Throws<ApplicationValidationException>(() => AuditPayloadSerializer.CanonicalizeJson("""{"a":1} /* comment */"""));
        Assert.Throws<ApplicationValidationException>(() => AuditPayloadSerializer.CanonicalizeJson("""{"a":1} {"b":2}"""));
    }

    #endregion

    #region Group C — CompanySettingRedactionPolicy, Key Grammar, isRedacted & Denylist (P101A_C01..C18)

    [Fact]
    public void P101A_C01_DefaultPolicy_HasEmptySafeKeyAllowlist_AndRedactsAllKeysByDefault()
    {
        CompanySettingRedactionPolicy policy = CompanySettingRedactionPolicy.CreateDefault();
        Assert.Empty(policy.SafeKeyAllowlist);
        Assert.True(policy.IsStaticallyRedacted("invoice.prefix"));

        RedactedSettingAuditSnapshot snapshot = policy.BuildAuditSnapshot(
            "invoice.prefix",
            "INV-2026",
            CompanySettingValueType.String,
            forceRedacted: false);

        Assert.True(snapshot.IsRedacted);
        Assert.StartsWith("key:sha256:", snapshot.AuditEntityKey, StringComparison.Ordinal);
        Assert.DoesNotContain("INV-2026", snapshot.AuditStateJson, StringComparison.Ordinal);
        Assert.Contains(CompanySettingRedactionPolicy.RedactedPlaceholder, snapshot.AuditStateJson, StringComparison.Ordinal);
    }

    [Fact]
    public void P101A_C02_ExplicitTestAllowlist_AllowsBenignKeyWithIsRedactedFalseAndCanonicalEntityKey()
    {
        CompanySettingRedactionPolicy policy = new(["invoice.prefix"]);
        Assert.True(policy.IsAllowlisted("invoice.prefix"));
        Assert.False(policy.IsStaticallyRedacted("invoice.prefix"));

        RedactedSettingAuditSnapshot snapshot = policy.BuildAuditSnapshot(
            "invoice.prefix",
            "INV-2026",
            CompanySettingValueType.String,
            forceRedacted: false);

        Assert.False(snapshot.IsRedacted);
        Assert.Equal("invoice.prefix", snapshot.AuditEntityKey);
        Assert.Contains("\"isRedacted\":false", snapshot.AuditStateJson, StringComparison.Ordinal);
        Assert.Contains("\"value\":\"INV-2026\"", snapshot.AuditStateJson, StringComparison.Ordinal);
    }

    [Fact]
    public void P101A_C03_DenylistCoversAllFourSensitiveCategories()
    {
        // Statutory/Tax, Banking/Payment, Credentials/Secrets/Auth, Personal/Contact PII
        string[] sensitiveKeys =
        [
            "tax.pan_code",
            "tax.gstin_value",
            "banking.ifsc_code",
            "payment.upi_id",
            "smtp.password_value",
            "integration.webhook_url",
            "company.phone_primary",
            "company.email_primary"
        ];

        foreach (string key in sensitiveKeys)
        {
            Assert.True(CompanySettingRedactionPolicy.IsDenylistedIdentifier(key), $"Expected '{key}' to match denylist.");
        }
    }

    [Fact]
    public void P101A_C04_DenylistMatchesCamelCasePascalCaseAndSeparatorVariations()
    {
        string[] variants =
        [
            "accessToken",
            "access_token",
            "RefreshToken",
            "refresh_token",
            "clientSecret",
            "client_secret",
            "apiKey",
            "api_key",
            "passwordHash",
            "password_hash",
            "authorizationHeader",
            "AuthorizationHeader",
            "bankAccountNumber",
            "connectionString"
        ];

        foreach (string variant in variants)
        {
            Assert.True(CompanySettingRedactionPolicy.IsDenylistedIdentifier(variant), $"Expected '{variant}' to match denylist.");
        }
    }

    [Fact]
    public void P101A_C05_ConstructorRejectsAnyAllowlistOverlapWithDenylist()
    {
        Assert.Throws<ArgumentException>(() => new CompanySettingRedactionPolicy(["smtp.password"]));
        Assert.Throws<ArgumentException>(() => new CompanySettingRedactionPolicy(["integration.api_key"]));
        Assert.Throws<ArgumentException>(() => new CompanySettingRedactionPolicy(["company.gstin"]));
        Assert.Throws<ArgumentException>(() => new CompanySettingRedactionPolicy(["company.email"]));
    }

    [Fact]
    public void P101A_C06_ForceRedactedOverride_RedactsEvenAllowlistedBenignKey()
    {
        CompanySettingRedactionPolicy policy = new(["invoice.prefix"]);
        RedactedSettingAuditSnapshot snapshot = policy.BuildAuditSnapshot(
            "invoice.prefix",
            "INV-SECRET",
            CompanySettingValueType.String,
            forceRedacted: true);

        Assert.True(snapshot.IsRedacted);
        Assert.StartsWith("key:sha256:", snapshot.AuditEntityKey, StringComparison.Ordinal);
        Assert.DoesNotContain("INV-SECRET", snapshot.AuditStateJson, StringComparison.Ordinal);
        Assert.Contains("\"isRedacted\":true", snapshot.AuditStateJson, StringComparison.Ordinal);
    }

    [Fact]
    public void P101A_C07_EmptyStringSettingValue_RedactsToRedactedPlaceholderWhenRedacted()
    {
        CompanySettingRedactionPolicy policy = CompanySettingRedactionPolicy.CreateDefault();
        RedactedSettingAuditSnapshot snapshot = policy.BuildAuditSnapshot(
            "invoice.note",
            string.Empty,
            CompanySettingValueType.String,
            forceRedacted: false);

        Assert.True(snapshot.IsRedacted);
        Assert.Contains("\"value\":\"[REDACTED]\"", snapshot.AuditStateJson, StringComparison.Ordinal);
    }

    [Fact]
    public void P101A_C08_AllowlistedJsonSetting_RedactsNestedSensitiveFieldsAndArrays_WhileKeepingBenignFields()
    {
        CompanySettingRedactionPolicy policy = new(["ui.config"]);
        string rawJson = """{"theme":"light","auth":{"apiKey":"SECRET_KEY_123","timeout":30},"items":[{"token":"TOK_99","label":"ok"}]}""";

        RedactedSettingAuditSnapshot snapshot = policy.BuildAuditSnapshot(
            "ui.config",
            rawJson,
            CompanySettingValueType.Json,
            forceRedacted: false);

        Assert.True(snapshot.IsRedacted); // Nested sensitive field triggered redaction -> truthful isRedacted=true
        Assert.DoesNotContain("SECRET_KEY_123", snapshot.AuditStateJson, StringComparison.Ordinal);
        Assert.DoesNotContain("TOK_99", snapshot.AuditStateJson, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", snapshot.AuditStateJson, StringComparison.Ordinal);
        Assert.Contains("light", snapshot.AuditStateJson, StringComparison.Ordinal);
    }

    [Fact]
    public void P101A_C09_AllowlistedJsonSetting_WithZeroSensitiveFields_PreservesIsRedactedFalse()
    {
        CompanySettingRedactionPolicy policy = new(["ui.config"]);
        string rawJson = """{"theme":"dark","pageSize":25,"features":["export","print"]}""";

        RedactedSettingAuditSnapshot snapshot = policy.BuildAuditSnapshot(
            "ui.config",
            rawJson,
            CompanySettingValueType.Json,
            forceRedacted: false);

        Assert.False(snapshot.IsRedacted);
        Assert.Equal("ui.config", snapshot.AuditEntityKey);
        Assert.Contains("\"isRedacted\":false", snapshot.AuditStateJson, StringComparison.Ordinal);
        Assert.DoesNotContain("[REDACTED]", snapshot.AuditStateJson, StringComparison.Ordinal);
    }

    [Fact]
    public void P101A_C10_MalformedOrOversizedJsonInRedaction_FailsClosedWithoutLeakingRawValue()
    {
        CompanySettingRedactionPolicy policy = new(["ui.config"]);
        const string secret = "SECRET_BROKEN_JSON_VAL";

        ApplicationValidationException ex1 = Assert.Throws<ApplicationValidationException>(
            () => policy.BuildAuditSnapshot("ui.config", "{\"k\":" + secret, CompanySettingValueType.Json, forceRedacted: false));
        Assert.Equal("AUDIT_JSON_MALFORMED", ex1.ErrorCode);
        Assert.DoesNotContain(secret, ex1.ToString(), StringComparison.Ordinal);

        string hugeJson = "{\"k\":\"" + new string('a', AuditPayloadSerializer.MaxInputBytes + 10) + "\"}";
        ApplicationValidationException ex2 = Assert.Throws<ApplicationValidationException>(
            () => policy.BuildAuditSnapshot("ui.config", hugeJson, CompanySettingValueType.Json, forceRedacted: false));
        Assert.Equal("AUDIT_JSON_PAYLOAD_TOO_LARGE", ex2.ErrorCode);
    }

    [Fact]
    public void P101A_C11_StrictKeyGrammar_RejectsEmbeddedPanGstinTanAndLongDigitRuns()
    {
        string[] unsafeKeys =
        [
            "tax.abcde1234f",         // PAN
            "tax.gst_27abcde1234f1z5",// Embedded GSTIN inside valid [a-z]-starting segment
            "tax.abcd12345e",         // TAN
            "acct.num_12345678"       // >= 8 contiguous digits
        ];

        foreach (string key in unsafeKeys)
        {
            ApplicationValidationException ex = Assert.Throws<ApplicationValidationException>(
                () => CompanySettingRedactionPolicy.ValidateAndCanonicalizeKey(key));
            Assert.Equal("VALIDATION_SETTING_KEY_UNSAFE_PATTERN", ex.ErrorCode);
            Assert.Equal("SettingKey", ex.FieldName);
            Assert.Null(ex.InnerException);
            Assert.DoesNotContain(key, ex.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void P101A_C12_PseudonymizedKeyDigest_IsDeterministicLowercaseSha256Format()
    {
        string digest1 = CompanySettingRedactionPolicy.FormatPseudonymizedKey("invoice.prefix");
        string digest2 = CompanySettingRedactionPolicy.FormatPseudonymizedKey("invoice.prefix");
        string digestOther = CompanySettingRedactionPolicy.FormatPseudonymizedKey("invoice.suffix");

        Assert.Equal(digest1, digest2);
        Assert.NotEqual(digest1, digestOther);
        Assert.StartsWith("key:sha256:", digest1, StringComparison.Ordinal);
        Assert.Equal("key:sha256:".Length + 64, digest1.Length);
        Assert.Equal(digest1, digest1.ToLowerInvariant());
    }

    [Fact]
    public void P101A_C13_TurkishCultureInvariance_DenylistMatchesIfscAndApiKeyUnderTrTr()
    {
        CultureInfo originalCulture = CultureInfo.CurrentCulture;
        CultureInfo originalUiCulture = CultureInfo.CurrentUICulture;

        try
        {
            CultureInfo tr = CultureInfo.GetCultureInfo("tr-TR");
            CultureInfo.CurrentCulture = tr;
            CultureInfo.CurrentUICulture = tr;

            Assert.True(CompanySettingRedactionPolicy.IsDenylistedIdentifier("IFSC"));
            Assert.True(CompanySettingRedactionPolicy.IsDenylistedIdentifier("IBAN"));
            Assert.True(CompanySettingRedactionPolicy.IsDenylistedIdentifier("APIKey"));
            Assert.True(CompanySettingRedactionPolicy.IsDenylistedIdentifier("clientId_apiKey"));
            Assert.False(CompanySettingRedactionPolicy.IsDenylistedIdentifier("invoice.prefix"));
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    [Fact]
    public async Task P101A_C14_NonExistentSnapshot_RepresentedAsSqlNull_NotSyntheticEmptyObject()
    {
        using RealSettingsTestHarness harness = await RealSettingsTestHarness.CreateAsync(allowlist: ["invoice.null_snap"]);

        await harness.Service.UpsertAsync(
            new UpsertCompanySettingRequest(CompanyIdA, "invoice.null_snap", "V1", CompanySettingValueType.String));
        await harness.Service.DeleteAsync(
            new DeleteCompanySettingRequest(CompanyIdA, "invoice.null_snap"));

        IReadOnlyList<AuditLogRecord> audits = await harness.AuditLogRepository.GetByEntityAsync(
            CompanyIdA,
            "CompanySetting",
            "invoice.null_snap");

        Assert.Equal(2, audits.Count);
        Assert.Null(audits[0].PreviousStateJson);
        Assert.NotNull(audits[0].NewStateJson);
        Assert.NotNull(audits[1].PreviousStateJson);
        Assert.Null(audits[1].NewStateJson);
    }

    [Fact]
    public void P101A_C15_RedactedAuditStateJson_ContainsCanonicalSortedKeysAndNoRawSettingKey()
    {
        CompanySettingRedactionPolicy policy = CompanySettingRedactionPolicy.CreateDefault();
        RedactedSettingAuditSnapshot snapshot = policy.BuildAuditSnapshot(
            "smtp.host",
            "mail.internal.local",
            CompanySettingValueType.String,
            forceRedacted: false);

        Assert.DoesNotContain("smtp.host", snapshot.AuditStateJson, StringComparison.Ordinal);
        Assert.DoesNotContain("mail.internal.local", snapshot.AuditStateJson, StringComparison.Ordinal);
        Assert.Equal(AuditPayloadSerializer.CanonicalizeJson(snapshot.AuditStateJson), snapshot.AuditStateJson);
    }

    [Fact]
    public void P101A_C16_NonAllowlistedIntegerAndBooleanSettings_RedactValuesCompletely()
    {
        CompanySettingRedactionPolicy policy = CompanySettingRedactionPolicy.CreateDefault();
        RedactedSettingAuditSnapshot intSnap = policy.BuildAuditSnapshot("billing.port", "587", CompanySettingValueType.Integer, false);
        RedactedSettingAuditSnapshot boolSnap = policy.BuildAuditSnapshot("billing.enabled", "true", CompanySettingValueType.Boolean, false);

        Assert.True(intSnap.IsRedacted);
        Assert.DoesNotContain("587", intSnap.AuditStateJson, StringComparison.Ordinal);
        Assert.True(boolSnap.IsRedacted);
        Assert.DoesNotContain("\"value\":\"true\"", boolSnap.AuditStateJson, StringComparison.Ordinal);
    }

    [Fact]
    public void P101A_C17_GetSafeKeyIdentifier_ReturnsCanonicalOnlyWhenAllowlistedAndNotRedacted()
    {
        CompanySettingRedactionPolicy policy = new(["invoice.prefix"]);
        Assert.Equal("invoice.prefix", policy.GetSafeKeyIdentifier("invoice.prefix", isRedacted: false));
        Assert.StartsWith("key:sha256:", policy.GetSafeKeyIdentifier("invoice.prefix", isRedacted: true), StringComparison.Ordinal);
        Assert.StartsWith("key:sha256:", policy.GetSafeKeyIdentifier("other.setting", isRedacted: false), StringComparison.Ordinal);
    }

    [Fact]
    public void P101A_C18_NestedJsonRedaction_DeepSensitiveKeyInsideNestedArrayAndObject_IsRedacted()
    {
        CompanySettingRedactionPolicy policy = new(["ui.layout"]);
        string json = """{"panels":[{"meta":{"privateKey":"RSA_SECRET","name":"main"}}]}""";
        RedactedSettingAuditSnapshot snap = policy.BuildAuditSnapshot("ui.layout", json, CompanySettingValueType.Json, forceRedacted: false);

        Assert.True(snap.IsRedacted);
        Assert.DoesNotContain("RSA_SECRET", snap.AuditStateJson, StringComparison.Ordinal);
        Assert.Contains("\"privateKey\":\"[REDACTED]\"", snap.AuditStateJson, StringComparison.Ordinal);
        Assert.Contains("\"name\":\"main\"", snap.AuditStateJson, StringComparison.Ordinal);
    }

    #endregion

    #region Group K — Setting-Key Independent Length & Boundary Validation (P101A_K01..K15)

    [Fact]
    public void P101A_K01_128CharValidKey_IsAccepted_AndUtf8ByteCountEquals128()
    {
        string key128 = new string('a', 32) + "." + new string('b', 32) + "." + new string('c', 32) + "." + new string('d', 29);
        Assert.Equal(128, key128.Length);
        string canonical = CompanySettingRedactionPolicy.ValidateAndCanonicalizeKey(key128);
        Assert.Equal(key128, canonical);
        Assert.Equal(128, Encoding.UTF8.GetByteCount(canonical));
    }

    [Fact]
    public void P101A_K02_129CharKey_WithAllSegmentsAtMost32_IsRejectedIndependently()
    {
        string key129 = new string('a', 32) + "." + new string('b', 32) + "." + new string('c', 32) + "." + new string('d', 30);
        Assert.Equal(129, key129.Length);
        AssertKeyRejected(key129, "VALIDATION_SETTING_KEY_TOO_LONG");
    }

    [Fact]
    public void P101A_K03_Four32CharSegmentsPlus3Dots_131Chars_IsRejectedIndependently()
    {
        string key131 = new string('a', 32) + "." + new string('b', 32) + "." + new string('c', 32) + "." + new string('d', 32);
        Assert.Equal(131, key131.Length);
        AssertKeyRejected(key131, "VALIDATION_SETTING_KEY_TOO_LONG");
    }

    [Fact]
    public void P101A_K04_MaxPermittedSegmentLength32_IsAccepted()
    {
        string k1 = new string('a', 32) + ".b";
        string k2 = "a." + new string('b', 32);
        Assert.Equal(k1, CompanySettingRedactionPolicy.ValidateAndCanonicalizeKey(k1));
        Assert.Equal(k2, CompanySettingRedactionPolicy.ValidateAndCanonicalizeKey(k2));
    }

    [Fact]
    public void P101A_K05_SegmentLength33_WithinTotal128_IsRejected()
    {
        AssertKeyRejected(new string('a', 33) + ".b", "VALIDATION_SETTING_KEY_INVALID");
        AssertKeyRejected("a." + new string('b', 33), "VALIDATION_SETTING_KEY_INVALID");
    }

    [Fact]
    public void P101A_K06_MinTotalLength3Accepted_AndLength2Rejected()
    {
        Assert.Equal("a.b", CompanySettingRedactionPolicy.ValidateAndCanonicalizeKey("a.b"));
        AssertKeyRejected("ab", "VALIDATION_SETTING_KEY_INVALID");
    }

    [Fact]
    public void P101A_K07_TooFewSegments_OneSegment_IsRejected()
    {
        AssertKeyRejected("invoice", "VALIDATION_SETTING_KEY_INVALID");
        AssertKeyRejected("a", "VALIDATION_SETTING_KEY_INVALID");
    }

    [Fact]
    public void P101A_K08_TooManySegments_FiveSegments_IsRejected()
    {
        AssertKeyRejected("a.b.c.d.e", "VALIDATION_SETTING_KEY_INVALID");
    }

    [Fact]
    public void P101A_K09_LeadingDot_IsRejected()
    {
        AssertKeyRejected(".a.b", "VALIDATION_SETTING_KEY_INVALID");
    }

    [Fact]
    public void P101A_K10_TrailingDot_IsRejected()
    {
        AssertKeyRejected("a.b.", "VALIDATION_SETTING_KEY_INVALID");
    }

    [Fact]
    public void P101A_K11_ConsecutiveDots_AreRejected()
    {
        AssertKeyRejected("a..b", "VALIDATION_SETTING_KEY_INVALID");
        AssertKeyRejected("a.b..c", "VALIDATION_SETTING_KEY_INVALID");
    }

    [Fact]
    public void P101A_K12_NonAsciiCharacters_AreRejectedWithoutLeakingInput()
    {
        AssertKeyRejected("app.caf\u00E9", "VALIDATION_SETTING_KEY_INVALID");
        AssertKeyRejected("app.\u20B9_rate", "VALIDATION_SETTING_KEY_INVALID");
        AssertKeyRejected("app.\u0131_key", "VALIDATION_SETTING_KEY_INVALID");
    }

    [Fact]
    public void P101A_K13_UppercaseCharacters_AreRejectedWithoutSilentLowercasing()
    {
        AssertKeyRejected("Invoice.Prefix", "VALIDATION_SETTING_KEY_INVALID");
        AssertKeyRejected("app.Name", "VALIDATION_SETTING_KEY_INVALID");
    }

    [Fact]
    public void P101A_K14_EmptyAndNullInputs_AreRejectedAsRequired()
    {
        AssertKeyRejected(string.Empty, "VALIDATION_SETTING_KEY_REQUIRED");
        ApplicationValidationException nullEx = Assert.Throws<ApplicationValidationException>(
            () => CompanySettingRedactionPolicy.ValidateAndCanonicalizeKey(null));
        Assert.Equal("VALIDATION_SETTING_KEY_REQUIRED", nullEx.ErrorCode);
        Assert.Equal("SettingKey", nullEx.FieldName);
        Assert.Null(nullEx.InnerException);
    }

    [Fact]
    public void P101A_K15_WhitespaceOnlyAndSurroundingSpaces_AreRejectedWithoutSilentTrimming()
    {
        AssertKeyRejected("   ", "VALIDATION_SETTING_KEY_REQUIRED");
        AssertKeyRejected("\t\r\n", "VALIDATION_SETTING_KEY_REQUIRED");
        AssertKeyRejected(" a.b ", "VALIDATION_SETTING_KEY_INVALID");
    }

    #endregion

    #region Group D — CompanySettingsService Integration, Sensitivity, Cancellation & Translation (P101A_D01..D20)

    [Fact]
    public async Task P101A_D01_UpsertCreate_AllFourValueTypes_PersistsAndAppendsCanonicalAuditLogWithNullPreviousState()
    {
        using RealSettingsTestHarness harness = await RealSettingsTestHarness.CreateAsync(
            allowlist: ["app.title", "app.page_size", "app.dark_mode", "app.layout_json"]);

        CompanySettingMutationResult sRes = await harness.Service.UpsertAsync(
            new UpsertCompanySettingRequest(CompanyIdA, "app.title", "LedgerDesk Co", CompanySettingValueType.String, Reason: "Init", OperatorId: "op1"));
        CompanySettingMutationResult iRes = await harness.Service.UpsertAsync(
            new UpsertCompanySettingRequest(CompanyIdA, "app.page_size", "50", CompanySettingValueType.Integer));
        CompanySettingMutationResult bRes = await harness.Service.UpsertAsync(
            new UpsertCompanySettingRequest(CompanyIdA, "app.dark_mode", "true", CompanySettingValueType.Boolean));
        CompanySettingMutationResult jRes = await harness.Service.UpsertAsync(
            new UpsertCompanySettingRequest(CompanyIdA, "app.layout_json", """{"b":2,"a":1}""", CompanySettingValueType.Json));

        Assert.True(sRes.WasCreated);
        Assert.False(sRes.WasRedacted);
        Assert.Equal("LedgerDesk Co", sRes.Setting.SettingValue);
        Assert.Equal(FixedUtcTime, sRes.Setting.UpdatedAtUtc);
        Assert.True(iRes.WasCreated);
        Assert.True(bRes.WasCreated);
        Assert.True(jRes.WasCreated);
        Assert.Equal("""{"b":2,"a":1}""", jRes.Setting.SettingValue);

        IReadOnlyList<AuditLogRecord> jsonAudits = await harness.AuditLogRepository.GetByEntityAsync(CompanyIdA, "CompanySetting", "app.layout_json");
        AuditLogRecord jsonAudit = Assert.Single(jsonAudits);
        Assert.Contains("""{"a":1,"b":2}""", jsonAudit.NewStateJson, StringComparison.Ordinal);

        IReadOnlyList<AuditLogRecord> titleAudits = await harness.AuditLogRepository.GetByEntityAsync(CompanyIdA, "CompanySetting", "app.title");
        AuditLogRecord audit = Assert.Single(titleAudits);
        Assert.Equal("Create", audit.Operation);
        Assert.Null(audit.PreviousStateJson);
        Assert.NotNull(audit.NewStateJson);
        Assert.Equal(FixedUtcTime, audit.OccurredAtUtc);
        Assert.Equal("Init", audit.Reason);
        Assert.Equal("op1", audit.OperatorId);
    }

    [Fact]
    public async Task P101A_D02_UpsertUpdate_PersistsNewValue_AndAppendsUpdateAuditWithPreviousAndNewSnapshots()
    {
        using RealSettingsTestHarness harness = await RealSettingsTestHarness.CreateAsync(allowlist: ["invoice.prefix"]);

        CompanySettingMutationResult created = await harness.Service.UpsertAsync(
            new UpsertCompanySettingRequest(CompanyIdA, "invoice.prefix", "INV-", CompanySettingValueType.String));
        harness.Clock.Advance(TimeSpan.FromMinutes(5));

        CompanySettingMutationResult updated = await harness.Service.UpsertAsync(
            new UpsertCompanySettingRequest(CompanyIdA, "invoice.prefix", "FY26-", CompanySettingValueType.String, Reason: "New FY"));

        Assert.True(created.WasCreated);
        Assert.False(updated.WasCreated);
        Assert.Equal("FY26-", updated.Setting.SettingValue);
        Assert.Equal(FixedUtcTime.AddMinutes(5), updated.Setting.UpdatedAtUtc);

        IReadOnlyList<AuditLogRecord> audits = await harness.AuditLogRepository.GetByEntityAsync(CompanyIdA, "CompanySetting", "invoice.prefix");
        Assert.Equal(2, audits.Count);
        Assert.Equal("Update", audits[1].Operation);
        Assert.Contains("INV-", audits[1].PreviousStateJson, StringComparison.Ordinal);
        Assert.Contains("FY26-", audits[1].NewStateJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task P101A_D03_DeleteExisting_RemovesRowAndAppendsDeleteAuditWithNullNewState()
    {
        using RealSettingsTestHarness harness = await RealSettingsTestHarness.CreateAsync(allowlist: ["invoice.prefix"]);

        await harness.Service.UpsertAsync(
            new UpsertCompanySettingRequest(CompanyIdA, "invoice.prefix", "INV-", CompanySettingValueType.String));

        CompanySettingDeleteResult deleted = await harness.Service.DeleteAsync(
            new DeleteCompanySettingRequest(CompanyIdA, "invoice.prefix", Reason: "Cleanup"));

        Assert.True(deleted.Deleted);
        Assert.NotNull(deleted.AuditLogId);
        Assert.False(deleted.WasRedacted);
        Assert.Null(await harness.Service.GetByKeyAsync(CompanyIdA, "invoice.prefix"));

        IReadOnlyList<AuditLogRecord> audits = await harness.AuditLogRepository.GetByEntityAsync(CompanyIdA, "CompanySetting", "invoice.prefix");
        Assert.Equal(2, audits.Count);
        Assert.Equal("Delete", audits[1].Operation);
        Assert.NotNull(audits[1].PreviousStateJson);
        Assert.Null(audits[1].NewStateJson);
    }

    [Fact]
    public async Task P101A_D04_DeleteMissing_IsNoOpWithZeroAuditLogRows()
    {
        using RealSettingsTestHarness harness = await RealSettingsTestHarness.CreateAsync();

        CompanySettingDeleteResult res = await harness.Service.DeleteAsync(
            new DeleteCompanySettingRequest(CompanyIdA, "invoice.missing_key"));

        Assert.False(res.Deleted);
        Assert.Null(res.AuditLogId);

        IReadOnlyList<AuditLogRecord> recent = await harness.AuditLogRepository.ListRecentAsync(CompanyIdA, 10);
        Assert.Empty(recent);
    }

    [Fact]
    public async Task P101A_D05_GetByKeyAndListAll_AreReadOnlyLockedReadsWithZeroAuditLogs()
    {
        using RealSettingsTestHarness harness = await RealSettingsTestHarness.CreateAsync(allowlist: ["invoice.prefix", "invoice.footer"]);

        await harness.Service.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "invoice.prefix", "INV-", CompanySettingValueType.String));
        await harness.Service.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "invoice.footer", "Thanks", CompanySettingValueType.String));

        int auditCountBefore = (await harness.AuditLogRepository.ListRecentAsync(CompanyIdA, 20)).Count;

        CompanySettingRecord? single = await harness.Service.GetByKeyAsync(CompanyIdA, "invoice.prefix");
        IReadOnlyList<CompanySettingRecord> all = await harness.Service.ListAllAsync(CompanyIdA);

        Assert.NotNull(single);
        Assert.Equal("INV-", single!.SettingValue);
        Assert.Equal(2, all.Count);

        int auditCountAfter = (await harness.AuditLogRepository.ListRecentAsync(CompanyIdA, 20)).Count;
        Assert.Equal(auditCountBefore, auditCountAfter);
    }

    [Fact]
    public async Task P101A_D06_PerTypeValueValidation_RejectsInvalidIntegerBooleanJsonOversizedAndInvalidCompanyId()
    {
        using RealSettingsTestHarness harness = await RealSettingsTestHarness.CreateAsync();

        ApplicationValidationException badInt = await Assert.ThrowsAsync<ApplicationValidationException>(() =>
            harness.Service.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.count", "12.5", CompanySettingValueType.Integer)));
        Assert.Equal("SETTING_VALUE_INVALID_INTEGER", badInt.ErrorCode);

        ApplicationValidationException badBool = await Assert.ThrowsAsync<ApplicationValidationException>(() =>
            harness.Service.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.flag", "TRUE", CompanySettingValueType.Boolean)));
        Assert.Equal("SETTING_VALUE_INVALID_BOOLEAN", badBool.ErrorCode);

        ApplicationValidationException badJson = await Assert.ThrowsAsync<ApplicationValidationException>(() =>
            harness.Service.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.cfg", "{not-json", CompanySettingValueType.Json)));
        Assert.Equal("AUDIT_JSON_MALFORMED", badJson.ErrorCode);

        string hugeVal = new('x', CompanySettingRedactionPolicy.MaxSettingValueBytes + 1);
        ApplicationValidationException tooBig = await Assert.ThrowsAsync<ApplicationValidationException>(() =>
            harness.Service.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.text", hugeVal, CompanySettingValueType.String)));
        Assert.Equal("SETTING_VALUE_TOO_LARGE", tooBig.ErrorCode);

        ApplicationValidationException badCompany = await Assert.ThrowsAsync<ApplicationValidationException>(() =>
            harness.Service.GetByKeyAsync("NOT-A-UUID", "app.text"));
        Assert.Equal("COMPANY_ID_INVALID", badCompany.ErrorCode);
    }

    [Fact]
    public async Task P101A_D07_FaultInjectedAuditAppendFailure_RollsBackSettingUpsertAndDeleteAtomically()
    {
        using RealSettingsTestHarness harness = await RealSettingsTestHarness.CreateAsync(allowlist: ["invoice.prefix"]);

        IAuditLogRepository failingAuditRepo = Substitute.For<IAuditLogRepository>();
        failingAuditRepo.GetByEntityAsync(Arg.Any<IUnitOfWork>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<AuditLogRecord>());
        failingAuditRepo.AppendAsync(Arg.Any<IUnitOfWork>(), Arg.Any<AuditLogRecord>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new PersistenceBusyException("Simulated busy audit append.", DatabaseKind.Company, "AppendAudit", 5, 5));

        CompanySettingsService svcWithFailingAudit = new(
            harness.UnitOfWorkFactory,
            harness.SettingsRepository,
            failingAuditRepo,
            harness.Policy,
            harness.Clock,
            harness.Logger);

        // 1. Upsert rollback when audit append fails -> 0 setting rows persisted.
        await Assert.ThrowsAsync<PersistenceBusyException>(() =>
            svcWithFailingAudit.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "invoice.prefix", "INV-1", CompanySettingValueType.String)));
        Assert.Null(await harness.Service.GetByKeyAsync(CompanyIdA, "invoice.prefix"));

        // 2. Seed real setting, then fail audit append on Delete -> setting row MUST remain intact!
        await harness.Service.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "invoice.prefix", "INV-KEEP", CompanySettingValueType.String));
        await Assert.ThrowsAsync<PersistenceBusyException>(() =>
            svcWithFailingAudit.DeleteAsync(new DeleteCompanySettingRequest(CompanyIdA, "invoice.prefix")));

        CompanySettingRecord? surviving = await harness.Service.GetByKeyAsync(CompanyIdA, "invoice.prefix");
        Assert.NotNull(surviving);
        Assert.Equal("INV-KEEP", surviving!.SettingValue);
    }

    [Fact]
    public async Task P101A_D08_FaultInjectedSettingsRepositoryFailure_AppendsZeroAuditRows_AndAuditImmutableTriggerRemainsEnforced()
    {
        using RealSettingsTestHarness harness = await RealSettingsTestHarness.CreateAsync(allowlist: ["invoice.prefix"]);

        ICompanySettingsRepository failingSettingsRepo = Substitute.For<ICompanySettingsRepository>();
        failingSettingsRepo.GetByKeyAsync(Arg.Any<IUnitOfWork>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((CompanySettingRecord?)null);
        failingSettingsRepo.UpsertAsync(Arg.Any<IUnitOfWork>(), Arg.Any<CompanySettingRecord>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new PersistenceCorruptionException("Simulated settings repo write failure.", DatabaseKind.Company, "UpsertSetting", 11, 11));

        CompanySettingsService svc = new(
            harness.UnitOfWorkFactory,
            failingSettingsRepo,
            harness.AuditLogRepository,
            harness.Policy,
            harness.Clock,
            harness.Logger);

        await Assert.ThrowsAsync<PersistenceCorruptionException>(() =>
            svc.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "invoice.prefix", "INV-FAIL", CompanySettingValueType.String)));
        Assert.Empty(await harness.AuditLogRepository.ListRecentAsync(CompanyIdA, 10));

        // Verify AUDIT_IMMUTABLE trigger protects real audit rows appended by CompanySettingsService.
        CompanySettingMutationResult created = await harness.Service.UpsertAsync(
            new UpsertCompanySettingRequest(CompanyIdA, "invoice.prefix", "INV-OK", CompanySettingValueType.String));

        await using IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA);
        await uow.BeginImmediateAsync();
        ISqliteTransactionContext ctx = SqliteTransactionContextAccessor.GetRequiredContext(uow);
        await using SqliteCommand cmd = ctx.Connection.CreateCommand();
        cmd.Transaction = ctx.Transaction;
        cmd.CommandText = "DELETE FROM audit_logs WHERE audit_log_id = $id;";
        cmd.Parameters.AddWithValue("$id", created.AuditLogId);
        SqliteException trigEx = await Assert.ThrowsAsync<SqliteException>(() => cmd.ExecuteNonQueryAsync());
        Assert.Contains("AUDIT_IMMUTABLE", trigEx.Message, StringComparison.Ordinal);
        await uow.RollbackAsync();
    }

    [Fact]
    public async Task P101A_D09_EightWayConcurrentUpserts_SerializeCleanlyViaWorkspaceLockWithConsistentAuditTrail()
    {
        using RealSettingsTestHarness harness = await RealSettingsTestHarness.CreateAsync(allowlist: ["invoice.counter"]);

        Task<CompanySettingMutationResult>[] tasks = Enumerable.Range(1, 8)
            .Select(i => harness.Service.UpsertAsync(
                new UpsertCompanySettingRequest(CompanyIdA, "invoice.counter", i.ToString(CultureInfo.InvariantCulture), CompanySettingValueType.Integer)))
            .ToArray();

        CompanySettingMutationResult[] results = await Task.WhenAll(tasks);

        Assert.Equal(8, results.Length);
        Assert.Equal(1, results.Count(static r => r.WasCreated));
        Assert.Equal(7, results.Count(static r => !r.WasCreated));

        IReadOnlyList<AuditLogRecord> audits = await harness.AuditLogRepository.GetByEntityAsync(CompanyIdA, "CompanySetting", "invoice.counter");
        Assert.Equal(8, audits.Count);
    }

    [Fact]
    public async Task P101A_D10_CompanyABIsolation_AndFixedTimeProviderUtcAlignment()
    {
        using RealSettingsTestHarness harness = await RealSettingsTestHarness.CreateAsync(allowlist: ["invoice.prefix"]);

        await harness.Service.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "invoice.prefix", "CO-A-", CompanySettingValueType.String));
        harness.Clock.Advance(TimeSpan.FromHours(2));
        await harness.Service.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdB, "invoice.prefix", "CO-B-", CompanySettingValueType.String));

        CompanySettingRecord? recA = await harness.Service.GetByKeyAsync(CompanyIdA, "invoice.prefix");
        CompanySettingRecord? recB = await harness.Service.GetByKeyAsync(CompanyIdB, "invoice.prefix");

        Assert.NotNull(recA);
        Assert.NotNull(recB);
        Assert.Equal("CO-A-", recA!.SettingValue);
        Assert.Equal("CO-B-", recB!.SettingValue);
        Assert.Equal(FixedUtcTime, recA.UpdatedAtUtc);
        Assert.Equal(FixedUtcTime.AddHours(2), recB.UpdatedAtUtc);
        Assert.Single(await harness.AuditLogRepository.GetByEntityAsync(CompanyIdA, "CompanySetting", "invoice.prefix"));
        Assert.Single(await harness.AuditLogRepository.GetByEntityAsync(CompanyIdB, "CompanySetting", "invoice.prefix"));
    }

    [Fact]
    public async Task P101A_D11_StickySensitivity_CreateSensitiveThenUpdateDefault_RemainsRedactedAndPseudonymized()
    {
        using RealSettingsTestHarness harness = await RealSettingsTestHarness.CreateAsync(allowlist: ["invoice.note"]);

        CompanySettingMutationResult createRes = await harness.Service.UpsertAsync(
            new UpsertCompanySettingRequest(CompanyIdA, "invoice.note", "SECRET_V1", CompanySettingValueType.String, IsSensitive: true));
        Assert.True(createRes.WasRedacted);

        // Subsequent update with IsSensitive = false MUST remain sticky-redacted!
        CompanySettingMutationResult updateRes = await harness.Service.UpsertAsync(
            new UpsertCompanySettingRequest(CompanyIdA, "invoice.note", "SECRET_V2", CompanySettingValueType.String, IsSensitive: false));
        Assert.True(updateRes.WasRedacted);

        IReadOnlyList<AuditLogRecord> allAudits = await harness.AuditLogRepository.ListRecentAsync(CompanyIdA, 10);
        Assert.Equal(2, allAudits.Count);
        foreach (AuditLogRecord row in allAudits)
        {
            Assert.StartsWith("key:sha256:", row.EntityId, StringComparison.Ordinal);
            Assert.DoesNotContain("SECRET_V1", row.PreviousStateJson ?? string.Empty, StringComparison.Ordinal);
            Assert.DoesNotContain("SECRET_V2", row.NewStateJson ?? string.Empty, StringComparison.Ordinal);
            Assert.DoesNotContain("invoice.note", row.NewStateJson ?? string.Empty, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task P101A_D12_StickySensitivity_CreateSensitiveThenDeleteDefault_RemainsRedactedAndPseudonymized()
    {
        using RealSettingsTestHarness harness = await RealSettingsTestHarness.CreateAsync(allowlist: ["invoice.note"]);

        await harness.Service.UpsertAsync(
            new UpsertCompanySettingRequest(CompanyIdA, "invoice.note", "SECRET_DELETE_ME", CompanySettingValueType.String, IsSensitive: true));

        CompanySettingDeleteResult delRes = await harness.Service.DeleteAsync(
            new DeleteCompanySettingRequest(CompanyIdA, "invoice.note", IsSensitive: false));

        Assert.True(delRes.Deleted);
        Assert.True(delRes.WasRedacted);

        IReadOnlyList<AuditLogRecord> allAudits = await harness.AuditLogRepository.ListRecentAsync(CompanyIdA, 10);
        Assert.Equal(2, allAudits.Count);
        foreach (AuditLogRecord row in allAudits)
        {
            Assert.StartsWith("key:sha256:", row.EntityId, StringComparison.Ordinal);
            Assert.DoesNotContain("SECRET_DELETE_ME", row.PreviousStateJson ?? string.Empty, StringComparison.Ordinal);
            Assert.DoesNotContain("SECRET_DELETE_ME", row.NewStateJson ?? string.Empty, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task P101A_D13_StickySensitivity_CreateNonSensitive_UpdateSensitive_ThenUpdateDefault_LocksRedacted()
    {
        using RealSettingsTestHarness harness = await RealSettingsTestHarness.CreateAsync(allowlist: ["invoice.note"]);

        CompanySettingMutationResult r1 = await harness.Service.UpsertAsync(
            new UpsertCompanySettingRequest(CompanyIdA, "invoice.note", "PUBLIC_V1", CompanySettingValueType.String, IsSensitive: false));
        CompanySettingMutationResult r2 = await harness.Service.UpsertAsync(
            new UpsertCompanySettingRequest(CompanyIdA, "invoice.note", "SENSITIVE_V2", CompanySettingValueType.String, IsSensitive: true));
        CompanySettingMutationResult r3 = await harness.Service.UpsertAsync(
            new UpsertCompanySettingRequest(CompanyIdA, "invoice.note", "STILL_LOCKED_V3", CompanySettingValueType.String, IsSensitive: false));

        Assert.False(r1.WasRedacted);
        Assert.True(r2.WasRedacted);
        Assert.True(r3.WasRedacted);

        IReadOnlyList<AuditLogRecord> recent = await harness.AuditLogRepository.ListRecentAsync(CompanyIdA, 10);
        Assert.Equal(3, recent.Count);
        AuditLogRecord latest = recent[0];
        Assert.StartsWith("key:sha256:", latest.EntityId, StringComparison.Ordinal);
        Assert.DoesNotContain("SENSITIVE_V2", latest.PreviousStateJson ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("STILL_LOCKED_V3", latest.NewStateJson ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task P101A_D14_AllowlistChangesAndPreExistingUnauditedRow_FailClosedToRedacted()
    {
        using RealSettingsTestHarness harness = await RealSettingsTestHarness.CreateAsync(); // Default empty allowlist

        // 1. Seed a pre-existing row directly in company_settings WITHOUT any prior audit history.
        await using (IUnitOfWork uow = await harness.UnitOfWorkFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA))
        {
            await uow.BeginImmediateAsync();
            await harness.SettingsRepository.UpsertAsync(
                uow,
                new CompanySettingRecord
                {
                    SettingKey = "invoice.legacy_val",
                    SettingValue = "PREEXISTING_SECRET",
                    ValueType = CompanySettingValueType.String,
                    UpdatedAtUtc = FixedUtcTime
                });
            await uow.CommitAsync();
        }

        // 2. Even if a service instance has "invoice.legacy_val" allowlisted, pre-existing unaudited row fails closed to redacted!
        CompanySettingsService allowlistedSvc = new(
            harness.UnitOfWorkFactory,
            harness.SettingsRepository,
            harness.AuditLogRepository,
            new CompanySettingRedactionPolicy(["invoice.legacy_val"]),
            harness.Clock,
            harness.Logger);

        CompanySettingMutationResult res = await allowlistedSvc.UpsertAsync(
            new UpsertCompanySettingRequest(CompanyIdA, "invoice.legacy_val", "NEW_VAL", CompanySettingValueType.String));
        Assert.True(res.WasRedacted);

        IReadOnlyList<AuditLogRecord> audits = await harness.AuditLogRepository.ListRecentAsync(CompanyIdA, 10);
        AuditLogRecord audit = Assert.Single(audits);
        Assert.DoesNotContain("PREEXISTING_SECRET", audit.PreviousStateJson ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("NEW_VAL", audit.NewStateJson ?? string.Empty, StringComparison.Ordinal);

        // 3. Removing a key from allowlist immediately redacts subsequent writes.
        CompanySettingMutationResult createdAllowed = await allowlistedSvc.UpsertAsync(
            new UpsertCompanySettingRequest(CompanyIdA, "invoice.legacy_val", "V2", CompanySettingValueType.String));
        Assert.True(createdAllowed.WasRedacted); // sticky!
    }

    [Fact]
    public async Task P101A_D15_Cancellation_SensitiveCustomMessageAndProviderInner_SanitizedWithPreservedToken()
    {
        const string secretValue = "SECRET_CANCEL_PAYLOAD_999";
        const string secretPath = @"C:\SecretTenant\company.db";

        IUnitOfWorkFactory uowFactory = Substitute.For<IUnitOfWorkFactory>();
        ICompanySettingsRepository settingsRepo = Substitute.For<ICompanySettingsRepository>();
        IAuditLogRepository auditRepo = Substitute.For<IAuditLogRepository>();
        CapturingLogger<CompanySettingsService> logger = new();

        using CancellationTokenSource cts = new();
        cts.Cancel();

        uowFactory.CreateCompanyUnitOfWorkAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new OperationCanceledException(secretValue, new IOException(secretPath), cts.Token));

        CompanySettingsService svc = new(uowFactory, settingsRepo, auditRepo, CompanySettingRedactionPolicy.CreateDefault(), new FixedTimeProvider(FixedUtcTime), logger);

        // Pass an uncanceled caller token so the service actually enters uowFactory and hits the custom OCE.
        OperationCanceledException thrown = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            svc.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "smtp.secret_key", "VAL_XYZ", CompanySettingValueType.String), CancellationToken.None));

        Assert.Equal("The company settings operation was canceled.", thrown.Message);
        Assert.Null(thrown.InnerException);
        Assert.Equal(cts.Token, thrown.CancellationToken);
        Assert.DoesNotContain(secretValue, thrown.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secretPath, thrown.ToString(), StringComparison.Ordinal);
        AssertLogsClean(logger, [secretValue, secretPath, "VAL_XYZ", "smtp.secret_key"]);
    }

    [Fact]
    public async Task P101A_D16_Cancellation_BeforeTxDuringMutationAndDuringAudit_TriggersRollbackAndDisposal()
    {
        using RealSettingsTestHarness harness = await RealSettingsTestHarness.CreateAsync(allowlist: ["invoice.prefix"]);

        // 1. Pre-canceled before UoW creation -> 0 rows.
        using (CancellationTokenSource ctsPre = new())
        {
            ctsPre.Cancel();
            OperationCanceledException exPre = await Assert.ThrowsAsync<OperationCanceledException>(() =>
                harness.Service.UpsertAsync(
                    new UpsertCompanySettingRequest(CompanyIdA, "invoice.prefix", "PRE", CompanySettingValueType.String),
                    ctsPre.Token));
            Assert.Null(exPre.InnerException);
            Assert.Equal(ctsPre.Token, exPre.CancellationToken);
        }

        // 2. Canceled during UpsertAsync -> rolled back, 0 rows, lock released.
        using (CancellationTokenSource ctsMut = new())
        {
            ICompanySettingsRepository cancelingSettingsRepo = Substitute.For<ICompanySettingsRepository>();
            cancelingSettingsRepo.GetByKeyAsync(Arg.Any<IUnitOfWork>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns((CompanySettingRecord?)null);
            cancelingSettingsRepo.UpsertAsync(Arg.Any<IUnitOfWork>(), Arg.Any<CompanySettingRecord>(), Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    ctsMut.Cancel();
                    throw new OperationCanceledException("RAW_MUT_CANCEL_SECRET", ctsMut.Token);
                });

            CompanySettingsService svcMut = new(harness.UnitOfWorkFactory, cancelingSettingsRepo, harness.AuditLogRepository, harness.Policy, harness.Clock, harness.Logger);
            OperationCanceledException exMut = await Assert.ThrowsAsync<OperationCanceledException>(() =>
                svcMut.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "invoice.prefix", "MUT", CompanySettingValueType.String), ctsMut.Token));
            Assert.Null(exMut.InnerException);
            Assert.DoesNotContain("RAW_MUT_CANCEL_SECRET", exMut.Message, StringComparison.Ordinal);
        }

        // 3. Canceled during AppendAsync -> rolled back on real SQLite DB, 0 partial rows, lock released!
        using (CancellationTokenSource ctsAudit = new())
        {
            IAuditLogRepository cancelingAuditRepo = Substitute.For<IAuditLogRepository>();
            cancelingAuditRepo.GetByEntityAsync(Arg.Any<IUnitOfWork>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Array.Empty<AuditLogRecord>());
            cancelingAuditRepo.AppendAsync(Arg.Any<IUnitOfWork>(), Arg.Any<AuditLogRecord>(), Arg.Any<CancellationToken>())
                .Returns<Task<long>>(_ =>
                {
                    ctsAudit.Cancel();
                    return Task.FromException<long>(new OperationCanceledException("RAW_AUDIT_CANCEL_SECRET", ctsAudit.Token));
                });

            CompanySettingsService svcAudit = new(harness.UnitOfWorkFactory, harness.SettingsRepository, cancelingAuditRepo, harness.Policy, harness.Clock, harness.Logger);
            OperationCanceledException exAudit = await Assert.ThrowsAsync<OperationCanceledException>(() =>
                svcAudit.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "invoice.prefix", "AUD", CompanySettingValueType.String), ctsAudit.Token));
            Assert.Null(exAudit.InnerException);
            Assert.DoesNotContain("RAW_AUDIT_CANCEL_SECRET", exAudit.Message, StringComparison.Ordinal);
        }

        Assert.Null(await harness.Service.GetByKeyAsync(CompanyIdA, "invoice.prefix"));
        Assert.Empty(await harness.AuditLogRepository.ListRecentAsync(CompanyIdA, 10));
    }

    [Fact]
    public async Task P101A_D17_Cancellation_DuringCommit_RollsBackAndDisposesCleanly()
    {
        using RealSettingsTestHarness harness = await RealSettingsTestHarness.CreateAsync(allowlist: ["invoice.prefix"]);
        using CancellationTokenSource cts = new();

        // Cancel token right after AuditLogRepository.AppendAsync succeeds so CommitAsync observes PreCommitCanceled!
        IAuditLogRepository cancelingAfterAppend = Substitute.For<IAuditLogRepository>();
        cancelingAfterAppend.GetByEntityAsync(Arg.Any<IUnitOfWork>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci => harness.AuditLogRepository.GetByEntityAsync(ci.Arg<IUnitOfWork>(), ci.ArgAt<string>(1), ci.ArgAt<string>(2), ci.Arg<CancellationToken>()));
        cancelingAfterAppend.AppendAsync(Arg.Any<IUnitOfWork>(), Arg.Any<AuditLogRecord>(), Arg.Any<CancellationToken>())
            .Returns(async ci =>
            {
                long id = await harness.AuditLogRepository.AppendAsync(ci.Arg<IUnitOfWork>(), ci.Arg<AuditLogRecord>(), ci.Arg<CancellationToken>());
                cts.Cancel();
                return id;
            });

        CompanySettingsService svc = new(harness.UnitOfWorkFactory, harness.SettingsRepository, cancelingAfterAppend, harness.Policy, harness.Clock, harness.Logger);

        OperationCanceledException ex = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            svc.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "invoice.prefix", "NEVER_COMMIT", CompanySettingValueType.String), cts.Token));

        Assert.Equal("The company settings operation was canceled.", ex.Message);
        Assert.Null(ex.InnerException);
        Assert.Equal(cts.Token, ex.CancellationToken);
        Assert.Null(await harness.Service.GetByKeyAsync(CompanyIdA, "invoice.prefix"));
        Assert.Empty(await harness.AuditLogRepository.ListRecentAsync(CompanyIdA, 10));
    }

    [Fact]
    public async Task P101A_D18_ProviderTranslation_SqliteDapperAndJsonExceptions_SanitizedAtBoundary()
    {
        const string secretSql = "SELECT setting_value FROM company_settings WHERE secret = 'S1'";
        const string secretJson = "SECRET_JSON_VALUE_999";

        // 1. Untrusted PersistenceBusyException with raw message + inner -> reconstructed cleanly.
        (CompanySettingsService svc1, IUnitOfWork uow1, CapturingLogger<CompanySettingsService> log1) = CreateMockedMutationService(
            onSettingsUpsert: _ => throw new PersistenceBusyException(secretSql, DatabaseKind.Company, "UpsertSetting", 5, 5, new IOException(@"C:\Secret\db")));
        PersistenceBusyException busyEx = await Assert.ThrowsAsync<PersistenceBusyException>(() =>
            svc1.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.secret_opt", "SENTINEL_VAL_D18", CompanySettingValueType.String)));
        Assert.Null(busyEx.InnerException);
        Assert.Equal(5, busyEx.SqliteErrorCode);
        Assert.DoesNotContain(secretSql, busyEx.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(@"C:\Secret\db", busyEx.ToString(), StringComparison.Ordinal);
        AssertLogsClean(log1, [secretSql, @"C:\Secret\db", "SENTINEL_VAL_D18", "app.secret_opt"]);

        // 2. Dapper DataException containing raw SQL -> SETTINGS_OPERATION_FAILED.
        (CompanySettingsService svc2, _, CapturingLogger<CompanySettingsService> log2) = CreateMockedMutationService(
            onSettingsUpsert: _ => throw new DataException(secretSql));
        ApplicationServiceException dapperEx = await Assert.ThrowsAsync<ApplicationServiceException>(() =>
            svc2.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.secret_opt", "SENTINEL_VAL_D18", CompanySettingValueType.String)));
        Assert.Equal("SETTINGS_OPERATION_FAILED", dapperEx.ErrorCode);
        Assert.Null(dapperEx.InnerException);
        Assert.DoesNotContain(secretSql, dapperEx.ToString(), StringComparison.Ordinal);
        AssertLogsClean(log2, [secretSql, "SENTINEL_VAL_D18", "app.secret_opt"]);

        // 3. JsonException containing raw setting value -> SETTING_VALUE_INVALID_JSON.
        (CompanySettingsService svc3, _, CapturingLogger<CompanySettingsService> log3) = CreateMockedMutationService(
            onSettingsUpsert: _ => throw new JsonException(secretJson));
        ApplicationValidationException jsonEx = await Assert.ThrowsAsync<ApplicationValidationException>(() =>
            svc3.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.secret_opt", "SENTINEL_VAL_D18", CompanySettingValueType.String)));
        Assert.Equal("SETTING_VALUE_INVALID_JSON", jsonEx.ErrorCode);
        Assert.Null(jsonEx.InnerException);
        Assert.DoesNotContain(secretJson, jsonEx.ToString(), StringComparison.Ordinal);
        AssertLogsClean(log3, [secretJson, "SENTINEL_VAL_D18", "app.secret_opt"]);
    }

    [Fact]
    public async Task P101A_D19_ProviderTranslation_IoAndUnauthorizedAccessWithPaths_SanitizedAtBoundary()
    {
        const string secretPath = @"C:\Users\SecretTenant\LedgerDesk\company.db";

        (CompanySettingsService svcIo, _, CapturingLogger<CompanySettingsService> logIo) = CreateMockedMutationService(
            onSettingsUpsert: _ => throw new IOException($"Failed opening {secretPath}"));
        ApplicationServiceException ioEx = await Assert.ThrowsAsync<ApplicationServiceException>(() =>
            svcIo.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.secret_opt", "V", CompanySettingValueType.String)));
        Assert.Equal("SETTINGS_STORAGE_IO_FAILED", ioEx.ErrorCode);
        Assert.Null(ioEx.InnerException);
        Assert.DoesNotContain(secretPath, ioEx.ToString(), StringComparison.Ordinal);
        AssertLogsClean(logIo, [secretPath, "app.secret_opt"]);

        (CompanySettingsService svcUnauth, _, CapturingLogger<CompanySettingsService> logUnauth) = CreateMockedMutationService(
            onSettingsUpsert: _ => throw new UnauthorizedAccessException($"Denied {secretPath}"));
        ApplicationServiceException unauthEx = await Assert.ThrowsAsync<ApplicationServiceException>(() =>
            svcUnauth.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.secret_opt", "V", CompanySettingValueType.String)));
        Assert.Equal("SETTINGS_STORAGE_IO_FAILED", unauthEx.ErrorCode);
        Assert.Null(unauthEx.InnerException);
        Assert.DoesNotContain(secretPath, unauthEx.ToString(), StringComparison.Ordinal);
        AssertLogsClean(logUnauth, [secretPath, "app.secret_opt"]);
    }

    [Fact]
    public async Task P101A_D20_ProviderTranslation_UnexpectedSensitiveAndNestedProviderChains_SanitizedAtBoundary()
    {
        const string secret = "SUPER_SECRET_DEEP_CHAIN_TOKEN";
        const string secretPath = @"C:\Secret\Deep\company.db";

        Exception deepChain = new InvalidOperationException(
            $"Outer {secret}",
            new AggregateException(new IOException($"Inner {secretPath}")));

        (CompanySettingsService svc, _, CapturingLogger<CompanySettingsService> logger) = CreateMockedMutationService(
            onSettingsUpsert: _ => throw deepChain);

        ApplicationServiceException ex = await Assert.ThrowsAsync<ApplicationServiceException>(() =>
            svc.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.secret_opt", "VAL_DEEP", CompanySettingValueType.String)));

        Assert.Equal("SETTINGS_OPERATION_FAILED", ex.ErrorCode);
        Assert.Null(ex.InnerException);
        Assert.DoesNotContain(secret, ex.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secretPath, ex.ToString(), StringComparison.Ordinal);
        AssertLogsClean(logger, [secret, secretPath, "VAL_DEEP", "app.secret_opt"]);
    }

    #endregion

    #region Group T — Rollback, Disposal, Cancellation, Outcome & Zero-Leakage Matrix (P101A_T01..T21, T25)

    [Fact]
    public async Task P101A_T01_Cancellation_FollowedBySuccessfulRollbackAndDisposal_ThrowsSanitizedOceWithZeroPartialRows()
    {
        using CancellationTokenSource cts = new();
        (CompanySettingsService svc, IUnitOfWork uow, CapturingLogger<CompanySettingsService> logger) = CreateMockedMutationService(
            onSettingsUpsert: _ =>
            {
                cts.Cancel();
                throw new OperationCanceledException("RAW_SECRET_T01", cts.Token);
            });

        OperationCanceledException thrown = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            svc.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.secret_t01", "VAL_T01", CompanySettingValueType.String), cts.Token));

        Assert.Equal("The company settings operation was canceled.", thrown.Message);
        Assert.Null(thrown.InnerException);
        Assert.Equal(cts.Token, thrown.CancellationToken);
        await uow.Received(1).RollbackAsync(CancellationToken.None);
        await uow.Received(1).DisposeAsync();
        AssertLogsClean(logger, ["RAW_SECRET_T01", "VAL_T01", "app.secret_t01"]);
    }

    [Fact]
    public async Task P101A_T02_Cancellation_FollowedByRollbackFailure_PreservesSanitizedOceAndLogsUnknown()
    {
        using CancellationTokenSource cts = new();
        (CompanySettingsService svc, IUnitOfWork uow, CapturingLogger<CompanySettingsService> logger) = CreateMockedMutationService(
            onSettingsUpsert: _ =>
            {
                cts.Cancel();
                throw new OperationCanceledException("RAW_CANCEL_T02", cts.Token);
            },
            onRollback: _ => throw new IOException("RAW_ROLLBACK_ERR_T02"));

        OperationCanceledException thrown = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            svc.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.secret_t02", "VAL_T02", CompanySettingValueType.String), cts.Token));

        Assert.Equal("The company settings operation was canceled.", thrown.Message);
        Assert.Null(thrown.InnerException);
        Assert.Equal(cts.Token, thrown.CancellationToken);
        await uow.Received(1).RollbackAsync(CancellationToken.None);
        await uow.Received(1).DisposeAsync();
        Assert.Contains(logger.Entries, static e => e.EventId == 3104 && e.Message.Contains("Unknown", StringComparison.Ordinal));
        AssertLogsClean(logger, ["RAW_CANCEL_T02", "RAW_ROLLBACK_ERR_T02", "VAL_T02", "app.secret_t02"]);
    }

    [Fact]
    public async Task P101A_T03_Cancellation_FollowedByDisposalFailure_PreservesSanitizedOceAndRolledBackOutcome()
    {
        using CancellationTokenSource cts = new();
        (CompanySettingsService svc, IUnitOfWork uow, CapturingLogger<CompanySettingsService> logger) = CreateMockedMutationService(
            onSettingsUpsert: _ =>
            {
                cts.Cancel();
                throw new OperationCanceledException("RAW_CANCEL_T03", cts.Token);
            },
            onDispose: () => throw new IOException("RAW_DISPOSE_ERR_T03"));

        OperationCanceledException thrown = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            svc.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.secret_t03", "VAL_T03", CompanySettingValueType.String), cts.Token));

        Assert.Equal("The company settings operation was canceled.", thrown.Message);
        Assert.Null(thrown.InnerException);
        Assert.Equal(cts.Token, thrown.CancellationToken);
        await uow.Received(1).RollbackAsync(CancellationToken.None);
        await uow.Received(1).DisposeAsync();
        Assert.Contains(logger.Entries, static e => e.EventId == 3105 && e.Message.Contains("RolledBack", StringComparison.Ordinal));
        AssertLogsClean(logger, ["RAW_CANCEL_T03", "RAW_DISPOSE_ERR_T03", "VAL_T03", "app.secret_t03"]);
    }

    [Fact]
    public async Task P101A_T04_Cancellation_FollowedByBothRollbackAndDisposalFailures_PreservesSanitizedOceAndLogsBoth()
    {
        using CancellationTokenSource cts = new();
        (CompanySettingsService svc, IUnitOfWork uow, CapturingLogger<CompanySettingsService> logger) = CreateMockedMutationService(
            onSettingsUpsert: _ =>
            {
                cts.Cancel();
                throw new OperationCanceledException("RAW_CANCEL_T04", cts.Token);
            },
            onRollback: _ => throw new IOException("RAW_RB_T04"),
            onDispose: () => throw new InvalidOperationException("RAW_DISP_T04"));

        OperationCanceledException thrown = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            svc.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.secret_t04", "VAL_T04", CompanySettingValueType.String), cts.Token));

        Assert.Equal("The company settings operation was canceled.", thrown.Message);
        Assert.Null(thrown.InnerException);
        await uow.Received(1).RollbackAsync(CancellationToken.None);
        await uow.Received(1).DisposeAsync();
        Assert.Contains(logger.Entries, static e => e.EventId == 3104);
        Assert.Contains(logger.Entries, static e => e.EventId == 3105 && e.Message.Contains("Unknown", StringComparison.Ordinal));
        AssertLogsClean(logger, ["RAW_CANCEL_T04", "RAW_RB_T04", "RAW_DISP_T04", "VAL_T04", "app.secret_t04"]);
    }

    [Fact]
    public async Task P101A_T05_BusinessRuleException_FollowedByRollbackFailure_PreservesPrimaryBusinessRuleException()
    {
        BusinessRuleViolationException primaryRule = BusinessRuleViolationException.Create("BUSINESS_RULE_VIOLATION", "RULE_TEST_T05");
        (CompanySettingsService svc, IUnitOfWork uow, CapturingLogger<CompanySettingsService> logger) = CreateMockedMutationService(
            onSettingsUpsert: _ => throw primaryRule,
            onRollback: _ => throw new IOException("RAW_RB_T05"));

        BusinessRuleViolationException thrown = await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            svc.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.secret_t05", "VAL_T05", CompanySettingValueType.String)));

        Assert.Same(primaryRule, thrown);
        Assert.Null(thrown.InnerException);
        await uow.Received(1).RollbackAsync(CancellationToken.None);
        await uow.Received(1).DisposeAsync();
        Assert.Contains(logger.Entries, static e => e.EventId == 3104 && e.Message.Contains("Unknown", StringComparison.Ordinal));
        AssertLogsClean(logger, ["RAW_RB_T05", "VAL_T05", "app.secret_t05"]);
    }

    [Fact]
    public async Task P101A_T06_PersistenceException_FollowedByDisposalFailure_PreservesSanitizedPersistenceException()
    {
        (CompanySettingsService svc, IUnitOfWork uow, CapturingLogger<CompanySettingsService> logger) = CreateMockedMutationService(
            onSettingsUpsert: _ => throw new PersistenceBusyException("RAW_SQL_T06", DatabaseKind.Company, "UpsertSetting", 5, 5, new IOException("RAW_INNER_T06")),
            onDispose: () => throw new IOException("RAW_DISPOSE_T06"));

        PersistenceBusyException thrown = await Assert.ThrowsAsync<PersistenceBusyException>(() =>
            svc.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.secret_t06", "VAL_T06", CompanySettingValueType.String)));

        Assert.Null(thrown.InnerException);
        Assert.Equal(5, thrown.SqliteErrorCode);
        Assert.DoesNotContain("RAW_SQL_T06", thrown.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("RAW_INNER_T06", thrown.ToString(), StringComparison.Ordinal);
        await uow.Received(1).RollbackAsync(CancellationToken.None);
        await uow.Received(1).DisposeAsync();
        Assert.Contains(logger.Entries, static e => e.EventId == 3105 && e.Message.Contains("RolledBack", StringComparison.Ordinal));
        AssertLogsClean(logger, ["RAW_SQL_T06", "RAW_INNER_T06", "RAW_DISPOSE_T06", "VAL_T06", "app.secret_t06"]);
    }

    [Fact]
    public async Task P101A_T07_CommitFailure_FollowedByDisposalFailure_SurfacesTransactionOutcomeUnknown()
    {
        (CompanySettingsService svc, IUnitOfWork uow, CapturingLogger<CompanySettingsService> logger) = CreateMockedMutationService(
            onCommit: _ => throw new IOException("RAW_COMMIT_ERR_T07"),
            commitOutcomeOnThrow: UnitOfWorkTransactionOutcome.CommitUncertain,
            onDispose: () => throw new InvalidOperationException("RAW_DISP_ERR_T07"));

        ApplicationServiceException thrown = await Assert.ThrowsAsync<ApplicationServiceException>(() =>
            svc.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.secret_t07", "VAL_T07", CompanySettingValueType.String)));

        Assert.Equal("SETTINGS_TRANSACTION_OUTCOME_UNKNOWN", thrown.ErrorCode);
        Assert.Null(thrown.InnerException);
        await uow.DidNotReceive().RollbackAsync(Arg.Any<CancellationToken>());
        await uow.Received(1).DisposeAsync();
        Assert.Contains(logger.Entries, static e => e.EventId == 3103);
        Assert.Contains(logger.Entries, static e => e.EventId == 3105 && e.Message.Contains("Unknown", StringComparison.Ordinal));
        AssertLogsClean(logger, ["RAW_COMMIT_ERR_T07", "RAW_DISP_ERR_T07", "VAL_T07", "app.secret_t07"]);
    }

    [Fact]
    public async Task P101A_T08_WorkspaceLockReleaseFailureAfterCommit_SurfacesCommittedLockReleaseFailedWithoutLeakingPath()
    {
        const string secretWsPath = @"C:\SecretTenantPath\Workspace\ledger.lock";
        (CompanySettingsService svc, IUnitOfWork uow, CapturingLogger<CompanySettingsService> logger) = CreateMockedMutationService(
            onDispose: () => throw new WorkspaceLockUnavailableException($"Failed releasing mutex for {secretWsPath}", new InvalidOperationException("RAW_MUTEX_INNER")));

        ApplicationServiceException thrown = await Assert.ThrowsAsync<ApplicationServiceException>(() =>
            svc.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.secret_t08", "VAL_T08", CompanySettingValueType.String)));

        Assert.Equal("SETTINGS_COMMITTED_WORKSPACE_LOCK_RELEASE_FAILED", thrown.ErrorCode);
        Assert.Null(thrown.InnerException);
        Assert.DoesNotContain(secretWsPath, thrown.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("RAW_MUTEX_INNER", thrown.ToString(), StringComparison.Ordinal);
        await uow.DidNotReceive().RollbackAsync(Arg.Any<CancellationToken>());
        await uow.Received(1).DisposeAsync();
        Assert.Contains(logger.Entries, static e => e.EventId == 3106 && e.Message.Contains("Committed", StringComparison.Ordinal));
        AssertLogsClean(logger, [secretWsPath, "RAW_MUTEX_INNER", "VAL_T08", "app.secret_t08"]);
    }

    [Fact]
    public async Task P101A_T09_DisposalInvokedStrictlyOnce_AcrossHappyCancellationBusinessPersistenceRollbackAndCommitPaths()
    {
        // 1. Happy path
        (CompanySettingsService s1, IUnitOfWork u1, _) = CreateMockedMutationService();
        await s1.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.k1", "v", CompanySettingValueType.String));
        await u1.Received(1).DisposeAsync();

        // 2. Pre-commit cancellation
        using CancellationTokenSource cts = new();
        (CompanySettingsService s2, IUnitOfWork u2, _) = CreateMockedMutationService(
            onSettingsUpsert: _ => { cts.Cancel(); throw new OperationCanceledException(cts.Token); });
        await Assert.ThrowsAsync<OperationCanceledException>(() => s2.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.k2", "v", CompanySettingValueType.String), cts.Token));
        await u2.Received(1).DisposeAsync();

        // 3. Business rule failure
        (CompanySettingsService s3, IUnitOfWork u3, _) = CreateMockedMutationService(
            onSettingsUpsert: _ => throw BusinessRuleViolationException.Create("BUSINESS_RULE_VIOLATION", "R1"));
        await Assert.ThrowsAsync<BusinessRuleViolationException>(() => s3.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.k3", "v", CompanySettingValueType.String)));
        await u3.Received(1).DisposeAsync();

        // 4. Rollback failure + Dispose failure
        (CompanySettingsService s4, IUnitOfWork u4, _) = CreateMockedMutationService(
            onSettingsUpsert: _ => throw new PersistenceBusyException("busy", DatabaseKind.Company, "Op", 5, 5),
            onRollback: _ => throw new IOException("rb"),
            onDispose: () => throw new IOException("disp"));
        await Assert.ThrowsAsync<PersistenceBusyException>(() => s4.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.k4", "v", CompanySettingValueType.String)));
        await u4.Received(1).DisposeAsync();

        // 5. Commit failure + Dispose failure
        (CompanySettingsService s5, IUnitOfWork u5, _) = CreateMockedMutationService(
            onCommit: _ => throw new IOException("commit"),
            commitOutcomeOnThrow: UnitOfWorkTransactionOutcome.CommitUncertain,
            onDispose: () => throw new IOException("disp"));
        await Assert.ThrowsAsync<ApplicationServiceException>(() => s5.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.k5", "v", CompanySettingValueType.String)));
        await u5.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task P101A_T10_RollbackAttemptedStrictlyOnceOnActiveFailure_AndZeroTimesWhenNotStartedOrCommitted()
    {
        // 1. Active failure -> RollbackAsync(CancellationToken.None) called strictly once even when rollback throws.
        (CompanySettingsService s1, IUnitOfWork u1, _) = CreateMockedMutationService(
            onSettingsUpsert: _ => throw new IOException("write fail"),
            onRollback: _ => throw new IOException("rb fail"));
        await Assert.ThrowsAsync<ApplicationServiceException>(() => s1.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.k1", "v", CompanySettingValueType.String)));
        await u1.Received(1).RollbackAsync(CancellationToken.None);

        // 2. BeginImmediateAsync fails (NotStarted) -> RollbackAsync called 0 times.
        (CompanySettingsService s2, IUnitOfWork u2, _) = CreateMockedMutationService(
            onBegin: _ => throw new PersistenceBusyException("begin fail", DatabaseKind.Company, "Begin", 5, 5));
        await Assert.ThrowsAsync<PersistenceBusyException>(() => s2.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.k2", "v", CompanySettingValueType.String)));
        await u2.DidNotReceive().RollbackAsync(Arg.Any<CancellationToken>());

        // 3. Committed -> RollbackAsync called 0 times even if DisposeAsync throws.
        (CompanySettingsService s3, IUnitOfWork u3, _) = CreateMockedMutationService(
            onDispose: () => throw new IOException("post-commit dispose fail"));
        await Assert.ThrowsAsync<ApplicationServiceException>(() => s3.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.k3", "v", CompanySettingValueType.String)));
        await u3.DidNotReceive().RollbackAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task P101A_T11_CleanupExceptionNeverReplacesPrimaryCancellationException()
    {
        using CancellationTokenSource cts = new();
        (CompanySettingsService svc, _, _) = CreateMockedMutationService(
            onSettingsUpsert: _ => { cts.Cancel(); throw new OperationCanceledException(cts.Token); },
            onDispose: () => throw new InvalidOperationException("CLEANUP_BOOM"));

        OperationCanceledException ex = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            svc.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.k11", "v", CompanySettingValueType.String), cts.Token));
        Assert.Equal("The company settings operation was canceled.", ex.Message);
        Assert.Null(ex.InnerException);
    }

    [Fact]
    public async Task P101A_T12_CleanupExceptionsNeverReplacePrimarySafeApplicationException()
    {
        ApplicationValidationException primary = ApplicationValidationException.Create("SETTING_VALUE_INVALID", "SettingValue");
        (CompanySettingsService svc, _, _) = CreateMockedMutationService(
            onSettingsUpsert: _ => throw primary,
            onRollback: _ => throw new IOException(@"C:\Secret\lock"),
            onDispose: () => throw new InvalidOperationException("DISPOSE_BOOM"));

        ApplicationValidationException ex = await Assert.ThrowsAsync<ApplicationValidationException>(() =>
            svc.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.k12", "v", CompanySettingValueType.String)));
        Assert.Same(primary, ex);
        Assert.Null(ex.InnerException);
    }

    [Fact]
    public async Task P101A_T13_UnknownTransactionOutcome_ProducesExplicitSafeErrorWithEmptyDataAndNullInner()
    {
        (CompanySettingsService svc, _, _) = CreateMockedMutationService(
            onCommit: _ => throw new PersistenceBusyException("SQLITE_BUSY_COMMIT", DatabaseKind.Company, "Commit", 5, 5),
            commitOutcomeOnThrow: UnitOfWorkTransactionOutcome.CommitUncertain);

        ApplicationServiceException ex = await Assert.ThrowsAsync<ApplicationServiceException>(() =>
            svc.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.k13", "v", CompanySettingValueType.String)));

        Assert.Equal("SETTINGS_TRANSACTION_OUTCOME_UNKNOWN", ex.ErrorCode);
        Assert.Contains("Do not automatically retry", ex.Message, StringComparison.Ordinal);
        Assert.Null(ex.InnerException);
        Assert.Empty(ex.Data);
    }

    [Fact]
    public async Task P101A_T14_NoAutomaticRetryOccursAfterUncertainCommit()
    {
        IUnitOfWorkFactory factory = Substitute.For<IUnitOfWorkFactory>();
        IUnitOfWork uow = Substitute.For<IUnitOfWork>();
        ICompanySettingsRepository settingsRepo = Substitute.For<ICompanySettingsRepository>();
        IAuditLogRepository auditRepo = Substitute.For<IAuditLogRepository>();
        CapturingLogger<CompanySettingsService> logger = new();

        uow.HasActiveTransaction.Returns(false);
        uow.LastTransactionOutcome.Returns(UnitOfWorkTransactionOutcome.CommitUncertain);
        uow.CommitAsync(Arg.Any<CancellationToken>())
            .ThrowsAsync(new PersistenceBusyException("transient commit fail", DatabaseKind.Company, "Commit", 5, 5));
        factory.CreateCompanyUnitOfWorkAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(uow);
        settingsRepo.GetByKeyAsync(uow, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((CompanySettingRecord?)null);
        auditRepo.GetByEntityAsync(uow, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<AuditLogRecord>());
        auditRepo.AppendAsync(uow, Arg.Any<AuditLogRecord>(), Arg.Any<CancellationToken>()).Returns(1L);

        CompanySettingsService svc = new(factory, settingsRepo, auditRepo, CompanySettingRedactionPolicy.CreateDefault(), new FixedTimeProvider(FixedUtcTime), logger);

        ApplicationServiceException ex = await Assert.ThrowsAsync<ApplicationServiceException>(() =>
            svc.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.k14", "v", CompanySettingValueType.String)));
        Assert.Equal("SETTINGS_TRANSACTION_OUTCOME_UNKNOWN", ex.ErrorCode);

        await factory.Received(1).CreateCompanyUnitOfWorkAsync(CompanyIdA, Arg.Any<CancellationToken>());
        await uow.Received(1).BeginImmediateAsync(Arg.Any<CancellationToken>());
        await settingsRepo.Received(1).UpsertAsync(uow, Arg.Any<CompanySettingRecord>(), Arg.Any<CancellationToken>());
        await auditRepo.Received(1).AppendAsync(uow, Arg.Any<AuditLogRecord>(), Arg.Any<CancellationToken>());
        await uow.Received(1).CommitAsync(Arg.Any<CancellationToken>());
        await uow.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task P101A_T15_ZeroRawProviderSqlPathValueOrSensitiveKeyLeakage_AcrossAllPhasesAndLogs()
    {
        const string sentinelSql = "SENTINEL_SQL_SELECT_FROM_SECRET";
        const string sentinelPath = @"C:\SecretTenant\Company.db";
        const string sentinelVal = "SENTINEL_SETTING_VALUE_ABC";
        const string sentinelKey = "smtp.secret_api_key";
        const string sentinelProvider = "SENTINEL_RAW_PROVIDER_MSG_XYZ";
        string[] sentinels = [sentinelSql, sentinelPath, sentinelVal, sentinelKey, sentinelProvider];

        // Pre-commit + rollback + dispose failure with all sentinels embedded
        (CompanySettingsService svc1, _, CapturingLogger<CompanySettingsService> log1) = CreateMockedMutationService(
            onSettingsUpsert: _ => throw new PersistenceCorruptionException($"{sentinelSql} | {sentinelProvider}", DatabaseKind.Company, "Upsert", 11, 11, new IOException(sentinelPath)),
            onRollback: _ => throw new IOException($"{sentinelPath} | {sentinelProvider}"),
            onDispose: () => throw new WorkspaceLockUnavailableException($"{sentinelPath} | {sentinelProvider}"));

        PersistenceCorruptionException ex1 = await Assert.ThrowsAsync<PersistenceCorruptionException>(() =>
            svc1.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, sentinelKey, sentinelVal, CompanySettingValueType.String)));
        Assert.Null(ex1.InnerException);
        AssertNoSentinels(ex1.ToString(), sentinels);
        AssertLogsClean(log1, sentinels);

        // Commit failure + dispose failure with all sentinels embedded
        (CompanySettingsService svc2, _, CapturingLogger<CompanySettingsService> log2) = CreateMockedMutationService(
            onCommit: _ => throw new IOException($"{sentinelSql} | {sentinelPath} | {sentinelProvider}"),
            commitOutcomeOnThrow: UnitOfWorkTransactionOutcome.CommitUncertain,
            onDispose: () => throw new InvalidOperationException($"{sentinelProvider} | {sentinelPath}"));

        ApplicationServiceException ex2 = await Assert.ThrowsAsync<ApplicationServiceException>(() =>
            svc2.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, sentinelKey, sentinelVal, CompanySettingValueType.String)));
        Assert.Equal("SETTINGS_TRANSACTION_OUTCOME_UNKNOWN", ex2.ErrorCode);
        Assert.Null(ex2.InnerException);
        AssertNoSentinels(ex2.ToString(), sentinels);
        AssertLogsClean(log2, sentinels);
    }

    [Fact]
    public async Task P101A_T16_SuccessfulCommitFollowedByNonLockDisposalFailure_PreservesCommitted_AndRev9ExactOnceGuarantees()
    {
        // Subcase A: CommitAsync returns normally, DisposeAsync throws non-lock IOException -> SETTINGS_COMMITTED_DISPOSAL_FAILED.
        const string secretErr = @"C:\Secret\conn_close_err_T16";
        (CompanySettingsService svcA, IUnitOfWork uowA, CapturingLogger<CompanySettingsService> logA) = CreateMockedMutationService(
            onDispose: () => throw new IOException(secretErr));

        ApplicationServiceException exA = await Assert.ThrowsAsync<ApplicationServiceException>(() =>
            svcA.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.t16_a", "VAL_A", CompanySettingValueType.String)));

        Assert.Equal("SETTINGS_COMMITTED_DISPOSAL_FAILED", exA.ErrorCode);
        Assert.Null(exA.InnerException);
        Assert.DoesNotContain(secretErr, exA.ToString(), StringComparison.Ordinal);
        await uowA.DidNotReceive().RollbackAsync(Arg.Any<CancellationToken>());
        await uowA.Received(1).CommitAsync(Arg.Any<CancellationToken>());
        await uowA.Received(1).DisposeAsync();
        Assert.Contains(logA.Entries, static e => e.EventId == 3105 && e.Message.Contains("Committed", StringComparison.Ordinal));
        AssertLogsClean(logA, [secretErr, "VAL_A", "app.t16_a"]);

        // Subcase B (Rev 9): Real SQLite COMMIT succeeds, post-COMMIT transaction disposal throws inside CommitAsync!
        // Service observes LastTransactionOutcome == Committed -> surfaces SETTINGS_COMMITTED_DISPOSAL_FAILED, 0 retries, DB retains committed row!
        using RealSettingsTestHarness harness = await RealSettingsTestHarness.CreateAsync(allowlist: ["invoice.t16_rev9"]);
        int txDisposeCount = 0;
        int connDisposeCount = 0;
        IWorkspaceLockHandle ownedLock = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
        SqliteUnitOfWork hookedUow = new(
            harness.ConnectionFactory,
            DatabaseKind.Company,
            CompanyIdA,
            harness.WorkspaceLock,
            ownedLock,
            ownsLockHandle: true,
            cleanupHooks: new UnitOfWorkCleanupHooks(
                DisposeTransactionAsync: async tx =>
                {
                    txDisposeCount++;
                    await tx.DisposeAsync();
                    throw new IOException("RAW_POST_COMMIT_TX_DISPOSE_T16");
                },
                DisposeConnectionAsync: async conn =>
                {
                    connDisposeCount++;
                    await conn.DisposeAsync();
                }));

        IUnitOfWorkFactory singleUowFactory = Substitute.For<IUnitOfWorkFactory>();
        singleUowFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA, Arg.Any<CancellationToken>()).Returns(hookedUow);

        CapturingLogger<CompanySettingsService> logB = new();
        CompanySettingsService svcB = new(singleUowFactory, harness.SettingsRepository, harness.AuditLogRepository, harness.Policy, harness.Clock, logB);

        ApplicationServiceException exB = await Assert.ThrowsAsync<ApplicationServiceException>(() =>
            svcB.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "invoice.t16_rev9", "COMMITTED_VAL", CompanySettingValueType.String)));

        Assert.Equal("SETTINGS_COMMITTED_DISPOSAL_FAILED", exB.ErrorCode);
        Assert.Null(exB.InnerException);
        Assert.Equal(UnitOfWorkTransactionOutcome.Committed, hookedUow.LastTransactionOutcome);
        Assert.Equal(1, txDisposeCount);
        Assert.Equal(1, connDisposeCount);
        Assert.False(ownedLock.IsHeld);
        AssertLogsClean(logB, ["RAW_POST_COMMIT_TX_DISPOSE_T16"]);

        // Row persisted on disk and workspace lock is cleanly acquirable.
        CompanySettingRecord? persisted = await harness.Service.GetByKeyAsync(CompanyIdA, "invoice.t16_rev9");
        Assert.NotNull(persisted);
        Assert.Equal("COMMITTED_VAL", persisted!.SettingValue);
    }

    [Fact]
    public async Task P101A_T17_NestedAggregateException_WithCancellationProviderAndCleanup_IsNeverMisclassifiedAsOrdinaryCancellation()
    {
        const string secretCancel = "SECRET_CANCEL_VAL_T17";
        const string secretSql = "SELECT secret FROM company_settings";
        const string secretPath = @"C:\Secret\db_t17";
        const string secretCleanup = "SECRET_CLEANUP_KEY_T17";
        string[] sentinels = [secretCancel, secretSql, secretPath, secretCleanup, "app.secret_t17", "VAL_T17"];

        AggregateException nestedAgg = new(
            new OperationCanceledException(secretCancel),
            new PersistenceBusyException(secretSql, DatabaseKind.Company, "Upsert", 5, 5, new IOException(secretPath)),
            new AggregateException(new InvalidOperationException(secretCleanup)));

        // 1. Pre-commit mixed aggregate -> NOT ordinary cancellation; surfaces sanitized PersistenceBusyException.
        (CompanySettingsService svcPre, _, CapturingLogger<CompanySettingsService> logPre) = CreateMockedMutationService(
            onSettingsUpsert: _ => throw nestedAgg);
        PersistenceBusyException preEx = await Assert.ThrowsAsync<PersistenceBusyException>(() =>
            svcPre.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.secret_t17", "VAL_T17", CompanySettingValueType.String)));
        Assert.Null(preEx.InnerException);
        AssertNoSentinels(preEx.ToString(), sentinels);
        AssertLogsClean(logPre, sentinels);

        // 2. Commit-phase mixed aggregate -> surfaces SETTINGS_TRANSACTION_OUTCOME_UNKNOWN.
        (CompanySettingsService svcCommit, _, CapturingLogger<CompanySettingsService> logCommit) = CreateMockedMutationService(
            onCommit: _ => throw nestedAgg,
            commitOutcomeOnThrow: UnitOfWorkTransactionOutcome.CommitUncertain);
        ApplicationServiceException commitEx = await Assert.ThrowsAsync<ApplicationServiceException>(() =>
            svcCommit.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.secret_t17", "VAL_T17", CompanySettingValueType.String)));
        Assert.Equal("SETTINGS_TRANSACTION_OUTCOME_UNKNOWN", commitEx.ErrorCode);
        Assert.Null(commitEx.InnerException);
        AssertNoSentinels(commitEx.ToString(), sentinels);
        AssertLogsClean(logCommit, sentinels);
    }

    [Fact]
    public async Task P101A_T18_DisposalFailureAfterSuccessfulRollback_PreservesRolledBackOutcomeAndPrimaryException()
    {
        BusinessRuleViolationException primaryRule = BusinessRuleViolationException.Create("BUSINESS_RULE_VIOLATION", "RULE_T18");
        (CompanySettingsService svc1, IUnitOfWork uow1, CapturingLogger<CompanySettingsService> log1) = CreateMockedMutationService(
            onSettingsUpsert: _ => throw primaryRule,
            onDispose: () => throw new IOException("RAW_DISPOSE_ERR_T18"));

        BusinessRuleViolationException thrown1 = await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            svc1.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.secret_t18", "VAL_T18", CompanySettingValueType.String)));
        Assert.Same(primaryRule, thrown1);
        await uow1.Received(1).RollbackAsync(CancellationToken.None);
        await uow1.Received(1).DisposeAsync();
        Assert.Contains(log1.Entries, static e => e.EventId == 3105 && e.Message.Contains("RolledBack", StringComparison.Ordinal));
        AssertLogsClean(log1, ["RAW_DISPOSE_ERR_T18", "VAL_T18", "app.secret_t18"]);

        // Sub-check with PersistenceException primary + Dispose failure -> RolledBack preserved.
        (CompanySettingsService svc2, _, CapturingLogger<CompanySettingsService> log2) = CreateMockedMutationService(
            onSettingsUpsert: _ => throw new PersistenceReadOnlyException("RAW_RO_T18", DatabaseKind.Company, "Upsert", 8, 8),
            onDispose: () => throw new IOException("RAW_DISPOSE_ERR2_T18"));

        PersistenceReadOnlyException thrown2 = await Assert.ThrowsAsync<PersistenceReadOnlyException>(() =>
            svc2.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.secret_t18", "VAL_T18", CompanySettingValueType.String)));
        Assert.Null(thrown2.InnerException);
        Assert.Contains(log2.Entries, static e => e.EventId == 3105 && e.Message.Contains("RolledBack", StringComparison.Ordinal));
        AssertLogsClean(log2, ["RAW_RO_T18", "RAW_DISPOSE_ERR2_T18", "VAL_T18", "app.secret_t18"]);
    }

    [Fact]
    public async Task P101A_T19_ExceptionAfterSuccessfulCommit_DistinguishesKnownCommittedFromUncertainCommit()
    {
        // Subcase A (Known-Committed): CommitAsync returned normally, DisposeAsync throws OperationCanceledException -> NOT ordinary cancellation!
        (CompanySettingsService svcA, IUnitOfWork uowA, CapturingLogger<CompanySettingsService> logA) = CreateMockedMutationService(
            onDispose: () => throw new OperationCanceledException("POST_COMMIT_CANCEL_T19"));
        ApplicationServiceException exA = await Assert.ThrowsAsync<ApplicationServiceException>(() =>
            svcA.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.t19_a", "V", CompanySettingValueType.String)));
        Assert.Equal("SETTINGS_COMMITTED_DISPOSAL_FAILED", exA.ErrorCode);
        Assert.Null(exA.InnerException);
        await uowA.DidNotReceive().RollbackAsync(Arg.Any<CancellationToken>());
        Assert.Contains(logA.Entries, static e => e.EventId == 3105 && e.Message.Contains("Committed", StringComparison.Ordinal));
        AssertLogsClean(logA, ["POST_COMMIT_CANCEL_T19"]);

        // Subcase B (Uncertain Commit): CommitAsync throws with CommitUncertain -> SETTINGS_TRANSACTION_OUTCOME_UNKNOWN!
        (CompanySettingsService svcB, IUnitOfWork uowB, CapturingLogger<CompanySettingsService> logB) = CreateMockedMutationService(
            onCommit: _ => throw new IOException("UNCERTAIN_COMMIT_T19"),
            commitOutcomeOnThrow: UnitOfWorkTransactionOutcome.CommitUncertain);
        ApplicationServiceException exB = await Assert.ThrowsAsync<ApplicationServiceException>(() =>
            svcB.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.t19_b", "V", CompanySettingValueType.String)));
        Assert.Equal("SETTINGS_TRANSACTION_OUTCOME_UNKNOWN", exB.ErrorCode);
        Assert.Null(exB.InnerException);
        await uowB.DidNotReceive().RollbackAsync(Arg.Any<CancellationToken>());
        Assert.DoesNotContain(logB.Entries, static e => e.Message.Contains("RolledBack", StringComparison.Ordinal));
        AssertLogsClean(logB, ["UNCERTAIN_COMMIT_T19"]);
    }

    [Fact]
    public async Task P101A_T20_CommitTimeOperationCanceledException_ClassifiedAcrossPreCommitPostCommitAndUncertainCases()
    {
        // Case 1: CommitAsync throws OperationCanceledException with LastTransactionOutcome == PreCommitCanceled -> sanitized OCE + Rollback!
        using CancellationTokenSource cts1 = new();
        (CompanySettingsService svc1, IUnitOfWork uow1, _) = CreateMockedMutationService(
            onCommit: _ => { cts1.Cancel(); throw new OperationCanceledException("RAW_PRE_COMMIT_OCE", cts1.Token); },
            commitOutcomeOnThrow: UnitOfWorkTransactionOutcome.PreCommitCanceled,
            hasActiveAfterCommitThrow: true);
        OperationCanceledException oce1 = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            svc1.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.t20_1", "V", CompanySettingValueType.String), CancellationToken.None));
        Assert.Equal("The company settings operation was canceled.", oce1.Message);
        Assert.Null(oce1.InnerException);
        await uow1.Received(1).RollbackAsync(CancellationToken.None);

        // Case 2: CommitAsync throws OperationCanceledException with LastTransactionOutcome == CommitUncertain -> SETTINGS_TRANSACTION_OUTCOME_UNKNOWN (NOT OCE!).
        (CompanySettingsService svc2, IUnitOfWork uow2, _) = CreateMockedMutationService(
            onCommit: _ => throw new OperationCanceledException("RAW_UNCERTAIN_OCE"),
            commitOutcomeOnThrow: UnitOfWorkTransactionOutcome.CommitUncertain);
        ApplicationServiceException ex2 = await Assert.ThrowsAsync<ApplicationServiceException>(() =>
            svc2.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.t20_2", "V", CompanySettingValueType.String), CancellationToken.None));
        Assert.Equal("SETTINGS_TRANSACTION_OUTCOME_UNKNOWN", ex2.ErrorCode);
        await uow2.DidNotReceive().RollbackAsync(Arg.Any<CancellationToken>());

        // Case 3: CommitAsync throws OperationCanceledException with LastTransactionOutcome == Committed -> SETTINGS_COMMITTED_DISPOSAL_FAILED (NOT OCE!).
        (CompanySettingsService svc3, IUnitOfWork uow3, _) = CreateMockedMutationService(
            onCommit: _ => throw new OperationCanceledException("RAW_POST_COMMIT_OCE"),
            commitOutcomeOnThrow: UnitOfWorkTransactionOutcome.Committed);
        ApplicationServiceException ex3 = await Assert.ThrowsAsync<ApplicationServiceException>(() =>
            svc3.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.t20_3", "V", CompanySettingValueType.String), CancellationToken.None));
        Assert.Equal("SETTINGS_COMMITTED_DISPOSAL_FAILED", ex3.ErrorCode);
        await uow3.DidNotReceive().RollbackAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task P101A_T21_UncertainCommit_EvenIfMockReportsHasActiveTransactionTrue_ZeroExplicitRollbackCalled()
    {
        (CompanySettingsService svc, IUnitOfWork uow, CapturingLogger<CompanySettingsService> logger) = CreateMockedMutationService(
            onCommit: _ => throw new PersistenceCorruptionException("RAW_CORRUPT_T21", DatabaseKind.Company, "Commit", 11, 11),
            commitOutcomeOnThrow: UnitOfWorkTransactionOutcome.CommitUncertain,
            hasActiveAfterCommitThrow: true);

        ApplicationServiceException ex = await Assert.ThrowsAsync<ApplicationServiceException>(() =>
            svc.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "app.t21", "VAL", CompanySettingValueType.String)));

        Assert.Equal("SETTINGS_TRANSACTION_OUTCOME_UNKNOWN", ex.ErrorCode);
        Assert.Null(ex.InnerException);
        // Zero explicit RollbackAsync calls after CommitUncertain even when HasActiveTransaction is true on a test double!
        await uow.DidNotReceive().RollbackAsync(Arg.Any<CancellationToken>());
        await uow.Received(1).CommitAsync(Arg.Any<CancellationToken>());
        await uow.Received(1).DisposeAsync();
        AssertLogsClean(logger, ["RAW_CORRUPT_T21", "VAL", "app.t21"]);
    }

    [Fact]
    public async Task P101A_T25_BothTransactionAndConnectionDisposalThrowDuringCleanup_OwnedLockStillReleasedAndPrimaryOutcomePreserved()
    {
        using RealSettingsTestHarness harness = await RealSettingsTestHarness.CreateAsync(allowlist: ["invoice.t25"]);

        int txDisposeCount = 0;
        int connDisposeCount = 0;
        IWorkspaceLockHandle ownedLock = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(5));
        SqliteUnitOfWork hookedUow = new(
            harness.ConnectionFactory,
            DatabaseKind.Company,
            CompanyIdA,
            harness.WorkspaceLock,
            ownedLock,
            ownsLockHandle: true,
            cleanupHooks: new UnitOfWorkCleanupHooks(
                DisposeTransactionAsync: async tx =>
                {
                    txDisposeCount++;
                    await tx.DisposeAsync();
                    throw new InvalidOperationException("RAW_TX_DISPOSE_T25");
                },
                DisposeConnectionAsync: async conn =>
                {
                    connDisposeCount++;
                    Assert.True(ownedLock.IsHeld);
                    await conn.DisposeAsync();
                    throw new IOException("RAW_CONN_DISPOSE_T25");
                }));

        IUnitOfWorkFactory singleFactory = Substitute.For<IUnitOfWorkFactory>();
        singleFactory.CreateCompanyUnitOfWorkAsync(CompanyIdA, Arg.Any<CancellationToken>()).Returns(hookedUow);

        CapturingLogger<CompanySettingsService> logger = new();
        CompanySettingsService svc = new(singleFactory, harness.SettingsRepository, harness.AuditLogRepository, harness.Policy, harness.Clock, logger);

        ApplicationServiceException ex = await Assert.ThrowsAsync<ApplicationServiceException>(() =>
            svc.UpsertAsync(new UpsertCompanySettingRequest(CompanyIdA, "invoice.t25", "COMMITTED_T25", CompanySettingValueType.String)));

        Assert.Equal("SETTINGS_COMMITTED_DISPOSAL_FAILED", ex.ErrorCode);
        Assert.Null(ex.InnerException);
        Assert.Equal(UnitOfWorkTransactionOutcome.Committed, hookedUow.LastTransactionOutcome);
        Assert.Equal(1, txDisposeCount);
        Assert.Equal(1, connDisposeCount);
        Assert.False(ownedLock.IsHeld);
        AssertLogsClean(logger, ["RAW_TX_DISPOSE_T25", "RAW_CONN_DISPOSE_T25"]);

        // Owned workspace lock was cleanly released strictly after connection disposal and is immediately acquirable.
        await using IWorkspaceLockHandle reacquired = await harness.WorkspaceLock.AcquireAsync(TimeSpan.FromSeconds(2));
        Assert.True(reacquired.IsHeld);
    }

    #endregion

    #region Test Helpers & Harnesses

    private static string BuildNestedJsonObject(int depth)
    {
        StringBuilder sb = new();
        for (int i = 0; i < depth; i++)
        {
            sb.Append("{\"a\":");
        }

        sb.Append('1');
        for (int i = 0; i < depth; i++)
        {
            sb.Append('}');
        }

        return sb.ToString();
    }

    private static void AssertKeyRejected(string invalidKey, string expectedErrorCode)
    {
        ApplicationValidationException ex = Assert.Throws<ApplicationValidationException>(
            () => CompanySettingRedactionPolicy.ValidateAndCanonicalizeKey(invalidKey));
        Assert.Equal(expectedErrorCode, ex.ErrorCode);
        Assert.Equal("SettingKey", ex.FieldName);
        Assert.Null(ex.InnerException);
        if (!string.IsNullOrWhiteSpace(invalidKey) && invalidKey.Length >= 3)
        {
            Assert.DoesNotContain(invalidKey, ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(invalidKey, ex.ToString(), StringComparison.Ordinal);
        }
    }

    private static void AssertNoSentinels(string text, IEnumerable<string> sentinels)
    {
        foreach (string sentinel in sentinels)
        {
            Assert.DoesNotContain(sentinel, text, StringComparison.Ordinal);
        }
    }

    private static void AssertLogsClean(CapturingLogger<CompanySettingsService> logger, IEnumerable<string> sentinels)
    {
        foreach (CapturedLogEntry entry in logger.Entries)
        {
            // Binding PO Comment 2: raw Exception objects must NEVER be passed to ordinary ILogger sinks.
            Assert.Null(entry.Exception);
            AssertNoSentinels(entry.Message, sentinels);
        }
    }

    private static (CompanySettingsService Service, IUnitOfWork Uow, CapturingLogger<CompanySettingsService> Logger) CreateMockedMutationService(
        Action<CancellationToken>? onBegin = null,
        Action<CompanySettingRecord>? onSettingsUpsert = null,
        Action<CancellationToken>? onCommit = null,
        UnitOfWorkTransactionOutcome commitOutcomeOnThrow = UnitOfWorkTransactionOutcome.CommitUncertain,
        bool hasActiveAfterCommitThrow = false,
        Action<CancellationToken>? onRollback = null,
        Action? onDispose = null)
    {
        IUnitOfWorkFactory factory = Substitute.For<IUnitOfWorkFactory>();
        IUnitOfWork uow = Substitute.For<IUnitOfWork>();
        ICompanySettingsRepository settingsRepo = Substitute.For<ICompanySettingsRepository>();
        IAuditLogRepository auditRepo = Substitute.For<IAuditLogRepository>();
        CapturingLogger<CompanySettingsService> logger = new();

        bool hasActive = false;
        UnitOfWorkTransactionOutcome lastOutcome = UnitOfWorkTransactionOutcome.NotStarted;

        uow.HasActiveTransaction.Returns(_ => hasActive);
        uow.LastTransactionOutcome.Returns(_ => lastOutcome);

        uow.BeginImmediateAsync(Arg.Any<CancellationToken>()).Returns(ci =>
        {
            onBegin?.Invoke(ci.Arg<CancellationToken>());
            hasActive = true;
            lastOutcome = UnitOfWorkTransactionOutcome.Active;
            return Task.CompletedTask;
        });

        uow.CommitAsync(Arg.Any<CancellationToken>()).Returns(ci =>
        {
            if (onCommit is not null)
            {
                lastOutcome = commitOutcomeOnThrow;
                hasActive = hasActiveAfterCommitThrow;
                onCommit(ci.Arg<CancellationToken>());
            }

            hasActive = false;
            lastOutcome = UnitOfWorkTransactionOutcome.Committed;
            return Task.CompletedTask;
        });

        uow.RollbackAsync(Arg.Any<CancellationToken>()).Returns(ci =>
        {
            if (onRollback is not null)
            {
                hasActive = false;
                lastOutcome = UnitOfWorkTransactionOutcome.RollbackFailed;
                onRollback(ci.Arg<CancellationToken>());
            }

            hasActive = false;
            lastOutcome = UnitOfWorkTransactionOutcome.RolledBack;
            return Task.CompletedTask;
        });

#pragma warning disable CA2012 // NSubstitute mock setup for ValueTask-returning DisposeAsync
        uow.DisposeAsync().Returns(_ =>
        {
            if (onDispose is not null)
            {
                onDispose();
            }

            return ValueTask.CompletedTask;
        });
#pragma warning restore CA2012

        factory.CreateCompanyUnitOfWorkAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(uow);
        settingsRepo.GetByKeyAsync(uow, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((CompanySettingRecord?)null);
        settingsRepo.UpsertAsync(uow, Arg.Any<CompanySettingRecord>(), Arg.Any<CancellationToken>()).Returns(ci =>
        {
            onSettingsUpsert?.Invoke(ci.Arg<CompanySettingRecord>());
            return Task.CompletedTask;
        });
        auditRepo.GetByEntityAsync(uow, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<AuditLogRecord>());
        auditRepo.AppendAsync(uow, Arg.Any<AuditLogRecord>(), Arg.Any<CancellationToken>()).Returns(100L);

        CompanySettingsService service = new(
            factory,
            settingsRepo,
            auditRepo,
            CompanySettingRedactionPolicy.CreateDefault(),
            new FixedTimeProvider(FixedUtcTime),
            logger);

        return (service, uow, logger);
    }

    private sealed class FixedTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _currentUtc = initialUtc.ToUniversalTime();

        public override DateTimeOffset GetUtcNow() => _currentUtc;

        public void Advance(TimeSpan delta) => _currentUtc = _currentUtc.Add(delta);
    }

    private sealed record CapturedLogEntry(LogLevel Level, int EventId, string Message, Exception? Exception);

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<CapturedLogEntry> _entries = new();

        public IReadOnlyList<CapturedLogEntry> Entries => [.. _entries];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            _entries.Enqueue(new CapturedLogEntry(logLevel, eventId.Id, formatter(state, exception), exception));
        }
    }

    private sealed class RealSettingsTestHarness : IDisposable
    {
        private RealSettingsTestHarness(
            string workspaceRoot,
            SqliteWorkspaceOptions options,
            SqliteConnectionFactory connectionFactory,
            WorkspaceMutexLock workspaceLock,
            SqliteMigrationRunner migrationRunner,
            SqliteUnitOfWorkFactory unitOfWorkFactory,
            CompanySettingsRepository settingsRepository,
            AuditLogRepository auditLogRepository,
            CompanySettingRedactionPolicy policy,
            FixedTimeProvider clock,
            CapturingLogger<CompanySettingsService> logger,
            CompanySettingsService service)
        {
            WorkspaceRoot = workspaceRoot;
            Options = options;
            ConnectionFactory = connectionFactory;
            WorkspaceLock = workspaceLock;
            MigrationRunner = migrationRunner;
            UnitOfWorkFactory = unitOfWorkFactory;
            SettingsRepository = settingsRepository;
            AuditLogRepository = auditLogRepository;
            Policy = policy;
            Clock = clock;
            Logger = logger;
            Service = service;
        }

        public string WorkspaceRoot { get; }

        public SqliteWorkspaceOptions Options { get; }

        public SqliteConnectionFactory ConnectionFactory { get; }

        public WorkspaceMutexLock WorkspaceLock { get; }

        public SqliteMigrationRunner MigrationRunner { get; }

        public SqliteUnitOfWorkFactory UnitOfWorkFactory { get; }

        public CompanySettingsRepository SettingsRepository { get; }

        public AuditLogRepository AuditLogRepository { get; }

        public CompanySettingRedactionPolicy Policy { get; }

        public FixedTimeProvider Clock { get; }

        public CapturingLogger<CompanySettingsService> Logger { get; }

        public CompanySettingsService Service { get; }

        public static async Task<RealSettingsTestHarness> CreateAsync(IEnumerable<string>? allowlist = null)
        {
            string root = Path.Combine(Path.GetTempPath(), $"ld_p101a_it_{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);

            SqliteWorkspaceOptions options = new(root);
            SqliteConnectionFactory connectionFactory = new(options);
            WorkspaceMutexLock workspaceLock = new(options);
            SqliteMigrationRunner migrationRunner = new(options, connectionFactory, workspaceLock);
            await migrationRunner.MigrateRegistryAsync();
            await migrationRunner.MigrateCompanyAsync(CompanyIdA);
            await migrationRunner.MigrateCompanyAsync(CompanyIdB);

            SqliteUnitOfWorkFactory uowFactory = new(options, connectionFactory, workspaceLock, migrationRunner, TimeSpan.FromSeconds(10));
            CompanySettingsRepository settingsRepo = new(uowFactory);
            AuditLogRepository auditRepo = new(uowFactory);
            CompanySettingRedactionPolicy policy = allowlist is null
                ? CompanySettingRedactionPolicy.CreateDefault()
                : new CompanySettingRedactionPolicy(allowlist);
            FixedTimeProvider clock = new(FixedUtcTime);
            CapturingLogger<CompanySettingsService> logger = new();
            CompanySettingsService service = new(uowFactory, settingsRepo, auditRepo, policy, clock, logger);

            return new RealSettingsTestHarness(
                root,
                options,
                connectionFactory,
                workspaceLock,
                migrationRunner,
                uowFactory,
                settingsRepo,
                auditRepo,
                policy,
                clock,
                logger,
                service);
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(WorkspaceRoot))
            {
                Directory.Delete(WorkspaceRoot, recursive: true);
            }
        }
    }

    #endregion
}
