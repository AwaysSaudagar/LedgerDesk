using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Mapping;
using LedgerDesk.Persistence.Transactions;

namespace LedgerDesk.DataAccess.Repositories;

/// <summary>
/// Dapper-backed repository owning <c>withholding_events</c> (all 37 columns) in a company SQLite database
/// (<c>DEC-P93C-01</c>, <c>DEC-P93C-05</c>, <c>DEC-P93C-06</c>, <c>DEC-P93C2-PO-01</c>,
/// <c>DEC-P93C2-PO-04</c>, <c>TAX-01</c>–<c>TAX-04</c>).
/// </summary>
/// <remarks>
/// Persistence-only boundary: methods mutate ONLY <c>withholding_events</c> and never create General Ledger
/// journals, stock movements, or audit logs. Intentionally exposes zero broad Draft update API.
/// </remarks>
public sealed class WithholdingEventRepository : IWithholdingEventRepository
{
    private const string SelectColumns = """
        SELECT
            withholding_event_id                 AS WithholdingEventId,
            financial_year_id                    AS FinancialYearId,
            party_id                             AS PartyId,
            tax_kind                             AS TaxKind,
            event_kind                           AS EventKind,
            source_event_kind                    AS SourceEventKind,
            voucher_id                           AS VoucherId,
            payment_id                           AS PaymentId,
            payment_allocation_id                AS PaymentAllocationId,
            recognition_idempotency_key          AS RecognitionIdempotencyKey,
            reversed_event_id                    AS ReversedEventId,
            journal_entry_id                     AS JournalEntryId,
            document_date                        AS DocumentDate,
            posting_date                         AS PostingDate,
            statutory_credit_or_debit_date       AS StatutoryCreditOrDebitDate,
            payment_or_receipt_date              AS PaymentOrReceiptDate,
            withholding_recognition_date         AS WithholdingRecognitionDate,
            deposit_due_date                     AS DepositDueDate,
            withholding_rule_id                  AS WithholdingRuleId,
            rule_code_snapshot                   AS RuleCodeSnapshot,
            statutory_regime_snapshot            AS StatutoryRegimeSnapshot,
            section_code_snapshot                AS SectionCodeSnapshot,
            table_item_ref_snapshot              AS TableItemRefSnapshot,
            trigger_event_type_snapshot          AS TriggerEventTypeSnapshot,
            pan_condition_snapshot               AS PanConditionSnapshot,
            calculation_base_snapshot            AS CalculationBaseSnapshot,
            rounding_method_snapshot             AS RoundingMethodSnapshot,
            rate_percentage_snapshot_scaled      AS RatePercentageSnapshot,
            rule_version_snapshot                AS RuleVersionSnapshot,
            gross_event_amount_money_scaled      AS GrossEventAmount,
            taxable_base_money_scaled            AS TaxableBase,
            already_withheld_base_money_scaled   AS AlreadyWithheldBase,
            net_withholding_base_money_scaled    AS NetWithholdingBase,
            withholding_tax_money_scaled         AS WithholdingTax,
            status                               AS Status,
            created_at                           AS CreatedAtUtc,
            posted_at                            AS PostedAtUtc
        FROM withholding_events
        """;

    private const string SelectByIdSql = SelectColumns + "\nWHERE withholding_event_id = @WithholdingEventId;";

    private const string SelectActiveByIdempotencyKeySql = SelectColumns + "\n" + """
        WHERE recognition_idempotency_key = @RecognitionIdempotencyKey
          AND status <> 'Reversed';
        """;

    private const string SelectByPartyAndFinancialYearSql = SelectColumns + "\n" + """
        WHERE party_id = @PartyId
          AND financial_year_id = @FinancialYearId
          AND (@TaxKind IS NULL OR tax_kind = @TaxKind)
          AND (@IncludeReversed = 1 OR status <> 'Reversed')
        ORDER BY withholding_recognition_date ASC, withholding_event_id ASC;
        """;

    private const string SelectByVoucherSql = SelectColumns + "\n" + """
        WHERE voucher_id = @VoucherId
          AND (@IncludeReversed = 1 OR status <> 'Reversed')
        ORDER BY withholding_recognition_date ASC, withholding_event_id ASC;
        """;

