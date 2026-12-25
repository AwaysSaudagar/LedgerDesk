using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Transactions;

namespace LedgerDesk.DataAccess.Repositories;

/// <summary>
/// Dapper-backed repository for structured, effective-dated <c>withholding_tax_rules</c>
/// (<c>TAX-02</c>, <c>TAX-05</c>, <c>TAX-GATE-01</c>).
/// Contains zero hardcoded production statutory rates or seed rows.
/// </summary>
public sealed class WithholdingTaxRuleRepository : IWithholdingTaxRuleRepository
{
    private const string SelectColumns = """
        SELECT
            withholding_rule_id                 AS WithholdingRuleId,
            rule_code                           AS RuleCode,
            statutory_regime                    AS StatutoryRegime,
            tax_kind                            AS TaxKind,
            section_code                        AS SectionCode,
            table_item_ref                      AS TableItemRef,
            nature_classification               AS NatureClassification,
            effective_from                      AS EffectiveFrom,
            effective_to                        AS EffectiveTo,
            payer_eligibility                   AS PayerEligibility,
            payee_eligibility                   AS PayeeEligibility,
            pan_condition                       AS PanCondition,
            trigger_event_type                  AS TriggerEventType,
            threshold_type                      AS ThresholdType,
            threshold_aggregation_period        AS ThresholdAggregationPeriod,
            single_threshold_money_scaled       AS SingleThreshold,
            aggregate_threshold_money_scaled    AS AggregateThreshold,
            calculation_base                    AS CalculationBase,
            rate_percentage_scaled              AS RatePercentage,
            surcharge_applicable                AS SurchargeApplicable,
            cess_applicable                     AS CessApplicable,
            rounding_method                     AS RoundingMethod,
            source_url                          AS SourceUrl,
            source_reference                    AS SourceReference,
            rule_version                        AS RuleVersion,
            review_status                       AS ReviewStatus,
            reviewed_by                         AS ReviewedBy,
            reviewed_at                         AS ReviewedAtUtc,
            is_active                           AS IsActive,
            created_at                          AS CreatedAtUtc
        FROM withholding_tax_rules
        """;

    private const string SelectByIdSql = SelectColumns + " WHERE withholding_rule_id = @WithholdingRuleId;";

    private const string SelectAllActiveOnlySql = SelectColumns + "\n" + """
        WHERE is_active = 1
        ORDER BY rule_code ASC, effective_from DESC, rule_version DESC, withholding_rule_id DESC;
        """;

    private const string SelectAllIncludingInactiveSql = SelectColumns + "\n" + """
        ORDER BY rule_code ASC, effective_from DESC, rule_version DESC, withholding_rule_id DESC;
        """;

    private const string SelectEffectiveAllSectionsActiveOnlySql = SelectColumns + "\n" + """
        WHERE tax_kind = @TaxKind
          AND statutory_regime = @StatutoryRegime
          AND effective_from <= @AsOfDate
          AND (effective_to IS NULL OR effective_to >= @AsOfDate)
          AND is_active = 1
        ORDER BY section_code ASC, effective_from DESC, rule_version DESC, withholding_rule_id DESC;
        """;

    private const string SelectEffectiveAllSectionsIncludingInactiveSql = SelectColumns + "\n" + """
        WHERE tax_kind = @TaxKind
          AND statutory_regime = @StatutoryRegime
          AND effective_from <= @AsOfDate
          AND (effective_to IS NULL OR effective_to >= @AsOfDate)
        ORDER BY section_code ASC, effective_from DESC, rule_version DESC, withholding_rule_id DESC;
        """;

    private const string SelectEffectiveBySectionActiveOnlySql = SelectColumns + "\n" + """
        WHERE tax_kind = @TaxKind
          AND statutory_regime = @StatutoryRegime
          AND section_code = @SectionCode
          AND effective_from <= @AsOfDate
          AND (effective_to IS NULL OR effective_to >= @AsOfDate)
          AND is_active = 1
        ORDER BY effective_from DESC, rule_version DESC, withholding_rule_id DESC;
        """;

    private const string SelectEffectiveBySectionIncludingInactiveSql = SelectColumns + "\n" + """
        WHERE tax_kind = @TaxKind
          AND statutory_regime = @StatutoryRegime
          AND section_code = @SectionCode
          AND effective_from <= @AsOfDate
          AND (effective_to IS NULL OR effective_to >= @AsOfDate)
        ORDER BY effective_from DESC, rule_version DESC, withholding_rule_id DESC;
        """;

