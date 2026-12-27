using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Application.Abstractions.Repositories;

/// <summary>
/// Immutable 23-column persistence record for a customer/supplier row in <c>parties</c>.
/// </summary>
public sealed record PartyRecord
{
    public long PartyId { get; init; }

    public string? PartyCode { get; init; }

    public required string PartyName { get; init; }

    public required PartyRole PartyRole { get; init; }

    public PartyEntityType EntityType { get; init; } = PartyEntityType.Other;

    public ResidencyStatus ResidencyStatus { get; init; } = ResidencyStatus.Resident;

    public GstRegistrationType GstRegistrationType { get; init; } = GstRegistrationType.Unregistered;

    public string? Gstin { get; init; }

    public string? Pan { get; init; }

    public PanStatus PanStatus { get; init; } = PanStatus.Missing;

    public string StateName { get; init; } = string.Empty;

    public string StateCode { get; init; } = string.Empty;

    public string? Phone { get; init; }

    public string? Email { get; init; }

    public string BillingAddress { get; init; } = string.Empty;

    public string ShippingAddress { get; init; } = string.Empty;

    public Money CreditLimit { get; init; } = Money.Zero;

    public int CreditDays { get; init; }

    /// <summary>
    /// Signed opening balance using the LedgerDesk accounting convention (Debit &gt; 0, Credit &lt; 0).
    /// </summary>
    public Money OpeningBalance { get; init; } = Money.Zero;

    public DateOnly? OpeningBalanceDate { get; init; }

    public bool IsActive { get; init; } = true;

    public required DateTimeOffset CreatedAtUtc { get; init; }

    public required DateTimeOffset UpdatedAtUtc { get; init; }
}

/// <summary>
/// Repository contract for <c>parties</c> in a company SQLite database (<c>DEC-P93B3-01</c>).
/// </summary>
public interface IPartyRepository : IRepository
{
    Task<long> CreateAsync(
        IUnitOfWork unitOfWork,
        PartyRecord party,
        CancellationToken cancellationToken = default);

    Task<bool> UpdateAsync(
        IUnitOfWork unitOfWork,
        PartyRecord party,
        CancellationToken cancellationToken = default);

    Task<bool> SetActiveAsync(
        IUnitOfWork unitOfWork,
        long partyId,
        bool isActive,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteIfUnreferencedAsync(
        IUnitOfWork unitOfWork,
        long partyId,
        CancellationToken cancellationToken = default);

    Task<PartyRecord?> GetByIdAsync(
        string companyId,
        long partyId,
        CancellationToken cancellationToken = default);

    Task<PartyRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long partyId,
        CancellationToken cancellationToken = default);

    Task<PartyRecord?> GetByCodeAsync(
        string companyId,
        string partyCode,
        CancellationToken cancellationToken = default);

    Task<PartyRecord?> GetByCodeAsync(
        IUnitOfWork unitOfWork,
        string partyCode,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PartyRecord>> ListAllAsync(
        string companyId,
        PartyRole? role = null,
        bool includeInactive = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PartyRecord>> ListAllAsync(
        IUnitOfWork unitOfWork,
        PartyRole? role = null,
        bool includeInactive = false,
        CancellationToken cancellationToken = default);
}

