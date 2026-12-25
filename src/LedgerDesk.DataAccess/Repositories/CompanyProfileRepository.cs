using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Transactions;

namespace LedgerDesk.DataAccess.Repositories;

/// <summary>
/// Dapper-backed repository for the singleton <c>company_profile</c> row (<c>profile_id = 1</c>).
/// </summary>
public sealed class CompanyProfileRepository : ICompanyProfileRepository
{
    private const string SelectProfileSql = """
        SELECT
            profile_id              AS ProfileId,
            company_name            AS CompanyName,
            trade_name              AS TradeName,
            entity_type             AS EntityType,
            prior_fy_turnover_band  AS PriorFyTurnoverBand,
            address_line1           AS AddressLine1,
            address_line2           AS AddressLine2,
            city                    AS City,
            postal_code             AS PostalCode,
            state_name              AS StateName,
            state_code              AS StateCode,
            country_code            AS CountryCode,
            gst_registration_type   AS GstRegistrationType,
            aato_tier               AS AatoTier,
            gstin                   AS Gstin,
            pan                     AS Pan,
            tan                     AS Tan,
            default_currency_code   AS DefaultCurrencyCode,
            currency_display_scale  AS CurrencyDisplayScale,
            fy_start_month          AS FyStartMonth,
            invoice_display_json    AS InvoiceDisplayJson,
            created_at              AS CreatedAtUtc,
            updated_at              AS UpdatedAtUtc
        FROM company_profile
        WHERE profile_id = 1;
        """;

    private const string UpsertProfileSql = """
        INSERT INTO company_profile (
            profile_id,
            company_name,
            trade_name,
            entity_type,
            prior_fy_turnover_band,
            address_line1,
            address_line2,
            city,
            postal_code,
            state_name,
            state_code,
            country_code,
            gst_registration_type,
            aato_tier,
            gstin,
            pan,
            tan,
            default_currency_code,
            currency_display_scale,
            fy_start_month,
            invoice_display_json,
            created_at,
            updated_at
        )
        VALUES (
            1,
            @CompanyName,
            @TradeName,
            @EntityType,
            @PriorFyTurnoverBand,
            @AddressLine1,
            @AddressLine2,
            @City,
            @PostalCode,
            @StateName,
            @StateCode,
            @CountryCode,
            @GstRegistrationType,
            @AatoTier,
            @Gstin,
            @Pan,
            @Tan,
            @DefaultCurrencyCode,
            @CurrencyDisplayScale,
            @FyStartMonth,
            @InvoiceDisplayJson,
            @CreatedAtUtc,
            @UpdatedAtUtc
        )
        ON CONFLICT(profile_id) DO UPDATE SET
            company_name            = excluded.company_name,
            trade_name              = excluded.trade_name,
            entity_type             = excluded.entity_type,
            prior_fy_turnover_band  = excluded.prior_fy_turnover_band,
            address_line1           = excluded.address_line1,
            address_line2           = excluded.address_line2,
            city                    = excluded.city,
            postal_code             = excluded.postal_code,
            state_name              = excluded.state_name,
            state_code              = excluded.state_code,
            country_code            = excluded.country_code,
            gst_registration_type   = excluded.gst_registration_type,
            aato_tier               = excluded.aato_tier,
            gstin                   = excluded.gstin,
            pan                     = excluded.pan,
            tan                     = excluded.tan,
            default_currency_code   = excluded.default_currency_code,
            currency_display_scale  = excluded.currency_display_scale,
            fy_start_month          = excluded.fy_start_month,
            invoice_display_json    = excluded.invoice_display_json,
            updated_at              = excluded.updated_at;
        """;

    private readonly SqliteUnitOfWorkFactory _unitOfWorkFactory;

    public CompanyProfileRepository(SqliteUnitOfWorkFactory unitOfWorkFactory)
    {
        _unitOfWorkFactory = Guard.NotNull(unitOfWorkFactory);
        DapperRepositoryHelper.EnsureTypeHandlersRegistered();
    }

    public Task<CompanyProfileRecord?> GetAsync(
        string companyId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "CompanyProfile.Get",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<CompanyProfileRecord>(
                conn,
                transaction: null,
                SelectProfileSql,
                parameters: null,
                ct),
            cancellationToken);
    }

    public Task<CompanyProfileRecord?> GetAsync(
        IUnitOfWork unitOfWork,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "CompanyProfile.Get",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<CompanyProfileRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectProfileSql,
                parameters: null,
                ct),
            cancellationToken);
    }

    public Task UpsertAsync(
        IUnitOfWork unitOfWork,
        CompanyProfileRecord profile,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(profile);

        if (profile.ProfileId != 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(profile),
                profile.ProfileId,
                "CompanyProfileRecord.ProfileId must be 1 for the singleton company_profile row.");
        }

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "CompanyProfile.Upsert",
            requireActiveTransaction: true,
            (ctx, ct) => DapperRepositoryHelper.ExecuteNonQueryAsync(
                ctx.Connection,
                ctx.Transaction,
                UpsertProfileSql,
                profile,
                ct),
            cancellationToken);
    }
}

