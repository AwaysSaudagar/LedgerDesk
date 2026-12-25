namespace LedgerDesk.Application.Abstractions.Repositories;

/// <summary>
/// Immutable persistence record for a row in <c>units</c>.
/// </summary>
public sealed record UnitRecord
{
    public long UnitId { get; init; }

    public required string UnitCode { get; init; }

    public required string UnitName { get; init; }

    public string GstUqc { get; init; } = "OTH";

    public int DecimalPlaces { get; init; } = 2;

    public bool IsActive { get; init; } = true;
}

/// <summary>
/// Repository contract for units of measurement (<c>units</c>) in a company SQLite database.
/// </summary>
public interface IUnitRepository : IRepository
{
    Task<long> CreateAsync(
        IUnitOfWork unitOfWork,
        UnitRecord unit,
        CancellationToken cancellationToken = default);

    Task<bool> UpdateAsync(
        IUnitOfWork unitOfWork,
        UnitRecord unit,
        CancellationToken cancellationToken = default);

    Task<bool> SetActiveAsync(
        IUnitOfWork unitOfWork,
        long unitId,
        bool isActive,
        CancellationToken cancellationToken = default);

    Task<UnitRecord?> GetByIdAsync(
        string companyId,
        long unitId,
        CancellationToken cancellationToken = default);

    Task<UnitRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long unitId,
        CancellationToken cancellationToken = default);

    Task<UnitRecord?> GetByCodeAsync(
        string companyId,
        string unitCode,
        CancellationToken cancellationToken = default);

    Task<UnitRecord?> GetByCodeAsync(
        IUnitOfWork unitOfWork,
        string unitCode,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<UnitRecord>> ListAllAsync(
        string companyId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<UnitRecord>> ListAllAsync(
        IUnitOfWork unitOfWork,
        bool includeInactive = false,
        CancellationToken cancellationToken = default);
}

