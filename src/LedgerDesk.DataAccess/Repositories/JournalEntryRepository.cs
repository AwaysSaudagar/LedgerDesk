using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Mapping;
using LedgerDesk.Persistence.Transactions;

namespace LedgerDesk.DataAccess.Repositories;

/// <summary>
/// Aggregate Dapper-backed repository owning <c>journal_entries</c> and <c>journal_lines</c>
/// (<c>DEC-P93C-01</c>, <c>DEC-P93C-03</c>, <c>DEC-P93C-05</c>, <c>DEC-P93C2-PO-01</c>,
/// <c>DEC-P93C2-PO-02</c>, <c>DEC-P93C2-TD-01</c>).
/// </summary>
/// <remarks>
/// Persistence-only boundary: <see cref="MarkPostedAsync"/> and <see cref="MarkReversedAsync"/>
/// modify ONLY <c>journal_entries</c> status/timestamps and never mutate vouchers, payments,
/// stock movements, withholding events, or audit logs.
/// </remarks>
public sealed class JournalEntryRepository : IJournalEntryRepository
{
    private const string HeaderSelectColumns = """
        SELECT
            journal_entry_id    AS JournalEntryId,
            entry_number        AS EntryNumber,
            financial_year_id   AS FinancialYearId,
            entry_date          AS EntryDate,
            source_type         AS SourceType,
            source_id           AS SourceId,
            posting_action      AS PostingAction,
            posting_key         AS PostingKey,
            reversed_entry_id   AS ReversedEntryId,
            status              AS Status,
            narration           AS Narration,
            created_at          AS CreatedAtUtc,
            posted_at           AS PostedAtUtc
        FROM journal_entries
        """;

    private const string LineSelectColumns = """
        SELECT
            journal_line_id     AS JournalLineId,
            journal_entry_id    AS JournalEntryId,
            account_id          AS AccountId,
            party_id            AS PartyId,
            debit_money_scaled  AS Debit,
            credit_money_scaled AS Credit,
            narration           AS Narration
        FROM journal_lines
        """;

    private const string SelectHeaderByIdSql = HeaderSelectColumns + "\nWHERE journal_entry_id = @JournalEntryId;";

    private const string SelectHeaderByPostingKeySql = HeaderSelectColumns + "\nWHERE posting_key = @PostingKey;";

    private const string SelectHeaderBySourceActionSql = HeaderSelectColumns + "\n" + """
        WHERE source_type = @SourceType
          AND source_id = @SourceId
          AND posting_action = @PostingAction;
        """;

    private const string SelectHeadersByFinancialYearSql = HeaderSelectColumns + "\n" + """
        WHERE financial_year_id = @FinancialYearId
          AND (@SourceType IS NULL OR source_type = @SourceType)
          AND (@Status IS NULL OR status = @Status)
        ORDER BY entry_date ASC, journal_entry_id ASC;
        """;

    private const string SelectLinesByJournalSql = LineSelectColumns + "\n" + """
        WHERE journal_entry_id = @JournalEntryId
        ORDER BY journal_line_id ASC;
        """;

    private const string SelectStatusSql = """
        SELECT status
        FROM journal_entries
        WHERE journal_entry_id = @JournalEntryId;
        """;

    private const string SelectLineScaledAmountsSql = """
        SELECT
            debit_money_scaled  AS DebitScaled,
            credit_money_scaled AS CreditScaled
        FROM journal_lines
        WHERE journal_entry_id = @JournalEntryId;
        """;

    private const string InsertHeaderSql = """
        INSERT INTO journal_entries (
            entry_number,
            financial_year_id,
            entry_date,
            source_type,
            source_id,
            posting_action,
            posting_key,
            reversed_entry_id,
            status,
            narration,
            created_at,
            posted_at
        )
        VALUES (
            @EntryNumber,
            @FinancialYearId,
            @EntryDate,
            @SourceType,
            @SourceId,
            @PostingAction,
            @PostingKey,
            @ReversedEntryId,
            @Status,
            @Narration,
            @CreatedAtUtc,
            @PostedAtUtc
        );
        SELECT last_insert_rowid();
        """;

