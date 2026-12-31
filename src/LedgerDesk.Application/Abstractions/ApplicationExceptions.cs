using System.Collections.Frozen;
using System.Globalization;
using System.Text.RegularExpressions;

namespace LedgerDesk.Application.Abstractions;

/// <summary>
/// Base application-layer exception enforcing a fixed static error-code-to-message catalog
/// with zero arbitrary caller-supplied public messages and fail-closed inner-exception discarding.
/// </summary>
/// <remarks>
/// Public factories unconditionally discard caller-supplied inner exceptions (<c>InnerException == null</c>)
/// because type-only checks cannot prove that an arbitrary <see cref="PersistenceException"/> or nested
/// exception chain is free of untrusted messages, SQL text, filesystem paths, or sensitive values.
/// </remarks>
public partial class ApplicationServiceException : InvalidOperationException
{
    private static readonly FrozenDictionary<string, string> SafeMessageCatalog =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SETTINGS_OPERATION_FAILED"] = "The company settings operation failed.",
            ["SETTINGS_STORAGE_IO_FAILED"] = "The company settings operation failed due to a storage I/O error.",
            ["SETTINGS_TRANSACTION_OUTCOME_UNKNOWN"] = "The company settings transaction outcome could not be confirmed. Do not automatically retry; verify current state before taking further action.",
            ["SETTINGS_COMMITTED_WORKSPACE_LOCK_RELEASE_FAILED"] = "The company settings change was committed, but releasing the workspace lock failed. Do not retry the mutation; workspace recovery may be required.",
            ["SETTINGS_COMMITTED_DISPOSAL_FAILED"] = "The company settings change was committed, but releasing database resources failed. Do not retry the mutation.",
            ["SETTINGS_WORKSPACE_LOCK_RELEASE_FAILED"] = "Releasing the workspace lock failed after the company settings read operation.",

            ["COMPANY_ID_INVALID"] = "The company identifier must be a valid canonical lowercase UUID v4.",
            ["VALIDATION_SETTING_KEY_REQUIRED"] = "A setting key is required.",
            ["SETTING_KEY_REQUIRED"] = "A setting key is required.",
            ["VALIDATION_SETTING_KEY_TOO_LONG"] = "The setting key exceeds the maximum permitted length of 128 ASCII characters.",
            ["SETTING_KEY_TOO_LONG"] = "The setting key exceeds the maximum permitted length of 128 ASCII characters.",
            ["VALIDATION_SETTING_KEY_INVALID"] = "The setting key does not satisfy the required lowercase ASCII namespace format.",
            ["SETTING_KEY_INVALID"] = "The setting key does not satisfy the required lowercase ASCII namespace format.",
            ["VALIDATION_SETTING_KEY_UNSAFE_PATTERN"] = "The setting key contains a prohibited identifier or sensitive pattern.",
            ["SETTING_KEY_UNSAFE_PATTERN"] = "The setting key contains a prohibited identifier or sensitive pattern.",
            ["SETTING_VALUE_TYPE_INVALID"] = "The setting value type is not supported.",
            ["SETTING_VALUE_INVALID"] = "The setting value is invalid.",
            ["SETTING_VALUE_TOO_LARGE"] = "The setting value exceeds the maximum permitted size of 64 KiB.",
            ["SETTING_VALUE_INVALID_UNICODE"] = "The setting value contains invalid Unicode characters.",
            ["SETTING_VALUE_INVALID_INTEGER"] = "The setting value must be a valid base-10 64-bit signed integer.",
            ["SETTING_VALUE_INVALID_BOOLEAN"] = "The setting value must be lowercase 'true' or 'false'.",
            ["SETTING_VALUE_INVALID_JSON"] = "The setting value must be valid RFC 8259 JSON.",
            ["AUDIT_METADATA_INVALID"] = "The supplied audit metadata does not satisfy length or character requirements.",

