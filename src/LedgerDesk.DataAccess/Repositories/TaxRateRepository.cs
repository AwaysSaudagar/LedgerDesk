using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Transactions;

namespace LedgerDesk.DataAccess.Repositories;

/// <summary>
/// Dapper-backed repository for effective-dated <c>tax_rates</c>.
/// </summary>
public sealed class TaxRateRepository : ITaxRateRepository
{
    private const string SelectColumns = """
        SELECT
            tax_rate_id             AS TaxRateId,
            tax_name                AS TaxName,
            tax_type                AS TaxType,
            tax_percentage_scaled   AS TaxPercentage,
            cgst_percentage_scaled  AS CgstPercentage,
            sgst_percentage_scaled  AS SgstPercentage,
            igst_percentage_scaled  AS IgstPercentage,
            cess_percentage_scaled  AS CessPercentage,
            hsn_sac_code            AS HsnSacCode,
            effective_from          AS EffectiveFrom,
            effective_to            AS EffectiveTo,
            is_active               AS IsActive,
            source_reference        AS SourceReference,
            created_at              AS CreatedAtUtc
        FROM tax_rates
        """;

    private const string SelectByIdSql = SelectColumns + " WHERE tax_rate_id = @TaxRateId;";

    private const string SelectAllActiveOnlySql = SelectColumns + "\n" + """
        WHERE is_active = 1
        ORDER BY tax_type ASC, tax_percentage_scaled ASC, effective_from ASC, tax_rate_id ASC;
        """;

    private const string SelectAllIncludingInactiveSql = SelectColumns + "\n" + """
        ORDER BY tax_type ASC, tax_percentage_scaled ASC, effective_from ASC, tax_rate_id ASC;
        """;

    private const string SelectEffectiveAllTypesActiveOnlySql = SelectColumns + "\n" + """
        WHERE effective_from <= @AsOfDate
          AND (effective_to IS NULL OR effective_to >= @AsOfDate)
          AND is_active = 1
        ORDER BY tax_type ASC, tax_percentage_scaled ASC, effective_from DESC, tax_rate_id DESC;
        """;

    private const string SelectEffectiveAllTypesIncludingInactiveSql = SelectColumns + "\n" + """
        WHERE effective_from <= @AsOfDate
          AND (effective_to IS NULL OR effective_to >= @AsOfDate)
        ORDER BY tax_type ASC, tax_percentage_scaled ASC, effective_from DESC, tax_rate_id DESC;
        """;

    private const string SelectEffectiveByTypeActiveOnlySql = SelectColumns + "\n" + """
        WHERE tax_type = @TaxType
          AND effective_from <= @AsOfDate
          AND (effective_to IS NULL OR effective_to >= @AsOfDate)
          AND is_active = 1
        ORDER BY tax_percentage_scaled ASC, effective_from DESC, tax_rate_id DESC;
        """;

    private const string SelectEffectiveByTypeIncludingInactiveSql = SelectColumns + "\n" + """
        WHERE tax_type = @TaxType
          AND effective_from <= @AsOfDate
          AND (effective_to IS NULL OR effective_to >= @AsOfDate)
        ORDER BY tax_percentage_scaled ASC, effective_from DESC, tax_rate_id DESC;
        """;

    private const string InsertSql = """
        INSERT INTO tax_rates (
            tax_name,
            tax_type,
            tax_percentage_scaled,
            cgst_percentage_scaled,
            sgst_percentage_scaled,
            igst_percentage_scaled,
            cess_percentage_scaled,
            hsn_sac_code,
            effective_from,
            effective_to,
            is_active,
            source_reference,
            created_at
        )
        VALUES (
            @TaxName,
            @TaxType,
            @TaxPercentage,
            @CgstPercentage,
            @SgstPercentage,
            @IgstPercentage,
            @CessPercentage,
            @HsnSacCode,
            @EffectiveFrom,
            @EffectiveTo,
            @IsActive,
            @SourceReference,
            @CreatedAtUtc
        );
        SELECT last_insert_rowid();
        """;

    private const string UpdateSql = """
        UPDATE tax_rates
        SET
            tax_name                = @TaxName,
            tax_type                = @TaxType,
            tax_percentage_scaled   = @TaxPercentage,
            cgst_percentage_scaled  = @CgstPercentage,
            sgst_percentage_scaled  = @SgstPercentage,
            igst_percentage_scaled  = @IgstPercentage,
            cess_percentage_scaled  = @CessPercentage,
            hsn_sac_code            = @HsnSacCode,
            effective_from          = @EffectiveFrom,
            effective_to            = @EffectiveTo,
            is_active               = @IsActive,
            source_reference        = @SourceReference
        WHERE tax_rate_id = @TaxRateId;
        """;

