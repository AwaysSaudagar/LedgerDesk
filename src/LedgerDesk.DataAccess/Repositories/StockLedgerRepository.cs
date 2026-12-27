using System.Globalization;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Domain.Common;
using LedgerDesk.Domain.Numeric;
using LedgerDesk.Persistence.Mapping;
using LedgerDesk.Persistence.Transactions;

namespace LedgerDesk.DataAccess.Repositories;

/// <summary>
/// Aggregate Dapper-backed repository owning <c>stock_movements</c>, <c>stock_lots</c>, and
/// <c>stock_lot_allocations</c> (<c>DEC-P93C-01</c>, <c>DEC-P93C-03</c>, <c>DEC-P93C-05</c>,
/// <c>DEC-P93C2-PO-03</c>, <c>DB-02</c>).
/// </summary>
/// <remarks>
/// Persistence-only boundary: methods persist FIFO ledger records strictly inside the caller's active
/// <c>BEGIN IMMEDIATE</c> transaction and never run FIFO costing calculations or mutate
/// <c>items.cached_stock_quantity_scaled</c> or General Ledger journals.
/// </remarks>
public sealed class StockLedgerRepository : IStockLedgerRepository
{
    private const string MovementSelectColumns = """
        SELECT
            movement_id             AS MovementId,
            financial_year_id       AS FinancialYearId,
            item_id                 AS ItemId,
            movement_date           AS MovementDate,
            movement_type           AS MovementType,
            source_type             AS SourceType,
            source_id               AS SourceId,
            source_line_id          AS SourceLineId,
            quantity_delta_scaled   AS QuantityDelta,
            unit_cost_money_scaled  AS UnitCost,
            total_cost_money_scaled AS TotalCost,
            is_reversed             AS IsReversed,
            notes                   AS Notes,
            created_at              AS CreatedAtUtc
        FROM stock_movements
        """;

    private const string LotSelectColumns = """
        SELECT
            stock_lot_id                AS StockLotId,
            item_id                     AS ItemId,
            source_movement_id          AS SourceMovementId,
            original_quantity_scaled    AS OriginalQuantity,
            remaining_quantity_scaled   AS RemainingQuantity,
            unit_cost_money_scaled      AS UnitCost,
            received_at                 AS ReceivedAt,
            created_at                  AS CreatedAtUtc
        FROM stock_lots
        """;

    private const string AllocationSelectColumns = """
        SELECT
            lot_allocation_id       AS LotAllocationId,
            stock_lot_id            AS StockLotId,
            movement_id             AS MovementId,
            allocation_kind         AS AllocationKind,
            quantity_scaled         AS Quantity,
            unit_cost_money_scaled  AS UnitCost,
            total_cost_money_scaled AS TotalCost,
            reference_allocation_id AS ReferenceAllocationId,
            created_at              AS CreatedAtUtc
        FROM stock_lot_allocations
        """;

    private const string SelectMovementByIdSql = MovementSelectColumns + "\nWHERE movement_id = @MovementId;";

    private const string SelectMovementsByItemSql = MovementSelectColumns + "\n" + """
        WHERE item_id = @ItemId
          AND (@FromDate IS NULL OR movement_date >= @FromDate)
          AND (@ToDate IS NULL OR movement_date <= @ToDate)
          AND (@IncludeReversed = 1 OR is_reversed = 0)
        ORDER BY movement_date ASC, movement_id ASC;
        """;

    private const string SelectLotByIdSql = LotSelectColumns + "\nWHERE stock_lot_id = @StockLotId;";

    private const string SelectLotBySourceMovementSql = LotSelectColumns + "\nWHERE source_movement_id = @SourceMovementId;";

    private const string SelectOpenLotsFifoSql = LotSelectColumns + "\n" + """
        WHERE item_id = @ItemId
          AND remaining_quantity_scaled > 0
          AND (@ReceivedOnOrBefore IS NULL OR received_at <= @ReceivedOnOrBefore)
        ORDER BY received_at ASC, stock_lot_id ASC;
        """;

    private const string SelectAllocationsByMovementSql = AllocationSelectColumns + "\n" + """
        WHERE movement_id = @MovementId
        ORDER BY lot_allocation_id ASC;
        """;

    private const string SelectAllocationsByLotSql = AllocationSelectColumns + "\n" + """
        WHERE stock_lot_id = @StockLotId
        ORDER BY lot_allocation_id ASC;
        """;

    private const string SelectLatestActiveAllocationDateSql = """
        SELECT MAX(sm.movement_date)
        FROM stock_lot_allocations sla
        INNER JOIN stock_movements sm ON sm.movement_id = sla.movement_id
        WHERE sm.item_id = @ItemId
          AND sm.is_reversed = 0;
        """;

