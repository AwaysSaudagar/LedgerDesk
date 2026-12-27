using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Application.Abstractions.Repositories;

/// <summary>
/// Immutable 45-column persistence record for an operational voucher header in <c>vouchers</c>
/// (<c>DEC-P93C-01</c>, <c>DEC-P93C-05</c>).
/// </summary>
public sealed record VoucherHeaderRecord
{
    public long VoucherId { get; init; }

    public long FinancialYearId { get; init; }

    public required VoucherType VoucherType { get; init; }

    public required string VoucherNumber { get; init; }

    public required DateOnly VoucherDate { get; init; }

    public DateOnly? DueDate { get; init; }

    public long? PartyId { get; init; }

    public long? ExpenseCategoryId { get; init; }

    public long? OriginalVoucherId { get; init; }

    public string? OriginalVoucherNumber { get; init; }

    public DateOnly? OriginalVoucherDate { get; init; }

    public string PartyNameSnapshot { get; init; } = string.Empty;

    public string? PartyGstinSnapshot { get; init; }

    public string PlaceOfSupplyCode { get; init; } = string.Empty;

    public bool IsInterState { get; init; }

    public bool IsReverseCharge { get; init; }

    public bool IsTaxInclusive { get; init; }

    public string RoundingPolicyJson { get; init; } = "{}";

    public Money Subtotal { get; init; } = Money.Zero;

    public Money DiscountTotal { get; init; } = Money.Zero;

    public Money TaxableTotal { get; init; } = Money.Zero;

    public Money CgstTotal { get; init; } = Money.Zero;

    public Money SgstTotal { get; init; } = Money.Zero;

    public Money IgstTotal { get; init; } = Money.Zero;

    public Money CessTotal { get; init; } = Money.Zero;

    public Money ChargesTotal { get; init; } = Money.Zero;

    /// <summary>
    /// Signed invoice round-off adjustment (<c>round_off_money_scaled</c>).
    /// </summary>
    public Money RoundOff { get; init; } = Money.Zero;

    public long? TdsRuleId { get; init; }

    public PercentageRate TdsPercentageSnapshot { get; init; } = PercentageRate.Zero;

    public Money TdsAmount { get; init; } = Money.Zero;

    public long? TcsRuleId { get; init; }

    public PercentageRate TcsPercentageSnapshot { get; init; } = PercentageRate.Zero;

    public Money TcsAmount { get; init; } = Money.Zero;

    public Money GrandTotal { get; init; } = Money.Zero;

    public Money NetPartyAmount { get; init; } = Money.Zero;

    public Money CachedPaid { get; init; } = Money.Zero;

    public Money CachedBalance { get; init; } = Money.Zero;

    public PaymentSettlementStatus CachedPaymentStatus { get; init; } = PaymentSettlementStatus.Unpaid;

    public DocumentStatus Status { get; init; } = DocumentStatus.Draft;

    public DateTimeOffset? PostedAtUtc { get; init; }

    public DateTimeOffset? ReversedAtUtc { get; init; }

    public string? ReversalReason { get; init; }

    public string Notes { get; init; } = string.Empty;

    public required DateTimeOffset CreatedAtUtc { get; init; }

    public required DateTimeOffset UpdatedAtUtc { get; init; }
}

/// <summary>
/// Immutable 29-column persistence record for a line item row in <c>voucher_lines</c>.
/// <see cref="UnitConversionScaled"/> stores the dimensionless conversion factor at canonical scale
/// <c>10,000</c> (<c>1.0000 = 10,000</c>), strictly positive (<c>DEC-P93C-04</c> Option B, <c>UQ-P93C-01</c>).
/// </summary>
public sealed record VoucherLineRecord
{
    public long VoucherLineId { get; init; }

    public long VoucherId { get; init; }

    public int LineNo { get; init; }

    public long? ItemId { get; init; }

    public long? OriginalVoucherLineId { get; init; }

    public required string DescriptionSnapshot { get; init; }

    public string? HsnSacSnapshot { get; init; }

    public long? UnitId { get; init; }

    public string UnitCodeSnapshot { get; init; } = string.Empty;

    /// <summary>
    /// Dimensionless unit conversion factor at canonical scale <c>10,000</c> (<c>1.0000 = 10,000</c>),
    /// strictly greater than zero (<c>DEC-P93C-04</c> Option B).
    /// </summary>
    public long UnitConversionScaled { get; init; } = 10_000L;

    public required Quantity Quantity { get; init; }

    public Quantity FreeQuantity { get; init; } = Quantity.Zero;

    public Money UnitPrice { get; init; } = Money.Zero;

    public Money Mrp { get; init; } = Money.Zero;

    public TaxCalculationMode TaxCalculationMode { get; init; } = TaxCalculationMode.ActualTax;

    public PercentageRate DiscountPercentage { get; init; } = PercentageRate.Zero;

    public Money DiscountAmount { get; init; } = Money.Zero;

    public Money TaxableAmount { get; init; } = Money.Zero;

    public long? TaxRateId { get; init; }

    public GstTaxType TaxTypeSnapshot { get; init; } = GstTaxType.Gst;