            ["AUDIT_JSON_DUPLICATE_PROPERTY"] = "The JSON payload contains duplicate property names.",
            ["AUDIT_JSON_INVALID_UNICODE"] = "The payload contains invalid Unicode surrogate characters.",
            ["AUDIT_JSON_NUMERIC_OUT_OF_RANGE"] = "A numeric value in the payload exceeds the supported exact decimal range.",
            ["AUDIT_JSON_INVALID_NUMBER"] = "A numeric token in the JSON payload is malformed.",
            ["AUDIT_JSON_INVALID_ENUM"] = "An enumeration value in the payload is not a defined member.",
            ["AUDIT_JSON_UNSUPPORTED_TYPE"] = "The payload contains a CLR type that cannot be serialized canonically.",
            ["AUDIT_JSON_CYCLE_DETECTED"] = "The payload contains a circular object reference.",
            ["AUDIT_JSON_NON_FINITE_NUMBER"] = "Non-finite floating-point values (NaN or Infinity) are not permitted.",
            ["AUDIT_JSON_UNSUPPORTED_NUMERIC_TYPE"] = "Floating-point numeric types (float and double) are not permitted; use exact decimal.",
            ["AUDIT_JSON_MAX_DEPTH_EXCEEDED"] = "The payload exceeds the maximum permitted nesting depth of 32.",
            ["AUDIT_JSON_PAYLOAD_TOO_LARGE"] = "The payload exceeds the maximum permitted canonical UTF-8 size of 256 KiB.",
            ["AUDIT_JSON_MALFORMED"] = "The input JSON payload is malformed.",

            ["ENTITY_NOT_FOUND"] = "The requested entity was not found.",
            ["FY_LOCKED"] = "The target financial year is locked and cannot be modified.",
            ["BUSINESS_RULE_VIOLATION"] = "The requested operation violates an application business rule.",

            ["FY_OPERATION_FAILED"] = "The financial year operation failed.",
            ["FY_STORAGE_IO_FAILED"] = "The financial year operation failed due to a storage I/O error.",
            ["FY_TRANSACTION_OUTCOME_UNKNOWN"] = "The financial year transaction outcome could not be confirmed. Do not automatically retry; verify current state before taking further action.",
            ["FY_COMMITTED_WORKSPACE_LOCK_RELEASE_FAILED"] = "The financial year change was committed, but releasing the workspace lock failed. Do not retry the mutation; workspace recovery may be required.",
            ["FY_COMMITTED_DISPOSAL_FAILED"] = "The financial year change was committed, but releasing database resources failed. Do not retry the mutation.",
            ["FY_WORKSPACE_LOCK_RELEASE_FAILED"] = "Releasing the workspace lock failed after the financial year operation.",
            ["FY_REQUEST_REQUIRED"] = "A financial year request is required.",
            ["FY_ID_INVALID"] = "The financial year identifier must be a positive integer.",
            ["FY_LABEL_REQUIRED"] = "A financial year label is required.",
            ["FY_LABEL_TOO_LONG"] = "The financial year label exceeds the maximum permitted length of 64 characters.",
            ["FY_LABEL_INVALID"] = "The financial year label contains invalid or prohibited control characters.",
            ["FY_DATE_RANGE_INVALID"] = "The financial year start date must be strictly earlier than the end date.",
            ["FY_REASON_REQUIRED"] = "A non-empty reason is required for this financial year operation.",
            ["FY_OPERATOR_ID_REQUIRED"] = "A non-empty operator identifier is required for this financial year operation.",
            ["FY_LABEL_DUPLICATE"] = "A financial year with the specified label already exists.",
            ["FY_OVERLAP"] = "The financial year date range overlaps an existing financial year.",
            ["FY_DATE_RANGE_SHRINK_FORBIDDEN"] = "The financial year date range cannot be shrunk past existing persisted transactions or activity.",
            ["FY_ALREADY_LOCKED"] = "The financial year is already locked.",
            ["FY_ALREADY_OPEN"] = "The financial year is already open.",
            ["FY_LOCK_UNPOSTED_DRAFTS_EXIST"] = "The financial year cannot be locked while unposted draft or validated documents exist.",
            ["FY_REOPEN_AUTHORIZATION_UNAVAILABLE"] = "Privileged financial year reopening is unavailable because verified operator authorization is not configured.",
            ["FY_LOCK_DATE_IN_FUTURE"] = "The operational financial year lock date cannot be in the future.",

