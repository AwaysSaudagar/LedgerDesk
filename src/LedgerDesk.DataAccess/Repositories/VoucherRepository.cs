using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Domain.Numeric;
using LedgerDesk.Persistence.Mapping;
using LedgerDesk.Persistence.Transactions;

namespace LedgerDesk.DataAccess.Repositories;

/// <summary>
/// Aggregate Dapper-backed repository owning <c>vouchers</c>, <c>voucher_lines</c>,
/// <c>voucher_charges</c>, and <c>voucher_tax_breakups</c> (<c>DEC-P93C-01</c>, <c>DEC-P93C-04</c>,
/// <c>DEC-P93C-05</c>, <c>DEC-P93C1-PO-01..03</c>).
/// </summary>
/// <remarks>
/// Persistence-only boundary: <see cref="MarkPostedAsync"/> and <see cref="MarkReversedOrCancelledAsync"/>
/// update ONLY the <c>vouchers</c> row status and timestamps; they NEVER create General Ledger journals,
/// FIFO stock movements/lots, withholding events, or audit logs.
/// </remarks>
public sealed class VoucherRepository : IVoucherRepository
{
    private const string HeaderSelectColumns = """
        SELECT
            voucher_id                      AS VoucherId,
            financial_year_id               AS FinancialYearId,
            voucher_type                    AS VoucherType,
            voucher_number                  AS VoucherNumber,
            voucher_date                    AS VoucherDate,
            due_date                        AS DueDate,
            party_id                        AS PartyId,
            expense_category_id             AS ExpenseCategoryId,
            original_voucher_id             AS OriginalVoucherId,
            original_voucher_number         AS OriginalVoucherNumber,
            original_voucher_date           AS OriginalVoucherDate,
            party_name_snapshot             AS PartyNameSnapshot,
            party_gstin_snapshot            AS PartyGstinSnapshot,
            place_of_supply_code            AS PlaceOfSupplyCode,
            is_inter_state                  AS IsInterState,
            is_reverse_charge               AS IsReverseCharge,
            is_tax_inclusive                AS IsTaxInclusive,
            rounding_policy_json            AS RoundingPolicyJson,
            subtotal_money_scaled           AS Subtotal,
            discount_total_money_scaled     AS DiscountTotal,
            taxable_total_money_scaled      AS TaxableTotal,
            cgst_total_money_scaled         AS CgstTotal,
            sgst_total_money_scaled         AS SgstTotal,
            igst_total_money_scaled         AS IgstTotal,
            cess_total_money_scaled         AS CessTotal,
            charges_total_money_scaled      AS ChargesTotal,
            round_off_money_scaled          AS RoundOff,
            tds_rule_id                     AS TdsRuleId,
            tds_percentage_snapshot_scaled  AS TdsPercentageSnapshot,
            tds_money_scaled                AS TdsAmount,
            tcs_rule_id                     AS TcsRuleId,
            tcs_percentage_snapshot_scaled  AS TcsPercentageSnapshot,
            tcs_money_scaled                AS TcsAmount,
            grand_total_money_scaled        AS GrandTotal,
            net_party_amount_money_scaled   AS NetPartyAmount,
            cached_paid_money_scaled        AS CachedPaid,
            cached_balance_money_scaled     AS CachedBalance,
            cached_payment_status           AS CachedPaymentStatus,
            status                          AS Status,
            posted_at                       AS PostedAtUtc,
            reversed_at                     AS ReversedAtUtc,
            reversal_reason                 AS ReversalReason,
            notes                           AS Notes,
            created_at                      AS CreatedAtUtc,
            updated_at                      AS UpdatedAtUtc
        FROM vouchers
        """;

    private const string LineSelectColumns = """
        SELECT
            voucher_line_id                 AS VoucherLineId,
            voucher_id                      AS VoucherId,
            line_no                         AS LineNo,
            item_id                         AS ItemId,
            original_voucher_line_id        AS OriginalVoucherLineId,
            description_snapshot            AS DescriptionSnapshot,
            hsn_sac_snapshot                AS HsnSacSnapshot,
            unit_id                         AS UnitId,
            unit_code_snapshot              AS UnitCodeSnapshot,
            unit_conversion_scaled          AS UnitConversionScaled,
            quantity_scaled                 AS Quantity,
            free_quantity_scaled            AS FreeQuantity,
            unit_price_money_scaled         AS UnitPrice,
            mrp_money_scaled                AS Mrp,
            tax_calculation_mode            AS TaxCalculationMode,
            discount_percentage_scaled      AS DiscountPercentage,
            discount_money_scaled           AS DiscountAmount,
            taxable_money_scaled            AS TaxableAmount,
            tax_rate_id                     AS TaxRateId,
            tax_type_snapshot               AS TaxTypeSnapshot,
            gst_percentage_snapshot_scaled  AS GstPercentageSnapshot,
            cess_percentage_snapshot_scaled AS CessPercentageSnapshot,
            cgst_money_scaled               AS CgstAmount,
            sgst_money_scaled               AS SgstAmount,
            igst_money_scaled               AS IgstAmount,
            cess_money_scaled               AS CessAmount,
            additional_cess_money_scaled    AS AdditionalCessAmount,
            itc_eligibility                 AS ItcEligibility,
            line_total_money_scaled         AS LineTotal
        FROM voucher_lines
        """;

