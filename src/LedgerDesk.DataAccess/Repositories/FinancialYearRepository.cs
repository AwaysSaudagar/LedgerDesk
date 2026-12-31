using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Transactions;

namespace LedgerDesk.DataAccess.Repositories;

/// <summary>
/// Dapper-backed repository for <c>financial_years</c>.
/// </summary>
public sealed class FinancialYearRepository : IFinancialYearRepository
{
    private const string SelectColumns = """
        SELECT
            financial_year_id   AS FinancialYearId,
            label               AS Label,
            start_date          AS StartDate,
            end_date            AS EndDate,
            status              AS Status,
            lock_date           AS LockDate,
            is_default          AS IsDefault,
            created_at          AS CreatedAtUtc,
            updated_at          AS UpdatedAtUtc
        FROM financial_years
        """;

    private const string SelectByIdSql = SelectColumns + " WHERE financial_year_id = @FinancialYearId;";
    private const string SelectByLabelSql = SelectColumns + " WHERE label = @Label;";
    private const string SelectDefaultSql = SelectColumns + " WHERE is_default = 1 LIMIT 1;";
    private const string SelectByDateSql = SelectColumns + " WHERE start_date <= @Date AND end_date >= @Date LIMIT 1;";
    private const string SelectAllSql = SelectColumns + " ORDER BY start_date ASC, financial_year_id ASC;";

    private const string InsertSql = """
        INSERT INTO financial_years (
            label,
            start_date,
            end_date,
            status,
            lock_date,
            is_default,
            created_at,
            updated_at
        )
        VALUES (
            @Label,
            @StartDate,
            @EndDate,
            @Status,
            @LockDate,
            @IsDefault,
            @CreatedAtUtc,
            @UpdatedAtUtc
        );
        SELECT last_insert_rowid();
        """;

    private const string UpdateMetadataSql = """
        UPDATE financial_years
        SET
            label       = @Label,
            start_date  = @StartDate,
            end_date    = @EndDate,
            updated_at  = @UpdatedAtUtc
        WHERE financial_year_id = @FinancialYearId;
        """;

    private const string SetStatusSql = """
        UPDATE financial_years
        SET
            status      = @Status,
            lock_date   = @LockDate,
            updated_at  = @UpdatedAtUtc
        WHERE financial_year_id = @FinancialYearId;
        """;

    private const string TargetExistsSql = """
        SELECT 1
        FROM financial_years
        WHERE financial_year_id = @FinancialYearId
        LIMIT 1;
        """;

    private const string ClearOtherDefaultsSql = """
        UPDATE financial_years
        SET
            is_default  = 0,
            updated_at  = @UpdatedAtUtc
        WHERE is_default = 1
          AND financial_year_id <> @FinancialYearId;
        """;

    private const string SetTargetDefaultSql = """
        UPDATE financial_years
        SET
            is_default  = 1,
            updated_at  = @UpdatedAtUtc
        WHERE financial_year_id = @FinancialYearId;
        """;

    private const string SelectActivitySummarySql = """
        WITH activity_dates(activity_date) AS (
            SELECT voucher_date FROM vouchers WHERE financial_year_id = @FinancialYearId
            UNION ALL
            SELECT payment_date FROM payments WHERE financial_year_id = @FinancialYearId
            UNION ALL
            SELECT transfer_date FROM bank_transfers WHERE financial_year_id = @FinancialYearId
            UNION ALL
            SELECT adjustment_date FROM stock_adjustments WHERE financial_year_id = @FinancialYearId
            UNION ALL
            SELECT movement_date FROM stock_movements WHERE financial_year_id = @FinancialYearId
            UNION ALL
            SELECT entry_date FROM journal_entries WHERE financial_year_id = @FinancialYearId
            UNION ALL
            SELECT withholding_recognition_date FROM withholding_events WHERE financial_year_id = @FinancialYearId
        )
        SELECT
            (SELECT MIN(activity_date) FROM activity_dates) AS EarliestActivityDate,
            (SELECT MAX(activity_date) FROM activity_dates) AS LatestActivityDate,
            (SELECT COUNT(*) FROM vouchers           WHERE financial_year_id = @FinancialYearId AND status IN ('Draft', 'Validated')) AS UnpostedVoucherCount,
            (SELECT COUNT(*) FROM payments           WHERE financial_year_id = @FinancialYearId AND status IN ('Draft', 'Validated')) AS UnpostedPaymentCount,
            (SELECT COUNT(*) FROM bank_transfers     WHERE financial_year_id = @FinancialYearId AND status IN ('Draft', 'Validated')) AS UnpostedBankTransferCount,
            (SELECT COUNT(*) FROM stock_adjustments  WHERE financial_year_id = @FinancialYearId AND status IN ('Draft', 'Validated')) AS UnpostedStockAdjustmentCount,
            (SELECT COUNT(*) FROM journal_entries    WHERE financial_year_id = @FinancialYearId AND status = 'Draft')                 AS DraftJournalEntryCount,
            (SELECT COUNT(*) FROM withholding_events WHERE financial_year_id = @FinancialYearId AND status = 'Draft')                 AS DraftWithholdingEventCount
        FROM financial_years fy
        WHERE fy.financial_year_id = @FinancialYearId
        LIMIT 1;
        """;

    private readonly SqliteUnitOfWorkFactory _unitOfWorkFactory;

    public FinancialYearRepository(SqliteUnitOfWorkFactory unitOfWorkFactory)
    {
        _unitOfWorkFactory = Guard.NotNull(unitOfWorkFactory);
        DapperRepositoryHelper.EnsureTypeHandlersRegistered();
    }

