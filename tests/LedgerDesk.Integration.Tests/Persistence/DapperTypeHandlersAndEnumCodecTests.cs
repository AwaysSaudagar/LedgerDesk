using System.Data;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Dapper;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.DataAccess.TypeHandlers;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Numeric;
using LedgerDesk.Persistence.Concurrency;
using LedgerDesk.Persistence.Configuration;
using LedgerDesk.Persistence.Connections;
using LedgerDesk.Persistence.Mapping;
using LedgerDesk.Persistence.Migrations;
using LedgerDesk.Persistence.Transactions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LedgerDesk.Integration.Tests.Persistence;

public sealed partial class DapperTypeHandlersAndEnumCodecTests
{
    private const string CompanyId = "3fa85f64-5717-4562-b3fc-2c963f66afa6";

    [Fact]
    public void NumericTypeHandlers_RoundTripExactScaledValues_Bounds_Widening_AndCultureIndependence()
    {
        MoneyTypeHandler moneyHandler = new();
        QuantityTypeHandler quantityHandler = new();
        PercentageRateTypeHandler rateHandler = new();

        RunUnderCulture("fr-FR", () =>
        {
            // Money: zero, positive, negative, 4-decimal fractional ticks, MinValue, MaxValue
            foreach (Money sample in new[]
            {
                Money.Zero,
                Money.FromDecimal(12345.6789m),
                Money.FromDecimal(-987654.3210m),
                Money.MinValue,
                Money.MaxValue
            })
            {
                SqliteParameter param = new();
                moneyHandler.SetValue(param, sample);
                Assert.Equal(DbType.Int64, param.DbType);
                long raw = Assert.IsType<long>(param.Value);
                Assert.Equal(sample.ScaledValue, raw);
                Assert.Equal(sample, moneyHandler.Parse(raw));
            }

            // Quantity: zero, positive, signed negative delta, 4-decimal ticks, MinValue, MaxValue
            foreach (Quantity sample in new[]
            {
                Quantity.Zero,
                Quantity.FromDecimal(42.1250m),
                Quantity.FromDecimal(-17.8750m),
                Quantity.MinValue,
                Quantity.MaxValue
            })
            {
                SqliteParameter param = new();
                quantityHandler.SetValue(param, sample);
                Assert.Equal(DbType.Int64, param.DbType);
                long raw = Assert.IsType<long>(param.Value);
                Assert.Equal(sample.ScaledValue, raw);
                Assert.Equal(sample, quantityHandler.Parse(raw));
            }

            // PercentageRate: zero, standard GST, sub-percent 4-decimal, MaxValue
            foreach (PercentageRate sample in new[]
            {
                PercentageRate.Zero,
                PercentageRate.FromPercent(18.0000m),
                PercentageRate.FromPercent(0.1250m),
                PercentageRate.OneHundredPercent,
                PercentageRate.MaxValue
            })
            {
                SqliteParameter param = new();
                rateHandler.SetValue(param, sample);
                Assert.Equal(DbType.Int64, param.DbType);
                long raw = Assert.IsType<long>(param.Value);
                Assert.Equal(sample.ScaledValue, raw);
                Assert.Equal(sample, rateHandler.Parse(raw));
            }

            // Lossless exact integer widening in Parse
            Assert.Equal(Money.FromScaled(100L), moneyHandler.Parse(100));
            Assert.Equal(Money.FromScaled(-25L), moneyHandler.Parse((short)-25));
            Assert.Equal(Money.FromScaled(7L), moneyHandler.Parse((byte)7));
            Assert.Equal(Money.FromScaled(-3L), moneyHandler.Parse((sbyte)-3));
            Assert.Equal(Quantity.FromScaled(500L), quantityHandler.Parse((ushort)500));
            Assert.Equal(Quantity.FromScaled(123456L), quantityHandler.Parse(123456u));
            Assert.Equal(PercentageRate.FromScaled(long.MaxValue), rateHandler.Parse((ulong)long.MaxValue));
        });
    }

    [Fact]
    public void NumericTypeHandlers_RejectOverflow_NegativeRate_NullDbNull_AndInvalidDatabaseTypes()
    {
        MoneyTypeHandler moneyHandler = new();
        QuantityTypeHandler quantityHandler = new();
        PercentageRateTypeHandler rateHandler = new();

        // Overflow on ulong > long.MaxValue
        ulong overflowValue = (ulong)long.MaxValue + 1UL;
        Assert.Throws<OverflowException>(() => moneyHandler.Parse(overflowValue));
        Assert.Throws<OverflowException>(() => quantityHandler.Parse(overflowValue));
        Assert.Throws<OverflowException>(() => rateHandler.Parse(overflowValue));

        // Negative PercentageRate rejected
        Assert.Throws<ArgumentOutOfRangeException>(() => rateHandler.Parse(-1L));
        Assert.Throws<ArgumentOutOfRangeException>(() => rateHandler.Parse(long.MinValue));

        // Null and DBNull rejected on direct Parse
        Assert.Throws<InvalidCastException>(() => moneyHandler.Parse(null!));
        Assert.Throws<InvalidCastException>(() => moneyHandler.Parse(DBNull.Value));
        Assert.Throws<InvalidCastException>(() => quantityHandler.Parse(null!));
        Assert.Throws<InvalidCastException>(() => quantityHandler.Parse(DBNull.Value));
        Assert.Throws<InvalidCastException>(() => rateHandler.Parse(null!));
        Assert.Throws<InvalidCastException>(() => rateHandler.Parse(DBNull.Value));

        // Invalid database types (float, double/REAL, decimal, string, bool, byte[], DateTime) strictly rejected
        object[] invalidInputs =
        [
            12.34d,
            12.34f,
            12.34m,
            "10000",
            true,
            new byte[] { 1, 2, 3, 4 },
            DateTime.UnixEpoch
        ];

        foreach (object invalid in invalidInputs)
        {
            Assert.Throws<InvalidCastException>(() => moneyHandler.Parse(invalid));
            Assert.Throws<InvalidCastException>(() => quantityHandler.Parse(invalid));
            Assert.Throws<InvalidCastException>(() => rateHandler.Parse(invalid));
        }
    }

