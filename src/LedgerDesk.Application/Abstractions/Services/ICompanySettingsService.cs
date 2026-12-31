using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Domain.Accounting;

namespace LedgerDesk.Application.Abstractions.Services;

/// <summary>
/// Request to atomically create or update a company setting with append-only audit logging (<c>PO-2</c>).
/// </summary>
public sealed record UpsertCompanySettingRequest(
    string CompanyId,
    string SettingKey,
    string SettingValue,
    CompanySettingValueType ValueType,
    bool IsSensitive = false,
    string? Reason = null,
    string? OperatorId = null);

/// <summary>
/// Request to atomically delete a company setting with append-only audit logging (<c>PO-2</c>).
/// </summary>
public sealed record DeleteCompanySettingRequest(
    string CompanyId,
    string SettingKey,
    bool IsSensitive = false,
    string? Reason = null,
    string? OperatorId = null);

/// <summary>
/// Result of an atomic audited company-setting upsert operation.
/// </summary>
public sealed record CompanySettingMutationResult(
    CompanySettingRecord Setting,
    bool WasCreated,
    long AuditLogId,
    bool WasRedacted);

/// <summary>
/// Result of an atomic audited company-setting delete operation.
/// </summary>
public sealed record CompanySettingDeleteResult(
    bool Deleted,
    long? AuditLogId,
    bool WasRedacted);

/// <summary>
/// Application-layer service owning validation, fail-closed redaction, sticky sensitivity,
/// and atomic audited persistence of <c>company_settings</c> (<c>PO-2</c>).
/// </summary>
public interface ICompanySettingsService
{
    Task<CompanySettingRecord?> GetByKeyAsync(
        string companyId,
        string settingKey,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CompanySettingRecord>> ListAllAsync(
        string companyId,
        CancellationToken cancellationToken = default);

    Task<CompanySettingMutationResult> UpsertAsync(
        UpsertCompanySettingRequest request,
        CancellationToken cancellationToken = default);

    Task<CompanySettingDeleteResult> DeleteAsync(
        DeleteCompanySettingRequest request,
        CancellationToken cancellationToken = default);
}