    private const string SelectByPaymentSql = SelectColumns + "\n" + """
        WHERE payment_id = @PaymentId
          AND (@IncludeReversed = 1 OR status <> 'Reversed')
        ORDER BY withholding_recognition_date ASC, withholding_event_id ASC;
        """;

    private const string SelectStatusSql = """
        SELECT status
        FROM withholding_events
        WHERE withholding_event_id = @WithholdingEventId;
        """;

    private const string SelectEventLinkContextSql = """
        SELECT
            financial_year_id AS FinancialYearId,
            status            AS StatusSql
        FROM withholding_events
        WHERE withholding_event_id = @WithholdingEventId;
        """;

    private const string SelectLocalJournalLinkContextSql = """
        SELECT
            financial_year_id AS FinancialYearId,
            source_type       AS SourceTypeSql,
            source_id         AS SourceId
        FROM journal_entries
        WHERE journal_entry_id = @JournalEntryId;
        """;

    private const string InsertDraftSql = """
        INSERT INTO withholding_events (
            financial_year_id,
            party_id,
            tax_kind,
            event_kind,
            source_event_kind,
            voucher_id,
            payment_id,
            payment_allocation_id,
            recognition_idempotency_key,
            reversed_event_id,
            journal_entry_id,
            document_date,
            posting_date,
            statutory_credit_or_debit_date,
            payment_or_receipt_date,
            withholding_recognition_date,
            deposit_due_date,
            withholding_rule_id,
            rule_code_snapshot,
            statutory_regime_snapshot,
            section_code_snapshot,
            table_item_ref_snapshot,
            trigger_event_type_snapshot,
            pan_condition_snapshot,
            calculation_base_snapshot,
            rounding_method_snapshot,
            rate_percentage_snapshot_scaled,
            rule_version_snapshot,
            gross_event_amount_money_scaled,
            taxable_base_money_scaled,
            already_withheld_base_money_scaled,
            net_withholding_base_money_scaled,
            withholding_tax_money_scaled,
            status,
            created_at,
            posted_at
        )
        VALUES (
            @FinancialYearId,
            @PartyId,
            @TaxKind,
            @EventKind,
            @SourceEventKind,
            @VoucherId,
            @PaymentId,
            @PaymentAllocationId,
            @RecognitionIdempotencyKey,
            @ReversedEventId,
            @JournalEntryId,
            @DocumentDate,
            @PostingDate,
            @StatutoryCreditOrDebitDate,
            @PaymentOrReceiptDate,
            @WithholdingRecognitionDate,
            @DepositDueDate,
            @WithholdingRuleId,
            @RuleCodeSnapshot,
            @StatutoryRegimeSnapshot,
            @SectionCodeSnapshot,
            @TableItemRefSnapshot,
            @TriggerEventTypeSnapshot,
            @PanConditionSnapshot,
            @CalculationBaseSnapshot,
            @RoundingMethodSnapshot,
            @RatePercentageSnapshot,
            @RuleVersionSnapshot,
            @GrossEventAmount,
            @TaxableBase,
            @AlreadyWithheldBase,
            @NetWithholdingBase,
            @WithholdingTax,
            @Status,
            @CreatedAtUtc,
            @PostedAtUtc
        );
        SELECT last_insert_rowid();
        """;

    private const string AttachJournalEntrySql = """
        UPDATE withholding_events
        SET journal_entry_id = @JournalEntryId
        WHERE withholding_event_id = @WithholdingEventId;
        """;

    private const string DeleteDraftSql = """
        DELETE FROM withholding_events
        WHERE withholding_event_id = @WithholdingEventId;
        """;

    private const string MarkPostedSql = """
        UPDATE withholding_events
        SET
            status    = 'Posted',
            posted_at = @PostedAtUtc
        WHERE withholding_event_id = @WithholdingEventId;
        """;

    private const string MarkReversedSql = """
        UPDATE withholding_events
        SET status = 'Reversed'
        WHERE withholding_event_id = @WithholdingEventId;
        """;

    private readonly SqliteUnitOfWorkFactory _unitOfWorkFactory;

