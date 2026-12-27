using LedgerDesk.Domain.Accounting;

namespace LedgerDesk.Application.Abstractions.Repositories;

/// <summary>
/// Immutable persistence record for a key-value row in <c>company_settings</c> (<c>PO-2</c>).
/// </summary>
public sealed record CompanySettingRecord
{
    public required string SettingKey { get; init; }

    public required string SettingValue { get; init; }

    public required CompanySettingValueType ValueType { get; init; }

    public required DateTimeOffset UpdatedAtUtc { get; init; }
}

/// <summary>
/// Repository contract for <c>company_settings</c> in a company SQLite database (<c>DEC-P93B3-01</c>, <c>PO-2</c>).
/// Audit tracking and value redaction remain deferred to Phase 10 Application services.
/// </summary>
public interface ICompanySettingsRepository : IRepository
{
    Task UpsertAsync(
        IUnitOfWork unitOfWork,
        CompanySettingRecord setting,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteAsync(
        IUnitOfWork unitOfWork,
        string settingKey,
        CancellationToken cancellationToken = default);

    Task<CompanySettingRecord?> GetByKeyAsync(
        string companyId,
        string settingKey,
        CancellationToken cancellationToken = default);

    Task<CompanySettingRecord?> GetByKeyAsync(
        IUnitOfWork unitOfWork,
        string settingKey,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CompanySettingRecord>> ListAllAsync(
        string companyId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CompanySettingRecord>> ListAllAsync(
        IUnitOfWork unitOfWork,
        CancellationToken cancellationToken = default);
}