    private const string ChargeSelectColumns = """
        SELECT
            voucher_charge_id               AS VoucherChargeId,
            voucher_id                      AS VoucherId,
            charge_name                     AS ChargeName,
            sac_code_snapshot               AS SacCodeSnapshot,
            cost_treatment                  AS CostTreatment,
            taxable_money_scaled            AS TaxableAmount,
            tax_rate_id                     AS TaxRateId,
            gst_percentage_snapshot_scaled  AS GstPercentageSnapshot,
            cgst_money_scaled               AS CgstAmount,
            sgst_money_scaled               AS SgstAmount,
            igst_money_scaled               AS IgstAmount,
            cess_money_scaled               AS CessAmount,
            itc_eligibility                 AS ItcEligibility,
            total_money_scaled              AS TotalAmount
        FROM voucher_charges
        """;

    private const string TaxBreakupSelectColumns = """
        SELECT
            tax_breakup_id                  AS TaxBreakupId,
            voucher_id                      AS VoucherId,
            tax_type                        AS TaxType,
            gst_percentage_scaled           AS GstPercentage,
            cess_percentage_scaled          AS CessPercentage,
            supply_classification           AS SupplyClassification,
            itc_eligibility                 AS ItcEligibility,
            taxable_money_scaled            AS TaxableAmount,
            cgst_money_scaled               AS CgstAmount,
            sgst_money_scaled               AS SgstAmount,
            igst_money_scaled               AS IgstAmount,
            cess_money_scaled               AS CessAmount
        FROM voucher_tax_breakups
        """;

    private const string SelectHeaderByIdSql = HeaderSelectColumns + "\nWHERE voucher_id = @VoucherId;";

    private const string SelectHeaderByNumberSql = HeaderSelectColumns + "\n" + """
        WHERE financial_year_id = @FinancialYearId
          AND voucher_type = @VoucherType
          AND voucher_number = @VoucherNumber;
        """;

    private const string SelectHeadersByFinancialYearSql = HeaderSelectColumns + "\n" + """
        WHERE financial_year_id = @FinancialYearId
          AND (@VoucherType IS NULL OR voucher_type = @VoucherType)
          AND (@Status IS NULL OR status = @Status)
        ORDER BY voucher_date ASC, voucher_id ASC;
        """;

    private const string SelectOpenByPartySql = HeaderSelectColumns + "\n" + """
        WHERE party_id = @PartyId
          AND status = 'Posted'
          AND cached_payment_status IN ('Unpaid', 'Partial')
          AND cached_balance_money_scaled > 0
        ORDER BY voucher_date ASC, voucher_id ASC;
        """;

    private const string SelectLinesByVoucherSql = LineSelectColumns + "\n" + """
        WHERE voucher_id = @VoucherId
        ORDER BY line_no ASC;
        """;

    private const string SelectChargesByVoucherSql = ChargeSelectColumns + "\n" + """
        WHERE voucher_id = @VoucherId
        ORDER BY voucher_charge_id ASC;
        """;

    private const string SelectTaxBreakupsByVoucherSql = TaxBreakupSelectColumns + "\n" + """
        WHERE voucher_id = @VoucherId
        ORDER BY tax_breakup_id ASC;
        """;

    private const string SelectStatusSql = """
        SELECT status
        FROM vouchers
        WHERE voucher_id = @VoucherId;
        """;

    private const string InsertHeaderSql = """
        INSERT INTO vouchers (
            financial_year_id,
            voucher_type,
            voucher_number,
            voucher_date,
            due_date,
            party_id,
            expense_category_id,
            original_voucher_id,
            original_voucher_number,
            original_voucher_date,
            party_name_snapshot,
            party_gstin_snapshot,
            place_of_supply_code,
            is_inter_state,
            is_reverse_charge,
            is_tax_inclusive,
            rounding_policy_json,
            subtotal_money_scaled,
            discount_total_money_scaled,
            taxable_total_money_scaled,
            cgst_total_money_scaled,
            sgst_total_money_scaled,
            igst_total_money_scaled,
            cess_total_money_scaled,
            charges_total_money_scaled,
            round_off_money_scaled,
            tds_rule_id,
            tds_percentage_snapshot_scaled,
            tds_money_scaled,
            tcs_rule_id,
            tcs_percentage_snapshot_scaled,
            tcs_money_scaled,
            grand_total_money_scaled,
            net_party_amount_money_scaled,
            cached_paid_money_scaled,
            cached_balance_money_scaled,
            cached_payment_status,
            status,
            posted_at,
            reversed_at,
            reversal_reason,
            notes,
            created_at,
            updated_at
        )
        VALUES (
            @FinancialYearId,
            @VoucherType,
            @VoucherNumber,
            @VoucherDate,
            @DueDate,
            @PartyId,
            @ExpenseCategoryId,
            @OriginalVoucherId,
            @OriginalVoucherNumber,
            @OriginalVoucherDate,
            @PartyNameSnapshot,
            @PartyGstinSnapshot,
            @PlaceOfSupplyCode,
            @IsInterState,
            @IsReverseCharge,
            @IsTaxInclusive,
            @RoundingPolicyJson,
            @Subtotal,
            @DiscountTotal,
            @TaxableTotal,
            @CgstTotal,
            @SgstTotal,
            @IgstTotal,
            @CessTotal,
            @ChargesTotal,
            @RoundOff,
            @TdsRuleId,
            @TdsPercentageSnapshot,
            @TdsAmount,
            @TcsRuleId,
            @TcsPercentageSnapshot,
            @TcsAmount,
            @GrandTotal,
            @NetPartyAmount,
            @CachedPaid,
            @CachedBalance,
            @CachedPaymentStatus,
            @Status,
            @PostedAtUtc,
            @ReversedAtUtc,
            @ReversalReason,
            @Notes,
            @CreatedAtUtc,
            @UpdatedAtUtc
        );
        SELECT last_insert_rowid();
        """;

