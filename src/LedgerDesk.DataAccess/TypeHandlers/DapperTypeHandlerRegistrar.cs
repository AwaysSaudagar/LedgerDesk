using Dapper;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Domain.Accounting;

namespace LedgerDesk.DataAccess.TypeHandlers;

/// <summary>
/// Thread-safe, idempotent one-time registrar binding all LedgerDesk numeric, date/timestamp,
/// and 48 persisted enum Dapper type handlers (45 company + 3 registry;
/// <c>DEC-P93B1-01</c>, <c>DEC-P93B1-02</c>, <c>DEC-P93B3-02</c>, <c>DEC-P93C-03</c>,
/// <c>DEC-P93C-06</c>, <c>DEC-P94-01</c>, <c>DEC-P10-07</c>).
/// </summary>
/// <remarks>
/// Registration is explicit rather than driven by a <c>[ModuleInitializer]</c> so startup and tests
/// control registration deterministically with zero unexpected global side effects.
/// </remarks>
public static class DapperTypeHandlerRegistrar
{
    private static readonly Lock SyncRoot = new();
    private static bool _isRegistered;

    public static bool IsRegistered
    {
        get
        {
            lock (SyncRoot)
            {
                return _isRegistered;
            }
        }
    }

    /// <summary>
    /// Registers all LedgerDesk Dapper type handlers exactly once across the process.
    /// Subsequent invocations are thread-safe idempotent no-ops.
    /// </summary>
    public static void RegisterAll()
    {
        lock (SyncRoot)
        {
            if (_isRegistered)
            {
                return;
            }

            // Dapper 2.1+ requires explicit opt-in so registered SqlEnumTypeHandler<TEnum>
            // handlers are invoked for enum parameters instead of defaulting to underlying Int32.
            SqlMapper.Settings.PreferTypeHandlersForEnums = true;

            // Numeric value objects (exact 10,000-scaled Int64 ticks)
            SqlMapper.AddTypeHandler(new MoneyTypeHandler());
            SqlMapper.AddTypeHandler(new QuantityTypeHandler());
            SqlMapper.AddTypeHandler(new PercentageRateTypeHandler());

            // Canonical ISO-8601 date & UTC timestamp handlers:
            // Remove Dapper's built-in Type/DbType entries first so Dapper routes write parameters
            // through DateOnlyTypeHandler.SetValue and DateTimeOffsetTypeHandler.SetValue rather than
            // bypassing them via Microsoft.Data.Sqlite's default DbType.Date / DbType.DateTimeOffset.
            SqlMapper.RemoveTypeMap(typeof(DateOnly));
            SqlMapper.RemoveTypeMap(typeof(DateOnly?));
            SqlMapper.RemoveTypeMap(typeof(DateTimeOffset));
            SqlMapper.RemoveTypeMap(typeof(DateTimeOffset?));
            SqlMapper.AddTypeHandler(new DateOnlyTypeHandler());
            SqlMapper.AddTypeHandler(new DateTimeOffsetTypeHandler());

            // All 45 persisted LedgerDesk.Domain.Accounting enums via SqlEnumCodec (DEC-P93B1-02, DEC-P93B3-02, DEC-P93C-03, DEC-P93C-06)
            // InventoryEnums.cs (4)
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<StockMovementType>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<StockAllocationKind>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<StockCostingMethod>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<StockMovementSourceType>());

            // TaxEnums.cs (8)
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<GstRegistrationType>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<SupplyClassification>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<GstTaxType>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<TaxCalculationMode>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<ItcEligibility>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<ChargeCostTreatment>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<ItemType>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<AatoTier>());

            // VoucherEnums.cs (11 persisted)
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<VoucherType>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<DocumentStatus>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<PaymentType>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<PaymentMode>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<PaymentSettlementStatus>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<AccountClass>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<AccountNormalSide>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<JournalPostingAction>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<JournalStatus>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<JournalEntrySourceType>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<FinancialYearStatus>());

            // WithholdingEnums.cs (18)
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<StatutoryRegime>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<WithholdingTaxKind>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<WithholdingEventKind>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<WithholdingEventStatus>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<WithholdingSourceEventKind>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<WithholdingTriggerEventType>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<WithholdingThresholdType>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<WithholdingAggregationPeriod>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<WithholdingCalculationBase>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<WithholdingRoundingMethod>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<PartyEntityType>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<ResidencyStatus>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<PanStatus>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<PanCondition>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<WithholdingRuleReviewStatus>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<PriorFyTurnoverBand>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<WithholdingPayerEligibility>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<WithholdingPayeeEligibility>());

            // MasterDataEnums.cs (4 — DEC-P93B3-02 Option A)
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<CompanySettingValueType>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<DocumentSeriesType>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<DocumentSeriesResetPolicy>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<PartyRole>());

            // WorkspaceBackupContracts.cs & CompanyProvisioningState.cs (3 registry enums — DEC-P94-01, DEC-P10-07)
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<WorkspaceOperationType>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<WorkspaceOperationState>());
            SqlMapper.AddTypeHandler(new SqlEnumTypeHandler<CompanyProvisioningState>());

            _isRegistered = true;
        }
    }
}

