using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Application.Abstractions.Repositories;

/// <summary>
/// Immutable persistence record for an effective-dated GST/tax rate row in <c>tax_rates</c>.
/// </summary>
public sealed record TaxRateRecord
{
    public long TaxRateId { get; init; }

    public required string TaxName { get; init; }

    public required GstTaxType TaxType { get; init; }

    public required PercentageRate TaxPercentage { get; init; }

    public required PercentageRate CgstPercentage { get; init; }

    public required PercentageRate SgstPercentage { get; init; }

    public required PercentageRate IgstPercentage { get; init; }

    public required PercentageRate CessPercentage { get; init; }

    public string? HsnSacCode { get; init; }

    public required DateOnly EffectiveFrom { get; init; }

    public DateOnly? EffectiveTo { get; init; }

    public bool IsActive { get; init; } = true;

    public string SourceReference { get; init; } = "CBIC";

    public required DateTimeOffset CreatedAtUtc { get; init; }
}

/// <summary>
/// Repository contract for effective-dated <c>tax_rates</c> in a company SQLite database.
/// </summary>
public interface ITaxRateRepository : IRepository
{
    Task<long> CreateAsync(
        IUnitOfWork unitOfWork,
        TaxRateRecord taxRate,
        CancellationToken cancellationToken = default);

    Task<bool> UpdateAsync(
        IUnitOfWork unitOfWork,
        TaxRateRecord taxRate,
        CancellationToken cancellationToken = default);

    Task<bool> SetActiveAsync(
        IUnitOfWork unitOfWork,
        long taxRateId,
        bool isActive,
        CancellationToken cancellationToken = default);

    Task<TaxRateRecord?> GetByIdAsync(
        string companyId,
        long taxRateId,
        CancellationToken cancellationToken = default);

    Task<TaxRateRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long taxRateId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TaxRateRecord>> ListAllAsync(
        string companyId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TaxRateRecord>> ListAllAsync(
        IUnitOfWork unitOfWork,
        bool includeInactive = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TaxRateRecord>> ListEffectiveAsync(
        string companyId,
        DateOnly asOfDate,
        GstTaxType? taxType = null,
        bool activeOnly = true,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TaxRateRecord>> ListEffectiveAsync(
        IUnitOfWork unitOfWork,
        DateOnly asOfDate,
        GstTaxType? taxType = null,
        bool activeOnly = true,
        CancellationToken cancellationToken = default);
}