    [Fact]
    public void DateOnlyTypeHandler_RoundTripsLeapDaysAndBounds_RejectsInvalidStringsAndTypes_CultureIndependent()
    {
        DateOnlyTypeHandler handler = new();

        foreach (string cultureName in new[] { "ar-SA", "fr-FR", "de-DE" })
        {
            RunUnderCulture(cultureName, () =>
            {
                (DateOnly Date, string ExpectedWire)[] samples =
                [
                    (new DateOnly(2024, 2, 29), "2024-02-29"),
                    (new DateOnly(2000, 2, 29), "2000-02-29"),
                    (DateOnly.MinValue, "0001-01-01"),
                    (DateOnly.MaxValue, "9999-12-31"),
                    (new DateOnly(2026, 4, 1), "2026-04-01")
                ];

                foreach ((DateOnly date, string expectedWire) in samples)
                {
                    SqliteParameter param = new();
                    handler.SetValue(param, date);
                    Assert.Equal(DbType.String, param.DbType);
                    string wire = Assert.IsType<string>(param.Value);
                    Assert.Equal(expectedWire, wire);
                    Assert.Equal(date, handler.Parse(wire));
                }
            });
        }

        // Invalid string formats rejected
        foreach (string badDate in new[]
        {
            "",
            "   ",
            "2026-4-1",
            "2026/04/01",
            "01-04-2026",
            "2025-02-29",
            " 2026-04-01",
            "2026-04-01 ",
            "2026-04-01T00:00:00Z"
        })
        {
            Assert.Throws<FormatException>(() => handler.Parse(badDate));
        }

        // Null, DBNull, and non-string types rejected
        Assert.Throws<InvalidCastException>(() => handler.Parse(null!));
        Assert.Throws<InvalidCastException>(() => handler.Parse(DBNull.Value));
        Assert.Throws<InvalidCastException>(() => handler.Parse(new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc)));
        Assert.Throws<InvalidCastException>(() => handler.Parse(20260401L));
        Assert.Throws<InvalidCastException>(() => handler.Parse(2026.04d));
    }

    [Fact]
    public void DateTimeOffsetTypeHandler_NormalizesToUtc_HandlesDistinctOffsetsAndBounds_RejectsTimezoneLessIndependentlyOfMachineTimezone()
    {
        DateTimeOffsetTypeHandler handler = new();

        foreach (string cultureName in new[] { "ar-SA", "fr-FR", "de-DE" })
        {
            RunUnderCulture(cultureName, () =>
            {
                // Distinct offsets representing the exact same instant normalize to identical UTC values
                DateTimeOffset istInstant = new(2026, 4, 15, 10, 30, 45, TimeSpan.FromHours(5.5));
                DateTimeOffset utcInstant = new(2026, 4, 15, 5, 0, 45, TimeSpan.Zero);
                DateTimeOffset edtInstant = new(2026, 4, 15, 1, 0, 45, TimeSpan.FromHours(-4));

                SqliteParameter istParam = new();
                handler.SetValue(istParam, istInstant);
                Assert.Equal(DbType.String, istParam.DbType);
                string istWire = Assert.IsType<string>(istParam.Value);
                Assert.Equal("2026-04-15T05:00:45.0000000+00:00", istWire);

                SqliteParameter edtParam = new();
                handler.SetValue(edtParam, edtInstant);
                Assert.Equal(istWire, Assert.IsType<string>(edtParam.Value));

                DateTimeOffset parsedFromIst = handler.Parse("2026-04-15T10:30:45+05:30");
                DateTimeOffset parsedFromZ = handler.Parse("2026-04-15T05:00:45Z");
                DateTimeOffset parsedFromEdt = handler.Parse("2026-04-15T01:00:45.0000000-04:00");

                Assert.Equal(TimeSpan.Zero, parsedFromIst.Offset);
                Assert.Equal(TimeSpan.Zero, parsedFromZ.Offset);
                Assert.Equal(TimeSpan.Zero, parsedFromEdt.Offset);
                Assert.Equal(utcInstant, parsedFromIst);
                Assert.Equal(utcInstant, parsedFromZ);
                Assert.Equal(utcInstant, parsedFromEdt);

                // MinValue and MaxValue bounds
                SqliteParameter minParam = new();
                handler.SetValue(minParam, DateTimeOffset.MinValue);
                Assert.Equal(DateTimeOffset.MinValue, handler.Parse(Assert.IsType<string>(minParam.Value)));

                SqliteParameter maxParam = new();
                handler.SetValue(maxParam, DateTimeOffset.MaxValue);
                Assert.Equal(DateTimeOffset.MaxValue, handler.Parse(Assert.IsType<string>(maxParam.Value)));
            });
        }

        // Timezone-less strings MUST be rejected independently of machine local timezone
        foreach (string timezoneLess in new[]
        {
            "2026-04-15T10:30:00",
            "2026-04-15T10:30:00.0000000",
            "2026-04-15 10:30:00",
            "2026-04-15",
            "2026-04-15 10:30:00Z",
            "2026-04-15t10:30:00Z",
            "2026-04-15T10:30:00z",
            " 2026-04-15T10:30:00Z",
            "2026-04-15T10:30:00Z ",
            "2026-02-30T10:30:00Z",
            "2026-04-15T10:30:00+25:00",
            "2026-04-15T10:30:00+14:01",
            "",
            "   "
        })
        {
            Assert.Throws<FormatException>(() => handler.Parse(timezoneLess));
        }

        // Null, DBNull, and non-string types rejected
        Assert.Throws<InvalidCastException>(() => handler.Parse(null!));
        Assert.Throws<InvalidCastException>(() => handler.Parse(DBNull.Value));
        Assert.Throws<InvalidCastException>(() => handler.Parse(DateTime.UtcNow));
        Assert.Throws<InvalidCastException>(() => handler.Parse(1713157245L));
    }

    [Fact]
    public void SqlEnumCodec_RoundTripsAll48ApprovedEnums_198Members_AndEnforcesStrictValidation()
    {
        Assert.Equal(48, SqlEnumCodec.SupportedEnumTypes.Count);

        int totalVerifiedMembers = 0;
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<StockMovementType>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<StockAllocationKind>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<StockCostingMethod>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<StockMovementSourceType>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<GstRegistrationType>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<SupplyClassification>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<GstTaxType>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<TaxCalculationMode>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<ItcEligibility>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<ChargeCostTreatment>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<ItemType>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<AatoTier>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<VoucherType>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<DocumentStatus>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<PaymentType>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<PaymentMode>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<PaymentSettlementStatus>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<AccountClass>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<AccountNormalSide>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<JournalPostingAction>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<JournalStatus>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<JournalEntrySourceType>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<FinancialYearStatus>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<StatutoryRegime>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<WithholdingTaxKind>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<WithholdingEventKind>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<WithholdingEventStatus>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<WithholdingSourceEventKind>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<WithholdingTriggerEventType>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<WithholdingThresholdType>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<WithholdingAggregationPeriod>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<WithholdingCalculationBase>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<WithholdingRoundingMethod>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<PartyEntityType>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<ResidencyStatus>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<PanStatus>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<PanCondition>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<WithholdingRuleReviewStatus>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<PriorFyTurnoverBand>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<WithholdingPayerEligibility>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<WithholdingPayeeEligibility>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<CompanySettingValueType>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<DocumentSeriesType>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<DocumentSeriesResetPolicy>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<PartyRole>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<WorkspaceOperationType>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<WorkspaceOperationState>();
        totalVerifiedMembers += VerifyAllEnumValuesRoundTrip<CompanyProvisioningState>();

        Assert.Equal(198, totalVerifiedMembers);

        // Explicit verification of all 8 enums whose SQLite literals differ from C# identifiers
        Assert.Equal("FIFO", SqlEnumCodec.ToSql(StockCostingMethod.Fifo));
        Assert.Equal("UIN", SqlEnumCodec.ToSql(GstRegistrationType.Uin));
        Assert.Equal("GST", SqlEnumCodec.ToSql(GstTaxType.Gst));
        Assert.Equal("Ineligible17_5", SqlEnumCodec.ToSql(ItcEligibility.IneligibleSection17Sub5));
        Assert.Equal("UPI", SqlEnumCodec.ToSql(PaymentMode.Upi));
        Assert.Equal("IT_ACT_1961", SqlEnumCodec.ToSql(StatutoryRegime.ItAct1961));
        Assert.Equal("IT_ACT_2025", SqlEnumCodec.ToSql(StatutoryRegime.ItAct2025));
        Assert.Equal("TDS", SqlEnumCodec.ToSql(WithholdingTaxKind.Tds));
        Assert.Equal("TCS", SqlEnumCodec.ToSql(WithholdingTaxKind.Tcs));
        Assert.Equal("HUF", SqlEnumCodec.ToSql(PartyEntityType.Huf));
        Assert.Equal("LLP", SqlEnumCodec.ToSql(PartyEntityType.Llp));
        Assert.Equal("AOP_BOI", SqlEnumCodec.ToSql(PartyEntityType.AopBoi));

        // Undefined enum values rejected
        Assert.Throws<ArgumentOutOfRangeException>(() => SqlEnumCodec.ToSql((PaymentMode)999));
        Assert.Throws<ArgumentOutOfRangeException>(() => SqlEnumCodec.ToSql((VoucherType)(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => SqlEnumCodec.ToSqlOrNull<PaymentMode>((PaymentMode)42));
        Assert.Throws<ArgumentOutOfRangeException>(() => SqlEnumCodec.ToSql((StockMovementSourceType)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => SqlEnumCodec.ToSql((JournalEntrySourceType)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => SqlEnumCodec.ToSql((WithholdingEventStatus)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => SqlEnumCodec.ToSql((WorkspaceOperationType)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => SqlEnumCodec.ToSql((WorkspaceOperationState)99));

        // Wrong-case / unknown literals rejected for P9.3c-2 & P9.4 enums (DEC-P93C-03, DEC-P93C-06, DEC-P94-01)
        Assert.Throws<FormatException>(() => SqlEnumCodec.FromSql<StockMovementSourceType>("itemopening"));
        Assert.Throws<FormatException>(() => SqlEnumCodec.FromSql<JournalEntrySourceType>("manualjournal"));
        Assert.Throws<FormatException>(() => SqlEnumCodec.FromSql<WithholdingEventStatus>("posted"));
        Assert.Throws<FormatException>(() => SqlEnumCodec.FromSql<WithholdingEventStatus>("Cancelled"));
        Assert.Throws<FormatException>(() => SqlEnumCodec.FromSql<WorkspaceOperationType>("backup"));
        Assert.Throws<FormatException>(() => SqlEnumCodec.FromSql<WorkspaceOperationState>("staged"));
        Assert.Throws<FormatException>(() => SqlEnumCodec.FromSql<WorkspaceOperationState>("CleanedUp"));

        // Unknown and wrong-case persisted literals rejected (strict StringComparer.Ordinal, no silent fallback)
        foreach (string invalidMode in new[] { "Cheque", "upi", "Upi", " UPI ", "cash", "", "   " })
        {
            Assert.Throws<FormatException>(() => SqlEnumCodec.FromSql<PaymentMode>(invalidMode));
            Assert.False(SqlEnumCodec.TryFromSql<PaymentMode>(invalidMode, out _));
        }

        Assert.Throws<FormatException>(() => SqlEnumCodec.FromSql<GstTaxType>("Gst"));
        Assert.Throws<FormatException>(() => SqlEnumCodec.FromSql<StockCostingMethod>("Fifo"));
        Assert.Throws<FormatException>(() => SqlEnumCodec.FromSql<StatutoryRegime>("ItAct1961"));
        Assert.Throws<FormatException>(() => SqlEnumCodec.FromSql<ItcEligibility>("IneligibleSection17Sub5"));

        // Nullable semantics: strictly null <-> null; empty/whitespace still rejected
        Assert.Null(SqlEnumCodec.ToSqlOrNull<PaymentMode>(null));
        Assert.Null(SqlEnumCodec.FromSqlOrNull<PaymentMode>(null));
        Assert.False(SqlEnumCodec.TryFromSql<PaymentMode>(null, out _));
        Assert.Throws<ArgumentNullException>(() => SqlEnumCodec.FromSql<PaymentMode>(null!));
        Assert.Throws<FormatException>(() => SqlEnumCodec.FromSqlOrNull<PaymentMode>(""));
        Assert.Throws<FormatException>(() => SqlEnumCodec.FromSqlOrNull<PaymentMode>(" "));

        // Excluded / unregistered enums strictly rejected (zero reflection fallback)
        Assert.Throws<NotSupportedException>(() => SqlEnumCodec.ToSql(RoundingMode.AwayFromZero));
        Assert.Throws<NotSupportedException>(() => SqlEnumCodec.ToSql(SettlementClassification.OverpaymentAdvance));
        Assert.Throws<NotSupportedException>(() => SqlEnumCodec.ToSql(InvoiceRoundOffMode.Nearest));
        Assert.Throws<NotSupportedException>(() => SqlEnumCodec.ToSql(DatabaseKind.Company));
        Assert.Throws<NotSupportedException>(() => SqlEnumCodec.FromSql<RoundingMode>("AwayFromZero"));
        Assert.Throws<NotSupportedException>(() => SqlEnumCodec.FromSqlOrNull<RoundingMode>(null));
        Assert.Throws<NotSupportedException>(() => SqlEnumCodec.ToSqlOrNull<RoundingMode>(null));
        Assert.Throws<NotSupportedException>(() => SqlEnumCodec.TryFromSql<RoundingMode>("AwayFromZero", out _));
        Assert.Throws<NotSupportedException>(() => SqlEnumCodec.GetAllowedSqlValues<RoundingMode>());

        // Direct SqlEnumTypeHandler verification
        SqlEnumTypeHandler<PaymentMode> enumHandler = new();
        SqliteParameter enumParam = new();
        enumHandler.SetValue(enumParam, PaymentMode.Upi);
        Assert.Equal(DbType.String, enumParam.DbType);
        Assert.Equal("UPI", enumParam.Value);
        Assert.Equal(PaymentMode.Upi, enumHandler.Parse("UPI"));
        Assert.Throws<InvalidCastException>(() => enumHandler.Parse(null!));
        Assert.Throws<InvalidCastException>(() => enumHandler.Parse(DBNull.Value));
        Assert.Throws<InvalidCastException>(() => enumHandler.Parse(2L));
        Assert.Throws<FormatException>(() => enumHandler.Parse("upi"));
    }

    [Fact]
    public void SqlEnumCodec_GetAllowedSqlValues_ReturnsCachedReadOnlyCollection_RejectingDowncastAndMutation()
    {
        IReadOnlyCollection<string> firstPaymentModes = SqlEnumCodec.GetAllowedSqlValues<PaymentMode>();
        IReadOnlyCollection<string> secondPaymentModes = SqlEnumCodec.GetAllowedSqlValues<PaymentMode>();
        IReadOnlyCollection<string> firstRegimes = SqlEnumCodec.GetAllowedSqlValues<StatutoryRegime>();
        IReadOnlyCollection<string> secondRegimes = SqlEnumCodec.GetAllowedSqlValues<StatutoryRegime>();

        // 1. Cannot be downcast to a mutable array
        Assert.False(firstPaymentModes is string[]);
        Assert.False(firstPaymentModes is Array);
        Assert.False(firstRegimes is string[]);
        Assert.False(firstRegimes is Array);

        // 2. Mutation through IList<string> / ICollection<string> is strictly rejected
        IList<string> paymentModeList = Assert.IsAssignableFrom<IList<string>>(firstPaymentModes);
        Assert.True(paymentModeList.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => paymentModeList[0] = "Mutated");
        Assert.Throws<NotSupportedException>(() => paymentModeList.Add("Cheque"));
        Assert.Throws<NotSupportedException>(() => paymentModeList.Remove("UPI"));
        Assert.Throws<NotSupportedException>(() => paymentModeList.Clear());

        IList<string> regimeList = Assert.IsAssignableFrom<IList<string>>(firstRegimes);
        Assert.True(regimeList.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => regimeList[0] = "MUTATED_REGIME");
        Assert.Throws<NotSupportedException>(() => regimeList.Add("IT_ACT_2099"));

        // 3. Repeated calls return the exact same cached, unchanged collection
        Assert.Same(firstPaymentModes, secondPaymentModes);
        Assert.Same(firstRegimes, secondRegimes);
        Assert.Equal(["Cash", "BankTransfer", "UPI", "Card", "SettlementAdjustment"], secondPaymentModes);
        Assert.Equal(["IT_ACT_1961", "IT_ACT_2025"], secondRegimes);

        // 4. ToSql, FromSql, and TryFromSql remain completely unaffected
        Assert.Equal("UPI", SqlEnumCodec.ToSql(PaymentMode.Upi));
        Assert.Equal(PaymentMode.Upi, SqlEnumCodec.FromSql<PaymentMode>("UPI"));
        Assert.True(SqlEnumCodec.TryFromSql("UPI", out PaymentMode parsedMode));
        Assert.Equal(PaymentMode.Upi, parsedMode);
        Assert.Equal("IT_ACT_1961", SqlEnumCodec.ToSql(StatutoryRegime.ItAct1961));
        Assert.Equal(StatutoryRegime.ItAct2025, SqlEnumCodec.FromSql<StatutoryRegime>("IT_ACT_2025"));
    }

    [Fact]
    public void SqlEnumCodec_AndCompanyAndRegistrySchemaCheckConstraints_HaveZeroDrift_AccountingForApprovedColumnSubsets()
    {
        string repoRoot = LocateRepositoryRoot();
        string companySql = File.ReadAllText(Path.Combine(repoRoot, "docs", "database", "company-schema.sql"), Encoding.UTF8);
        string registrySql = File.ReadAllText(Path.Combine(repoRoot, "docs", "database", "registry-schema.sql"), Encoding.UTF8);

        Dictionary<string, HashSet<string>> schemaColumns = ExtractColumnLevelTextCheckInConstraints(companySql);
        Dictionary<string, HashSet<string>> registryColumns = ExtractColumnLevelTextCheckInConstraints(registrySql);
        Assert.Equal(58, schemaColumns.Count);
        Assert.Equal(3, registryColumns.Count);

        foreach ((string key, HashSet<string> values) in registryColumns)
        {
            Assert.True(schemaColumns.TryAdd(key, values), $"Duplicate schema column key '{key}' across company and registry schemas.");
        }

        // All 60 company-schema.sql (58) + registry-schema.sql (2) CHECK IN columns are now mapped (0 deferred after P9.4)
        HashSet<string> deferredSchemaColumns = new(StringComparer.Ordinal);
        Assert.Empty(deferredSchemaColumns);

        // Explicit mapping of all 60 persisted company + registry CHECK IN columns -> (EnumType, AllowedSqlValues, ApprovedExcludedValues)
        (string ColumnKey, Type EnumType, IReadOnlyCollection<string> CodecValues, string[] ApprovedColumnExclusions)[] columnMappings =
        [
            ("company_settings.value_type", typeof(CompanySettingValueType), SqlEnumCodec.GetAllowedSqlValues<CompanySettingValueType>(), []),
            ("document_series.document_type", typeof(DocumentSeriesType), SqlEnumCodec.GetAllowedSqlValues<DocumentSeriesType>(), []),
            ("document_series.reset_policy", typeof(DocumentSeriesResetPolicy), SqlEnumCodec.GetAllowedSqlValues<DocumentSeriesResetPolicy>(), []),
            ("parties.party_role", typeof(PartyRole), SqlEnumCodec.GetAllowedSqlValues<PartyRole>(), []),
            ("company_profile.entity_type", typeof(PartyEntityType), SqlEnumCodec.GetAllowedSqlValues<PartyEntityType>(), []),
            ("company_profile.prior_fy_turnover_band", typeof(PriorFyTurnoverBand), SqlEnumCodec.GetAllowedSqlValues<PriorFyTurnoverBand>(), []),
            ("company_profile.gst_registration_type", typeof(GstRegistrationType), SqlEnumCodec.GetAllowedSqlValues<GstRegistrationType>(), ["UIN"]),
            ("company_profile.aato_tier", typeof(AatoTier), SqlEnumCodec.GetAllowedSqlValues<AatoTier>(), []),
            ("financial_years.status", typeof(FinancialYearStatus), SqlEnumCodec.GetAllowedSqlValues<FinancialYearStatus>(), []),
            ("parties.entity_type", typeof(PartyEntityType), SqlEnumCodec.GetAllowedSqlValues<PartyEntityType>(), []),
            ("parties.residency_status", typeof(ResidencyStatus), SqlEnumCodec.GetAllowedSqlValues<ResidencyStatus>(), []),
            ("parties.gst_registration_type", typeof(GstRegistrationType), SqlEnumCodec.GetAllowedSqlValues<GstRegistrationType>(), []),
            ("parties.pan_status", typeof(PanStatus), SqlEnumCodec.GetAllowedSqlValues<PanStatus>(), []),
            ("tax_rates.tax_type", typeof(GstTaxType), SqlEnumCodec.GetAllowedSqlValues<GstTaxType>(), []),
            ("withholding_tax_rules.statutory_regime", typeof(StatutoryRegime), SqlEnumCodec.GetAllowedSqlValues<StatutoryRegime>(), []),
            ("withholding_tax_rules.tax_kind", typeof(WithholdingTaxKind), SqlEnumCodec.GetAllowedSqlValues<WithholdingTaxKind>(), []),
            ("withholding_tax_rules.payer_eligibility", typeof(WithholdingPayerEligibility), SqlEnumCodec.GetAllowedSqlValues<WithholdingPayerEligibility>(), []),
            ("withholding_tax_rules.payee_eligibility", typeof(WithholdingPayeeEligibility), SqlEnumCodec.GetAllowedSqlValues<WithholdingPayeeEligibility>(), []),
            ("withholding_tax_rules.pan_condition", typeof(PanCondition), SqlEnumCodec.GetAllowedSqlValues<PanCondition>(), []),
            ("withholding_tax_rules.trigger_event_type", typeof(WithholdingTriggerEventType), SqlEnumCodec.GetAllowedSqlValues<WithholdingTriggerEventType>(), []),
            ("withholding_tax_rules.threshold_type", typeof(WithholdingThresholdType), SqlEnumCodec.GetAllowedSqlValues<WithholdingThresholdType>(), []),
            ("withholding_tax_rules.threshold_aggregation_period", typeof(WithholdingAggregationPeriod), SqlEnumCodec.GetAllowedSqlValues<WithholdingAggregationPeriod>(), []),
            ("withholding_tax_rules.calculation_base", typeof(WithholdingCalculationBase), SqlEnumCodec.GetAllowedSqlValues<WithholdingCalculationBase>(), []),
            ("withholding_tax_rules.rounding_method", typeof(WithholdingRoundingMethod), SqlEnumCodec.GetAllowedSqlValues<WithholdingRoundingMethod>(), []),
            ("withholding_tax_rules.review_status", typeof(WithholdingRuleReviewStatus), SqlEnumCodec.GetAllowedSqlValues<WithholdingRuleReviewStatus>(), []),
            ("items.item_type", typeof(ItemType), SqlEnumCodec.GetAllowedSqlValues<ItemType>(), []),
            ("items.tax_calculation_mode", typeof(TaxCalculationMode), SqlEnumCodec.GetAllowedSqlValues<TaxCalculationMode>(), []),
            ("accounts.account_class", typeof(AccountClass), SqlEnumCodec.GetAllowedSqlValues<AccountClass>(), []),
            ("accounts.normal_side", typeof(AccountNormalSide), SqlEnumCodec.GetAllowedSqlValues<AccountNormalSide>(), []),
            ("vouchers.voucher_type", typeof(VoucherType), SqlEnumCodec.GetAllowedSqlValues<VoucherType>(), []),
            ("vouchers.cached_payment_status", typeof(PaymentSettlementStatus), SqlEnumCodec.GetAllowedSqlValues<PaymentSettlementStatus>(), []),
            ("vouchers.status", typeof(DocumentStatus), SqlEnumCodec.GetAllowedSqlValues<DocumentStatus>(), []),
            ("voucher_lines.tax_calculation_mode", typeof(TaxCalculationMode), SqlEnumCodec.GetAllowedSqlValues<TaxCalculationMode>(), []),
            ("voucher_lines.tax_type_snapshot", typeof(GstTaxType), SqlEnumCodec.GetAllowedSqlValues<GstTaxType>(), []),
            ("voucher_lines.itc_eligibility", typeof(ItcEligibility), SqlEnumCodec.GetAllowedSqlValues<ItcEligibility>(), []),
            ("voucher_charges.cost_treatment", typeof(ChargeCostTreatment), SqlEnumCodec.GetAllowedSqlValues<ChargeCostTreatment>(), []),
            ("voucher_charges.itc_eligibility", typeof(ItcEligibility), SqlEnumCodec.GetAllowedSqlValues<ItcEligibility>(), []),
            ("voucher_tax_breakups.tax_type", typeof(GstTaxType), SqlEnumCodec.GetAllowedSqlValues<GstTaxType>(), []),
            ("voucher_tax_breakups.supply_classification", typeof(SupplyClassification), SqlEnumCodec.GetAllowedSqlValues<SupplyClassification>(), []),
            ("voucher_tax_breakups.itc_eligibility", typeof(ItcEligibility), SqlEnumCodec.GetAllowedSqlValues<ItcEligibility>(), []),
            ("payments.payment_type", typeof(PaymentType), SqlEnumCodec.GetAllowedSqlValues<PaymentType>(), []),
            ("payments.payment_mode", typeof(PaymentMode), SqlEnumCodec.GetAllowedSqlValues<PaymentMode>(), []),
            ("payments.status", typeof(DocumentStatus), SqlEnumCodec.GetAllowedSqlValues<DocumentStatus>(), []),
            ("stock_movements.movement_type", typeof(StockMovementType), SqlEnumCodec.GetAllowedSqlValues<StockMovementType>(), []),
            ("stock_movements.source_type", typeof(StockMovementSourceType), SqlEnumCodec.GetAllowedSqlValues<StockMovementSourceType>(), []),
            ("stock_lot_allocations.allocation_kind", typeof(StockAllocationKind), SqlEnumCodec.GetAllowedSqlValues<StockAllocationKind>(), []),
            ("journal_entries.source_type", typeof(JournalEntrySourceType), SqlEnumCodec.GetAllowedSqlValues<JournalEntrySourceType>(), []),
            ("journal_entries.posting_action", typeof(JournalPostingAction), SqlEnumCodec.GetAllowedSqlValues<JournalPostingAction>(), []),
            ("journal_entries.status", typeof(JournalStatus), SqlEnumCodec.GetAllowedSqlValues<JournalStatus>(), []),
            ("withholding_events.tax_kind", typeof(WithholdingTaxKind), SqlEnumCodec.GetAllowedSqlValues<WithholdingTaxKind>(), []),
            ("withholding_events.event_kind", typeof(WithholdingEventKind), SqlEnumCodec.GetAllowedSqlValues<WithholdingEventKind>(), []),
            ("withholding_events.source_event_kind", typeof(WithholdingSourceEventKind), SqlEnumCodec.GetAllowedSqlValues<WithholdingSourceEventKind>(), []),
            ("withholding_events.statutory_regime_snapshot", typeof(StatutoryRegime), SqlEnumCodec.GetAllowedSqlValues<StatutoryRegime>(), []),
            ("withholding_events.pan_condition_snapshot", typeof(PanCondition), SqlEnumCodec.GetAllowedSqlValues<PanCondition>(), []),
            ("withholding_events.status", typeof(WithholdingEventStatus), SqlEnumCodec.GetAllowedSqlValues<WithholdingEventStatus>(), []),
            ("bank_transfers.status", typeof(DocumentStatus), SqlEnumCodec.GetAllowedSqlValues<DocumentStatus>(), []),
            ("stock_adjustments.status", typeof(DocumentStatus), SqlEnumCodec.GetAllowedSqlValues<DocumentStatus>(), []),
            ("stock_adjustment_lines.costing_method", typeof(StockCostingMethod), SqlEnumCodec.GetAllowedSqlValues<StockCostingMethod>(), []),
            ("workspace_operations_log.operation_type", typeof(WorkspaceOperationType), SqlEnumCodec.GetAllowedSqlValues<WorkspaceOperationType>(), []),
            ("workspace_operations_log.state", typeof(WorkspaceOperationState), SqlEnumCodec.GetAllowedSqlValues<WorkspaceOperationState>(), []),
            ("companies.provisioning_state", typeof(CompanyProvisioningState), SqlEnumCodec.GetAllowedSqlValues<CompanyProvisioningState>(), [])
        ];

        Assert.Equal(61, columnMappings.Length);
        Assert.Equal(61, schemaColumns.Count);

        // Verify every column in company-schema.sql is accounted for (mapped or explicitly deferred)
        HashSet<string> accountedColumns = columnMappings
            .Select(static m => m.ColumnKey)
            .Concat(deferredSchemaColumns)
            .ToHashSet(StringComparer.Ordinal);
        Assert.True(
            schemaColumns.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(accountedColumns),
            $"Unaccounted company-schema.sql CHECK IN column(s). " +
            $"Missing from guard: [{string.Join(", ", schemaColumns.Keys.Except(accountedColumns))}]; " +
            $"Extra in guard: [{string.Join(", ", accountedColumns.Except(schemaColumns.Keys))}].");

        // Track union of schema values across all mapped columns for each of the 38 enums
        Dictionary<Type, HashSet<string>> unionByEnum = [];
        Dictionary<Type, HashSet<string>> codecByEnum = [];

        foreach ((string columnKey, Type enumType, IReadOnlyCollection<string> codecValues, string[] exclusions) in columnMappings)
        {
            Assert.True(schemaColumns.TryGetValue(columnKey, out HashSet<string>? schemaValues), $"Missing column {columnKey}");
            HashSet<string> codecSet = codecValues.ToHashSet(StringComparer.Ordinal);
            codecByEnum[enumType] = codecSet;

            if (!unionByEnum.TryGetValue(enumType, out HashSet<string>? unionSet))
            {
                unionSet = new HashSet<string>(StringComparer.Ordinal);
                unionByEnum[enumType] = unionSet;
            }

            unionSet.UnionWith(schemaValues);

            if (exclusions.Length == 0)
            {
                Assert.True(
                    codecSet.SetEquals(schemaValues),
                    $"Column '{columnKey}' drifted from {enumType.Name}. " +
                    $"Schema=[{string.Join(", ", schemaValues)}], Codec=[{string.Join(", ", codecSet)}].");
            }
            else
            {
                Assert.True(
                    schemaValues.IsSubsetOf(codecSet),
                    $"Subset column '{columnKey}' contains value(s) missing from {enumType.Name}: " +
                    $"[{string.Join(", ", schemaValues.Except(codecSet))}].");
                Assert.True(
                    codecSet.Except(schemaValues).ToHashSet(StringComparer.Ordinal).SetEquals(exclusions),
                    $"Subset column '{columnKey}' exclusion mismatch for {enumType.Name}. " +
                    $"Expected excluded=[{string.Join(", ", exclusions)}], Actual excluded=[{string.Join(", ", codecSet.Except(schemaValues))}].");
            }
        }

        // Verify every one of the 38 registered enums is exercised and its schema union equals the full codec set
        Assert.True(SqlEnumCodec.SupportedEnumTypes.SetEquals(codecByEnum.Keys));
        foreach ((Type enumType, HashSet<string> codecSet) in codecByEnum)
        {
            Assert.True(
                codecSet.SetEquals(unionByEnum[enumType]),
                $"Union of schema columns for {enumType.Name} does not cover full codec set.");
        }
    }

    [Fact]
    public async Task DapperTypeHandlerRegistrar_IsIdempotentAndThreadSafe_AndRoundTripsLiveMigratedCompanyDatabase()
    {
        // Concurrent idempotent registration
        await Task.WhenAll(Enumerable.Range(0, 8).Select(static _ => Task.Run(DapperTypeHandlerRegistrar.RegisterAll)));
        Assert.True(DapperTypeHandlerRegistrar.IsRegistered);
        DapperTypeHandlerRegistrar.RegisterAll();

        string tempRoot = Path.Combine(Path.GetTempPath(), $"ld_p93b1_it_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            SqliteWorkspaceOptions options = new(tempRoot);
            SqliteConnectionFactory connectionFactory = new(options);
            WorkspaceMutexLock workspaceLock = new(options);
            SqliteMigrationRunner migrationRunner = new(options, connectionFactory, workspaceLock);
            SqliteUnitOfWorkFactory uowFactory = new(options, connectionFactory, workspaceLock, migrationRunner, TimeSpan.FromSeconds(5));

            await migrationRunner.MigrateCompanyAsync(CompanyId);

            DateOnly fyStart = new(2024, 2, 29); // Leap day
            DateOnly fyEnd = new(2025, 3, 31);
            DateTimeOffset istTimestamp = new(2024, 2, 29, 10, 30, 0, TimeSpan.FromHours(5.5));
            DateTimeOffset expectedUtc = istTimestamp.ToUniversalTime();
            Money expectedTaxable = Money.FromDecimal(1000.2500m);
            Money expectedRoundOff = Money.FromDecimal(-0.2500m);
            Money expectedGrandTotal = Money.FromDecimal(1180.0000m);
            Quantity expectedQty = Quantity.FromDecimal(2.5000m);
            PercentageRate expectedGstRate = PercentageRate.FromPercent(18.0000m);

            await using (IUnitOfWork uow = await uowFactory.CreateCompanyUnitOfWorkAsync(CompanyId))
            {
                ISqliteTransactionContext ctx = SqliteTransactionContextAccessor.GetRequiredContext(uow);
                await uow.BeginImmediateAsync();

                // Insert company_profile (Regular — valid subset on company_profile.gst_registration_type)
                await ctx.Connection.ExecuteAsync(
                    """
                    INSERT INTO company_profile
                        (profile_id, company_name, entity_type, prior_fy_turnover_band, gst_registration_type, aato_tier, created_at, updated_at)
                    VALUES
                        (1, 'Acme Traders', @EntityType, @TurnoverBand, @GstReg, @Aato, @Ts, @Ts);
                    """,
                    new
                    {
                        EntityType = PartyEntityType.AopBoi,
                        TurnoverBand = PriorFyTurnoverBand.AuditApplicableBelow10Cr,
                        GstReg = GstRegistrationType.Regular,
                        Aato = AatoTier.UpTo5Cr,
                        Ts = istTimestamp
                    },
                    ctx.Transaction);

                // Insert financial_year with leap day DateOnly and UTC-normalized DateTimeOffset
                await ctx.Connection.ExecuteAsync(
                    """
                    INSERT INTO financial_years
                        (financial_year_id, label, start_date, end_date, status, is_default, created_at, updated_at)
                    VALUES
                        (1, 'FY 2024-25', @Start, @End, @Status, 1, @Ts, @Ts);
                    """,
                    new
                    {
                        Start = fyStart,
                        End = fyEnd,
                        Status = FinancialYearStatus.Open,
                        Ts = istTimestamp
                    },
                    ctx.Transaction);

                // Insert party using GstRegistrationType.Uin & PartyEntityType.Huf (non-identity enum literals)
                await ctx.Connection.ExecuteAsync(
                    """
                    INSERT INTO parties
                        (party_id, party_role, party_name, entity_type, residency_status, gst_registration_type, pan, pan_status,
                         opening_balance_money_scaled, opening_balance_date, created_at, updated_at)
                    VALUES
                        (1, 'Customer', 'Embassy Client', @EntityType, @Residency, @GstReg, 'ABCDE1234F', @PanStatus, @OpeningBal, @OpeningDate, @Ts, @Ts);
                    """,
                    new
                    {
                        EntityType = PartyEntityType.Huf,
                        Residency = ResidencyStatus.Resident,
                        GstReg = GstRegistrationType.Uin,
                        PanStatus = PanStatus.Valid,
                        OpeningBal = Money.FromDecimal(-500.5000m),
                        OpeningDate = (DateOnly?)null,
                        Ts = istTimestamp
                    },
                    ctx.Transaction);

                // Insert voucher + voucher_line exercising Money, Quantity, PercentageRate, DateOnly, DateTimeOffset, and non-identity enums
                await ctx.Connection.ExecuteAsync(
                    """
                    INSERT INTO vouchers
                        (voucher_id, financial_year_id, voucher_type, voucher_number, voucher_date, due_date, party_id,
                         taxable_total_money_scaled, round_off_money_scaled, grand_total_money_scaled, net_party_amount_money_scaled,
                         cached_payment_status, status, created_at, updated_at)
                    VALUES
                        (1, 1, @VoucherType, 'INV-001', @VoucherDate, @DueDate, 1,
                         @Taxable, @RoundOff, @GrandTotal, @NetParty,
                         @PayStatus, @Status, @Ts, @Ts);
                    """,
                    new
                    {
                        VoucherType = VoucherType.Sale,
                        VoucherDate = fyStart,
                        DueDate = (DateOnly?)null,
                        Taxable = expectedTaxable,
                        RoundOff = expectedRoundOff,
                        GrandTotal = expectedGrandTotal,
                        NetParty = expectedGrandTotal,
                        PayStatus = PaymentSettlementStatus.Unpaid,
                        Status = DocumentStatus.Draft,
                        Ts = istTimestamp
                    },
                    ctx.Transaction);

                await ctx.Connection.ExecuteAsync(
                    """
                    INSERT INTO voucher_lines
                        (voucher_line_id, voucher_id, line_no, description_snapshot, quantity_scaled, unit_price_money_scaled,
                         taxable_money_scaled, tax_type_snapshot, gst_percentage_snapshot_scaled, itc_eligibility, line_total_money_scaled)
                    VALUES
                        (1, 1, 1, 'Widget', @Qty, @UnitPrice, @Taxable, @TaxType, @GstRate, @Itc, @LineTotal);
                    """,
                    new
                    {
                        Qty = expectedQty,
                        UnitPrice = Money.FromDecimal(400.1000m),
                        Taxable = expectedTaxable,
                        TaxType = GstTaxType.Gst,
                        GstRate = expectedGstRate,
                        Itc = ItcEligibility.IneligibleSection17Sub5,
                        LineTotal = expectedGrandTotal
                    },
                    ctx.Transaction);

                // Insert payment with PaymentMode.Upi (verifies SQLite CHECK accepts 'UPI')
                await ctx.Connection.ExecuteAsync(
                    """
                    INSERT INTO accounts (account_id, account_code, account_name, account_class, account_sub_type, normal_side, created_at, updated_at)
                    VALUES (1, '1001', 'Cash', @Class, 'Cash', @NormalSide, @Ts, @Ts);

                    INSERT INTO payments
                        (payment_id, financial_year_id, payment_type, payment_number, payment_date, party_id, account_id,
                         payment_mode, amount_money_scaled, status, created_at, updated_at)
                    VALUES
                        (1, 1, @PayType, 'RCP-001', @PayDate, 1, 1, @PayMode, @Amount, @Status, @Ts, @Ts);
                    """,
                    new
                    {
                        Class = AccountClass.Asset,
                        NormalSide = AccountNormalSide.Debit,
                        PayType = PaymentType.Receipt,
                        PayDate = fyStart,
                        PayMode = PaymentMode.Upi,
                        Amount = expectedGrandTotal,
                        Status = DocumentStatus.Draft,
                        Ts = istTimestamp
                    },
                    ctx.Transaction);

                // Insert withholding_tax_rule with StatutoryRegime.ItAct1961 & WithholdingTaxKind.Tds (non-identity literals)
                await ctx.Connection.ExecuteAsync(
                    """
                    INSERT INTO withholding_tax_rules
                        (withholding_rule_id, rule_code, statutory_regime, tax_kind, section_code, nature_classification, rule_version,
                         effective_from, payer_eligibility, payee_eligibility, pan_condition, trigger_event_type,
                         threshold_type, threshold_aggregation_period, calculation_base, rate_percentage_scaled,
                         rounding_method, source_url, source_reference, review_status, created_at)
                    VALUES
                        (1, 'TDS-194C-TEST', @Regime, @TaxKind, '194C', 'Contractual Services', 1,
                         @EffFrom, @Payer, @Payee, @PanCond, @Trigger,
                         @ThreshType, @AggPeriod, @CalcBase, @Rate,
                         @Rounding, 'https://incometaxindia.gov.in/test', 'Test Fixture Ref', @Review, @Ts);
                    """,
                    new
                    {
                        Regime = StatutoryRegime.ItAct1961,
                        TaxKind = WithholdingTaxKind.Tds,
                        EffFrom = fyStart,
                        Payer = WithholdingPayerEligibility.CompanyOrFirm,
                        Payee = WithholdingPayeeEligibility.ResidentOtherThanIndHuf,
                        PanCond = PanCondition.ValidPanFurnished,
                        Trigger = WithholdingTriggerEventType.CreditOrPaymentEarlier,
                        ThreshType = WithholdingThresholdType.SingleOrAnnualAggregate,
                        AggPeriod = WithholdingAggregationPeriod.FinancialYear,
                        CalcBase = WithholdingCalculationBase.PreTaxTaxableValue,
                        Rate = PercentageRate.FromPercent(2.0000m),
                        Rounding = WithholdingRoundingMethod.NearestRupee,
                        Review = WithholdingRuleReviewStatus.ApprovedByCA,
                        Ts = istTimestamp
                    },
                    ctx.Transaction);

                // Insert stock_adjustment + line with StockCostingMethod.Fifo and signed negative Quantity delta
                await ctx.Connection.ExecuteAsync(
                    """
                    INSERT INTO units (unit_id, unit_code, unit_name, decimal_places) VALUES (1, 'PCS', 'Pieces', 4);
                    INSERT INTO items (item_id, item_name, item_type, base_unit_id, created_at, updated_at)
                    VALUES (1, 'Widget', @ItemType, 1, @Ts, @Ts);

                    INSERT INTO stock_adjustments
                        (adjustment_id, financial_year_id, adjustment_number, adjustment_date, reason, status, created_at, updated_at)
                    VALUES
                        (1, 1, 'ADJ-001', @AdjDate, 'Physical count variance', @Status, @Ts, @Ts);

                    INSERT INTO stock_adjustment_lines
                        (adjustment_line_id, adjustment_id, line_no, item_id, quantity_delta_scaled, costing_method, unit_cost_money_scaled)
                    VALUES
                        (1, 1, 1, 1, @DeltaQty, @CostingMethod, @UnitCost);
                    """,
                    new
                    {
                        ItemType = ItemType.Goods,
                        AdjDate = fyStart,
                        Status = DocumentStatus.Draft,
                        DeltaQty = Quantity.FromDecimal(-1.2500m),
                        CostingMethod = StockCostingMethod.Fifo,
                        UnitCost = Money.FromDecimal(250.0000m),
                        Ts = istTimestamp
                    },
                    ctx.Transaction);

                await uow.CommitAsync();
            }

            // Read back through a locked read-only session using Dapper strongly typed DTOs
            await using SqliteLockedReadOnlySession ro = await uowFactory.OpenCompanyReadOnlySessionAsync(CompanyId);

            VoucherLineRoundTripDto dto = await ro.Connection.QuerySingleAsync<VoucherLineRoundTripDto>(
                """
                SELECT
                    v.voucher_type AS VoucherType,
                    v.voucher_date AS VoucherDate,
                    v.due_date AS DueDate,
                    v.taxable_total_money_scaled AS TaxableTotal,
                    v.round_off_money_scaled AS RoundOff,
                    v.grand_total_money_scaled AS GrandTotal,
                    v.created_at AS CreatedAt,
                    v.posted_at AS PostedAt,
                    vl.quantity_scaled AS Quantity,
                    vl.gst_percentage_snapshot_scaled AS GstRate,
                    vl.tax_type_snapshot AS TaxType,
                    vl.itc_eligibility AS ItcEligibility,
                    p.payment_mode AS PaymentMode,
                    pr.entity_type AS PartyEntityType,
                    pr.gst_registration_type AS PartyGstReg,
                    r.statutory_regime AS StatutoryRegime,
                    r.tax_kind AS WithholdingTaxKind,
                    sal.quantity_delta_scaled AS AdjustmentDelta,
                    sal.costing_method AS CostingMethod
                FROM vouchers v
                JOIN voucher_lines vl ON vl.voucher_id = v.voucher_id
                JOIN payments p ON p.payment_id = 1
                JOIN parties pr ON pr.party_id = v.party_id
                JOIN withholding_tax_rules r ON r.withholding_rule_id = 1
                JOIN stock_adjustment_lines sal ON sal.adjustment_line_id = 1
                WHERE v.voucher_id = 1;
                """);

            Assert.Equal(VoucherType.Sale, dto.VoucherType);
            Assert.Equal(fyStart, dto.VoucherDate);
            Assert.Null(dto.DueDate);
            Assert.Equal(expectedTaxable, dto.TaxableTotal);
            Assert.Equal(expectedRoundOff, dto.RoundOff);
            Assert.Equal(expectedGrandTotal, dto.GrandTotal);
            Assert.Equal(expectedUtc, dto.CreatedAt);
            Assert.Equal(TimeSpan.Zero, dto.CreatedAt.Offset);
            Assert.Null(dto.PostedAt);
            Assert.Equal(expectedQty, dto.Quantity);
            Assert.Equal(expectedGstRate, dto.GstRate);
            Assert.Equal(GstTaxType.Gst, dto.TaxType);
            Assert.Equal(ItcEligibility.IneligibleSection17Sub5, dto.ItcEligibility);
            Assert.Equal(PaymentMode.Upi, dto.PaymentMode);
            Assert.Equal(PartyEntityType.Huf, dto.PartyEntityType);
            Assert.Equal(GstRegistrationType.Uin, dto.PartyGstReg);
            Assert.Equal(StatutoryRegime.ItAct1961, dto.StatutoryRegime);
            Assert.Equal(WithholdingTaxKind.Tds, dto.WithholdingTaxKind);
            Assert.Equal(Quantity.FromDecimal(-1.2500m), dto.AdjustmentDelta);
            Assert.Equal(StockCostingMethod.Fifo, dto.CostingMethod);

            // Verify exact canonical wire formats persisted in SQLite (proving SetValue ran on write)
            string persistedCreatedAt = await ro.Connection.QuerySingleAsync<string>(
                "SELECT created_at FROM vouchers WHERE voucher_id = 1;");
            Assert.Equal("2024-02-29T05:00:00.0000000+00:00", persistedCreatedAt);

            string persistedVoucherDate = await ro.Connection.QuerySingleAsync<string>(
                "SELECT voucher_date FROM vouchers WHERE voucher_id = 1;");
            Assert.Equal("2024-02-29", persistedVoucherDate);

            string persistedPaymentMode = await ro.Connection.QuerySingleAsync<string>(
                "SELECT payment_mode FROM payments WHERE payment_id = 1;");
            Assert.Equal("UPI", persistedPaymentMode);

            // Nullable NULL round-trip via Dapper for every handler family
            NullableRoundTripDto nulls = await ro.Connection.QuerySingleAsync<NullableRoundTripDto>(
                """
                SELECT
                    CAST(NULL AS INTEGER) AS MoneyVal,
                    CAST(NULL AS INTEGER) AS QtyVal,
                    CAST(NULL AS INTEGER) AS RateVal,
                    CAST(NULL AS TEXT) AS DateVal,
                    CAST(NULL AS TEXT) AS TimestampVal,
                    CAST(NULL AS TEXT) AS ModeVal;
                """);

            Assert.Null(nulls.MoneyVal);
            Assert.Null(nulls.QtyVal);
            Assert.Null(nulls.RateVal);
            Assert.Null(nulls.DateVal);
            Assert.Null(nulls.TimestampVal);
            Assert.Null(nulls.ModeVal);

            // Live SQLite REAL column rejected by MoneyTypeHandler (NUM-RULE-01)
            await Assert.ThrowsAsync<InvalidCastException>(
                () => ro.Connection.QuerySingleAsync<Money>("SELECT CAST(12.34 AS REAL);"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private static int VerifyAllEnumValuesRoundTrip<TEnum>()
        where TEnum : struct, Enum
    {
        TEnum[] defined = Enum.GetValues<TEnum>();
        IReadOnlyCollection<string> allowed = SqlEnumCodec.GetAllowedSqlValues<TEnum>();
        Assert.Equal(defined.Length, allowed.Count);

        foreach (TEnum value in defined)
        {
            string sql = SqlEnumCodec.ToSql(value);
            Assert.Contains(sql, allowed);
            Assert.Equal(value, SqlEnumCodec.FromSql<TEnum>(sql));
            Assert.True(SqlEnumCodec.TryFromSql(sql, out TEnum parsed));
            Assert.Equal(value, parsed);
            Assert.Equal(sql, SqlEnumCodec.ToSqlOrNull<TEnum>(value));
            Assert.Equal(value, SqlEnumCodec.FromSqlOrNull<TEnum>(sql));
        }

        return defined.Length;
    }

    private static void RunUnderCulture(string cultureName, Action action)
    {
        CultureInfo previousCulture = CultureInfo.CurrentCulture;
        CultureInfo previousUiCulture = CultureInfo.CurrentUICulture;
        CultureInfo target = CultureInfo.GetCultureInfo(cultureName);
        try
        {
            CultureInfo.CurrentCulture = target;
            CultureInfo.CurrentUICulture = target;
            action();
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }

    private static Dictionary<string, HashSet<string>> ExtractColumnLevelTextCheckInConstraints(string schemaSql)
    {
        Dictionary<string, HashSet<string>> result = new(StringComparer.Ordinal);
        foreach (Match tableMatch in CreateTableRegex().Matches(schemaSql))
        {
            string tableName = tableMatch.Groups[1].Value;
            string body = tableMatch.Groups[2].Value;

            foreach (Match colMatch in ColumnTextCheckInRegex().Matches(body))
            {
                string colName = colMatch.Groups[1].Value;
                string rawList = colMatch.Groups[2].Value;
                HashSet<string> literals = new(StringComparer.Ordinal);
                foreach (Match lit in QuotedSqlLiteralRegex().Matches(rawList))
                {
                    literals.Add(lit.Groups[1].Value);
                }

                result[$"{tableName}.{colName}"] = literals;
            }
        }

        return result;
    }

    private static string LocateRepositoryRoot()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "LedgerDesk.sln")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate LedgerDesk repository root containing LedgerDesk.sln.");
    }

    [GeneratedRegex(@"CREATE TABLE (\w+)\s*\((.*?)\);", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex CreateTableRegex();

    [GeneratedRegex(
        @"^\s*(\w+)\s+TEXT\b[^\n]*(?:\r?\n\s+CHECK\b[^\n]*)*\s*CHECK\s*\(\s*(?:\1\s+IS\s+NULL\s+OR\s+)?\1\s+IN\s*\(([^)]+)\)",
        RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex ColumnTextCheckInRegex();

    [GeneratedRegex(@"'([^']+)'", RegexOptions.CultureInvariant)]
    private static partial Regex QuotedSqlLiteralRegex();

    private sealed class VoucherLineRoundTripDto
    {
        public VoucherType VoucherType { get; init; }
        public DateOnly VoucherDate { get; init; }
        public DateOnly? DueDate { get; init; }
        public Money TaxableTotal { get; init; }
        public Money RoundOff { get; init; }
        public Money GrandTotal { get; init; }
        public DateTimeOffset CreatedAt { get; init; }
        public DateTimeOffset? PostedAt { get; init; }
        public Quantity Quantity { get; init; }
        public PercentageRate GstRate { get; init; }
        public GstTaxType TaxType { get; init; }
        public ItcEligibility ItcEligibility { get; init; }
        public PaymentMode PaymentMode { get; init; }
        public PartyEntityType PartyEntityType { get; init; }
        public GstRegistrationType PartyGstReg { get; init; }
        public StatutoryRegime StatutoryRegime { get; init; }
        public WithholdingTaxKind WithholdingTaxKind { get; init; }
        public Quantity AdjustmentDelta { get; init; }
        public StockCostingMethod CostingMethod { get; init; }
    }

    private sealed class NullableRoundTripDto
    {
        public Money? MoneyVal { get; init; }
        public Quantity? QtyVal { get; init; }
        public PercentageRate? RateVal { get; init; }
        public DateOnly? DateVal { get; init; }
        public DateTimeOffset? TimestampVal { get; init; }
        public PaymentMode? ModeVal { get; init; }
    }
}