    // Preserves created_at and posted_at.
    private const string UpdateDraftHeaderSql = """
        UPDATE journal_entries
        SET
            entry_number        = @EntryNumber,
            financial_year_id   = @FinancialYearId,
            entry_date          = @EntryDate,
            source_type         = @SourceType,
            source_id           = @SourceId,
            posting_action      = @PostingAction,
            posting_key         = @PostingKey,
            reversed_entry_id   = @ReversedEntryId,
            status              = @Status,
            narration           = @Narration
        WHERE journal_entry_id = @JournalEntryId;
        """;

    private const string DeleteLinesByJournalSql = """
        DELETE FROM journal_lines
        WHERE journal_entry_id = @JournalEntryId;
        """;

    private const string InsertLineSql = """
        INSERT INTO journal_lines (
            journal_entry_id,
            account_id,
            party_id,
            debit_money_scaled,
            credit_money_scaled,
            narration
        )
        VALUES (
            @JournalEntryId,
            @AccountId,
            @PartyId,
            @Debit,
            @Credit,
            @Narration
        );
        """;

    private const string DeleteHeaderSql = """
        DELETE FROM journal_entries
        WHERE journal_entry_id = @JournalEntryId;
        """;

    private const string MarkPostedSql = """
        UPDATE journal_entries
        SET
            status    = 'Posted',
            posted_at = @PostedAtUtc
        WHERE journal_entry_id = @JournalEntryId;
        """;

    private const string MarkReversedSql = """
        UPDATE journal_entries
        SET status = 'Reversed'
        WHERE journal_entry_id = @JournalEntryId;
        """;

    private readonly SqliteUnitOfWorkFactory _unitOfWorkFactory;

    public JournalEntryRepository(SqliteUnitOfWorkFactory unitOfWorkFactory)
    {
        _unitOfWorkFactory = Guard.NotNull(unitOfWorkFactory);
    }

