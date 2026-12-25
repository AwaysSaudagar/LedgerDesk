using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Transactions;

namespace LedgerDesk.DataAccess.Repositories;

/// <summary>
/// Dapper-backed repository for <c>units</c>.
/// </summary>
public sealed class UnitRepository : IUnitRepository
{
    private const string SelectColumns = """
        SELECT
            unit_id         AS UnitId,
            unit_code       AS UnitCode,
            unit_name       AS UnitName,
            gst_uqc         AS GstUqc,
            decimal_places  AS DecimalPlaces,
            is_active       AS IsActive
        FROM units
        """;

    private const string SelectByIdSql = SelectColumns + " WHERE unit_id = @UnitId;";
    private const string SelectByCodeSql = SelectColumns + " WHERE unit_code = @UnitCode;";

    private const string SelectAllActiveOnlySql = SelectColumns + "\n" + """
        WHERE is_active = 1
        ORDER BY unit_code ASC, unit_id ASC;
        """;

    private const string SelectAllIncludingInactiveSql = SelectColumns + "\n" + """
        ORDER BY unit_code ASC, unit_id ASC;
        """;

    private const string InsertSql = """
        INSERT INTO units (
            unit_code,
            unit_name,
            gst_uqc,
            decimal_places,
            is_active
        )
        VALUES (
            @UnitCode,
            @UnitName,
            @GstUqc,
            @DecimalPlaces,
            @IsActive
        );
        SELECT last_insert_rowid();
        """;

    private const string UpdateSql = """
        UPDATE units
        SET
            unit_code       = @UnitCode,
            unit_name       = @UnitName,
            gst_uqc         = @GstUqc,
            decimal_places  = @DecimalPlaces,
            is_active       = @IsActive
        WHERE unit_id = @UnitId;
        """;

    private const string SetActiveSql = """
        UPDATE units
        SET is_active = @IsActive
        WHERE unit_id = @UnitId;
        """;

    private readonly SqliteUnitOfWorkFactory _unitOfWorkFactory;

    public UnitRepository(SqliteUnitOfWorkFactory unitOfWorkFactory)
    {
        _unitOfWorkFactory = Guard.NotNull(unitOfWorkFactory);
        DapperRepositoryHelper.EnsureTypeHandlersRegistered();
    }

    public Task<long> CreateAsync(
        IUnitOfWork unitOfWork,
        UnitRecord unit,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(unit);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Unit.Create",
            requireActiveTransaction: true,
            (ctx, ct) => DapperRepositoryHelper.ExecuteScalarAsync<long>(
                ctx.Connection,
                ctx.Transaction,
                InsertSql,
                unit,
                ct),
            cancellationToken);
    }

    public Task<bool> UpdateAsync(
        IUnitOfWork unitOfWork,
        UnitRecord unit,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(unit);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Unit.Update",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    UpdateSql,
                    unit,
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<bool> SetActiveAsync(
        IUnitOfWork unitOfWork,
        long unitId,
        bool isActive,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Unit.SetActive",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    SetActiveSql,
                    new
                    {
                        UnitId = unitId,
                        IsActive = isActive
                    },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<UnitRecord?> GetByIdAsync(
        string companyId,
        long unitId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "Unit.GetById",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<UnitRecord>(
                conn,
                transaction: null,
                SelectByIdSql,
                new { UnitId = unitId },
                ct),
            cancellationToken);
    }

    public Task<UnitRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long unitId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Unit.GetById",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<UnitRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectByIdSql,
                new { UnitId = unitId },
                ct),
            cancellationToken);
    }

    public Task<UnitRecord?> GetByCodeAsync(
        string companyId,
        string unitCode,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNullOrWhiteSpace(unitCode);

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "Unit.GetByCode",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<UnitRecord>(
                conn,
                transaction: null,
                SelectByCodeSql,
                new { UnitCode = unitCode },
                ct),
            cancellationToken);
    }

    public Task<UnitRecord?> GetByCodeAsync(
        IUnitOfWork unitOfWork,
        string unitCode,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNullOrWhiteSpace(unitCode);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Unit.GetByCode",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<UnitRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectByCodeSql,
                new { UnitCode = unitCode },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<UnitRecord>> ListAllAsync(
        string companyId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        string sql = includeInactive ? SelectAllIncludingInactiveSql : SelectAllActiveOnlySql;

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "Unit.ListAll",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<UnitRecord>(
                conn,
                transaction: null,
                sql,
                parameters: null,
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<UnitRecord>> ListAllAsync(
        IUnitOfWork unitOfWork,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        string sql = includeInactive ? SelectAllIncludingInactiveSql : SelectAllActiveOnlySql;

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Unit.ListAll",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<UnitRecord>(
                ctx.Connection,
                ctx.Transaction,
                sql,
                parameters: null,
                ct),
            cancellationToken);
    }
}

