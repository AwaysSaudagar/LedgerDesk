using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Mapping;
using LedgerDesk.Persistence.Transactions;

namespace LedgerDesk.DataAccess.Repositories;

/// <summary>
/// Dapper-backed repository for 23-column <c>parties</c> rows (<c>DEC-P93B3-01</c>).
/// </summary>
public sealed class PartyRepository : IPartyRepository
{
    private const string SelectColumns = """
        SELECT
            party_id                        AS PartyId,
            party_code                      AS PartyCode,
            party_name                      AS PartyName,
            party_role                      AS PartyRole,
            entity_type                     AS EntityType,
            residency_status                AS ResidencyStatus,
            gst_registration_type           AS GstRegistrationType,
            gstin                           AS Gstin,
            pan                             AS Pan,
            pan_status                      AS PanStatus,
            state_name                      AS StateName,
            state_code                      AS StateCode,
            phone                           AS Phone,
            email                           AS Email,
            billing_address                 AS BillingAddress,
            shipping_address                AS ShippingAddress,
            credit_limit_money_scaled       AS CreditLimit,
            credit_days                     AS CreditDays,
            opening_balance_money_scaled    AS OpeningBalance,
            opening_balance_date            AS OpeningBalanceDate,
            is_active                       AS IsActive,
            created_at                      AS CreatedAtUtc,
            updated_at                      AS UpdatedAtUtc
        FROM parties
        """;

    private const string SelectByIdSql = SelectColumns + "\nWHERE party_id = @PartyId;";
    private const string SelectByCodeSql = SelectColumns + "\nWHERE party_code = @PartyCode;";

    private const string SelectAllActiveOnlySql = SelectColumns + "\n" + """
        WHERE is_active = 1
        ORDER BY party_name ASC, party_id ASC;
        """;

    private const string SelectAllIncludingInactiveSql = SelectColumns + "\n" + """
        ORDER BY party_name ASC, party_id ASC;
        """;

    private const string SelectByRoleActiveOnlySql = SelectColumns + "\n" + """
        WHERE party_role = @PartyRole
          AND is_active = 1
        ORDER BY party_name ASC, party_id ASC;
        """;

    private const string SelectByRoleIncludingInactiveSql = SelectColumns + "\n" + """
        WHERE party_role = @PartyRole
        ORDER BY party_name ASC, party_id ASC;
        """;

    private const string InsertSql = """
        INSERT INTO parties (
            party_code,
            party_name,
            party_role,
            entity_type,
            residency_status,
            gst_registration_type,
            gstin,
            pan,
            pan_status,
            state_name,
            state_code,
            phone,
            email,
            billing_address,
            shipping_address,
            credit_limit_money_scaled,
            credit_days,
            opening_balance_money_scaled,
            opening_balance_date,
            is_active,
            created_at,
            updated_at
        )
        VALUES (
            @PartyCode,
            @PartyName,
            @PartyRole,
            @EntityType,
            @ResidencyStatus,
            @GstRegistrationType,
            @Gstin,
            @Pan,
            @PanStatus,
            @StateName,
            @StateCode,
            @Phone,
            @Email,
            @BillingAddress,
            @ShippingAddress,
            @CreditLimit,
            @CreditDays,
            @OpeningBalance,
            @OpeningBalanceDate,
            @IsActive,
            @CreatedAtUtc,
            @UpdatedAtUtc
        );
        SELECT last_insert_rowid();
        """;

    private const string UpdateSql = """
        UPDATE parties
        SET
            party_code                      = @PartyCode,
            party_name                      = @PartyName,
            party_role                      = @PartyRole,
            entity_type                     = @EntityType,
            residency_status                = @ResidencyStatus,
            gst_registration_type           = @GstRegistrationType,
            gstin                           = @Gstin,
            pan                             = @Pan,
            pan_status                      = @PanStatus,
            state_name                      = @StateName,
            state_code                      = @StateCode,
            phone                           = @Phone,
            email                           = @Email,
            billing_address                 = @BillingAddress,
            shipping_address                = @ShippingAddress,
            credit_limit_money_scaled       = @CreditLimit,
            credit_days                     = @CreditDays,
            opening_balance_money_scaled    = @OpeningBalance,
            opening_balance_date            = @OpeningBalanceDate,
            is_active                       = @IsActive,
            updated_at                      = @UpdatedAtUtc
        WHERE party_id = @PartyId;
        """;

    private const string SetActiveSql = """
        UPDATE parties
        SET
            is_active   = @IsActive,
            updated_at  = @UpdatedAtUtc
        WHERE party_id = @PartyId;
        """;

    private const string DeleteSql = """
        DELETE FROM parties
        WHERE party_id = @PartyId;
        """;

