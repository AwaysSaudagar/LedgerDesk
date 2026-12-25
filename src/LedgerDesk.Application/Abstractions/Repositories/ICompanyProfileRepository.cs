using LedgerDesk.Domain.Accounting;

namespace LedgerDesk.Application.Abstractions.Repositories;

/// <summary>
/// Immutable persistence record for the singleton <c>company_profile</c> row (<c>profile_id = 1</c>).
/// </summary>
public sealed record CompanyProfileRecord
{
    public long ProfileId { get; init; } = 1;

    public required string CompanyName { get; init; }

    public string? TradeName { get; init; }

    public required PartyEntityType EntityType { get; init; }

    public required PriorFyTurnoverBand PriorFyTurnoverBand { get; init; }

    public string AddressLine1 { get; init; } = string.Empty;

    public string AddressLine2 { get; init; } = string.Empty;

    public string City { get; init; } = string.Empty;

    public string PostalCode { get; init; } = string.Empty;

    public string StateName { get; init; } = string.Empty;

    public string StateCode { get; init; } = string.Empty;

    public string CountryCode { get; init; } = "IN";

    public required GstRegistrationType GstRegistrationType { get; init; }

    public required AatoTier AatoTier { get; init; }

    public string? Gstin { get; init; }

    public string? Pan { get; init; }

    public string? Tan { get; init; }

    public string DefaultCurrencyCode { get; init; } = "INR";

    public int CurrencyDisplayScale { get; init; } = 2;

    public int FyStartMonth { get; init; } = 4;

    public string InvoiceDisplayJson { get; init; } = "{}";

    public required DateTimeOffset CreatedAtUtc { get; init; }

    public required DateTimeOffset UpdatedAtUtc { get; init; }
}

/// <summary>
/// Repository contract for the singleton <c>company_profile</c> table in a company SQLite database.
/// </summary>
public interface ICompanyProfileRepository : IRepository
{
    Task<CompanyProfileRecord?> GetAsync(string companyId, CancellationToken cancellationToken = default);

    Task<CompanyProfileRecord?> GetAsync(IUnitOfWork unitOfWork, CancellationToken cancellationToken = default);

    /// <summary>
    /// Inserts the singleton company profile (<c>profile_id = 1</c>) or updates it in place while
    /// preserving the original <c>created_at</c> timestamp.
    /// </summary>
    Task UpsertAsync(IUnitOfWork unitOfWork, CompanyProfileRecord profile, CancellationToken cancellationToken = default);
}

