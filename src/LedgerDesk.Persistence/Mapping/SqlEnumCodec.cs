using System.Collections.Frozen;
using System.Collections.ObjectModel;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Domain.Accounting;

namespace LedgerDesk.Persistence.Mapping;

/// <summary>
/// Deterministic, zero-reflection, strictly case-sensitive (<see cref="StringComparer.Ordinal"/>)
/// codec mapping all 48 persisted LedgerDesk enums (198 values across <c>company-schema.sql</c>
/// and <c>registry-schema.sql</c>) to and from their exact SQLite <c>TEXT CHECK (... IN (...))</c>
/// wire literals (<c>DEC-P93B1-01</c>, <c>DEC-P93B3-02</c>, <c>DEC-P93C-03</c>, <c>DEC-P93C-06</c>,
/// <c>DEC-P94-01</c>, <c>DEC-P10-07</c>).
/// </summary>
public static class SqlEnumCodec
{
    private interface IEnumMap
    {
        IReadOnlyCollection<string> AllowedSqlValues { get; }
    }

    private sealed class EnumMap<TEnum> : IEnumMap
        where TEnum : struct, Enum
    {
        private readonly FrozenDictionary<TEnum, string> _toSql;
        private readonly FrozenDictionary<string, TEnum> _fromSql;
        private readonly ReadOnlyCollection<string> _allowedValues;

        public EnumMap((TEnum Value, string SqlLiteral)[] pairs)
        {
            Dictionary<TEnum, string> toSql = new(pairs.Length);
            Dictionary<string, TEnum> fromSql = new(pairs.Length, StringComparer.Ordinal);
            List<string> allowed = new(pairs.Length);

            foreach ((TEnum value, string sqlLiteral) in pairs)
            {
                if (string.IsNullOrWhiteSpace(sqlLiteral) || !string.Equals(sqlLiteral, sqlLiteral.Trim(), StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Invalid SQL literal configuration for enum '{typeof(TEnum).Name}'.");
                }

                if (!toSql.TryAdd(value, sqlLiteral))
                {
                    throw new InvalidOperationException(
                        $"Duplicate enum value '{value}' configured for '{typeof(TEnum).Name}'.");
                }

                if (!fromSql.TryAdd(sqlLiteral, value))
                {
                    throw new InvalidOperationException(
                        $"Duplicate SQL literal '{sqlLiteral}' configured for '{typeof(TEnum).Name}'.");
                }

                allowed.Add(sqlLiteral);
            }

            _toSql = toSql.ToFrozenDictionary();
            _fromSql = fromSql.ToFrozenDictionary(StringComparer.Ordinal);
            _allowedValues = Array.AsReadOnly(allowed.ToArray());
        }

        public IReadOnlyCollection<string> AllowedSqlValues => _allowedValues;

        public string ToSql(TEnum value)
        {
            if (_toSql.TryGetValue(value, out string? sql))
            {
                return sql;
            }

            throw new ArgumentOutOfRangeException(
                nameof(value),
                value,
                $"Enum value '{value}' is not a supported persisted value for '{typeof(TEnum).Name}'.");
        }

        public TEnum FromSql(string value)
        {
            ArgumentNullException.ThrowIfNull(value);

            if (_fromSql.TryGetValue(value, out TEnum parsed))
            {
                return parsed;
            }

            throw new FormatException(
                $"Persisted SQL literal '{value}' is not a valid case-sensitive value for '{typeof(TEnum).Name}'.");
        }

        public bool TryFromSql(string? value, out TEnum result)
        {
            if (value is not null && _fromSql.TryGetValue(value, out result))
            {
                return true;
            }

            result = default;
            return false;
        }
    }

    private static readonly FrozenDictionary<Type, IEnumMap> Maps = BuildMaps();
    private static readonly FrozenSet<Type> SupportedTypes = Maps.Keys.ToFrozenSet();

    /// <summary>
    /// Exact set of the 48 approved persisted LedgerDesk enum types (45 company + 3 registry).
    /// </summary>
    public static IReadOnlySet<Type> SupportedEnumTypes => SupportedTypes;

    /// <summary>
    /// Converts a supported persisted enum value to its exact SQLite <c>TEXT</c> literal.
    /// Rejects unregistered enum types (<see cref="NotSupportedException"/>) and undefined values
    /// (<see cref="ArgumentOutOfRangeException"/>).
    /// </summary>
    public static string ToSql<TEnum>(TEnum value)
        where TEnum : struct, Enum =>
        GetRequiredMap<TEnum>().ToSql(value);

    /// <summary>
    /// Converts a nullable persisted enum value to its exact SQLite <c>TEXT</c> literal, or <c>null</c>.
    /// </summary>
    public static string? ToSqlOrNull<TEnum>(TEnum? value)
        where TEnum : struct, Enum
    {
        EnumMap<TEnum> map = GetRequiredMap<TEnum>();
        return value.HasValue ? map.ToSql(value.Value) : null;
    }

    /// <summary>
    /// Parses a strictly case-sensitive (<see cref="StringComparer.Ordinal"/>) SQLite <c>TEXT</c>
    /// literal into its enum value. Rejects unregistered enum types (<see cref="NotSupportedException"/>),
    /// <c>null</c> (<see cref="ArgumentNullException"/>), and unknown/wrong-case/padded strings
    /// (<see cref="FormatException"/>).
    /// </summary>
    public static TEnum FromSql<TEnum>(string value)
        where TEnum : struct, Enum =>
        GetRequiredMap<TEnum>().FromSql(value);

    /// <summary>
    /// Parses a nullable SQLite <c>TEXT</c> literal into a nullable enum value. Returns <c>null</c>
    /// strictly when <paramref name="value"/> is <c>null</c>; empty or whitespace strings throw
    /// <see cref="FormatException"/>.
    /// </summary>
    public static TEnum? FromSqlOrNull<TEnum>(string? value)
        where TEnum : struct, Enum
    {
        EnumMap<TEnum> map = GetRequiredMap<TEnum>();
        return value is null ? null : map.FromSql(value);
    }

    /// <summary>
    /// Attempts to parse a strictly case-sensitive SQLite <c>TEXT</c> literal into its enum value.
    /// Throws <see cref="NotSupportedException"/> for unregistered enum types.
    /// </summary>
    public static bool TryFromSql<TEnum>(string? value, out TEnum result)
        where TEnum : struct, Enum =>
        GetRequiredMap<TEnum>().TryFromSql(value, out result);

    /// <summary>
    /// Returns the exact collection of permitted SQLite <c>TEXT</c> literals for <typeparamref name="TEnum"/>.
    /// </summary>
    public static IReadOnlyCollection<string> GetAllowedSqlValues<TEnum>()
        where TEnum : struct, Enum =>
        GetRequiredMap<TEnum>().AllowedSqlValues;

    private static EnumMap<TEnum> GetRequiredMap<TEnum>()
        where TEnum : struct, Enum
    {
        if (Maps.TryGetValue(typeof(TEnum), out IEnumMap? map))
        {
            return (EnumMap<TEnum>)map;
        }

        throw new NotSupportedException(
            $"Enum type '{typeof(TEnum).FullName}' is not registered as a persisted SQLite column enum in {nameof(SqlEnumCodec)}.");
    }

    private static FrozenDictionary<Type, IEnumMap> BuildMaps()
    {
        Dictionary<Type, IEnumMap> registry = new(47);

        // --- InventoryEnums.cs (4 enums) ---
        Register(registry,
        [
            (StockMovementType.Opening, "Opening"),
            (StockMovementType.Purchase, "Purchase"),
            (StockMovementType.Sale, "Sale"),
            (StockMovementType.SalesReturn, "SalesReturn"),
            (StockMovementType.PurchaseReturn, "PurchaseReturn"),
            (StockMovementType.AdjustmentAdd, "AdjustmentAdd"),
            (StockMovementType.AdjustmentReduce, "AdjustmentReduce"),
            (StockMovementType.Reversal, "Reversal")
        ]);

        Register(registry,
        [
            (StockAllocationKind.Consumption, "Consumption"),
            (StockAllocationKind.SalesReturnRestore, "SalesReturnRestore"),
            (StockAllocationKind.PurchaseReturnReverse, "PurchaseReturnReverse"),
            (StockAllocationKind.AdjustmentReduce, "AdjustmentReduce"),
            (StockAllocationKind.ReversalRestore, "ReversalRestore"),
            (StockAllocationKind.ReversalConsume, "ReversalConsume")
        ]);

        Register(registry,
        [
            (StockCostingMethod.Fifo, "FIFO"),
            (StockCostingMethod.ExplicitUnitCost, "ExplicitUnitCost")
        ]);

        Register(registry,
        [
            (StockMovementSourceType.ItemOpening, "ItemOpening"),
            (StockMovementSourceType.Voucher, "Voucher"),
            (StockMovementSourceType.StockAdjustment, "StockAdjustment"),
            (StockMovementSourceType.Reversal, "Reversal")
        ]);

        // --- TaxEnums.cs (8 enums) ---
        Register(registry,
        [
            (GstRegistrationType.Regular, "Regular"),
            (GstRegistrationType.Composition, "Composition"),
            (GstRegistrationType.Unregistered, "Unregistered"),
            (GstRegistrationType.Uin, "UIN")
        ]);

        Register(registry,
        [
            (SupplyClassification.IntraState, "IntraState"),
            (SupplyClassification.InterState, "InterState")
        ]);

        Register(registry,
        [
            (GstTaxType.Gst, "GST"),
            (GstTaxType.ZeroRated, "ZeroRated"),
            (GstTaxType.NilRated, "NilRated"),
            (GstTaxType.Exempt, "Exempt"),
            (GstTaxType.NonGst, "NonGst")
        ]);

        Register(registry,
        [
            (TaxCalculationMode.ActualTax, "ActualTax"),
            (TaxCalculationMode.MrpDeemedTax, "MrpDeemedTax")
        ]);

        Register(registry,
        [
            (ItcEligibility.NotApplicable, "NotApplicable"),
            (ItcEligibility.EligibleInputs, "EligibleInputs"),
            (ItcEligibility.EligibleServices, "EligibleServices"),
            (ItcEligibility.EligibleCapitalGoods, "EligibleCapitalGoods"),
            (ItcEligibility.IneligibleSection17Sub5, "Ineligible17_5"),
            (ItcEligibility.IneligibleOther, "IneligibleOther")
        ]);

        Register(registry,
        [
            (ChargeCostTreatment.CapitalizeToInventory, "CapitalizeToInventory"),
            (ChargeCostTreatment.Expense, "Expense"),
            (ChargeCostTreatment.Revenue, "Revenue")
        ]);

        Register(registry,
        [
            (ItemType.Goods, "Goods"),
            (ItemType.Service, "Service")
        ]);

        Register(registry,
        [
            (AatoTier.UpTo5Cr, "UpTo5Cr"),
            (AatoTier.Above5Cr, "Above5Cr")
        ]);

        // --- VoucherEnums.cs (11 persisted enums; SettlementClassification & InvoiceRoundOffMode excluded) ---
        Register(registry,
        [
            (VoucherType.Sale, "Sale"),
            (VoucherType.Purchase, "Purchase"),
            (VoucherType.SalesReturn, "SalesReturn"),
            (VoucherType.PurchaseReturn, "PurchaseReturn"),
            (VoucherType.Expense, "Expense")
        ]);

        Register(registry,
        [
            (DocumentStatus.Draft, "Draft"),
            (DocumentStatus.Validated, "Validated"),
            (DocumentStatus.Posted, "Posted"),
            (DocumentStatus.Reversed, "Reversed"),
            (DocumentStatus.Cancelled, "Cancelled")
        ]);

        Register(registry,
        [
            (PaymentType.Receipt, "Receipt"),
            (PaymentType.Payment, "Payment")
        ]);

        Register(registry,
        [
            (PaymentMode.Cash, "Cash"),
            (PaymentMode.BankTransfer, "BankTransfer"),
            (PaymentMode.Upi, "UPI"),
            (PaymentMode.Card, "Card"),
            (PaymentMode.SettlementAdjustment, "SettlementAdjustment")
        ]);

        Register(registry,
        [
            (PaymentSettlementStatus.Unpaid, "Unpaid"),
            (PaymentSettlementStatus.Partial, "Partial"),
            (PaymentSettlementStatus.Paid, "Paid"),
            (PaymentSettlementStatus.ZeroValue, "ZeroValue"),
            (PaymentSettlementStatus.Reversed, "Reversed")
        ]);

        Register(registry,
        [
            (AccountClass.Asset, "Asset"),
            (AccountClass.Liability, "Liability"),
            (AccountClass.Equity, "Equity"),
            (AccountClass.Income, "Income"),
            (AccountClass.Expense, "Expense")
        ]);

        Register(registry,
        [
            (AccountNormalSide.Debit, "Debit"),
            (AccountNormalSide.Credit, "Credit")
        ]);

        Register(registry,
        [
            (JournalPostingAction.Post, "Post"),
            (JournalPostingAction.Reverse, "Reverse")
        ]);

        Register(registry,
        [
            (JournalStatus.Draft, "Draft"),
            (JournalStatus.Posted, "Posted"),
            (JournalStatus.Reversed, "Reversed")
        ]);

        Register(registry,
        [
            (JournalEntrySourceType.OpeningBalance, "OpeningBalance"),
            (JournalEntrySourceType.Voucher, "Voucher"),
            (JournalEntrySourceType.Payment, "Payment"),
            (JournalEntrySourceType.BankTransfer, "BankTransfer"),
            (JournalEntrySourceType.StockAdjustment, "StockAdjustment"),
            (JournalEntrySourceType.WithholdingEvent, "WithholdingEvent"),
            (JournalEntrySourceType.ManualJournal, "ManualJournal"),
            (JournalEntrySourceType.Reversal, "Reversal")
        ]);

        Register(registry,
        [
            (FinancialYearStatus.Open, "Open"),
            (FinancialYearStatus.Locked, "Locked")
        ]);

        // --- WithholdingEnums.cs (18 enums) ---
        Register(registry,
        [
            (StatutoryRegime.ItAct1961, "IT_ACT_1961"),
            (StatutoryRegime.ItAct2025, "IT_ACT_2025")
        ]);

        Register(registry,
        [
            (WithholdingTaxKind.Tds, "TDS"),
            (WithholdingTaxKind.Tcs, "TCS")
        ]);

        Register(registry,
        [
            (WithholdingEventKind.Recognition, "Recognition"),
            (WithholdingEventKind.Adjustment, "Adjustment"),
            (WithholdingEventKind.Reversal, "Reversal")
        ]);

        Register(registry,
        [
            (WithholdingEventStatus.Draft, "Draft"),
            (WithholdingEventStatus.Posted, "Posted"),
            (WithholdingEventStatus.Reversed, "Reversed")
        ]);

        Register(registry,
        [
            (WithholdingSourceEventKind.VoucherCredit, "VoucherCredit"),
            (WithholdingSourceEventKind.VoucherDebit, "VoucherDebit"),
            (WithholdingSourceEventKind.AdvancePayment, "AdvancePayment"),
            (WithholdingSourceEventKind.AdvanceReceipt, "AdvanceReceipt"),
            (WithholdingSourceEventKind.PartialPayment, "PartialPayment"),
            (WithholdingSourceEventKind.PartialReceipt, "PartialReceipt"),
            (WithholdingSourceEventKind.Reversal, "Reversal"),
            (WithholdingSourceEventKind.Adjustment, "Adjustment")
        ]);

        Register(registry,
        [
            (WithholdingTriggerEventType.CreditOrPaymentEarlier, "CreditOrPaymentEarlier"),
            (WithholdingTriggerEventType.PaymentOnly, "PaymentOnly"),
            (WithholdingTriggerEventType.DebitOrReceiptEarlier, "DebitOrReceiptEarlier"),
            (WithholdingTriggerEventType.ReceiptOnly, "ReceiptOnly"),
            (WithholdingTriggerEventType.PeriodEndOrPayment, "PeriodEndOrPayment")
        ]);

        Register(registry,
        [
            (WithholdingThresholdType.None, "None"),
            (WithholdingThresholdType.SingleTransaction, "SingleTransaction"),
            (WithholdingThresholdType.AnnualAggregate, "AnnualAggregate"),
            (WithholdingThresholdType.SingleOrAnnualAggregate, "SingleOrAnnualAggregate")
        ]);

        Register(registry,
        [
            (WithholdingAggregationPeriod.None, "None"),
            (WithholdingAggregationPeriod.PerTransaction, "PerTransaction"),
            (WithholdingAggregationPeriod.FinancialYear, "FinancialYear")
        ]);

        Register(registry,
        [
            (WithholdingCalculationBase.PreTaxTaxableValue, "PreTaxTaxableValue"),
            (WithholdingCalculationBase.PostTaxInvoiceTotal, "PostTaxInvoiceTotal"),
            (WithholdingCalculationBase.WholeAdvancePayment, "WholeAdvancePayment"),
            (WithholdingCalculationBase.ExcessOverThreshold, "ExcessOverThreshold")
        ]);

        Register(registry,
        [
            (WithholdingRoundingMethod.CurrencyDisplayScale, "CurrencyDisplayScale"),
            (WithholdingRoundingMethod.NearestRupee, "NearestRupee"),
            (WithholdingRoundingMethod.Section288BNearestTen, "Section288BNearestTen"),
            (WithholdingRoundingMethod.FloorRupee, "FloorRupee"),
            (WithholdingRoundingMethod.CeilingRupee, "CeilingRupee")
        ]);

        Register(registry,
        [
            (PartyEntityType.Individual, "Individual"),
            (PartyEntityType.Huf, "HUF"),
            (PartyEntityType.Company, "Company"),
            (PartyEntityType.Firm, "Firm"),
            (PartyEntityType.Llp, "LLP"),
            (PartyEntityType.AopBoi, "AOP_BOI"),
            (PartyEntityType.Government, "Government"),
            (PartyEntityType.Other, "Other")
        ]);

        Register(registry,
        [
            (ResidencyStatus.Resident, "Resident"),
            (ResidencyStatus.NonResident, "NonResident")
        ]);

        Register(registry,
        [
            (PanStatus.Valid, "Valid"),
            (PanStatus.Missing, "Missing"),
            (PanStatus.Inoperative, "Inoperative"),
            (PanStatus.Unverified, "Unverified")
        ]);

        Register(registry,
        [
            (PanCondition.ValidPanFurnished, "ValidPanFurnished"),
            (PanCondition.PanMissingOrInoperative, "PanMissingOrInoperative")
        ]);

        Register(registry,
        [
            (WithholdingRuleReviewStatus.Draft, "Draft"),
            (WithholdingRuleReviewStatus.PendingProfessionalReview, "PendingProfessionalReview"),
            (WithholdingRuleReviewStatus.ApprovedByCA, "ApprovedByCA"),
            (WithholdingRuleReviewStatus.Superseded, "Superseded")
        ]);

        Register(registry,
        [
            (PriorFyTurnoverBand.Unknown, "Unknown"),
            (PriorFyTurnoverBand.BelowAuditThreshold, "BelowAuditThreshold"),
            (PriorFyTurnoverBand.AuditApplicableBelow10Cr, "AuditApplicableBelow10Cr"),
            (PriorFyTurnoverBand.Above10Cr, "Above10Cr")
        ]);

        Register(registry,
        [
            (WithholdingPayerEligibility.Any, "Any"),
            (WithholdingPayerEligibility.SpecifiedAuditTurnover, "SpecifiedAuditTurnover"),
            (WithholdingPayerEligibility.TurnoverAbove10Cr, "TurnoverAbove10Cr"),
            (WithholdingPayerEligibility.CompanyOrFirm, "CompanyOrFirm"),
            (WithholdingPayerEligibility.IndividualOrHuf, "IndividualOrHuf"),
            (WithholdingPayerEligibility.SellerTurnoverAbove10Cr, "SellerTurnoverAbove10Cr")
        ]);

        Register(registry,
        [
            (WithholdingPayeeEligibility.ResidentAny, "ResidentAny"),
            (WithholdingPayeeEligibility.ResidentIndividualOrHuf, "ResidentIndividualOrHuf"),
            (WithholdingPayeeEligibility.ResidentOtherThanIndHuf, "ResidentOtherThanIndHuf"),
            (WithholdingPayeeEligibility.NonResident, "NonResident"),
            (WithholdingPayeeEligibility.Any, "Any")
        ]);

        // --- MasterDataEnums.cs (4 enums — DEC-P93B3-02 Option A) ---
        Register(registry,
        [
            (CompanySettingValueType.String, "String"),
            (CompanySettingValueType.Integer, "Integer"),
            (CompanySettingValueType.Boolean, "Boolean"),
            (CompanySettingValueType.Json, "Json")
        ]);

        Register(registry,
        [
            (DocumentSeriesType.Sale, "Sale"),
            (DocumentSeriesType.Purchase, "Purchase"),
            (DocumentSeriesType.SalesReturn, "SalesReturn"),
            (DocumentSeriesType.PurchaseReturn, "PurchaseReturn"),
            (DocumentSeriesType.Expense, "Expense"),
            (DocumentSeriesType.Receipt, "Receipt"),
            (DocumentSeriesType.Payment, "Payment"),
            (DocumentSeriesType.ContraTransfer, "ContraTransfer"),
            (DocumentSeriesType.StockAdjustment, "StockAdjustment"),
            (DocumentSeriesType.ManualJournal, "ManualJournal")
        ]);

        Register(registry,
        [
            (DocumentSeriesResetPolicy.PerFinancialYear, "PerFinancialYear"),
            (DocumentSeriesResetPolicy.Never, "Never")
        ]);

        Register(registry,
        [
            (PartyRole.Customer, "Customer"),
            (PartyRole.Supplier, "Supplier"),
            (PartyRole.Both, "Both")
        ]);

        // --- WorkspaceBackupContracts.cs (2 registry enums — DEC-P94-01 Option A) ---
        Register(registry,
        [
            (WorkspaceOperationType.Backup, "Backup"),
            (WorkspaceOperationType.Restore, "Restore")
        ]);

        Register(registry,
        [
            (WorkspaceOperationState.Staged, "Staged"),
            (WorkspaceOperationState.ArchiveStaged, "ArchiveStaged"),
            (WorkspaceOperationState.Quiesced, "Quiesced"),
            (WorkspaceOperationState.LiveBackedUp, "LiveBackedUp"),
            (WorkspaceOperationState.TargetReplaced, "TargetReplaced"),
            (WorkspaceOperationState.RegistryCommitted, "RegistryCommitted"),
            (WorkspaceOperationState.Completed, "Completed"),
            (WorkspaceOperationState.RollbackInProgress, "RollbackInProgress"),
            (WorkspaceOperationState.RolledBack, "RolledBack"),
            (WorkspaceOperationState.Failed, "Failed"),
            (WorkspaceOperationState.ManualRecoveryRequired, "ManualRecoveryRequired")
        ]);

        // --- CompanyProvisioningState.cs (1 registry enum — DEC-P10-07 Option A) ---
        Register(registry,
        [
            (CompanyProvisioningState.Provisioning, "Provisioning"),
            (CompanyProvisioningState.Ready, "Ready")
        ]);

        return registry.ToFrozenDictionary();
    }

    private static void Register<TEnum>(
        Dictionary<Type, IEnumMap> registry,
        (TEnum Value, string SqlLiteral)[] pairs)
        where TEnum : struct, Enum
    {
        registry.Add(typeof(TEnum), new EnumMap<TEnum>(pairs));
    }
}