    private readonly SqliteUnitOfWorkFactory _unitOfWorkFactory;

    public PartyRepository(SqliteUnitOfWorkFactory unitOfWorkFactory)
    {
        _unitOfWorkFactory = Guard.NotNull(unitOfWorkFactory);
        DapperRepositoryHelper.EnsureTypeHandlersRegistered();
    }

    public Task<long> CreateAsync(
        IUnitOfWork unitOfWork,
        PartyRecord party,
        CancellationToken cancellationToken = default)
    {
        ValidateParty(party);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Party.Create",
            requireActiveTransaction: true,
            (ctx, ct) => DapperRepositoryHelper.ExecuteScalarAsync<long>(
                ctx.Connection,
                ctx.Transaction,
                InsertSql,
                party,
                ct),
            cancellationToken);
    }

    public Task<bool> UpdateAsync(
        IUnitOfWork unitOfWork,
        PartyRecord party,
        CancellationToken cancellationToken = default)
    {
        ValidateParty(party);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Party.Update",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (party.PartyId <= 0L)
                {
                    return false;
                }

                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    UpdateSql,
                    party,
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<bool> SetActiveAsync(
        IUnitOfWork unitOfWork,
        long partyId,
        bool isActive,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Party.SetActive",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    SetActiveSql,
                    new
                    {
                        PartyId = partyId,
                        IsActive = isActive,
                        UpdatedAtUtc = updatedAtUtc
                    },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<bool> DeleteIfUnreferencedAsync(
        IUnitOfWork unitOfWork,
        long partyId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Party.DeleteIfUnreferenced",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    DeleteSql,
                    new { PartyId = partyId },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<PartyRecord?> GetByIdAsync(
        string companyId,
        long partyId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "Party.GetById",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<PartyRecord>(
                conn,
                transaction: null,
                SelectByIdSql,
                new { PartyId = partyId },
                ct),
            cancellationToken);
    }

    public Task<PartyRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long partyId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Party.GetById",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<PartyRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectByIdSql,
                new { PartyId = partyId },
                ct),
            cancellationToken);
    }

    public Task<PartyRecord?> GetByCodeAsync(
        string companyId,
        string partyCode,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNullOrWhiteSpace(partyCode);

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "Party.GetByCode",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<PartyRecord>(
                conn,
                transaction: null,
                SelectByCodeSql,
                new { PartyCode = partyCode },
                ct),
            cancellationToken);
    }

    public Task<PartyRecord?> GetByCodeAsync(
        IUnitOfWork unitOfWork,
        string partyCode,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNullOrWhiteSpace(partyCode);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Party.GetByCode",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<PartyRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectByCodeSql,
                new { PartyCode = partyCode },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<PartyRecord>> ListAllAsync(
        string companyId,
        PartyRole? role = null,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        if (role.HasValue)
        {
            _ = SqlEnumCodec.ToSql(role.Value);
        }

        string sql = SelectListSql(role, includeInactive);
        object? parameters = role.HasValue ? new { PartyRole = role.Value } : null;

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "Party.ListAll",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<PartyRecord>(
                conn,
                transaction: null,
                sql,
                parameters,
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<PartyRecord>> ListAllAsync(
        IUnitOfWork unitOfWork,
        PartyRole? role = null,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        if (role.HasValue)
        {
            _ = SqlEnumCodec.ToSql(role.Value);
        }

        string sql = SelectListSql(role, includeInactive);
        object? parameters = role.HasValue ? new { PartyRole = role.Value } : null;

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Party.ListAll",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<PartyRecord>(
                ctx.Connection,
                ctx.Transaction,
                sql,
                parameters,
                ct),
            cancellationToken);
    }

    private static string SelectListSql(PartyRole? role, bool includeInactive)
    {
        return (role.HasValue, includeInactive) switch
        {
            (false, false) => SelectAllActiveOnlySql,
            (false, true) => SelectAllIncludingInactiveSql,
            (true, false) => SelectByRoleActiveOnlySql,
            (true, true) => SelectByRoleIncludingInactiveSql
        };
    }

    private static void ValidateParty(PartyRecord party)
    {
        Guard.NotNull(party);
        Guard.NotNull(party.StateName);
        Guard.NotNull(party.StateCode);
        Guard.NotNull(party.BillingAddress);
        Guard.NotNull(party.ShippingAddress);
        _ = SqlEnumCodec.ToSql(party.PartyRole);
        _ = SqlEnumCodec.ToSql(party.EntityType);
        _ = SqlEnumCodec.ToSql(party.ResidencyStatus);
        _ = SqlEnumCodec.ToSql(party.GstRegistrationType);
        _ = SqlEnumCodec.ToSql(party.PanStatus);
    }
}

