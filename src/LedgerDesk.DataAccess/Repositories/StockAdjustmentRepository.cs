using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Mapping;
using LedgerDesk.Persistence.Transactions;

namespace LedgerDesk.DataAccess.Repositories;

/// <summary>
/// Aggregate Dapper-backed repository owning <c>stock_adjustments</c> and <c>stock_adjustment_lines</c>
/// (<c>DEC-P93C-01</c>, <c>DEC-P93C-05</c>, <c>DEC-P93C1-PO-01</c>, <c>DEC-P93C1-PO-03</c>).
/// </summary>
/// <remarks>
/// Persistence-only boundary: <see cref="MarkPostedAsync"/> and <see cref="MarkReversedOrCancelledAsync"/>
/// update ONLY the <c>stock_adjustments</c> row status and timestamps; they NEVER create FIFO stock
/// movements, stock lots, stock lot allocations, General Ledger journals, or audit logs.
/// </remarks>
public sealed class StockAdjustmentRepository : IStockAdjustmentRepository
{
    private const string HeaderSelectColumns = """
        SELECT
            adjustment_id       AS AdjustmentId,
            financial_year_id   AS FinancialYearId,
            adjustment_number   AS AdjustmentNumber,
            adjustment_date     AS AdjustmentDate,
            reason              AS Reason,
            status              AS Status,
            posted_at           AS PostedAtUtc,
            operator_id         AS OperatorId,
            notes               AS Notes,
            created_at          AS CreatedAtUtc,
            updated_at          AS UpdatedAtUtc
        FROM stock_adjustments
        """;

    private const string LineSelectColumns = """
        SELECT
            adjustment_line_id      AS AdjustmentLineId,
            adjustment_id           AS AdjustmentId,
            line_no                 AS LineNo,
            item_id                 AS ItemId,
            quantity_delta_scaled   AS QuantityDelta,
            costing_method          AS CostingMethod,
            unit_cost_money_scaled  AS UnitCost,
            target_stock_lot_id     AS TargetStockLotId,
            notes                   AS Notes
        FROM stock_adjustment_lines
        """;

    private const string SelectHeaderByIdSql = HeaderSelectColumns + "\nWHERE adjustment_id = @AdjustmentId;";

    private const string SelectHeaderByNumberSql = HeaderSelectColumns + "\n" + """
        WHERE financial_year_id = @FinancialYearId
          AND adjustment_number = @AdjustmentNumber;
        """;

    private const string SelectHeadersByFinancialYearSql = HeaderSelectColumns + "\n" + """
        WHERE financial_year_id = @FinancialYearId
          AND (@Status IS NULL OR status = @Status)
        ORDER BY adjustment_date ASC, adjustment_id ASC;
        """;

    private const string SelectLinesByAdjustmentSql = LineSelectColumns + "\n" + """
        WHERE adjustment_id = @AdjustmentId
        ORDER BY line_no ASC;
        """;

    private const string SelectStatusSql = """
        SELECT status
        FROM stock_adjustments
        WHERE adjustment_id = @AdjustmentId;
        """;

    private const string InsertHeaderSql = """
        INSERT INTO stock_adjustments (
            financial_year_id,
            adjustment_number,
            adjustment_date,
            reason,
            status,
            posted_at,
            operator_id,
            notes,
            created_at,
            updated_at
        )
        VALUES (
            @FinancialYearId,
            @AdjustmentNumber,
            @AdjustmentDate,
            @Reason,
            @Status,
            @PostedAtUtc,
            @OperatorId,
            @Notes,
            @CreatedAtUtc,
            @UpdatedAtUtc
        );
        SELECT last_insert_rowid();
        """;

    // Preserves created_at and posted_at.
    private const string UpdateDraftHeaderSql = """
        UPDATE stock_adjustments
        SET
            financial_year_id   = @FinancialYearId,
            adjustment_number   = @AdjustmentNumber,
            adjustment_date     = @AdjustmentDate,
            reason              = @Reason,
            status              = @Status,
            operator_id         = @OperatorId,
            notes               = @Notes,
            updated_at          = @UpdatedAtUtc
        WHERE adjustment_id = @AdjustmentId;
        """;