    public Task<long> CreateDraftAsync(
        IUnitOfWork unitOfWork,
        JournalEntryRecord header,
        CancellationToken cancellationToken = default)
    {
        ValidateHeader(header);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "JournalEntry.CreateDraft",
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
        JournalEntryRecord header,
        CancellationToken cancellationToken = default)
    {
        ValidateHeader(header);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "JournalEntry.UpdateDraftHeader",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (header.JournalEntryId <= 0L)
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
        long journalEntryId,
        IReadOnlyList<JournalLineRecord> lines,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(lines);
        for (int i = 0; i < lines.Count; i++)
        {
            JournalLineRecord line = Guard.NotNull(lines[i]);
            ValidateLine(line, journalEntryId);
        }

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "JournalEntry.ReplaceDraftLines",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (journalEntryId <= 0L)
                {
                    return false;
                }

                JournalStatus? currentStatus = await ReadStatusAsync(ctx, journalEntryId, ct).ConfigureAwait(false);
                if (!currentStatus.HasValue)
                {
                    return false;
                }

                // DEC-P93C2-PO-02: Reject empty replacement lists on Posted or Reversed journal entries.
                if (lines.Count == 0 && currentStatus.Value is JournalStatus.Posted or JournalStatus.Reversed)
                {
                    throw new InvalidOperationException(
                        $"Cannot replace journal lines with an empty list when journal entry status is '{currentStatus.Value}' (DEC-P93C2-PO-02).");
                }

                await ExecuteInSavepointAsync(
                    ctx,
                    "sp_journal_replace_lines",
                    async innerCt =>
                    {
                        await DapperRepositoryHelper.ExecuteNonQueryAsync(
                            ctx.Connection,
                            ctx.Transaction,
                            DeleteLinesByJournalSql,
                            new { JournalEntryId = journalEntryId },
                            innerCt).ConfigureAwait(false);

                        foreach (JournalLineRecord line in lines)
                        {
                            JournalLineRecord boundLine = line.JournalEntryId == journalEntryId
                                ? line
                                : line with { JournalEntryId = journalEntryId };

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

    public Task<bool> DeleteDraftAsync(
        IUnitOfWork unitOfWork,
        long journalEntryId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "JournalEntry.DeleteDraft",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (journalEntryId <= 0L)
                {
                    return false;
                }

                bool deleted = false;

                await ExecuteInSavepointAsync(
                    ctx,
                    "sp_journal_delete_draft",
                    async innerCt =>
                    {
                        // journal_lines omits ON DELETE CASCADE; delete child lines before header.
                        await DapperRepositoryHelper.ExecuteNonQueryAsync(
                            ctx.Connection,
                            ctx.Transaction,
                            DeleteLinesByJournalSql,
                            new { JournalEntryId = journalEntryId },
                            innerCt).ConfigureAwait(false);

                        int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                            ctx.Connection,
                            ctx.Transaction,
                            DeleteHeaderSql,
                            new { JournalEntryId = journalEntryId },
                            innerCt).ConfigureAwait(false);

                        deleted = affected > 0;
                    },
                    ct).ConfigureAwait(false);

                return deleted;
            },
            cancellationToken);
    }

    public Task<bool> MarkPostedAsync(
        IUnitOfWork unitOfWork,
        long journalEntryId,
        DateTimeOffset postedAtUtc,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "JournalEntry.MarkPosted",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (journalEntryId <= 0L)
                {
                    return false;
                }

                JournalStatus? currentStatus = await ReadStatusAsync(ctx, journalEntryId, ct).ConfigureAwait(false);
                if (!currentStatus.HasValue)
                {
                    return false;
                }

                // DEC-P93C2-PO-01: Posting an already-Posted journal entry must throw.
                if (currentStatus.Value == JournalStatus.Posted)
                {
                    throw new InvalidOperationException(
                        "Journal entry is already Posted and cannot be posted again (DEC-P93C2-PO-01).");
                }

                // DEC-P93C2-TD-01: Guard solely against Int64 overflow in SQLite SUM(debit/credit_money_scaled)
                // using exact C# decimal arithmetic; leave JRN_MIN_LINES, JRN_UNBALANCED, FY_LOCKED,
                // FY_DATE_RANGE, and JRN_IMMUTABLE enforcement strictly to SQLite triggers.
                if (currentStatus.Value == JournalStatus.Draft)
                {
                    await GuardLineTotalsAgainstInt64OverflowAsync(ctx, journalEntryId, ct).ConfigureAwait(false);
                }

                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    MarkPostedSql,
                    new
                    {
                        JournalEntryId = journalEntryId,
                        PostedAtUtc = postedAtUtc
                    },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<bool> MarkReversedAsync(
        IUnitOfWork unitOfWork,
        long journalEntryId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "JournalEntry.MarkReversed",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (journalEntryId <= 0L)
                {
                    return false;
                }

                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    MarkReversedSql,
                    new { JournalEntryId = journalEntryId },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<JournalEntryRecord?> GetByIdAsync(
        string companyId,
        long journalEntryId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "JournalEntry.GetById",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<JournalEntryRecord>(
                conn,
                transaction: null,
                SelectHeaderByIdSql,
                new { JournalEntryId = journalEntryId },
                ct),
            cancellationToken);
    }

    public Task<JournalEntryRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long journalEntryId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "JournalEntry.GetById",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<JournalEntryRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectHeaderByIdSql,
                new { JournalEntryId = journalEntryId },
                ct),
            cancellationToken);
    }

    public Task<JournalEntryAggregateRecord?> GetAggregateByIdAsync(
        string companyId,
        long journalEntryId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "JournalEntry.GetAggregateById",
            async (conn, ct) =>
            {
                JournalEntryRecord? header = await DapperRepositoryHelper.QuerySingleOrDefaultAsync<JournalEntryRecord>(
                    conn,
                    transaction: null,
                    SelectHeaderByIdSql,
                    new { JournalEntryId = journalEntryId },
                    ct).ConfigureAwait(false);

                if (header is null)
                {
                    return null;
                }

                IReadOnlyList<JournalLineRecord> lines = await DapperRepositoryHelper.QueryListAsync<JournalLineRecord>(
                    conn,
                    transaction: null,
                    SelectLinesByJournalSql,
                    new { JournalEntryId = journalEntryId },
                    ct).ConfigureAwait(false);

                return new JournalEntryAggregateRecord(header, lines);
            },
            cancellationToken);
    }

    public Task<JournalEntryAggregateRecord?> GetAggregateByIdAsync(
        IUnitOfWork unitOfWork,
        long journalEntryId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "JournalEntry.GetAggregateById",
            requireActiveTransaction: false,
            async (ctx, ct) =>
            {
                JournalEntryRecord? header = await DapperRepositoryHelper.QuerySingleOrDefaultAsync<JournalEntryRecord>(
                    ctx.Connection,
                    ctx.Transaction,
                    SelectHeaderByIdSql,
                    new { JournalEntryId = journalEntryId },
                    ct).ConfigureAwait(false);

                if (header is null)
                {
                    return null;
                }

                IReadOnlyList<JournalLineRecord> lines = await DapperRepositoryHelper.QueryListAsync<JournalLineRecord>(
                    ctx.Connection,
                    ctx.Transaction,
                    SelectLinesByJournalSql,
                    new { JournalEntryId = journalEntryId },
                    ct).ConfigureAwait(false);

                return new JournalEntryAggregateRecord(header, lines);
            },
            cancellationToken);
    }

    public Task<JournalEntryRecord?> GetByPostingKeyAsync(
        string companyId,
        string postingKey,
        CancellationToken cancellationToken = default)
    {
        string safeKey = Guard.NotNullOrWhiteSpace(postingKey);

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "JournalEntry.GetByPostingKey",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<JournalEntryRecord>(
                conn,
                transaction: null,
                SelectHeaderByPostingKeySql,
                new { PostingKey = safeKey },
                ct),
            cancellationToken);
    }

    public Task<JournalEntryRecord?> GetByPostingKeyAsync(
        IUnitOfWork unitOfWork,
        string postingKey,
        CancellationToken cancellationToken = default)
    {
        string safeKey = Guard.NotNullOrWhiteSpace(postingKey);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "JournalEntry.GetByPostingKey",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<JournalEntryRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectHeaderByPostingKeySql,
                new { PostingKey = safeKey },
                ct),
            cancellationToken);
    }

    public Task<JournalEntryRecord?> GetBySourceActionAsync(
        string companyId,
        JournalEntrySourceType sourceType,
        long sourceId,
        JournalPostingAction postingAction,
        CancellationToken cancellationToken = default)
    {
        string sourceTypeSql = SqlEnumCodec.ToSql(sourceType);
        string postingActionSql = SqlEnumCodec.ToSql(postingAction);

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "JournalEntry.GetBySourceAction",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<JournalEntryRecord>(
                conn,
                transaction: null,
                SelectHeaderBySourceActionSql,
                new
                {
                    SourceType = sourceTypeSql,
                    SourceId = sourceId,
                    PostingAction = postingActionSql
                },
                ct),
            cancellationToken);
    }

    public Task<JournalEntryRecord?> GetBySourceActionAsync(
        IUnitOfWork unitOfWork,
        JournalEntrySourceType sourceType,
        long sourceId,
        JournalPostingAction postingAction,
        CancellationToken cancellationToken = default)
    {
        string sourceTypeSql = SqlEnumCodec.ToSql(sourceType);
        string postingActionSql = SqlEnumCodec.ToSql(postingAction);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "JournalEntry.GetBySourceAction",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<JournalEntryRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectHeaderBySourceActionSql,
                new
                {
                    SourceType = sourceTypeSql,
                    SourceId = sourceId,
                    PostingAction = postingActionSql
                },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<JournalEntryRecord>> ListByFinancialYearAsync(
        string companyId,
        long financialYearId,
        JournalEntrySourceType? sourceType = null,
        JournalStatus? status = null,
        CancellationToken cancellationToken = default)
    {
        string? sourceTypeSql = sourceType.HasValue ? SqlEnumCodec.ToSql(sourceType.Value) : null;
        string? statusSql = status.HasValue ? SqlEnumCodec.ToSql(status.Value) : null;

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "JournalEntry.ListByFinancialYear",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<JournalEntryRecord>(
                conn,
                transaction: null,
                SelectHeadersByFinancialYearSql,
                new
                {
                    FinancialYearId = financialYearId,
                    SourceType = sourceTypeSql,
                    Status = statusSql
                },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<JournalEntryRecord>> ListByFinancialYearAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        JournalEntrySourceType? sourceType = null,
        JournalStatus? status = null,
        CancellationToken cancellationToken = default)
    {
        string? sourceTypeSql = sourceType.HasValue ? SqlEnumCodec.ToSql(sourceType.Value) : null;
        string? statusSql = status.HasValue ? SqlEnumCodec.ToSql(status.Value) : null;

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "JournalEntry.ListByFinancialYear",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<JournalEntryRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectHeadersByFinancialYearSql,
                new
                {
                    FinancialYearId = financialYearId,
                    SourceType = sourceTypeSql,
                    Status = statusSql
                },
                ct),
            cancellationToken);
    }

    private static async Task<JournalStatus?> ReadStatusAsync(
        ISqliteTransactionContext ctx,
        long journalEntryId,
        CancellationToken cancellationToken)
    {
        string? statusSql = await DapperRepositoryHelper.ExecuteScalarAsync<string?>(
            ctx.Connection,
            ctx.Transaction,
            SelectStatusSql,
            new { JournalEntryId = journalEntryId },
            cancellationToken).ConfigureAwait(false);

        return statusSql is null ? null : SqlEnumCodec.FromSql<JournalStatus>(statusSql);
    }

    private static async Task GuardLineTotalsAgainstInt64OverflowAsync(
        ISqliteTransactionContext ctx,
        long journalEntryId,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<LineScaledRow> lineAmounts = await DapperRepositoryHelper.QueryListAsync<LineScaledRow>(
            ctx.Connection,
            ctx.Transaction,
            SelectLineScaledAmountsSql,
            new { JournalEntryId = journalEntryId },
            cancellationToken).ConfigureAwait(false);

        decimal totalDebitScaled = 0m;
        decimal totalCreditScaled = 0m;

        for (int i = 0; i < lineAmounts.Count; i++)
        {
            totalDebitScaled += lineAmounts[i].DebitScaled;
            totalCreditScaled += lineAmounts[i].CreditScaled;
        }

        if (totalDebitScaled > long.MaxValue || totalCreditScaled > long.MaxValue)
        {
            throw new OverflowException(
                "Journal entry debit or credit total exceeds Int64 range and cannot be safely summed in SQLite (DEC-P93C2-TD-01).");
        }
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

    private static void ValidateHeader(JournalEntryRecord header)
    {
        Guard.NotNull(header);
        Guard.NotNullOrWhiteSpace(header.EntryNumber);
        Guard.NotNullOrWhiteSpace(header.PostingKey);
        Guard.NotNull(header.Narration);
        _ = SqlEnumCodec.ToSql(header.SourceType);
        _ = SqlEnumCodec.ToSql(header.PostingAction);
        _ = SqlEnumCodec.ToSql(header.Status);
    }

    private static void ValidateLine(JournalLineRecord line, long expectedJournalEntryId)
    {
        if (line.JournalEntryId != 0L && line.JournalEntryId != expectedJournalEntryId)
        {
            throw new ArgumentException(
                $"Journal line belongs to journal entry {line.JournalEntryId}, which does not match target journal entry {expectedJournalEntryId}.",
                nameof(line));
        }

        Guard.NotNull(line.Narration);
    }

    private sealed record LineScaledRow
    {
        public long DebitScaled { get; init; }

        public long CreditScaled { get; init; }
    }
}