    public WithholdingEventRepository(SqliteUnitOfWorkFactory unitOfWorkFactory)
    {
        _unitOfWorkFactory = Guard.NotNull(unitOfWorkFactory);
    }

    public Task<long> CreateDraftAsync(
        IUnitOfWork unitOfWork,
        WithholdingEventRecord withholdingEvent,
        CancellationToken cancellationToken = default)
    {
        ValidateEvent(withholdingEvent);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "WithholdingEvent.CreateDraft",
            requireActiveTransaction: true,
            (ctx, ct) => DapperRepositoryHelper.ExecuteScalarAsync<long>(
                ctx.Connection,
                ctx.Transaction,
                InsertDraftSql,
                withholdingEvent,
                ct),
            cancellationToken);
    }

    public Task<bool> AttachJournalEntryToDraftAsync(
        IUnitOfWork unitOfWork,
        long withholdingEventId,
        long journalEntryId,
        CancellationToken cancellationToken = default)
    {
        if (journalEntryId <= 0L)
        {
            throw new ArgumentOutOfRangeException(
                nameof(journalEntryId),
                journalEntryId,
                "JournalEntryId must be a positive identifier.");
        }

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "WithholdingEvent.AttachJournalEntryToDraft",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (withholdingEventId <= 0L)
                {
                    return false;
                }

                EventLinkContextRow? eventContext = await DapperRepositoryHelper
                    .QuerySingleOrDefaultAsync<EventLinkContextRow>(
                        ctx.Connection,
                        ctx.Transaction,
                        SelectEventLinkContextSql,
                        new { WithholdingEventId = withholdingEventId },
                        ct).ConfigureAwait(false);

                if (eventContext is null)
                {
                    return false;
                }

                WithholdingEventStatus currentStatus = SqlEnumCodec.FromSql<WithholdingEventStatus>(
                    eventContext.StatusSql);

                // DEC-P93C2-PO-04 (Rev 3 clarification): Resolve journalEntryId strictly within the current
                // company's SQLite database attached to the active IUnitOfWork. Note: a bare long ID that
                // coincidentally matches a valid local journal ID in the current company database cannot be
                // distinguished from that local ID without a separate company-identity contract.
                if (currentStatus == WithholdingEventStatus.Draft)
                {
                    JournalLinkContextRow? localJournal = await DapperRepositoryHelper
                        .QuerySingleOrDefaultAsync<JournalLinkContextRow>(
                            ctx.Connection,
                            ctx.Transaction,
                            SelectLocalJournalLinkContextSql,
                            new { JournalEntryId = journalEntryId },
                            ct).ConfigureAwait(false);

                    // If localJournal is null, fall through to the narrow UPDATE so SQLite's foreign key
                    // constraint raises PersistenceConstraintViolationException(ForeignKey) with zero partial mutation.
                    if (localJournal is not null)
                    {
                        if (localJournal.FinancialYearId != eventContext.FinancialYearId)
                        {
                            throw new InvalidOperationException(
                                "Cannot attach a journal entry from a different financial year to a Draft withholding event (DEC-P93C2-PO-04).");
                        }

                        JournalEntrySourceType sourceType = SqlEnumCodec.FromSql<JournalEntrySourceType>(
                            localJournal.SourceTypeSql);

                        if (sourceType == JournalEntrySourceType.WithholdingEvent
                            && localJournal.SourceId != withholdingEventId)
                        {
                            throw new InvalidOperationException(
                                "Cannot attach a WithholdingEvent journal entry that belongs to a different withholding event (DEC-P93C2-PO-04).");
                        }
                    }
                }

                // For Posted/Reversed events, this narrow UPDATE hits trg_wht_events_update_guard (WHT_IMMUTABLE).
                // For locked financial years on Draft events, it hits FY_LOCKED.
                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    AttachJournalEntrySql,
                    new
                    {
                        WithholdingEventId = withholdingEventId,
                        JournalEntryId = journalEntryId
                    },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<bool> DeleteDraftAsync(
        IUnitOfWork unitOfWork,
        long withholdingEventId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "WithholdingEvent.DeleteDraft",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (withholdingEventId <= 0L)
                {
                    return false;
                }

                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    DeleteDraftSql,
                    new { WithholdingEventId = withholdingEventId },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<bool> MarkPostedAsync(
        IUnitOfWork unitOfWork,
        long withholdingEventId,
        DateTimeOffset postedAtUtc,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "WithholdingEvent.MarkPosted",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (withholdingEventId <= 0L)
                {
                    return false;
                }

                WithholdingEventStatus? currentStatus = await ReadStatusAsync(
                    ctx,
                    withholdingEventId,
                    ct).ConfigureAwait(false);

                if (!currentStatus.HasValue)
                {
                    return false;
                }

                // DEC-P93C2-PO-01: Posting an already-Posted withholding event must throw.
                if (currentStatus.Value == WithholdingEventStatus.Posted)
                {
                    throw new InvalidOperationException(
                        "Withholding event is already Posted and cannot be posted again (DEC-P93C2-PO-01).");
                }

                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    MarkPostedSql,
                    new
                    {
                        WithholdingEventId = withholdingEventId,
                        PostedAtUtc = postedAtUtc
                    },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<bool> MarkReversedAsync(
        IUnitOfWork unitOfWork,
        long withholdingEventId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "WithholdingEvent.MarkReversed",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (withholdingEventId <= 0L)
                {
                    return false;
                }

                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    MarkReversedSql,
                    new { WithholdingEventId = withholdingEventId },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<WithholdingEventRecord?> GetByIdAsync(
        string companyId,
        long withholdingEventId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "WithholdingEvent.GetById",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<WithholdingEventRecord>(
                conn,
                transaction: null,
                SelectByIdSql,
                new { WithholdingEventId = withholdingEventId },
                ct),
            cancellationToken);
    }

    public Task<WithholdingEventRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long withholdingEventId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "WithholdingEvent.GetById",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<WithholdingEventRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectByIdSql,
                new { WithholdingEventId = withholdingEventId },
                ct),
            cancellationToken);
    }

    public Task<WithholdingEventRecord?> GetActiveByIdempotencyKeyAsync(
        string companyId,
        string recognitionIdempotencyKey,
        CancellationToken cancellationToken = default)
    {
        string safeKey = Guard.NotNullOrWhiteSpace(recognitionIdempotencyKey);

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "WithholdingEvent.GetActiveByIdempotencyKey",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<WithholdingEventRecord>(
                conn,
                transaction: null,
                SelectActiveByIdempotencyKeySql,
                new { RecognitionIdempotencyKey = safeKey },
                ct),
            cancellationToken);
    }

    public Task<WithholdingEventRecord?> GetActiveByIdempotencyKeyAsync(
        IUnitOfWork unitOfWork,
        string recognitionIdempotencyKey,
        CancellationToken cancellationToken = default)
    {
        string safeKey = Guard.NotNullOrWhiteSpace(recognitionIdempotencyKey);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "WithholdingEvent.GetActiveByIdempotencyKey",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<WithholdingEventRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectActiveByIdempotencyKeySql,
                new { RecognitionIdempotencyKey = safeKey },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<WithholdingEventRecord>> ListByPartyAndFinancialYearAsync(
        string companyId,
        long partyId,
        long financialYearId,
        WithholdingTaxKind? taxKind = null,
        bool includeReversed = false,
        CancellationToken cancellationToken = default)
    {
        string? taxKindSql = taxKind.HasValue ? SqlEnumCodec.ToSql(taxKind.Value) : null;

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "WithholdingEvent.ListByPartyAndFinancialYear",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<WithholdingEventRecord>(
                conn,
                transaction: null,
                SelectByPartyAndFinancialYearSql,
                new
                {
                    PartyId = partyId,
                    FinancialYearId = financialYearId,
                    TaxKind = taxKindSql,
                    IncludeReversed = includeReversed ? 1 : 0
                },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<WithholdingEventRecord>> ListByPartyAndFinancialYearAsync(
        IUnitOfWork unitOfWork,
        long partyId,
        long financialYearId,
        WithholdingTaxKind? taxKind = null,
        bool includeReversed = false,
        CancellationToken cancellationToken = default)
    {
        string? taxKindSql = taxKind.HasValue ? SqlEnumCodec.ToSql(taxKind.Value) : null;

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "WithholdingEvent.ListByPartyAndFinancialYear",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<WithholdingEventRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectByPartyAndFinancialYearSql,
                new
                {
                    PartyId = partyId,
                    FinancialYearId = financialYearId,
                    TaxKind = taxKindSql,
                    IncludeReversed = includeReversed ? 1 : 0
                },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<WithholdingEventRecord>> ListByVoucherAsync(
        string companyId,
        long voucherId,
        bool includeReversed = false,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "WithholdingEvent.ListByVoucher",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<WithholdingEventRecord>(
                conn,
                transaction: null,
                SelectByVoucherSql,
                new
                {
                    VoucherId = voucherId,
                    IncludeReversed = includeReversed ? 1 : 0
                },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<WithholdingEventRecord>> ListByVoucherAsync(
        IUnitOfWork unitOfWork,
        long voucherId,
        bool includeReversed = false,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "WithholdingEvent.ListByVoucher",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<WithholdingEventRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectByVoucherSql,
                new
                {
                    VoucherId = voucherId,
                    IncludeReversed = includeReversed ? 1 : 0
                },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<WithholdingEventRecord>> ListByPaymentAsync(
        string companyId,
        long paymentId,
        bool includeReversed = false,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "WithholdingEvent.ListByPayment",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<WithholdingEventRecord>(
                conn,
                transaction: null,
                SelectByPaymentSql,
                new
                {
                    PaymentId = paymentId,
                    IncludeReversed = includeReversed ? 1 : 0
                },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<WithholdingEventRecord>> ListByPaymentAsync(
        IUnitOfWork unitOfWork,
        long paymentId,
        bool includeReversed = false,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "WithholdingEvent.ListByPayment",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<WithholdingEventRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectByPaymentSql,
                new
                {
                    PaymentId = paymentId,
                    IncludeReversed = includeReversed ? 1 : 0
                },
                ct),
            cancellationToken);
    }

    private static async Task<WithholdingEventStatus?> ReadStatusAsync(
        ISqliteTransactionContext ctx,
        long withholdingEventId,
        CancellationToken cancellationToken)
    {
        string? statusSql = await DapperRepositoryHelper.ExecuteScalarAsync<string?>(
            ctx.Connection,
            ctx.Transaction,
            SelectStatusSql,
            new { WithholdingEventId = withholdingEventId },
            cancellationToken).ConfigureAwait(false);

        return statusSql is null ? null : SqlEnumCodec.FromSql<WithholdingEventStatus>(statusSql);
    }

    private static void ValidateEvent(WithholdingEventRecord withholdingEvent)
    {
        Guard.NotNull(withholdingEvent);
        Guard.NotNull(withholdingEvent.RecognitionIdempotencyKey);
        Guard.NotNull(withholdingEvent.RuleCodeSnapshot);
        Guard.NotNull(withholdingEvent.SectionCodeSnapshot);
        _ = SqlEnumCodec.ToSql(withholdingEvent.TaxKind);
        _ = SqlEnumCodec.ToSql(withholdingEvent.EventKind);
        _ = SqlEnumCodec.ToSql(withholdingEvent.SourceEventKind);
        _ = SqlEnumCodec.ToSql(withholdingEvent.StatutoryRegimeSnapshot);
        _ = SqlEnumCodec.ToSql(withholdingEvent.TriggerEventTypeSnapshot);
        _ = SqlEnumCodec.ToSql(withholdingEvent.PanConditionSnapshot);
        _ = SqlEnumCodec.ToSql(withholdingEvent.CalculationBaseSnapshot);
        _ = SqlEnumCodec.ToSql(withholdingEvent.RoundingMethodSnapshot);
        _ = SqlEnumCodec.ToSql(withholdingEvent.Status);
    }

    private sealed record EventLinkContextRow
    {
        public long FinancialYearId { get; init; }

        public required string StatusSql { get; init; }
    }

    private sealed record JournalLinkContextRow
    {
        public long FinancialYearId { get; init; }

        public required string SourceTypeSql { get; init; }

        public long? SourceId { get; init; }
    }
}