    private const string DeleteLinesByAdjustmentSql = """
        DELETE FROM stock_adjustment_lines
        WHERE adjustment_id = @AdjustmentId;
        """;

    private const string InsertLineSql = """
        INSERT INTO stock_adjustment_lines (
            adjustment_id,
            line_no,
            item_id,
            quantity_delta_scaled,
            costing_method,
            unit_cost_money_scaled,
            target_stock_lot_id,
            notes
        )
        VALUES (
            @AdjustmentId,
            @LineNo,
            @ItemId,
            @QuantityDelta,
            @CostingMethod,
            @UnitCost,
            @TargetStockLotId,
            @Notes
        );
        """;

    private const string DeleteDraftSql = """
        DELETE FROM stock_adjustments
        WHERE adjustment_id = @AdjustmentId;
        """;

    private const string MarkPostedSql = """
        UPDATE stock_adjustments
        SET
            status      = 'Posted',
            posted_at   = @PostedAtUtc,
            updated_at  = @UpdatedAtUtc
        WHERE adjustment_id = @AdjustmentId;
        """;

    // Narrow transition update: preserves posted_at.
    private const string MarkReversedOrCancelledSql = """
        UPDATE stock_adjustments
        SET
            status      = @TargetStatus,
            updated_at  = @UpdatedAtUtc
        WHERE adjustment_id = @AdjustmentId;
        """;

    private readonly SqliteUnitOfWorkFactory _unitOfWorkFactory;

    public StockAdjustmentRepository(SqliteUnitOfWorkFactory unitOfWorkFactory)
    {
        _unitOfWorkFactory = Guard.NotNull(unitOfWorkFactory);
        DapperRepositoryHelper.EnsureTypeHandlersRegistered();
    }

