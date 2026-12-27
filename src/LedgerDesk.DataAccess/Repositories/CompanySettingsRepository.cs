using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Mapping;
using LedgerDesk.Persistence.Transactions;

namespace LedgerDesk.DataAccess.Repositories;

/// <summary>
/// Dapper-backed repository for <c>company_settings</c> (<c>DEC-P93B3-01</c>, <c>PO-2</c>).
/// Intentionally omits audit tracking, audit triggers, and sensitive setting-value logging
/// (deferred to Phase 10 Application services).
/// </summary>
public sealed class CompanySettingsRepository : ICompanySettingsRepository
{
    private const string SelectColumns = """
        SELECT
            setting_key     AS SettingKey,
            setting_value   AS SettingValue,
            value_type      AS ValueType,
            updated_at      AS UpdatedAtUtc
        FROM company_settings
        """;

    private const string SelectByKeySql = SelectColumns + "\nWHERE setting_key = @SettingKey;";
    private const string SelectAllSql = SelectColumns + "\nORDER BY setting_key ASC;";

    private const string UpsertSql = """
        INSERT INTO company_settings (
            setting_key,
            setting_value,
            value_type,
            updated_at
        )
        VALUES (
            @SettingKey,
            @SettingValue,
            @ValueType,
            @UpdatedAtUtc
        )
        ON CONFLICT(setting_key) DO UPDATE SET
            setting_value   = excluded.setting_value,
            value_type      = excluded.value_type,
            updated_at      = excluded.updated_at;
        """;

    private const string DeleteSql = """
        DELETE FROM company_settings
        WHERE setting_key = @SettingKey;
        """;

    private readonly SqliteUnitOfWorkFactory _unitOfWorkFactory;

    public CompanySettingsRepository(SqliteUnitOfWorkFactory unitOfWorkFactory)
    {
        _unitOfWorkFactory = Guard.NotNull(unitOfWorkFactory);
        DapperRepositoryHelper.EnsureTypeHandlersRegistered();
    }

    public Task UpsertAsync(
        IUnitOfWork unitOfWork,
        CompanySettingRecord setting,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(setting);
        Guard.NotNullOrWhiteSpace(setting.SettingKey);
        Guard.NotNull(setting.SettingValue);
        _ = SqlEnumCodec.ToSql(setting.ValueType);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "CompanySettings.Upsert",
            requireActiveTransaction: true,
            (ctx, ct) => DapperRepositoryHelper.ExecuteNonQueryAsync(
                ctx.Connection,
                ctx.Transaction,
                UpsertSql,
                setting,
                ct),
            cancellationToken);
    }

    public Task<bool> DeleteAsync(
        IUnitOfWork unitOfWork,
        string settingKey,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNullOrWhiteSpace(settingKey);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "CompanySettings.Delete",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    DeleteSql,
                    new { SettingKey = settingKey },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<CompanySettingRecord?> GetByKeyAsync(
        string companyId,
        string settingKey,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNullOrWhiteSpace(settingKey);

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "CompanySettings.GetByKey",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<CompanySettingRecord>(
                conn,
                transaction: null,
                SelectByKeySql,
                new { SettingKey = settingKey },
                ct),
            cancellationToken);
    }

    public Task<CompanySettingRecord?> GetByKeyAsync(
        IUnitOfWork unitOfWork,
        string settingKey,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNullOrWhiteSpace(settingKey);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "CompanySettings.GetByKey",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<CompanySettingRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectByKeySql,
                new { SettingKey = settingKey },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<CompanySettingRecord>> ListAllAsync(
        string companyId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "CompanySettings.ListAll",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<CompanySettingRecord>(
                conn,
                transaction: null,
                SelectAllSql,
                parameters: null,
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<CompanySettingRecord>> ListAllAsync(
        IUnitOfWork unitOfWork,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "CompanySettings.ListAll",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<CompanySettingRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectAllSql,
                parameters: null,
                ct),
            cancellationToken);
    }
}