    private const string InsertMovementSql = """
        INSERT INTO stock_movements (
            financial_year_id,
            item_id,
            movement_date,
            movement_type,
            source_type,
            source_id,
            source_line_id,
            quantity_delta_scaled,
            unit_cost_money_scaled,
            total_cost_money_scaled,
            is_reversed,
            notes,
            created_at
        )
        VALUES (
            @FinancialYearId,
            @ItemId,
            @MovementDate,
            @MovementType,
            @SourceType,
            @SourceId,
            @SourceLineId,
            @QuantityDelta,
            @UnitCost,
            @TotalCost,
            @IsReversed,
            @Notes,
            @CreatedAtUtc
        );
        SELECT last_insert_rowid();
        """;

    private const string MarkMovementReversedSql = """
        UPDATE stock_movements
        SET is_reversed = 1
        WHERE movement_id = @MovementId;
        """;

    private const string InsertLotSql = """
        INSERT INTO stock_lots (
            item_id,
            source_movement_id,
            original_quantity_scaled,
            remaining_quantity_scaled,
            unit_cost_money_scaled,
            received_at,
            created_at
        )
        VALUES (
            @ItemId,
            @SourceMovementId,
            @OriginalQuantity,
            @RemainingQuantity,
            @UnitCost,
            @ReceivedAt,
            @CreatedAtUtc
        );
        SELECT last_insert_rowid();
        """;

    private const string InsertAllocationSql = """
        INSERT INTO stock_lot_allocations (
            stock_lot_id,
            movement_id,
            allocation_kind,
            quantity_scaled,
            unit_cost_money_scaled,
            total_cost_money_scaled,
            reference_allocation_id,
            created_at
        )
        VALUES (
            @StockLotId,
            @MovementId,
            @AllocationKind,
            @Quantity,
            @UnitCost,
            @TotalCost,
            @ReferenceAllocationId,
            @CreatedAtUtc
        );
        SELECT last_insert_rowid();
        """;

    private const string UpdateLotRemainingSql = """
        UPDATE stock_lots
        SET remaining_quantity_scaled = @ExpectedNewRemainingQuantity
        WHERE stock_lot_id = @StockLotId;
        """;

    private readonly SqliteUnitOfWorkFactory _unitOfWorkFactory;

    public StockLedgerRepository(SqliteUnitOfWorkFactory unitOfWorkFactory)
    {
        _unitOfWorkFactory = Guard.NotNull(unitOfWorkFactory);
    }