    // Preserves created_at and posted_at.
    private const string UpdateDraftHeaderSql = """
        UPDATE vouchers
        SET
            financial_year_id               = @FinancialYearId,
            voucher_type                    = @VoucherType,
            voucher_number                  = @VoucherNumber,
            voucher_date                    = @VoucherDate,
            due_date                        = @DueDate,
            party_id                        = @PartyId,
            expense_category_id             = @ExpenseCategoryId,
            original_voucher_id             = @OriginalVoucherId,
            original_voucher_number         = @OriginalVoucherNumber,
            original_voucher_date           = @OriginalVoucherDate,
            party_name_snapshot             = @PartyNameSnapshot,
            party_gstin_snapshot            = @PartyGstinSnapshot,
            place_of_supply_code            = @PlaceOfSupplyCode,
            is_inter_state                  = @IsInterState,
            is_reverse_charge               = @IsReverseCharge,
            is_tax_inclusive                = @IsTaxInclusive,
            rounding_policy_json            = @RoundingPolicyJson,
            subtotal_money_scaled           = @Subtotal,
            discount_total_money_scaled     = @DiscountTotal,
            taxable_total_money_scaled      = @TaxableTotal,
            cgst_total_money_scaled         = @CgstTotal,
            sgst_total_money_scaled         = @SgstTotal,
            igst_total_money_scaled         = @IgstTotal,
            cess_total_money_scaled         = @CessTotal,
            charges_total_money_scaled      = @ChargesTotal,
            round_off_money_scaled          = @RoundOff,
            tds_rule_id                     = @TdsRuleId,
            tds_percentage_snapshot_scaled  = @TdsPercentageSnapshot,
            tds_money_scaled                = @TdsAmount,
            tcs_rule_id                     = @TcsRuleId,
            tcs_percentage_snapshot_scaled  = @TcsPercentageSnapshot,
            tcs_money_scaled                = @TcsAmount,
            grand_total_money_scaled        = @GrandTotal,
            net_party_amount_money_scaled   = @NetPartyAmount,
            cached_paid_money_scaled        = @CachedPaid,
            cached_balance_money_scaled     = @CachedBalance,
            cached_payment_status           = @CachedPaymentStatus,
            status                          = @Status,
            notes                           = @Notes,
            updated_at                      = @UpdatedAtUtc
        WHERE voucher_id = @VoucherId;
        """;

    private const string DeleteLinesByVoucherSql = """
        DELETE FROM voucher_lines
        WHERE voucher_id = @VoucherId;
        """;

    private const string InsertLineSql = """
        INSERT INTO voucher_lines (
            voucher_id,
            line_no,
            item_id,
            original_voucher_line_id,
            description_snapshot,
            hsn_sac_snapshot,
            unit_id,
            unit_code_snapshot,
            unit_conversion_scaled,
            quantity_scaled,
            free_quantity_scaled,
            unit_price_money_scaled,
            mrp_money_scaled,
            tax_calculation_mode,
            discount_percentage_scaled,
            discount_money_scaled,
            taxable_money_scaled,
            tax_rate_id,
            tax_type_snapshot,
            gst_percentage_snapshot_scaled,
            cess_percentage_snapshot_scaled,
            cgst_money_scaled,
            sgst_money_scaled,
            igst_money_scaled,
            cess_money_scaled,
            additional_cess_money_scaled,
            itc_eligibility,
            line_total_money_scaled
        )
        VALUES (
            @VoucherId,
            @LineNo,
            @ItemId,
            @OriginalVoucherLineId,
            @DescriptionSnapshot,
            @HsnSacSnapshot,
            @UnitId,
            @UnitCodeSnapshot,
            @UnitConversionScaled,
            @Quantity,
            @FreeQuantity,
            @UnitPrice,
            @Mrp,
            @TaxCalculationMode,
            @DiscountPercentage,
            @DiscountAmount,
            @TaxableAmount,
            @TaxRateId,
            @TaxTypeSnapshot,
            @GstPercentageSnapshot,
            @CessPercentageSnapshot,
            @CgstAmount,
            @SgstAmount,
            @IgstAmount,
            @CessAmount,
            @AdditionalCessAmount,
            @ItcEligibility,
            @LineTotal
        );
        """;