            ["DOC_SERIES_OPERATION_FAILED"] = "The document series operation failed.",
            ["DOC_SERIES_STORAGE_IO_FAILED"] = "The document series operation failed due to a storage I/O error.",
            ["DOC_SERIES_TRANSACTION_OUTCOME_UNKNOWN"] = "The document series transaction outcome could not be confirmed. Do not automatically retry; verify current state before taking further action.",
            ["DOC_SERIES_COMMITTED_WORKSPACE_LOCK_RELEASE_FAILED"] = "The document series change was committed, but releasing the workspace lock failed. Do not retry the mutation; workspace recovery may be required.",
            ["DOC_SERIES_COMMITTED_DISPOSAL_FAILED"] = "The document series change was committed, but releasing database resources failed. Do not retry the mutation.",
            ["DOC_SERIES_WORKSPACE_LOCK_RELEASE_FAILED"] = "Releasing the workspace lock failed after the document series operation.",
            ["DOC_SERIES_REQUEST_REQUIRED"] = "A document series request is required.",
            ["DOC_SERIES_ID_INVALID"] = "The document series identifier must be a positive integer.",
            ["DOC_SERIES_TYPE_INVALID"] = "The document series type is not supported.",
            ["DOC_SERIES_RESET_POLICY_INVALID"] = "The document series reset policy is not supported.",
            ["DOC_SERIES_PREFIX_INVALID"] = "The document series prefix contains prohibited control characters, invalid Unicode surrogates, or leading or trailing whitespace.",
            ["DOC_SERIES_PREFIX_TOO_LONG"] = "The document series prefix exceeds the maximum permitted length of 32 characters.",
            ["DOC_SERIES_PADDING_INVALID"] = "The document series padding length must be between 0 and 12.",
            ["DOC_SERIES_NEXT_NUMBER_INVALID"] = "The document series next number must be a positive integer.",
            ["DOC_SERIES_DUPLICATE_PREFIX"] = "A document series with the same financial year, document type, and prefix already exists.",
            ["DOC_SERIES_RETIRED"] = "The target document series is retired and cannot be modified or used for allocation.",
            ["DOC_SERIES_DEFAULT_NOT_FOUND"] = "No active default document series is configured for the specified financial year and document type.",
            ["DOC_SERIES_NEXT_NUMBER_DECREASE_FORBIDDEN"] = "The document series next number cannot be decreased.",
            ["DOC_SERIES_NEVER_BELOW_CONTINUOUS_FLOOR"] = "A continuous Never-reset document series cannot be set below the active continuous sequence floor.",
            ["DOC_SERIES_IN_USE_RETIRE_REQUIRED"] = "The document series has recorded allocation usage and cannot be deleted or change reset policy; retire it instead.",
            ["DOC_SERIES_HISTORICAL_USAGE_RETIRE_REQUIRED"] = "Matching or indeterminate historical issued documents exist for this document series; retire it instead.",
            ["DOC_SERIES_NEVER_RESERVATION_RETIRE_REQUIRED"] = "This Never-reset document series preserves a manually advanced sequence reservation above sibling series; retire it instead.",
            ["DOC_SERIES_COLLISION"] = "The candidate formatted document number collides with an existing issued document.",
            ["DOC_SERIES_OVERFLOW"] = "The document series counter has reached its maximum representable integer value."
        }.ToFrozenDictionary(StringComparer.Ordinal);

    private protected ApplicationServiceException(string errorCode, string fixedTemplateMessage)
        : base(fixedTemplateMessage, innerException: null)
    {
        ErrorCode = errorCode;
    }

    public string ErrorCode { get; }

    public static bool IsKnownErrorCode(string? errorCode) =>
        errorCode is not null && SafeMessageCatalog.ContainsKey(errorCode);

    /// <summary>
    /// Creates an <see cref="ApplicationServiceException"/> from the fixed static message catalog.
    /// Any caller-supplied <paramref name="innerException"/> is unconditionally discarded so untrusted
    /// messages or nested exception chains can never escape through <see cref="Exception.InnerException"/>
    /// or <see cref="Exception.ToString()"/>.
    /// </summary>
    public static ApplicationServiceException FromCode(string errorCode, Exception? innerException = null)
    {
        _ = innerException;
        string template = ResolveTemplate(errorCode);
        return new ApplicationServiceException(errorCode, template);
    }

    internal static string ResolveTemplate(string? errorCode)
    {
        if (errorCode is null || !SafeMessageCatalog.TryGetValue(errorCode, out string? template))
        {
            throw new ArgumentOutOfRangeException(nameof(errorCode), "Unknown or invalid application error code.");
        }

        return template;
    }

    internal static string? ValidateOptionalIdentifier(string? value, string paramName, bool uppercaseCodeOnly)
    {
        if (value is null)
        {
            return null;
        }

        bool valid = uppercaseCodeOnly
            ? UppercaseCodeRegex().IsMatch(value)
            : FieldIdentifierRegex().IsMatch(value);

        if (!valid)
        {
            throw new ArgumentException("Identifier parameter does not match the permitted safe token format.", paramName);
        }

        return value;
    }

    internal static string ValidatePascalIdentifier(string? value, string paramName)
    {
        if (value is null || !PascalIdentifierRegex().IsMatch(value))
        {
            throw new ArgumentException("EntityType must be a valid ASCII PascalCase identifier.", paramName);
        }

        return value;
    }

    internal static string? ValidateSafeEntityKey(string? value, string paramName)
    {
        if (value is null)
        {
            return null;
        }

        if (NumericEntityKeyRegex().IsMatch(value)
            || CanonicalUuidV4Regex().IsMatch(value)
            || PseudonymizedKeyRegex().IsMatch(value))
        {
            return value;
        }

        throw new ArgumentException(
            "EntityKey must be a numeric identifier, canonical lowercase UUID v4, or pseudonymized SHA-256 key token.",
            paramName);
    }

    [GeneratedRegex("^[A-Z0-9_]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex UppercaseCodeRegex();

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_.]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex FieldIdentifierRegex();

    [GeneratedRegex("^[A-Z][A-Za-z0-9]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex PascalIdentifierRegex();

    [GeneratedRegex("^[0-9]{1,20}$", RegexOptions.CultureInvariant)]
    private static partial Regex NumericEntityKeyRegex();

    [GeneratedRegex("^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$", RegexOptions.CultureInvariant)]
    private static partial Regex CanonicalUuidV4Regex();

    [GeneratedRegex("^key:sha256:[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex PseudonymizedKeyRegex();
}

/// <summary>
/// Raised when caller input fails application validation rules. Always carries a fixed catalog message,
/// validated ASCII field identifier, and <c>InnerException == null</c>.
/// </summary>
public sealed class ApplicationValidationException : ApplicationServiceException
{
    private ApplicationValidationException(string errorCode, string templateMessage, string? fieldName)
        : base(errorCode, templateMessage)
    {
        FieldName = fieldName;
    }

    public string? FieldName { get; }

    public static ApplicationValidationException Create(string errorCode, string? fieldName = null)
    {
        string template = ResolveTemplate(errorCode);
        string? validatedField = ValidateOptionalIdentifier(fieldName, nameof(fieldName), uppercaseCodeOnly: false);
        return new ApplicationValidationException(errorCode, template, validatedField);
    }
}

/// <summary>
/// Raised when a valid request violates an application business rule.
/// </summary>
public sealed class BusinessRuleViolationException : ApplicationServiceException
{
    private BusinessRuleViolationException(
        string errorCode,
        string templateMessage,
        string? ruleCode)
        : base(errorCode, templateMessage)
    {
        RuleCode = ruleCode;
    }

    public string? RuleCode { get; }

    /// <summary>
    /// Creates a <see cref="BusinessRuleViolationException"/> from the fixed static message catalog.
    /// Any caller-supplied <paramref name="innerException"/> is unconditionally discarded to prevent
    /// untrusted messages or nested exception chains from escaping.
    /// </summary>
    public static BusinessRuleViolationException Create(
        string errorCode,
        string? ruleCode = null,
        Exception? innerException = null)
    {
        _ = innerException;
        string template = ResolveTemplate(errorCode);
        string? validatedRule = ValidateOptionalIdentifier(ruleCode, nameof(ruleCode), uppercaseCodeOnly: true);
        return new BusinessRuleViolationException(errorCode, template, validatedRule);
    }
}

/// <summary>
/// Raised when a referenced entity does not exist. Never interpolates raw entity keys into the message.
/// </summary>
public sealed class EntityNotFoundException : ApplicationServiceException
{
    private EntityNotFoundException(string entityType, string? entityKey)
        : base("ENTITY_NOT_FOUND", ResolveTemplate("ENTITY_NOT_FOUND"))
    {
        EntityType = entityType;
        EntityKey = entityKey;
    }

    public string EntityType { get; }

    public string? EntityKey { get; }

    public static EntityNotFoundException Create(string entityType, string? safeEntityId = null)
    {
        string validatedType = ValidatePascalIdentifier(entityType, nameof(entityType));
        string? validatedKey = ValidateSafeEntityKey(safeEntityId, nameof(safeEntityId));
        return new EntityNotFoundException(validatedType, validatedKey);
    }
}

/// <summary>
/// Raised when a mutation targets a locked financial year.
/// </summary>
public sealed class FinancialYearLockedException : ApplicationServiceException
{
    private FinancialYearLockedException(long financialYearId)
        : base("FY_LOCKED", ResolveTemplate("FY_LOCKED"))
    {
        FinancialYearId = financialYearId;
    }

    public long FinancialYearId { get; }

    public static FinancialYearLockedException Create(long financialYearId)
    {
        if (financialYearId <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(financialYearId),
                string.Format(CultureInfo.InvariantCulture, "FinancialYearId must be positive."));
        }

        return new FinancialYearLockedException(financialYearId);
    }
}