    public Task<long> AppendMovementAsync(
        IUnitOfWork unitOfWork,
        StockMovementRecord movement,
        CancellationToken cancellationToken = default)
    {
        ValidateMovement(movement);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "StockLedger.AppendMovement",
            requireActiveTransaction: true,
            (ctx, ct) => DapperRepositoryHelper.ExecuteScalarAsync<long>(
                ctx.Connection,
                ctx.Transaction,
                InsertMovementSql,
                movement,
                ct),
            cancellationToken);
    }

    public Task<bool> MarkMovementReversedAsync(
        IUnitOfWork unitOfWork,
        long movementId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "StockLedger.MarkMovementReversed",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (movementId <= 0L)
                {
                    return false;
                }

                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    MarkMovementReversedSql,
                    new { MovementId = movementId },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<long> CreateLotAsync(
        IUnitOfWork unitOfWork,
        StockLotRecord lot,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(lot);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "StockLedger.CreateLot",
            requireActiveTransaction: true,
            (ctx, ct) => DapperRepositoryHelper.ExecuteScalarAsync<long>(
                ctx.Connection,
                ctx.Transaction,
                InsertLotSql,
                lot,
                ct),
            cancellationToken);
    }

    public Task<long> AppendLotAllocationAndReconcileLotAsync(
        IUnitOfWork unitOfWork,
        StockLotAllocationRecord allocation,
        Quantity expectedNewRemainingQuantity,
        CancellationToken cancellationToken = default)
    {
        ValidateAllocation(allocation);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "StockLedger.AppendLotAllocationAndReconcileLot",
            requireActiveTransaction: true,
            (ctx, ct) => ExecuteInSavepointAsync(
                ctx,
                "sp_stock_alloc_reconcile",
                async innerCt =>
                {
                    // DB-02 step 1: insert the append-only allocation row first so
                    // trg_stock_lots_immutable_update sees the new allocation during step 2.
                    long allocationId = await DapperRepositoryHelper.ExecuteScalarAsync<long>(
                        ctx.Connection,
                        ctx.Transaction,
                        InsertAllocationSql,
                        allocation,
                        innerCt).ConfigureAwait(false);

                    // DB-02 step 2 / DEC-P93C2-PO-03: apply caller-supplied expectedNewRemainingQuantity;
                    // SQLite CHECKs and trg_stock_lots_immutable_update remain authoritative.
                    int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                        ctx.Connection,
                        ctx.Transaction,
                        UpdateLotRemainingSql,
                        new
                        {
                            allocation.StockLotId,
                            ExpectedNewRemainingQuantity = expectedNewRemainingQuantity
                        },
                        innerCt).ConfigureAwait(false);

                    if (affected != 1)
                    {
                        throw new InvalidOperationException(
                            $"Expected to reconcile exactly 1 stock_lots row for stock_lot_id {allocation.StockLotId}, but updated {affected}.");
                    }

                    return allocationId;
                },
                ct),
            cancellationToken);
    }

    public Task<StockMovementRecord?> GetMovementByIdAsync(
        string companyId,
        long movementId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "StockLedger.GetMovementById",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<StockMovementRecord>(
                conn,
                transaction: null,
                SelectMovementByIdSql,
                new { MovementId = movementId },
                ct),
            cancellationToken);
    }

    public Task<StockMovementRecord?> GetMovementByIdAsync(
        IUnitOfWork unitOfWork,
        long movementId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "StockLedger.GetMovementById",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<StockMovementRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectMovementByIdSql,
                new { MovementId = movementId },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<StockMovementRecord>> ListMovementsByItemAsync(
        string companyId,
        long itemId,
        DateOnly? fromDate = null,
        DateOnly? toDate = null,
        bool includeReversed = true,
        CancellationToken cancellationToken = default)
    {
        string? fromDateSql = FormatOptionalDate(fromDate);
        string? toDateSql = FormatOptionalDate(toDate);

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "StockLedger.ListMovementsByItem",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<StockMovementRecord>(
                conn,
                transaction: null,
                SelectMovementsByItemSql,
                new
                {
                    ItemId = itemId,
                    FromDate = fromDateSql,
                    ToDate = toDateSql,
                    IncludeReversed = includeReversed ? 1 : 0
                },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<StockMovementRecord>> ListMovementsByItemAsync(
        IUnitOfWork unitOfWork,
        long itemId,
        DateOnly? fromDate = null,
        DateOnly? toDate = null,
        bool includeReversed = true,
        CancellationToken cancellationToken = default)
    {
        string? fromDateSql = FormatOptionalDate(fromDate);
        string? toDateSql = FormatOptionalDate(toDate);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "StockLedger.ListMovementsByItem",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<StockMovementRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectMovementsByItemSql,
                new
                {
                    ItemId = itemId,
                    FromDate = fromDateSql,
                    ToDate = toDateSql,
                    IncludeReversed = includeReversed ? 1 : 0
                },
                ct),
            cancellationToken);
    }

    public Task<StockLotRecord?> GetLotByIdAsync(
        string companyId,
        long stockLotId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "StockLedger.GetLotById",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<StockLotRecord>(
                conn,
                transaction: null,
                SelectLotByIdSql,
                new { StockLotId = stockLotId },
                ct),
            cancellationToken);
    }

    public Task<StockLotRecord?> GetLotByIdAsync(
        IUnitOfWork unitOfWork,
        long stockLotId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "StockLedger.GetLotById",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<StockLotRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectLotByIdSql,
                new { StockLotId = stockLotId },
                ct),
            cancellationToken);
    }

    public Task<StockLotRecord?> GetLotBySourceMovementAsync(
        string companyId,
        long sourceMovementId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "StockLedger.GetLotBySourceMovement",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<StockLotRecord>(
                conn,
                transaction: null,
                SelectLotBySourceMovementSql,
                new { SourceMovementId = sourceMovementId },
                ct),
            cancellationToken);
    }

    public Task<StockLotRecord?> GetLotBySourceMovementAsync(
        IUnitOfWork unitOfWork,
        long sourceMovementId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "StockLedger.GetLotBySourceMovement",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<StockLotRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectLotBySourceMovementSql,
                new { SourceMovementId = sourceMovementId },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<StockLotRecord>> ListOpenLotsFifoAsync(
        string companyId,
        long itemId,
        DateOnly? receivedOnOrBefore = null,
        CancellationToken cancellationToken = default)
    {
        string? receivedOnOrBeforeSql = FormatOptionalDate(receivedOnOrBefore);

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "StockLedger.ListOpenLotsFifo",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<StockLotRecord>(
                conn,
                transaction: null,
                SelectOpenLotsFifoSql,
                new
                {
                    ItemId = itemId,
                    ReceivedOnOrBefore = receivedOnOrBeforeSql
                },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<StockLotRecord>> ListOpenLotsFifoAsync(
        IUnitOfWork unitOfWork,
        long itemId,
        DateOnly? receivedOnOrBefore = null,
        CancellationToken cancellationToken = default)
    {
        string? receivedOnOrBeforeSql = FormatOptionalDate(receivedOnOrBefore);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "StockLedger.ListOpenLotsFifo",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<StockLotRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectOpenLotsFifoSql,
                new
                {
                    ItemId = itemId,
                    ReceivedOnOrBefore = receivedOnOrBeforeSql
                },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<StockLotAllocationRecord>> ListAllocationsByMovementAsync(
        string companyId,
        long movementId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "StockLedger.ListAllocationsByMovement",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<StockLotAllocationRecord>(
                conn,
                transaction: null,
                SelectAllocationsByMovementSql,
                new { MovementId = movementId },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<StockLotAllocationRecord>> ListAllocationsByMovementAsync(
        IUnitOfWork unitOfWork,
        long movementId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "StockLedger.ListAllocationsByMovement",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<StockLotAllocationRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectAllocationsByMovementSql,
                new { MovementId = movementId },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<StockLotAllocationRecord>> ListAllocationsByLotAsync(
        string companyId,
        long stockLotId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "StockLedger.ListAllocationsByLot",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<StockLotAllocationRecord>(
                conn,
                transaction: null,
                SelectAllocationsByLotSql,
                new { StockLotId = stockLotId },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<StockLotAllocationRecord>> ListAllocationsByLotAsync(
        IUnitOfWork unitOfWork,
        long stockLotId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "StockLedger.ListAllocationsByLot",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<StockLotAllocationRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectAllocationsByLotSql,
                new { StockLotId = stockLotId },
                ct),
            cancellationToken);
    }

    public Task<DateOnly?> GetLatestActiveAllocationDateAsync(
        string companyId,
        long itemId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "StockLedger.GetLatestActiveAllocationDate",
            async (conn, ct) =>
            {
                string? rawDate = await DapperRepositoryHelper.ExecuteScalarAsync<string?>(
                    conn,
                    transaction: null,
                    SelectLatestActiveAllocationDateSql,
                    new { ItemId = itemId },
                    ct).ConfigureAwait(false);

                return ParseOptionalDate(rawDate);
            },
            cancellationToken);
    }

    public Task<DateOnly?> GetLatestActiveAllocationDateAsync(
        IUnitOfWork unitOfWork,
        long itemId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "StockLedger.GetLatestActiveAllocationDate",
            requireActiveTransaction: false,
            async (ctx, ct) =>
            {
                string? rawDate = await DapperRepositoryHelper.ExecuteScalarAsync<string?>(
                    ctx.Connection,
                    ctx.Transaction,
                    SelectLatestActiveAllocationDateSql,
                    new { ItemId = itemId },
                    ct).ConfigureAwait(false);

                return ParseOptionalDate(rawDate);
            },
            cancellationToken);
    }

    private static async Task<T> ExecuteInSavepointAsync<T>(
        ISqliteTransactionContext ctx,
        string savepointName,
        Func<CancellationToken, Task<T>> work,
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
            T result = await work(cancellationToken).ConfigureAwait(false);

            await DapperRepositoryHelper.ExecuteNonQueryAsync(
                ctx.Connection,
                ctx.Transaction,
                $"RELEASE SAVEPOINT {savepointName};",
                parameters: null,
                cancellationToken).ConfigureAwait(false);

            return result;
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

    private static void ValidateMovement(StockMovementRecord movement)
    {
        Guard.NotNull(movement);
        Guard.NotNull(movement.Notes);
        _ = SqlEnumCodec.ToSql(movement.MovementType);
        _ = SqlEnumCodec.ToSql(movement.SourceType);

        if (movement.IsReversed)
        {
            throw new ArgumentException(
                "New stock movements must be appended with IsReversed = false.",
                nameof(movement));
        }
    }

    private static void ValidateAllocation(StockLotAllocationRecord allocation)
    {
        Guard.NotNull(allocation);
        _ = SqlEnumCodec.ToSql(allocation.AllocationKind);
    }

    private static string? FormatOptionalDate(DateOnly? date)
    {
        return date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private static DateOnly? ParseOptionalDate(string? rawDate)
    {
        return string.IsNullOrEmpty(rawDate)
            ? null
            : DateOnly.ParseExact(rawDate, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    }
}