    public Task<long> CreateDraftAsync(
        IUnitOfWork unitOfWork,
        StockAdjustmentRecord header,
        CancellationToken cancellationToken = default)
    {
        ValidateHeader(header);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "StockAdjustment.CreateDraft",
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
        StockAdjustmentRecord header,
        CancellationToken cancellationToken = default)
    {
        ValidateHeader(header);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "StockAdjustment.UpdateDraftHeader",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (header.AdjustmentId <= 0L)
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
        long adjustmentId,
        IReadOnlyList<StockAdjustmentLineRecord> lines,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(lines);
        for (int i = 0; i < lines.Count; i++)
        {
            StockAdjustmentLineRecord line = Guard.NotNull(lines[i]);
            ValidateLine(line, adjustmentId);
        }

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "StockAdjustment.ReplaceDraftLines",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (adjustmentId <= 0L)
                {
                    return false;
                }

                DocumentStatus? currentStatus = await ReadStatusAsync(ctx, adjustmentId, ct).ConfigureAwait(false);
                if (!currentStatus.HasValue)
                {
                    return false;
                }

                // DEC-P93C1-PO-03: Reject empty replacement list on Posted, Reversed, or Cancelled parents.
                if (lines.Count == 0 && IsImmutableStatus(currentStatus.Value))
                {
                    throw new InvalidOperationException(
                        $"Cannot replace stock adjustment lines with an empty list when adjustment status is '{currentStatus.Value}' (DEC-P93C1-PO-03).");
                }

                await ExecuteInSavepointAsync(
                    ctx,
                    "sp_stock_adj_replace_lines",
                    async innerCt =>
                    {
                        await DapperRepositoryHelper.ExecuteNonQueryAsync(
                            ctx.Connection,
                            ctx.Transaction,
                            DeleteLinesByAdjustmentSql,
                            new { AdjustmentId = adjustmentId },
                            innerCt).ConfigureAwait(false);

                        foreach (StockAdjustmentLineRecord line in lines)
                        {
                            StockAdjustmentLineRecord boundLine = line.AdjustmentId == adjustmentId
                                ? line
                                : line with { AdjustmentId = adjustmentId };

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
        long adjustmentId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "StockAdjustment.DeleteDraft",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (adjustmentId <= 0L)
                {
                    return false;
                }

                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    DeleteDraftSql,
                    new { AdjustmentId = adjustmentId },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<bool> MarkPostedAsync(
        IUnitOfWork unitOfWork,
        long adjustmentId,
        DateTimeOffset postedAtUtc,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "StockAdjustment.MarkPosted",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (adjustmentId <= 0L)
                {
                    return false;
                }

                DocumentStatus? currentStatus = await ReadStatusAsync(ctx, adjustmentId, ct).ConfigureAwait(false);
                if (!currentStatus.HasValue)
                {
                    return false;
                }

                // DEC-P93C1-PO-01: Calling MarkPostedAsync on an already-Posted document must throw.
                if (currentStatus.Value == DocumentStatus.Posted)
                {
                    throw new InvalidOperationException(
                        "Stock adjustment is already Posted and cannot be posted again (DEC-P93C1-PO-01).");
                }

                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    MarkPostedSql,
                    new
                    {
                        AdjustmentId = adjustmentId,
                        PostedAtUtc = postedAtUtc,
                        UpdatedAtUtc = updatedAtUtc
                    },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<bool> MarkReversedOrCancelledAsync(
        IUnitOfWork unitOfWork,
        long adjustmentId,
        DocumentStatus targetStatus,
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
            "StockAdjustment.MarkReversedOrCancelled",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (adjustmentId <= 0L)
                {
                    return false;
                }

                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    MarkReversedOrCancelledSql,
                    new
                    {
                        AdjustmentId = adjustmentId,
                        TargetStatus = targetStatus,
                        UpdatedAtUtc = updatedAtUtc
                    },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<StockAdjustmentRecord?> GetByIdAsync(
        string companyId,
        long adjustmentId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "StockAdjustment.GetById",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<StockAdjustmentRecord>(
                conn,
                transaction: null,
                SelectHeaderByIdSql,
                new { AdjustmentId = adjustmentId },
                ct),
            cancellationToken);
    }

    public Task<StockAdjustmentRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long adjustmentId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "StockAdjustment.GetById",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<StockAdjustmentRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectHeaderByIdSql,
                new { AdjustmentId = adjustmentId },
                ct),
            cancellationToken);
    }

    public Task<StockAdjustmentAggregateRecord?> GetAggregateByIdAsync(
        string companyId,
        long adjustmentId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "StockAdjustment.GetAggregateById",
            async (conn, ct) =>
            {
                StockAdjustmentRecord? header = await DapperRepositoryHelper.QuerySingleOrDefaultAsync<StockAdjustmentRecord>(
                    conn,
                    transaction: null,
                    SelectHeaderByIdSql,
                    new { AdjustmentId = adjustmentId },
                    ct).ConfigureAwait(false);

                if (header is null)
                {
                    return null;
                }

                IReadOnlyList<StockAdjustmentLineRecord> lines = await DapperRepositoryHelper.QueryListAsync<StockAdjustmentLineRecord>(
                    conn,
                    transaction: null,
                    SelectLinesByAdjustmentSql,
                    new { AdjustmentId = adjustmentId },
                    ct).ConfigureAwait(false);

                return new StockAdjustmentAggregateRecord(header, lines);
            },
            cancellationToken);
    }

    public Task<StockAdjustmentAggregateRecord?> GetAggregateByIdAsync(
        IUnitOfWork unitOfWork,
        long adjustmentId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "StockAdjustment.GetAggregateById",
            requireActiveTransaction: false,
            async (ctx, ct) =>
            {
                StockAdjustmentRecord? header = await DapperRepositoryHelper.QuerySingleOrDefaultAsync<StockAdjustmentRecord>(
                    ctx.Connection,
                    ctx.Transaction,
                    SelectHeaderByIdSql,
                    new { AdjustmentId = adjustmentId },
                    ct).ConfigureAwait(false);

                if (header is null)
                {
                    return null;
                }

                IReadOnlyList<StockAdjustmentLineRecord> lines = await DapperRepositoryHelper.QueryListAsync<StockAdjustmentLineRecord>(
                    ctx.Connection,
                    ctx.Transaction,
                    SelectLinesByAdjustmentSql,
                    new { AdjustmentId = adjustmentId },
                    ct).ConfigureAwait(false);

                return new StockAdjustmentAggregateRecord(header, lines);
            },
            cancellationToken);
    }