    private const string SetActiveSql = """
        UPDATE tax_rates
        SET is_active = @IsActive
        WHERE tax_rate_id = @TaxRateId;
        """;

    private readonly SqliteUnitOfWorkFactory _unitOfWorkFactory;

    public TaxRateRepository(SqliteUnitOfWorkFactory unitOfWorkFactory)
    {
        _unitOfWorkFactory = Guard.NotNull(unitOfWorkFactory);
        DapperRepositoryHelper.EnsureTypeHandlersRegistered();
    }

    public Task<long> CreateAsync(
        IUnitOfWork unitOfWork,
        TaxRateRecord taxRate,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(taxRate);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "TaxRate.Create",
            requireActiveTransaction: true,
            (ctx, ct) => DapperRepositoryHelper.ExecuteScalarAsync<long>(
                ctx.Connection,
                ctx.Transaction,
                InsertSql,
                taxRate,
                ct),
            cancellationToken);
    }

    public Task<bool> UpdateAsync(
        IUnitOfWork unitOfWork,
        TaxRateRecord taxRate,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(taxRate);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "TaxRate.Update",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    UpdateSql,
                    taxRate,
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<bool> SetActiveAsync(
        IUnitOfWork unitOfWork,
        long taxRateId,
        bool isActive,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "TaxRate.SetActive",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    SetActiveSql,
                    new
                    {
                        TaxRateId = taxRateId,
                        IsActive = isActive
                    },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<TaxRateRecord?> GetByIdAsync(
        string companyId,
        long taxRateId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "TaxRate.GetById",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<TaxRateRecord>(
                conn,
                transaction: null,
                SelectByIdSql,
                new { TaxRateId = taxRateId },
                ct),
            cancellationToken);
    }

    public Task<TaxRateRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long taxRateId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "TaxRate.GetById",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<TaxRateRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectByIdSql,
                new { TaxRateId = taxRateId },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<TaxRateRecord>> ListAllAsync(
        string companyId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        string sql = includeInactive ? SelectAllIncludingInactiveSql : SelectAllActiveOnlySql;

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "TaxRate.ListAll",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<TaxRateRecord>(
                conn,
                transaction: null,
                sql,
                parameters: null,
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<TaxRateRecord>> ListAllAsync(
        IUnitOfWork unitOfWork,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        string sql = includeInactive ? SelectAllIncludingInactiveSql : SelectAllActiveOnlySql;

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "TaxRate.ListAll",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<TaxRateRecord>(
                ctx.Connection,
                ctx.Transaction,
                sql,
                parameters: null,
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<TaxRateRecord>> ListEffectiveAsync(
        string companyId,
        DateOnly asOfDate,
        GstTaxType? taxType = null,
        bool activeOnly = true,
        CancellationToken cancellationToken = default)
    {
        (string sql, object parameters) = BuildEffectiveQuery(asOfDate, taxType, activeOnly);

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "TaxRate.ListEffective",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<TaxRateRecord>(
                conn,
                transaction: null,
                sql,
                parameters,
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<TaxRateRecord>> ListEffectiveAsync(
        IUnitOfWork unitOfWork,
        DateOnly asOfDate,
        GstTaxType? taxType = null,
        bool activeOnly = true,
        CancellationToken cancellationToken = default)
    {
        (string sql, object parameters) = BuildEffectiveQuery(asOfDate, taxType, activeOnly);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "TaxRate.ListEffective",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<TaxRateRecord>(
                ctx.Connection,
                ctx.Transaction,
                sql,
                parameters,
                ct),
            cancellationToken);
    }

    private static (string Sql, object Parameters) BuildEffectiveQuery(
        DateOnly asOfDate,
        GstTaxType? taxType,
        bool activeOnly)
    {
        if (taxType.HasValue)
        {
            string sql = activeOnly
                ? SelectEffectiveByTypeActiveOnlySql
                : SelectEffectiveByTypeIncludingInactiveSql;
            return (sql, new { AsOfDate = asOfDate, TaxType = taxType.Value });
        }

        string allTypesSql = activeOnly
            ? SelectEffectiveAllTypesActiveOnlySql
            : SelectEffectiveAllTypesIncludingInactiveSql;
        return (allTypesSql, new { AsOfDate = asOfDate });
    }
}