    public PercentageRate GstPercentageSnapshot { get; init; } = PercentageRate.Zero;

    public PercentageRate CessPercentageSnapshot { get; init; } = PercentageRate.Zero;

    public Money CgstAmount { get; init; } = Money.Zero;

    public Money SgstAmount { get; init; } = Money.Zero;

    public Money IgstAmount { get; init; } = Money.Zero;

    public Money CessAmount { get; init; } = Money.Zero;

    public Money AdditionalCessAmount { get; init; } = Money.Zero;

    public ItcEligibility ItcEligibility { get; init; } = ItcEligibility.EligibleInputs;

    public Money LineTotal { get; init; } = Money.Zero;
}

/// <summary>
/// Immutable 14-column persistence record for an additional charge row in <c>voucher_charges</c>.
/// </summary>
public sealed record VoucherChargeRecord
{
    public long VoucherChargeId { get; init; }

    public long VoucherId { get; init; }

    public required string ChargeName { get; init; }

    public string? SacCodeSnapshot { get; init; }

    public ChargeCostTreatment CostTreatment { get; init; } = ChargeCostTreatment.Expense;

    public Money TaxableAmount { get; init; } = Money.Zero;

    public long? TaxRateId { get; init; }

    public PercentageRate GstPercentageSnapshot { get; init; } = PercentageRate.Zero;

    public Money CgstAmount { get; init; } = Money.Zero;

    public Money SgstAmount { get; init; } = Money.Zero;

    public Money IgstAmount { get; init; } = Money.Zero;

    public Money CessAmount { get; init; } = Money.Zero;

    public ItcEligibility ItcEligibility { get; init; } = ItcEligibility.EligibleServices;

    public Money TotalAmount { get; init; } = Money.Zero;
}

/// <summary>
/// Immutable 12-column persistence record for a GST tax summary bucket in <c>voucher_tax_breakups</c>.
/// </summary>
public sealed record VoucherTaxBreakupRecord
{
    public long TaxBreakupId { get; init; }

    public long VoucherId { get; init; }

    public required GstTaxType TaxType { get; init; }

    public PercentageRate GstPercentage { get; init; } = PercentageRate.Zero;

    public PercentageRate CessPercentage { get; init; } = PercentageRate.Zero;

    public required SupplyClassification SupplyClassification { get; init; }

    public required ItcEligibility ItcEligibility { get; init; }

    public Money TaxableAmount { get; init; } = Money.Zero;

    public Money CgstAmount { get; init; } = Money.Zero;

    public Money SgstAmount { get; init; } = Money.Zero;

    public Money IgstAmount { get; init; } = Money.Zero;

    public Money CessAmount { get; init; } = Money.Zero;
}

/// <summary>
/// Aggregate view combining a <see cref="VoucherHeaderRecord"/> with its ordered lines, charges, and tax breakups.
/// </summary>
public sealed record VoucherAggregateRecord(
    VoucherHeaderRecord Header,
    IReadOnlyList<VoucherLineRecord> Lines,
    IReadOnlyList<VoucherChargeRecord> Charges,
    IReadOnlyList<VoucherTaxBreakupRecord> TaxBreakups);