    public Task<StockAdjustmentRecord?> GetByNumberAsync(
        string companyId,
        long financialYearId,
        string adjustmentNumber,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNullOrWhiteSpace(adjustmentNumber);

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "StockAdjustment.GetByNumber",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<StockAdjustmentRecord>(
                conn,
                transaction: null,
                SelectHeaderByNumberSql,
                new
                {
                    FinancialYearId = financialYearId,
                    AdjustmentNumber = adjustmentNumber
                },
                ct),
            cancellationToken);
    }

    public Task<StockAdjustmentRecord?> GetByNumberAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        string adjustmentNumber,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNullOrWhiteSpace(adjustmentNumber);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "StockAdjustment.GetByNumber",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<StockAdjustmentRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectHeaderByNumberSql,
                new
                {
                    FinancialYearId = financialYearId,
                    AdjustmentNumber = adjustmentNumber
                },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<StockAdjustmentRecord>> ListByFinancialYearAsync(
        string companyId,
        long financialYearId,
        DocumentStatus? status = null,
        CancellationToken cancellationToken = default)
    {
        string? statusSql = status.HasValue ? SqlEnumCodec.ToSql(status.Value) : null;

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "StockAdjustment.ListByFinancialYear",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<StockAdjustmentRecord>(
                conn,
                transaction: null,
                SelectHeadersByFinancialYearSql,
                new
                {
                    FinancialYearId = financialYearId,
                    Status = statusSql
                },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<StockAdjustmentRecord>> ListByFinancialYearAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        DocumentStatus? status = null,
        CancellationToken cancellationToken = default)
    {
        string? statusSql = status.HasValue ? SqlEnumCodec.ToSql(status.Value) : null;

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "StockAdjustment.ListByFinancialYear",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<StockAdjustmentRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectHeadersByFinancialYearSql,
                new
                {
                    FinancialYearId = financialYearId,
                    Status = statusSql
                },
                ct),
            cancellationToken);
    }

    private static async Task<DocumentStatus?> ReadStatusAsync(
        ISqliteTransactionContext ctx,
        long adjustmentId,
        CancellationToken cancellationToken)
    {
        string? statusSql = await DapperRepositoryHelper.ExecuteScalarAsync<string?>(
            ctx.Connection,
            ctx.Transaction,
            SelectStatusSql,
            new { AdjustmentId = adjustmentId },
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

    private static void ValidateHeader(StockAdjustmentRecord header)
    {
        Guard.NotNull(header);
        Guard.NotNullOrWhiteSpace(header.AdjustmentNumber);
        Guard.NotNull(header.Reason);
        Guard.NotNull(header.Notes);
        _ = SqlEnumCodec.ToSql(header.Status);
    }

    private static void ValidateLine(StockAdjustmentLineRecord line, long expectedAdjustmentId)
    {
        if (line.AdjustmentId != 0L && line.AdjustmentId != expectedAdjustmentId)
        {
            throw new ArgumentException(
                $"Stock adjustment line belongs to adjustment {line.AdjustmentId}, which does not match target adjustment {expectedAdjustmentId}.",
                nameof(line));
        }

        Guard.NotNull(line.Notes);
        _ = SqlEnumCodec.ToSql(line.CostingMethod);
    }
}

