using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Application.Abstractions.Repositories;

/// <summary>
/// Immutable persistence record for a structured, effective-dated TDS/TCS rule in
/// <c>withholding_tax_rules</c> (<c>TAX-02</c>, <c>TAX-05</c>, <c>TAX-GATE-01</c>).
/// </summary>
public sealed record WithholdingTaxRuleRecord
{
    public long WithholdingRuleId { get; init; }

    public required string RuleCode { get; init; }

    public required StatutoryRegime StatutoryRegime { get; init; }

    public required WithholdingTaxKind TaxKind { get; init; }

    public required string SectionCode { get; init; }

    public string? TableItemRef { get; init; }

    public required string NatureClassification { get; init; }

    public required DateOnly EffectiveFrom { get; init; }

    public DateOnly? EffectiveTo { get; init; }

    public required WithholdingPayerEligibility PayerEligibility { get; init; }

    public required WithholdingPayeeEligibility PayeeEligibility { get; init; }

    public required PanCondition PanCondition { get; init; }

    public required WithholdingTriggerEventType TriggerEventType { get; init; }

    public required WithholdingThresholdType ThresholdType { get; init; }

    public required WithholdingAggregationPeriod ThresholdAggregationPeriod { get; init; }

    public required Money SingleThreshold { get; init; }

    public required Money AggregateThreshold { get; init; }

    public required WithholdingCalculationBase CalculationBase { get; init; }

    public required PercentageRate RatePercentage { get; init; }

    public bool SurchargeApplicable { get; init; }

    public bool CessApplicable { get; init; }

    public required WithholdingRoundingMethod RoundingMethod { get; init; }

    public required string SourceUrl { get; init; }

    public required string SourceReference { get; init; }

    public int RuleVersion { get; init; } = 1;

    public required WithholdingRuleReviewStatus ReviewStatus { get; init; }

    public string? ReviewedBy { get; init; }

    public DateTimeOffset? ReviewedAtUtc { get; init; }

    public bool IsActive { get; init; } = true;

    public required DateTimeOffset CreatedAtUtc { get; init; }
}

/// <summary>
/// Repository contract for <c>withholding_tax_rules</c> in a company SQLite database.
/// Enforces <c>TAX-05</c> immutability on referenced rules via dedicated <see cref="RetireAsync"/>
/// (<c>is_active: 1 -&gt; 0</c> only) and versioned <see cref="CreateAsync"/> without altering historical rows.
/// </summary>
public interface IWithholdingTaxRuleRepository : IRepository
{
    Task<long> CreateAsync(
        IUnitOfWork unitOfWork,
        WithholdingTaxRuleRecord rule,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates an unreferenced withholding rule (preserving <c>created_at</c>).
    /// Fails with <see cref="PersistenceConstraintViolationException"/> (<c>WHT_RULE_IMMUTABLE</c>)
    /// if the rule is referenced by any voucher or withholding event.
    /// </summary>
    Task<bool> UpdateAsync(
        IUnitOfWork unitOfWork,
        WithholdingTaxRuleRecord rule,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes the <c>TAX-05</c>-permitted retirement transition (<c>is_active: 1 -&gt; 0</c>)
    /// without altering any of the 29 frozen historical columns.
    /// </summary>
    Task<bool> RetireAsync(
        IUnitOfWork unitOfWork,
        long withholdingRuleId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes an unreferenced withholding rule. Fails with
    /// <see cref="PersistenceConstraintViolationException"/> (<c>WHT_RULE_IMMUTABLE</c>) if referenced.
    /// </summary>
    Task<bool> DeleteIfUnreferencedAsync(
        IUnitOfWork unitOfWork,
        long withholdingRuleId,
        CancellationToken cancellationToken = default);

    Task<WithholdingTaxRuleRecord?> GetByIdAsync(
        string companyId,
        long withholdingRuleId,
        CancellationToken cancellationToken = default);

    Task<WithholdingTaxRuleRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long withholdingRuleId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WithholdingTaxRuleRecord>> ListAllAsync(
        string companyId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WithholdingTaxRuleRecord>> ListAllAsync(
        IUnitOfWork unitOfWork,
        bool includeInactive = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WithholdingTaxRuleRecord>> ListEffectiveAsync(
        string companyId,
        WithholdingTaxKind taxKind,
        StatutoryRegime regime,
        DateOnly asOfDate,
        string? sectionCode = null,
        bool activeOnly = true,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WithholdingTaxRuleRecord>> ListEffectiveAsync(
        IUnitOfWork unitOfWork,
        WithholdingTaxKind taxKind,
        StatutoryRegime regime,
        DateOnly asOfDate,
        string? sectionCode = null,
        bool activeOnly = true,
        CancellationToken cancellationToken = default);
}

