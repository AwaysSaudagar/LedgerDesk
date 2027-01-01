using System.Text.RegularExpressions;
using LedgerDesk.Application.Abstractions;

namespace LedgerDesk.Application.Services;

/// <summary>
/// Zero-SQLite canonical RFC 4122 lowercase UUID v4 validator and pure identity helper
/// (<c>DB-01</c>, <c>DEC-P101D-05</c> Option A).
/// </summary>
public static partial class CompanyIdValidator
{
    /// <summary>
    /// Validates that <paramref name="companyId"/> is a canonical 36-character lowercase RFC 4122 UUID v4.
    /// Throws <see cref="ApplicationValidationException"/> (<c>COMPANY_ID_INVALID</c>) on any invalid value.
    /// </summary>
    public static string Validate(string? companyId, string fieldName = "CompanyId")
    {
        if (!IsValid(companyId))
        {
            throw ApplicationValidationException.Create("COMPANY_ID_INVALID", fieldName);
        }

        return companyId!;
    }

    /// <summary>
    /// Returns <c>true</c> if and only if <paramref name="companyId"/> is a canonical 36-character
    /// lowercase RFC 4122 UUID v4.
    /// </summary>
    public static bool IsValid(string? companyId) =>
        companyId is not null
        && companyId.Length == 36
        && CanonicalUuidV4Regex().IsMatch(companyId);

    /// <summary>
    /// Pure, side-effect-free helper for UI and calling layers to generate a canonical lowercase
    /// RFC 4122 UUID v4 before durably retaining the provisioning request and invoking
    /// <c>ICompanyProvisioningService.ProvisionCompanyAsync</c>. Performs zero workspace, filesystem,
    /// or database I/O.
    /// </summary>
    public static string CreateNewCompanyId()
    {
        string generated = Guid.NewGuid().ToString("D").ToLowerInvariant();
        return Validate(generated);
    }

    [GeneratedRegex("^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$", RegexOptions.CultureInvariant)]
    private static partial Regex CanonicalUuidV4Regex();
}