    private const string InsertSql = """
        INSERT INTO withholding_tax_rules (
            rule_code,
            statutory_regime,
            tax_kind,
            section_code,
            table_item_ref,
            nature_classification,
            effective_from,
            effective_to,
            payer_eligibility,
            payee_eligibility,
            pan_condition,
            trigger_event_type,
            threshold_type,
            threshold_aggregation_period,
            single_threshold_money_scaled,
            aggregate_threshold_money_scaled,
            calculation_base,
            rate_percentage_scaled,
            surcharge_applicable,
            cess_applicable,
            rounding_method,
            source_url,
            source_reference,
            rule_version,
            review_status,
            reviewed_by,
            reviewed_at,
            is_active,
            created_at
        )
        VALUES (
            @RuleCode,
            @StatutoryRegime,
            @TaxKind,
            @SectionCode,
            @TableItemRef,
            @NatureClassification,
            @EffectiveFrom,
            @EffectiveTo,
            @PayerEligibility,
            @PayeeEligibility,
            @PanCondition,
            @TriggerEventType,
            @ThresholdType,
            @ThresholdAggregationPeriod,
            @SingleThreshold,
            @AggregateThreshold,
            @CalculationBase,
            @RatePercentage,
            @SurchargeApplicable,
            @CessApplicable,
            @RoundingMethod,
            @SourceUrl,
            @SourceReference,
            @RuleVersion,
            @ReviewStatus,
            @ReviewedBy,
            @ReviewedAtUtc,
            @IsActive,
            @CreatedAtUtc
        );
        SELECT last_insert_rowid();
        """;

    private const string UpdateSql = """
        UPDATE withholding_tax_rules
        SET
            rule_code                           = @RuleCode,
            statutory_regime                    = @StatutoryRegime,
            tax_kind                            = @TaxKind,
            section_code                        = @SectionCode,
            table_item_ref                      = @TableItemRef,
            nature_classification               = @NatureClassification,
            effective_from                      = @EffectiveFrom,
            effective_to                        = @EffectiveTo,
            payer_eligibility                   = @PayerEligibility,
            payee_eligibility                   = @PayeeEligibility,
            pan_condition                       = @PanCondition,
            trigger_event_type                  = @TriggerEventType,
            threshold_type                      = @ThresholdType,
            threshold_aggregation_period        = @ThresholdAggregationPeriod,
            single_threshold_money_scaled       = @SingleThreshold,
            aggregate_threshold_money_scaled    = @AggregateThreshold,
            calculation_base                    = @CalculationBase,
            rate_percentage_scaled              = @RatePercentage,
            surcharge_applicable                = @SurchargeApplicable,
            cess_applicable                     = @CessApplicable,
            rounding_method                     = @RoundingMethod,
            source_url                          = @SourceUrl,
            source_reference                    = @SourceReference,
            rule_version                        = @RuleVersion,
            review_status                       = @ReviewStatus,
            reviewed_by                         = @ReviewedBy,
            reviewed_at                         = @ReviewedAtUtc,
            is_active                           = @IsActive
        WHERE withholding_rule_id = @WithholdingRuleId;
        """;

    // TAX-05: Only is_active 1 -> 0 is permitted on referenced withholding rules;
    // all 29 other columns remain untouched.
    private const string RetireSql = """
        UPDATE withholding_tax_rules
        SET is_active = 0
        WHERE withholding_rule_id = @WithholdingRuleId
          AND is_active = 1;
        """;

    private const string DeleteSql = """
        DELETE FROM withholding_tax_rules
        WHERE withholding_rule_id = @WithholdingRuleId;
        """;

    private readonly SqliteUnitOfWorkFactory _unitOfWorkFactory;

    public WithholdingTaxRuleRepository(SqliteUnitOfWorkFactory unitOfWorkFactory)
    {
        _unitOfWorkFactory = Guard.NotNull(unitOfWorkFactory);
        DapperRepositoryHelper.EnsureTypeHandlersRegistered();
    }