    private const string DeleteChargesByVoucherSql = """
        DELETE FROM voucher_charges
        WHERE voucher_id = @VoucherId;
        """;

    private const string InsertChargeSql = """
        INSERT INTO voucher_charges (
            voucher_id,
            charge_name,
            sac_code_snapshot,
            cost_treatment,
            taxable_money_scaled,
            tax_rate_id,
            gst_percentage_snapshot_scaled,
            cgst_money_scaled,
            sgst_money_scaled,
            igst_money_scaled,
            cess_money_scaled,
            itc_eligibility,
            total_money_scaled
        )
        VALUES (
            @VoucherId,
            @ChargeName,
            @SacCodeSnapshot,
            @CostTreatment,
            @TaxableAmount,
            @TaxRateId,
            @GstPercentageSnapshot,
            @CgstAmount,
            @SgstAmount,
            @IgstAmount,
            @CessAmount,
            @ItcEligibility,
            @TotalAmount
        );
        """;

    private const string DeleteTaxBreakupsByVoucherSql = """
        DELETE FROM voucher_tax_breakups
        WHERE voucher_id = @VoucherId;
        """;

    private const string InsertTaxBreakupSql = """
        INSERT INTO voucher_tax_breakups (
            voucher_id,
            tax_type,
            gst_percentage_scaled,
            cess_percentage_scaled,
            supply_classification,
            itc_eligibility,
            taxable_money_scaled,
            cgst_money_scaled,
            sgst_money_scaled,
            igst_money_scaled,
            cess_money_scaled
        )
        VALUES (
            @VoucherId,
            @TaxType,
            @GstPercentage,
            @CessPercentage,
            @SupplyClassification,
            @ItcEligibility,
            @TaxableAmount,
            @CgstAmount,
            @SgstAmount,
            @IgstAmount,
            @CessAmount
        );
        """;

    private const string DeleteDraftSql = """
        DELETE FROM vouchers
        WHERE voucher_id = @VoucherId;
        """;

    private const string MarkPostedSql = """
        UPDATE vouchers
        SET
            status      = 'Posted',
            posted_at   = @PostedAtUtc,
            updated_at  = @UpdatedAtUtc
        WHERE voucher_id = @VoucherId;
        """;

    private const string UpdateSettlementCachesSql = """
        UPDATE vouchers
        SET
            cached_paid_money_scaled    = @CachedPaid,
            cached_balance_money_scaled = @CachedBalance,
            cached_payment_status       = @CachedPaymentStatus,
            updated_at                  = @UpdatedAtUtc
        WHERE voucher_id = @VoucherId;
        """;

    // Narrow transition update: preserves posted_at.
    private const string MarkReversedOrCancelledSql = """
        UPDATE vouchers
        SET
            status          = @TargetStatus,
            reversed_at     = @ReversedAtUtc,
            reversal_reason = @ReversalReason,
            updated_at      = @UpdatedAtUtc
        WHERE voucher_id = @VoucherId;
        """;

    private readonly SqliteUnitOfWorkFactory _unitOfWorkFactory;

    public VoucherRepository(SqliteUnitOfWorkFactory unitOfWorkFactory)
    {
        _unitOfWorkFactory = Guard.NotNull(unitOfWorkFactory);
        DapperRepositoryHelper.EnsureTypeHandlersRegistered();
    }