    public Task<long> CreateAsync(
        IUnitOfWork unitOfWork,
        FinancialYearRecord financialYear,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(financialYear);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "FinancialYear.Create",
            requireActiveTransaction: true,
            (ctx, ct) => DapperRepositoryHelper.ExecuteScalarAsync<long>(
                ctx.Connection,
                ctx.Transaction,
                InsertSql,
                financialYear,
                ct),
            cancellationToken);
    }

    public Task<bool> UpdateMetadataAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        string label,
        DateOnly startDate,
        DateOnly endDate,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNullOrWhiteSpace(label);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "FinancialYear.UpdateMetadata",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    UpdateMetadataSql,
                    new
                    {
                        FinancialYearId = financialYearId,
                        Label = label,
                        StartDate = startDate,
                        EndDate = endDate,
                        UpdatedAtUtc = updatedAtUtc
                    },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<bool> SetStatusAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        FinancialYearStatus status,
        DateOnly? lockDate,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "FinancialYear.SetStatus",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    SetStatusSql,
                    new
                    {
                        FinancialYearId = financialYearId,
                        Status = status,
                        LockDate = lockDate,
                        UpdatedAtUtc = updatedAtUtc
                    },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<bool> SetDefaultAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "FinancialYear.SetDefault",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                // Verify target exists BEFORE clearing any existing default so an invalid ID
                // never removes the company's current default financial year.
                long? exists = await DapperRepositoryHelper.ExecuteScalarAsync<long?>(
                    ctx.Connection,
                    ctx.Transaction,
                    TargetExistsSql,
                    new { FinancialYearId = financialYearId },
                    ct).ConfigureAwait(false);

                if (!exists.HasValue)
                {
                    return false;
                }

                await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    ClearOtherDefaultsSql,
                    new
                    {
                        FinancialYearId = financialYearId,
                        UpdatedAtUtc = updatedAtUtc
                    },
                    ct).ConfigureAwait(false);

                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    SetTargetDefaultSql,
                    new
                    {
                        FinancialYearId = financialYearId,
                        UpdatedAtUtc = updatedAtUtc
                    },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<FinancialYearRecord?> GetByIdAsync(
        string companyId,
        long financialYearId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "FinancialYear.GetById",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<FinancialYearRecord>(
                conn,
                transaction: null,
                SelectByIdSql,
                new { FinancialYearId = financialYearId },
                ct),
            cancellationToken);
    }

    public Task<FinancialYearRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "FinancialYear.GetById",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<FinancialYearRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectByIdSql,
                new { FinancialYearId = financialYearId },
                ct),
            cancellationToken);
    }

    public Task<FinancialYearRecord?> GetByLabelAsync(
        string companyId,
        string label,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNullOrWhiteSpace(label);

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "FinancialYear.GetByLabel",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<FinancialYearRecord>(
                conn,
                transaction: null,
                SelectByLabelSql,
                new { Label = label },
                ct),
            cancellationToken);
    }

    public Task<FinancialYearRecord?> GetByLabelAsync(
        IUnitOfWork unitOfWork,
        string label,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNullOrWhiteSpace(label);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "FinancialYear.GetByLabel",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<FinancialYearRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectByLabelSql,
                new { Label = label },
                ct),
            cancellationToken);
    }

    public Task<FinancialYearRecord?> GetDefaultAsync(
        string companyId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "FinancialYear.GetDefault",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<FinancialYearRecord>(
                conn,
                transaction: null,
                SelectDefaultSql,
                parameters: null,
                ct),
            cancellationToken);
    }

    public Task<FinancialYearRecord?> GetDefaultAsync(
        IUnitOfWork unitOfWork,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "FinancialYear.GetDefault",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<FinancialYearRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectDefaultSql,
                parameters: null,
                ct),
            cancellationToken);
    }

    public Task<FinancialYearRecord?> GetByDateAsync(
        string companyId,
        DateOnly targetDate,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "FinancialYear.GetByDate",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<FinancialYearRecord>(
                conn,
                transaction: null,
                SelectByDateSql,
                new { Date = targetDate },
                ct),
            cancellationToken);
    }

    public Task<FinancialYearRecord?> GetByDateAsync(
        IUnitOfWork unitOfWork,
        DateOnly targetDate,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "FinancialYear.GetByDate",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<FinancialYearRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectByDateSql,
                new { Date = targetDate },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<FinancialYearRecord>> ListAllAsync(
        string companyId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "FinancialYear.ListAll",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<FinancialYearRecord>(
                conn,
                transaction: null,
                SelectAllSql,
                parameters: null,
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<FinancialYearRecord>> ListAllAsync(
        IUnitOfWork unitOfWork,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "FinancialYear.ListAll",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<FinancialYearRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectAllSql,
                parameters: null,
                ct),
            cancellationToken);
    }

    public Task<FinancialYearActivitySummaryRecord?> GetActivitySummaryAsync(
        string companyId,
        long financialYearId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "FinancialYear.GetActivitySummary",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<FinancialYearActivitySummaryRecord>(
                conn,
                transaction: null,
                SelectActivitySummarySql,
                new { FinancialYearId = financialYearId },
                ct),
            cancellationToken);
    }

    public Task<FinancialYearActivitySummaryRecord?> GetActivitySummaryAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "FinancialYear.GetActivitySummary",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<FinancialYearActivitySummaryRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectActivitySummarySql,
                new { FinancialYearId = financialYearId },
                ct),
            cancellationToken);
    }
}