    public Task<long> CreateAsync(
        IUnitOfWork unitOfWork,
        WithholdingTaxRuleRecord rule,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(rule);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "WithholdingTaxRule.Create",
            requireActiveTransaction: true,
            (ctx, ct) => DapperRepositoryHelper.ExecuteScalarAsync<long>(
                ctx.Connection,
                ctx.Transaction,
                InsertSql,
                rule,
                ct),
            cancellationToken);
    }

    public Task<bool> UpdateAsync(
        IUnitOfWork unitOfWork,
        WithholdingTaxRuleRecord rule,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(rule);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "WithholdingTaxRule.Update",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    UpdateSql,
                    rule,
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<bool> RetireAsync(
        IUnitOfWork unitOfWork,
        long withholdingRuleId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "WithholdingTaxRule.Retire",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    RetireSql,
                    new { WithholdingRuleId = withholdingRuleId },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<bool> DeleteIfUnreferencedAsync(
        IUnitOfWork unitOfWork,
        long withholdingRuleId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "WithholdingTaxRule.DeleteIfUnreferenced",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    DeleteSql,
                    new { WithholdingRuleId = withholdingRuleId },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<WithholdingTaxRuleRecord?> GetByIdAsync(
        string companyId,
        long withholdingRuleId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "WithholdingTaxRule.GetById",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<WithholdingTaxRuleRecord>(
                conn,
                transaction: null,
                SelectByIdSql,
                new { WithholdingRuleId = withholdingRuleId },
                ct),
            cancellationToken);
    }

    public Task<WithholdingTaxRuleRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long withholdingRuleId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "WithholdingTaxRule.GetById",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<WithholdingTaxRuleRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectByIdSql,
                new { WithholdingRuleId = withholdingRuleId },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<WithholdingTaxRuleRecord>> ListAllAsync(
        string companyId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        string sql = includeInactive ? SelectAllIncludingInactiveSql : SelectAllActiveOnlySql;

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "WithholdingTaxRule.ListAll",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<WithholdingTaxRuleRecord>(
                conn,
                transaction: null,
                sql,
                parameters: null,
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<WithholdingTaxRuleRecord>> ListAllAsync(
        IUnitOfWork unitOfWork,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        string sql = includeInactive ? SelectAllIncludingInactiveSql : SelectAllActiveOnlySql;

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "WithholdingTaxRule.ListAll",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<WithholdingTaxRuleRecord>(
                ctx.Connection,
                ctx.Transaction,
                sql,
                parameters: null,
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<WithholdingTaxRuleRecord>> ListEffectiveAsync(
        string companyId,
        WithholdingTaxKind taxKind,
        StatutoryRegime regime,
        DateOnly asOfDate,
        string? sectionCode = null,
        bool activeOnly = true,
        CancellationToken cancellationToken = default)
    {
        (string sql, object parameters) = BuildEffectiveQuery(taxKind, regime, asOfDate, sectionCode, activeOnly);

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "WithholdingTaxRule.ListEffective",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<WithholdingTaxRuleRecord>(
                conn,
                transaction: null,
                sql,
                parameters,
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<WithholdingTaxRuleRecord>> ListEffectiveAsync(
        IUnitOfWork unitOfWork,
        WithholdingTaxKind taxKind,
        StatutoryRegime regime,
        DateOnly asOfDate,
        string? sectionCode = null,
        bool activeOnly = true,
        CancellationToken cancellationToken = default)
    {
        (string sql, object parameters) = BuildEffectiveQuery(taxKind, regime, asOfDate, sectionCode, activeOnly);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "WithholdingTaxRule.ListEffective",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<WithholdingTaxRuleRecord>(
                ctx.Connection,
                ctx.Transaction,
                sql,
                parameters,
                ct),
            cancellationToken);
    }

    private static (string Sql, object Parameters) BuildEffectiveQuery(
        WithholdingTaxKind taxKind,
        StatutoryRegime regime,
        DateOnly asOfDate,
        string? sectionCode,
        bool activeOnly)
    {
        if (!string.IsNullOrWhiteSpace(sectionCode))
        {
            string sql = activeOnly
                ? SelectEffectiveBySectionActiveOnlySql
                : SelectEffectiveBySectionIncludingInactiveSql;

            return (sql, new
            {
                TaxKind = taxKind,
                StatutoryRegime = regime,
                SectionCode = sectionCode,
                AsOfDate = asOfDate
            });
        }

        string allSectionsSql = activeOnly
            ? SelectEffectiveAllSectionsActiveOnlySql
            : SelectEffectiveAllSectionsIncludingInactiveSql;

        return (allSectionsSql, new
        {
            TaxKind = taxKind,
            StatutoryRegime = regime,
            AsOfDate = asOfDate
        });
    }
}