    public Task<long> CreateDraftAsync(
        IUnitOfWork unitOfWork,
        VoucherHeaderRecord header,
        CancellationToken cancellationToken = default)
    {
        ValidateHeader(header);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Voucher.CreateDraft",
            requireActiveTransaction: true,
            (ctx, ct) => DapperRepositoryHelper.ExecuteScalarAsync<long>(
                ctx.Connection,
                ctx.Transaction,
                InsertHeaderSql,
                header,
                ct),
            cancellationToken);
    }

    public Task<bool> UpdateDraftHeaderAsync(
        IUnitOfWork unitOfWork,
        VoucherHeaderRecord header,
        CancellationToken cancellationToken = default)
    {
        ValidateHeader(header);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Voucher.UpdateDraftHeader",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (header.VoucherId <= 0L)
                {
                    return false;
                }

                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    UpdateDraftHeaderSql,
                    header,
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<bool> ReplaceDraftLinesAsync(
        IUnitOfWork unitOfWork,
        long voucherId,
        IReadOnlyList<VoucherLineRecord> lines,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(lines);
        for (int i = 0; i < lines.Count; i++)
        {
            VoucherLineRecord line = Guard.NotNull(lines[i]);
            ValidateLine(line, voucherId);
        }

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Voucher.ReplaceDraftLines",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (voucherId <= 0L)
                {
                    return false;
                }

                DocumentStatus? currentStatus = await ReadStatusAsync(ctx, voucherId, ct).ConfigureAwait(false);
                if (!currentStatus.HasValue)
                {
                    return false;
                }

                // DEC-P93C1-PO-03: Reject empty replacement list on Posted, Reversed, or Cancelled parents.
                if (lines.Count == 0 && IsImmutableStatus(currentStatus.Value))
                {
                    throw new InvalidOperationException(
                        $"Cannot replace voucher lines with an empty list when voucher status is '{currentStatus.Value}' (DEC-P93C1-PO-03).");
                }

                await ExecuteInSavepointAsync(
                    ctx,
                    "sp_voucher_replace_lines",
                    async innerCt =>
                    {
                        await DapperRepositoryHelper.ExecuteNonQueryAsync(
                            ctx.Connection,
                            ctx.Transaction,
                            DeleteLinesByVoucherSql,
                            new { VoucherId = voucherId },
                            innerCt).ConfigureAwait(false);

                        foreach (VoucherLineRecord line in lines)
                        {
                            VoucherLineRecord boundLine = line.VoucherId == voucherId
                                ? line
                                : line with { VoucherId = voucherId };

                            await DapperRepositoryHelper.ExecuteNonQueryAsync(
                                ctx.Connection,
                                ctx.Transaction,
                                InsertLineSql,
                                boundLine,
                                innerCt).ConfigureAwait(false);
                        }
                    },
                    ct).ConfigureAwait(false);

                return true;
            },
            cancellationToken);
    }

    public Task<bool> ReplaceDraftChargesAsync(
        IUnitOfWork unitOfWork,
        long voucherId,
        IReadOnlyList<VoucherChargeRecord> charges,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(charges);
        for (int i = 0; i < charges.Count; i++)
        {
            VoucherChargeRecord charge = Guard.NotNull(charges[i]);
            ValidateCharge(charge, voucherId);
        }

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Voucher.ReplaceDraftCharges",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (voucherId <= 0L)
                {
                    return false;
                }

                DocumentStatus? currentStatus = await ReadStatusAsync(ctx, voucherId, ct).ConfigureAwait(false);
                if (!currentStatus.HasValue)
                {
                    return false;
                }

                // DEC-P93C1-PO-03: Reject empty replacement list on Posted, Reversed, or Cancelled parents.
                if (charges.Count == 0 && IsImmutableStatus(currentStatus.Value))
                {
                    throw new InvalidOperationException(
                        $"Cannot replace voucher charges with an empty list when voucher status is '{currentStatus.Value}' (DEC-P93C1-PO-03).");
                }

                await ExecuteInSavepointAsync(
                    ctx,
                    "sp_voucher_replace_charges",
                    async innerCt =>
                    {
                        await DapperRepositoryHelper.ExecuteNonQueryAsync(
                            ctx.Connection,
                            ctx.Transaction,
                            DeleteChargesByVoucherSql,
                            new { VoucherId = voucherId },
                            innerCt).ConfigureAwait(false);

                        foreach (VoucherChargeRecord charge in charges)
                        {
                            VoucherChargeRecord boundCharge = charge.VoucherId == voucherId
                                ? charge
                                : charge with { VoucherId = voucherId };

                            await DapperRepositoryHelper.ExecuteNonQueryAsync(
                                ctx.Connection,
                                ctx.Transaction,
                                InsertChargeSql,
                                boundCharge,
                                innerCt).ConfigureAwait(false);
                        }
                    },
                    ct).ConfigureAwait(false);

                return true;
            },
            cancellationToken);
    }

    public Task<bool> ReplaceDraftTaxBreakupsAsync(
        IUnitOfWork unitOfWork,
        long voucherId,
        IReadOnlyList<VoucherTaxBreakupRecord> taxBreakups,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(taxBreakups);
        for (int i = 0; i < taxBreakups.Count; i++)
        {
            VoucherTaxBreakupRecord breakup = Guard.NotNull(taxBreakups[i]);
            ValidateTaxBreakup(breakup, voucherId);
        }

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Voucher.ReplaceDraftTaxBreakups",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (voucherId <= 0L)
                {
                    return false;
                }

                DocumentStatus? currentStatus = await ReadStatusAsync(ctx, voucherId, ct).ConfigureAwait(false);
                if (!currentStatus.HasValue)
                {
                    return false;
                }

                // DEC-P93C1-PO-03: Reject empty replacement list on Posted, Reversed, or Cancelled parents.
                if (taxBreakups.Count == 0 && IsImmutableStatus(currentStatus.Value))
                {
                    throw new InvalidOperationException(
                        $"Cannot replace voucher tax breakups with an empty list when voucher status is '{currentStatus.Value}' (DEC-P93C1-PO-03).");
                }

                await ExecuteInSavepointAsync(
                    ctx,
                    "sp_voucher_replace_tax_breakups",
                    async innerCt =>
                    {
                        await DapperRepositoryHelper.ExecuteNonQueryAsync(
                            ctx.Connection,
                            ctx.Transaction,
                            DeleteTaxBreakupsByVoucherSql,
                            new { VoucherId = voucherId },
                            innerCt).ConfigureAwait(false);

                        foreach (VoucherTaxBreakupRecord breakup in taxBreakups)
                        {
                            VoucherTaxBreakupRecord boundBreakup = breakup.VoucherId == voucherId
                                ? breakup
                                : breakup with { VoucherId = voucherId };

                            await DapperRepositoryHelper.ExecuteNonQueryAsync(
                                ctx.Connection,
                                ctx.Transaction,
                                InsertTaxBreakupSql,
                                boundBreakup,
                                innerCt).ConfigureAwait(false);
                        }
                    },
                    ct).ConfigureAwait(false);

                return true;
            },
            cancellationToken);
    }

    public Task<bool> DeleteDraftAsync(
        IUnitOfWork unitOfWork,
        long voucherId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Voucher.DeleteDraft",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (voucherId <= 0L)
                {
                    return false;
                }

                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    DeleteDraftSql,
                    new { VoucherId = voucherId },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<bool> MarkPostedAsync(
        IUnitOfWork unitOfWork,
        long voucherId,
        DateTimeOffset postedAtUtc,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Voucher.MarkPosted",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (voucherId <= 0L)
                {
                    return false;
                }

                DocumentStatus? currentStatus = await ReadStatusAsync(ctx, voucherId, ct).ConfigureAwait(false);
                if (!currentStatus.HasValue)
                {
                    return false;
                }

                // DEC-P93C1-PO-01: Calling MarkPostedAsync on an already-Posted document must throw.
                if (currentStatus.Value == DocumentStatus.Posted)
                {
                    throw new InvalidOperationException(
                        "Voucher is already Posted and cannot be posted again (DEC-P93C1-PO-01).");
                }

                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    MarkPostedSql,
                    new
                    {
                        VoucherId = voucherId,
                        PostedAtUtc = postedAtUtc,
                        UpdatedAtUtc = updatedAtUtc
                    },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<bool> UpdateSettlementCachesAsync(
        IUnitOfWork unitOfWork,
        long voucherId,
        Money cachedPaid,
        Money cachedBalance,
        PaymentSettlementStatus cachedPaymentStatus,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        _ = SqlEnumCodec.ToSql(cachedPaymentStatus);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Voucher.UpdateSettlementCaches",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (voucherId <= 0L)
                {
                    return false;
                }

                DocumentStatus? currentStatus = await ReadStatusAsync(ctx, voucherId, ct).ConfigureAwait(false);
                if (!currentStatus.HasValue)
                {
                    return false;
                }

                // DEC-P93C1-PO-02 / DEC-M225-03: Reject Draft and Validated vouchers with InvalidOperationException;
                // allow Posted (subject to SQLite constraints) and let Reversed/Cancelled hit DOC_IMMUTABLE triggers.
                if (currentStatus.Value is DocumentStatus.Draft or DocumentStatus.Validated)
                {
                    throw new InvalidOperationException(
                        $"Settlement caches cannot be updated while voucher status is '{currentStatus.Value}' (DEC-P93C1-PO-02).");
                }

                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    UpdateSettlementCachesSql,
                    new
                    {
                        VoucherId = voucherId,
                        CachedPaid = cachedPaid,
                        CachedBalance = cachedBalance,
                        CachedPaymentStatus = cachedPaymentStatus,
                        UpdatedAtUtc = updatedAtUtc
                    },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<bool> MarkReversedOrCancelledAsync(
        IUnitOfWork unitOfWork,
        long voucherId,
        DocumentStatus targetStatus,
        DateTimeOffset? reversedAtUtc,
        string? reversalReason,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        if (targetStatus is not (DocumentStatus.Reversed or DocumentStatus.Cancelled))
        {
            throw new ArgumentOutOfRangeException(
                nameof(targetStatus),
                targetStatus,
                "Target status must be Reversed or Cancelled.");
        }

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Voucher.MarkReversedOrCancelled",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (voucherId <= 0L)
                {
                    return false;
                }

                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    MarkReversedOrCancelledSql,
                    new
                    {
                        VoucherId = voucherId,
                        TargetStatus = targetStatus,
                        ReversedAtUtc = reversedAtUtc,
                        ReversalReason = reversalReason,
                        UpdatedAtUtc = updatedAtUtc
                    },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<VoucherHeaderRecord?> GetByIdAsync(
        string companyId,
        long voucherId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "Voucher.GetById",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<VoucherHeaderRecord>(
                conn,
                transaction: null,
                SelectHeaderByIdSql,
                new { VoucherId = voucherId },
                ct),
            cancellationToken);
    }

    public Task<VoucherHeaderRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long voucherId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Voucher.GetById",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<VoucherHeaderRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectHeaderByIdSql,
                new { VoucherId = voucherId },
                ct),
            cancellationToken);
    }

    public Task<VoucherAggregateRecord?> GetAggregateByIdAsync(
        string companyId,
        long voucherId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "Voucher.GetAggregateById",
            async (conn, ct) =>
            {
                VoucherHeaderRecord? header = await DapperRepositoryHelper.QuerySingleOrDefaultAsync<VoucherHeaderRecord>(
                    conn,
                    transaction: null,
                    SelectHeaderByIdSql,
                    new { VoucherId = voucherId },
                    ct).ConfigureAwait(false);

                if (header is null)
                {
                    return null;
                }

                IReadOnlyList<VoucherLineRecord> lines = await DapperRepositoryHelper.QueryListAsync<VoucherLineRecord>(
                    conn,
                    transaction: null,
                    SelectLinesByVoucherSql,
                    new { VoucherId = voucherId },
                    ct).ConfigureAwait(false);

                IReadOnlyList<VoucherChargeRecord> charges = await DapperRepositoryHelper.QueryListAsync<VoucherChargeRecord>(
                    conn,
                    transaction: null,
                    SelectChargesByVoucherSql,
                    new { VoucherId = voucherId },
                    ct).ConfigureAwait(false);

                IReadOnlyList<VoucherTaxBreakupRecord> taxBreakups = await DapperRepositoryHelper.QueryListAsync<VoucherTaxBreakupRecord>(
                    conn,
                    transaction: null,
                    SelectTaxBreakupsByVoucherSql,
                    new { VoucherId = voucherId },
                    ct).ConfigureAwait(false);

                return new VoucherAggregateRecord(header, lines, charges, taxBreakups);
            },
            cancellationToken);
    }

    public Task<VoucherAggregateRecord?> GetAggregateByIdAsync(
        IUnitOfWork unitOfWork,
        long voucherId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Voucher.GetAggregateById",
            requireActiveTransaction: false,
            async (ctx, ct) =>
            {
                VoucherHeaderRecord? header = await DapperRepositoryHelper.QuerySingleOrDefaultAsync<VoucherHeaderRecord>(
                    ctx.Connection,
                    ctx.Transaction,
                    SelectHeaderByIdSql,
                    new { VoucherId = voucherId },
                    ct).ConfigureAwait(false);

                if (header is null)
                {
                    return null;
                }

                IReadOnlyList<VoucherLineRecord> lines = await DapperRepositoryHelper.QueryListAsync<VoucherLineRecord>(
                    ctx.Connection,
                    ctx.Transaction,
                    SelectLinesByVoucherSql,
                    new { VoucherId = voucherId },
                    ct).ConfigureAwait(false);

                IReadOnlyList<VoucherChargeRecord> charges = await DapperRepositoryHelper.QueryListAsync<VoucherChargeRecord>(
                    ctx.Connection,
                    ctx.Transaction,
                    SelectChargesByVoucherSql,
                    new { VoucherId = voucherId },
                    ct).ConfigureAwait(false);

                IReadOnlyList<VoucherTaxBreakupRecord> taxBreakups = await DapperRepositoryHelper.QueryListAsync<VoucherTaxBreakupRecord>(
                    ctx.Connection,
                    ctx.Transaction,
                    SelectTaxBreakupsByVoucherSql,
                    new { VoucherId = voucherId },
                    ct).ConfigureAwait(false);

                return new VoucherAggregateRecord(header, lines, charges, taxBreakups);
            },
            cancellationToken);
    }

    public Task<VoucherHeaderRecord?> GetByNumberAsync(
        string companyId,
        long financialYearId,
        VoucherType voucherType,
        string voucherNumber,
        CancellationToken cancellationToken = default)
    {
        _ = SqlEnumCodec.ToSql(voucherType);
        Guard.NotNullOrWhiteSpace(voucherNumber);

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "Voucher.GetByNumber",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<VoucherHeaderRecord>(
                conn,
                transaction: null,
                SelectHeaderByNumberSql,
                new
                {
                    FinancialYearId = financialYearId,
                    VoucherType = voucherType,
                    VoucherNumber = voucherNumber
                },
                ct),
            cancellationToken);
    }

    public Task<VoucherHeaderRecord?> GetByNumberAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        VoucherType voucherType,
        string voucherNumber,
        CancellationToken cancellationToken = default)
    {
        _ = SqlEnumCodec.ToSql(voucherType);
        Guard.NotNullOrWhiteSpace(voucherNumber);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Voucher.GetByNumber",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<VoucherHeaderRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectHeaderByNumberSql,
                new
                {
                    FinancialYearId = financialYearId,
                    VoucherType = voucherType,
                    VoucherNumber = voucherNumber
                },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<VoucherHeaderRecord>> ListByFinancialYearAsync(
        string companyId,
        long financialYearId,
        VoucherType? voucherType = null,
        DocumentStatus? status = null,
        CancellationToken cancellationToken = default)
    {
        string? voucherTypeSql = voucherType.HasValue ? SqlEnumCodec.ToSql(voucherType.Value) : null;
        string? statusSql = status.HasValue ? SqlEnumCodec.ToSql(status.Value) : null;

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "Voucher.ListByFinancialYear",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<VoucherHeaderRecord>(
                conn,
                transaction: null,
                SelectHeadersByFinancialYearSql,
                new
                {
                    FinancialYearId = financialYearId,
                    VoucherType = voucherTypeSql,
                    Status = statusSql
                },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<VoucherHeaderRecord>> ListByFinancialYearAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        VoucherType? voucherType = null,
        DocumentStatus? status = null,
        CancellationToken cancellationToken = default)
    {
        string? voucherTypeSql = voucherType.HasValue ? SqlEnumCodec.ToSql(voucherType.Value) : null;
        string? statusSql = status.HasValue ? SqlEnumCodec.ToSql(status.Value) : null;

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Voucher.ListByFinancialYear",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<VoucherHeaderRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectHeadersByFinancialYearSql,
                new
                {
                    FinancialYearId = financialYearId,
                    VoucherType = voucherTypeSql,
                    Status = statusSql
                },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<VoucherHeaderRecord>> ListOpenByPartyAsync(
        string companyId,
        long partyId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "Voucher.ListOpenByParty",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<VoucherHeaderRecord>(
                conn,
                transaction: null,
                SelectOpenByPartySql,
                new { PartyId = partyId },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<VoucherHeaderRecord>> ListOpenByPartyAsync(
        IUnitOfWork unitOfWork,
        long partyId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Voucher.ListOpenByParty",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<VoucherHeaderRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectOpenByPartySql,
                new { PartyId = partyId },
                ct),
            cancellationToken);
    }

    private static async Task<DocumentStatus?> ReadStatusAsync(
        ISqliteTransactionContext ctx,
        long voucherId,
        CancellationToken cancellationToken)
    {
        string? statusSql = await DapperRepositoryHelper.ExecuteScalarAsync<string?>(
            ctx.Connection,
            ctx.Transaction,
            SelectStatusSql,
            new { VoucherId = voucherId },
            cancellationToken).ConfigureAwait(false);

        return statusSql is null ? null : SqlEnumCodec.FromSql<DocumentStatus>(statusSql);
    }

    private static bool IsImmutableStatus(DocumentStatus status)
    {
        return status is DocumentStatus.Posted or DocumentStatus.Reversed or DocumentStatus.Cancelled;
    }

    private static async Task ExecuteInSavepointAsync(
        ISqliteTransactionContext ctx,
        string savepointName,
        Func<CancellationToken, Task> work,
        CancellationToken cancellationToken)
    {
        await DapperRepositoryHelper.ExecuteNonQueryAsync(
            ctx.Connection,
            ctx.Transaction,
            $"SAVEPOINT {savepointName};",
            parameters: null,
            cancellationToken).ConfigureAwait(false);

        try
        {
            await work(cancellationToken).ConfigureAwait(false);

            await DapperRepositoryHelper.ExecuteNonQueryAsync(
                ctx.Connection,
                ctx.Transaction,
                $"RELEASE SAVEPOINT {savepointName};",
                parameters: null,
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            try
            {
                await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    $"ROLLBACK TO SAVEPOINT {savepointName}; RELEASE SAVEPOINT {savepointName};",
                    parameters: null,
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Preserve original failure if savepoint cleanup fails.
            }

            throw;
        }
    }

    private static void ValidateHeader(VoucherHeaderRecord header)
    {
        Guard.NotNull(header);
        Guard.NotNullOrWhiteSpace(header.VoucherNumber);
        Guard.NotNull(header.PartyNameSnapshot);
        Guard.NotNull(header.PlaceOfSupplyCode);
        Guard.NotNull(header.RoundingPolicyJson);
        Guard.NotNull(header.Notes);
        _ = SqlEnumCodec.ToSql(header.VoucherType);
        _ = SqlEnumCodec.ToSql(header.CachedPaymentStatus);
        _ = SqlEnumCodec.ToSql(header.Status);
    }

    private static void ValidateLine(VoucherLineRecord line, long expectedVoucherId)
    {
        if (line.VoucherId != 0L && line.VoucherId != expectedVoucherId)
        {
            throw new ArgumentException(
                $"Voucher line belongs to voucher {line.VoucherId}, which does not match target voucher {expectedVoucherId}.",
                nameof(line));
        }

        Guard.NotNull(line.DescriptionSnapshot);
        Guard.NotNull(line.UnitCodeSnapshot);
        _ = SqlEnumCodec.ToSql(line.TaxCalculationMode);
        _ = SqlEnumCodec.ToSql(line.TaxTypeSnapshot);
        _ = SqlEnumCodec.ToSql(line.ItcEligibility);
    }

    private static void ValidateCharge(VoucherChargeRecord charge, long expectedVoucherId)
    {
        if (charge.VoucherId != 0L && charge.VoucherId != expectedVoucherId)
        {
            throw new ArgumentException(
                $"Voucher charge belongs to voucher {charge.VoucherId}, which does not match target voucher {expectedVoucherId}.",
                nameof(charge));
        }

        Guard.NotNull(charge.ChargeName);
        _ = SqlEnumCodec.ToSql(charge.CostTreatment);
        _ = SqlEnumCodec.ToSql(charge.ItcEligibility);
    }

    private static void ValidateTaxBreakup(VoucherTaxBreakupRecord breakup, long expectedVoucherId)
    {
        if (breakup.VoucherId != 0L && breakup.VoucherId != expectedVoucherId)
        {
            throw new ArgumentException(
                $"Voucher tax breakup belongs to voucher {breakup.VoucherId}, which does not match target voucher {expectedVoucherId}.",
                nameof(breakup));
        }

        _ = SqlEnumCodec.ToSql(breakup.TaxType);
        _ = SqlEnumCodec.ToSql(breakup.SupplyClassification);
        _ = SqlEnumCodec.ToSql(breakup.ItcEligibility);
    }
}