/// <summary>
/// Aggregate repository contract owning <c>vouchers</c>, <c>voucher_lines</c>, <c>voucher_charges</c>,
/// and <c>voucher_tax_breakups</c> in a company SQLite database (<c>DEC-P93C-01</c>, <c>DEC-P93C-04</c>,
/// <c>DEC-P93C-05</c>, <c>DEC-P93C1-PO-01..03</c>).
/// </summary>
/// <remarks>
/// Persistence-only boundary: <see cref="MarkPostedAsync"/> and <see cref="MarkReversedOrCancelledAsync"/>
/// execute narrow operational row-status updates ONLY and NEVER generate General Ledger journals,
/// FIFO stock movements/lots, withholding events, or audit logs.
/// </remarks>
public interface IVoucherRepository : IRepository
{
    Task<long> CreateDraftAsync(
        IUnitOfWork unitOfWork,
        VoucherHeaderRecord header,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates a <c>Draft</c> or <c>Validated</c> voucher header inside the caller's active transaction,
    /// preserving <c>created_at</c> and <c>posted_at</c>.
    /// </summary>
    Task<bool> UpdateDraftHeaderAsync(
        IUnitOfWork unitOfWork,
        VoucherHeaderRecord header,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically replaces all <c>voucher_lines</c> for <paramref name="voucherId"/> inside the caller's
    /// active transaction. Rejects empty replacement lists on <c>Posted</c>, <c>Reversed</c>, or
    /// <c>Cancelled</c> parents with <see cref="InvalidOperationException"/> (<c>DEC-P93C1-PO-03</c>).
    /// </summary>
    Task<bool> ReplaceDraftLinesAsync(
        IUnitOfWork unitOfWork,
        long voucherId,
        IReadOnlyList<VoucherLineRecord> lines,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically replaces all <c>voucher_charges</c> for <paramref name="voucherId"/> inside the caller's
    /// active transaction. Rejects empty replacement lists on <c>Posted</c>, <c>Reversed</c>, or
    /// <c>Cancelled</c> parents with <see cref="InvalidOperationException"/> (<c>DEC-P93C1-PO-03</c>).
    /// </summary>
    Task<bool> ReplaceDraftChargesAsync(
        IUnitOfWork unitOfWork,
        long voucherId,
        IReadOnlyList<VoucherChargeRecord> charges,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically replaces all <c>voucher_tax_breakups</c> for <paramref name="voucherId"/> inside the
    /// caller's active transaction. Rejects empty replacement lists on <c>Posted</c>, <c>Reversed</c>, or
    /// <c>Cancelled</c> parents with <see cref="InvalidOperationException"/> (<c>DEC-P93C1-PO-03</c>).
    /// </summary>
    Task<bool> ReplaceDraftTaxBreakupsAsync(
        IUnitOfWork unitOfWork,
        long voucherId,
        IReadOnlyList<VoucherTaxBreakupRecord> taxBreakups,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteDraftAsync(
        IUnitOfWork unitOfWork,
        long voucherId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes the narrow persistence status transition to <c>Posted</c> ONLY (zero GL, FIFO, or WHT side effects).
    /// Throws <see cref="InvalidOperationException"/> if the voucher is already <c>Posted</c> (<c>DEC-P93C1-PO-01</c>).
    /// </summary>
    Task<bool> MarkPostedAsync(
        IUnitOfWork unitOfWork,
        long voucherId,
        DateTimeOffset postedAtUtc,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates settlement cache fields (<c>cached_paid_money_scaled</c>, <c>cached_balance_money_scaled</c>,
    /// <c>cached_payment_status</c>, <c>updated_at</c>). Rejects <c>Draft</c> and <c>Validated</c> vouchers with
    /// <see cref="InvalidOperationException"/>, permits <c>Posted</c> vouchers subject to SQLite constraints,
    /// and allows <c>Reversed</c> and <c>Cancelled</c> vouchers to be rejected by SQLite <c>DOC_IMMUTABLE</c>
    /// triggers (<c>DEC-P93C1-PO-02</c>, <c>DEC-M225-03</c>).
    /// </summary>
    Task<bool> UpdateSettlementCachesAsync(
        IUnitOfWork unitOfWork,
        long voucherId,
        Money cachedPaid,
        Money cachedBalance,
        PaymentSettlementStatus cachedPaymentStatus,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes the narrow persistence status transition to <c>Reversed</c> or <c>Cancelled</c> ONLY
    /// (zero GL, FIFO, or WHT side effects), preserving <c>posted_at</c>.
    /// </summary>
    Task<bool> MarkReversedOrCancelledAsync(
        IUnitOfWork unitOfWork,
        long voucherId,
        DocumentStatus targetStatus,
        DateTimeOffset? reversedAtUtc,
        string? reversalReason,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default);

    Task<VoucherHeaderRecord?> GetByIdAsync(
        string companyId,
        long voucherId,
        CancellationToken cancellationToken = default);

    Task<VoucherHeaderRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long voucherId,
        CancellationToken cancellationToken = default);

    Task<VoucherAggregateRecord?> GetAggregateByIdAsync(
        string companyId,
        long voucherId,
        CancellationToken cancellationToken = default);

    Task<VoucherAggregateRecord?> GetAggregateByIdAsync(
        IUnitOfWork unitOfWork,
        long voucherId,
        CancellationToken cancellationToken = default);

    Task<VoucherHeaderRecord?> GetByNumberAsync(
        string companyId,
        long financialYearId,
        VoucherType voucherType,
        string voucherNumber,
        CancellationToken cancellationToken = default);

    Task<VoucherHeaderRecord?> GetByNumberAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        VoucherType voucherType,
        string voucherNumber,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<VoucherHeaderRecord>> ListByFinancialYearAsync(
        string companyId,
        long financialYearId,
        VoucherType? voucherType = null,
        DocumentStatus? status = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<VoucherHeaderRecord>> ListByFinancialYearAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        VoucherType? voucherType = null,
        DocumentStatus? status = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists open settleable vouchers for <paramref name="partyId"/> strictly where
    /// <c>status = 'Posted'</c>, <c>cached_payment_status IN ('Unpaid', 'Partial')</c>,
    /// and <c>cached_balance_money_scaled &gt; 0</c>.
    /// </summary>
    Task<IReadOnlyList<VoucherHeaderRecord>> ListOpenByPartyAsync(
        string companyId,
        long partyId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists open settleable vouchers for <paramref name="partyId"/> inside the caller's active transaction
    /// strictly where <c>status = 'Posted'</c>, <c>cached_payment_status IN ('Unpaid', 'Partial')</c>,
    /// and <c>cached_balance_money_scaled &gt; 0</c>.
    /// </summary>
    Task<IReadOnlyList<VoucherHeaderRecord>> ListOpenByPartyAsync(
        IUnitOfWork unitOfWork,
        long partyId,
        CancellationToken cancellationToken = default);
}

