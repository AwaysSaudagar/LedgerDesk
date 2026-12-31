using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Domain.Accounting;

namespace LedgerDesk.Application.Services;

/// <summary>
/// Result of redacting a single company-setting audit state snapshot.
/// </summary>
public sealed record RedactedSettingAuditSnapshot(
    string AuditStateJson,
    string AuditEntityKey,
    bool IsRedacted);

/// <summary>
/// Deterministic fail-closed redaction, setting-key grammar validation, sensitive denylist matching,
/// and deterministic SHA-256 key pseudonymization policy (<c>DEC-P10-04</c>, <c>DEC-P101A-01</c>,
/// <c>DEC-P101A-02</c>, <c>DEC-P101A-04</c>, <c>DEC-P101A-05</c>).
/// </summary>
/// <remarks>
/// Plain SHA-256 key tokens (<c>key:sha256:&lt;64-lower-hex&gt;</c>) provide deterministic pseudonymization
/// ONLY — never encryption or confidentiality protection against offline dictionary guessing.
/// </remarks>
public sealed partial class CompanySettingRedactionPolicy
{
    public const string RedactedPlaceholder = "[REDACTED]";
    public const int MinSettingKeyLength = 3;
    public const int MaxSettingKeyLength = 128;
    public const int MinSettingKeySegments = 2;
    public const int MaxSettingKeySegments = 4;
    public const int MaxSettingKeySegmentLength = 32;
    public const int MaxSettingValueBytes = 64 * 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly FrozenSet<string> DenylistSingleTokens = FrozenSet.ToFrozenSet(
        [
            // Statutory / Tax Identifiers
            "pan", "gstin", "tan", "aadhaar", "aadhar", "tin", "cin", "din", "ssn",
            // Banking & Payment Details
            "bank", "ifsc", "iban", "swift", "upi", "vpa", "card", "cvv", "micr", "cheque", "acct", "routing",
            // Credentials, Secrets & Auth
            "secret", "password", "passwd", "pwd", "token", "auth", "authorization", "credential", "credentials",
            "cert", "certificate", "pfx", "pem", "passphrase", "salt", "otp", "pin", "bearer", "cookie",
            "session", "dsn", "webhook",
            // Personal & Contact PII
            "address", "street", "phone", "mobile", "email", "mail", "contact", "dob", "birth",
            "passport", "signature", "signatory"
        ],
        StringComparer.Ordinal);

    private static readonly FrozenSet<string> DenylistMultiTokenPhrases = FrozenSet.ToFrozenSet(
        [
            "access+token", "refresh+token", "client+secret", "api+key", "password+hash",
            "authorization+header", "auth+header", "private+key", "signing+key", "license+key",
            "encryption+key", "access+key", "account+number", "account+no", "bank+account",
            "routing+number", "tax+id", "gst+no", "connection+string", "birth+date"
        ],
        StringComparer.Ordinal);

    private static readonly FrozenSet<string> DenylistCollapsedTerms = FrozenSet.ToFrozenSet(
        DenylistSingleTokens.Concat(
            DenylistMultiTokenPhrases.Select(static p => p.Replace("+", string.Empty, StringComparison.Ordinal))),
        StringComparer.Ordinal);

    private readonly FrozenSet<string> _safeKeyAllowlist;

    public CompanySettingRedactionPolicy(IEnumerable<string>? safeKeyAllowlist = null)
    {
        HashSet<string> normalized = new(StringComparer.Ordinal);

        if (safeKeyAllowlist is not null)
        {
            foreach (string rawKey in safeKeyAllowlist)
            {
                string validatedKey = ValidateAndCanonicalizeKey(rawKey);
                if (IsDenylistedIdentifier(validatedKey))
                {
                    throw new ArgumentException(
                        "Safe setting-key allowlist must not overlap with the sensitive denylist.",
                        nameof(safeKeyAllowlist));
                }

                normalized.Add(validatedKey);
            }
        }

        _safeKeyAllowlist = normalized.ToFrozenSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Creates the default fail-closed policy with an empty safe-key allowlist (<c>DEC-P101A-01</c> Option A).
    /// </summary>
    public static CompanySettingRedactionPolicy CreateDefault() => new();

    public IReadOnlySet<string> SafeKeyAllowlist => _safeKeyAllowlist;

    /// <summary>
    /// Validates a setting key using the explicit 8-step contract (<c>DEC-P101A-02</c> Option A):
    /// independently enforces total ASCII length (<c>3..128</c>) before segment parsing, rejects
    /// invalid separators, uppercase, non-ASCII, whitespace, and embedded PII patterns without
    /// silently trimming or lowercasing.
    /// </summary>
    public static string ValidateAndCanonicalizeKey(string? settingKey)
    {
        // Step 1: Reject null, empty, or whitespace-only input.
        if (string.IsNullOrWhiteSpace(settingKey))
        {
            throw ApplicationValidationException.Create("VALIDATION_SETTING_KEY_REQUIRED", "SettingKey");
        }

        // Step 2: Independently enforce total ASCII character length limit (3..128) BEFORE segment processing.
        if (settingKey.Length > MaxSettingKeyLength)
        {
            throw ApplicationValidationException.Create("VALIDATION_SETTING_KEY_TOO_LONG", "SettingKey");
        }

        if (settingKey.Length < MinSettingKeyLength)
        {
            throw ApplicationValidationException.Create("VALIDATION_SETTING_KEY_INVALID", "SettingKey");
        }

        // Step 3: Validate strict permitted lowercase ASCII character set ([a-z0-9_.]).
        // Because only ASCII characters are permitted, settingKey.Length == UTF-8 byte count.
        for (int i = 0; i < settingKey.Length; i++)
        {
            char ch = settingKey[i];
            bool allowed = (ch is >= 'a' and <= 'z')
                || (ch is >= '0' and <= '9')
                || ch == '_'
                || ch == '.';

            if (!allowed)
            {
                throw ApplicationValidationException.Create("VALIDATION_SETTING_KEY_INVALID", "SettingKey");
            }
        }

        // Step 4: Validate segment count (2..4 dot-separated segments).
        if (settingKey[0] == '.' || settingKey[^1] == '.')
        {
            throw ApplicationValidationException.Create("VALIDATION_SETTING_KEY_INVALID", "SettingKey");
        }

        string[] segments = settingKey.Split('.', StringSplitOptions.None);
        if (segments.Length is < MinSettingKeySegments or > MaxSettingKeySegments)
        {
            throw ApplicationValidationException.Create("VALIDATION_SETTING_KEY_INVALID", "SettingKey");
        }

        // Steps 5 & 6: Reject empty/consecutive segments and validate each segment's start char & max length (32).
        for (int i = 0; i < segments.Length; i++)
        {
            string segment = segments[i];
            if (segment.Length == 0 || segment.Length > MaxSettingKeySegmentLength)
            {
                throw ApplicationValidationException.Create("VALIDATION_SETTING_KEY_INVALID", "SettingKey");
            }

            if (segment[0] is < 'a' or > 'z')
            {
                throw ApplicationValidationException.Create("VALIDATION_SETTING_KEY_INVALID", "SettingKey");
            }
        }

        // Step 7: Apply embedded-PII and unsafe-pattern checks (PAN, GSTIN, TAN, >=8 contiguous digits).
        if (ContainsEmbeddedUnsafePattern(settingKey))
        {
            throw ApplicationValidationException.Create("VALIDATION_SETTING_KEY_UNSAFE_PATTERN", "SettingKey");
        }

        // Step 8: Return exact canonical validated key only after all checks pass.
        return settingKey;
    }

    public bool IsAllowlisted(string canonicalKey) =>
        _safeKeyAllowlist.Contains(canonicalKey);

    public bool IsStaticallyRedacted(string canonicalKey) =>
        !_safeKeyAllowlist.Contains(canonicalKey) || IsDenylistedIdentifier(canonicalKey);

    /// <summary>
    /// Deterministic culture-independent ASCII denylist matcher handling camelCase, PascalCase,
    /// acronyms, and separator variations (immune to Turkish <c>tr-TR</c> casing differences).
    /// </summary>
    public static bool IsDenylistedIdentifier(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            return true;
        }

        List<string> tokens = TokenizeAsciiIdentifier(identifier);
        if (tokens.Count == 0)
        {
            return true;
        }

        // Rule 1: Single-token exact match.
        for (int i = 0; i < tokens.Count; i++)
        {
            if (DenylistSingleTokens.Contains(tokens[i]))
            {
                return true;
            }
        }

        // Rule 2: Adjacent multi-token phrase match.
        for (int i = 0; i + 1 < tokens.Count; i++)
        {
            string pair = tokens[i] + "+" + tokens[i + 1];
            if (DenylistMultiTokenPhrases.Contains(pair))
            {
                return true;
            }
        }

        // Rule 3: Collapsed alphanumeric exact match.
        StringBuilder collapsed = new();
        for (int i = 0; i < tokens.Count; i++)
        {
            collapsed.Append(tokens[i]);
        }

        return DenylistCollapsedTerms.Contains(collapsed.ToString());
    }

    /// <summary>
    /// Computes a deterministic SHA-256 pseudonymized key token (<c>key:sha256:&lt;64-lower-hex&gt;</c>)
    /// per <c>DEC-P101A-05</c> Option A. Provides deterministic pseudonymization ONLY — NOT encryption
    /// or confidentiality protection against offline dictionary guessing.
    /// </summary>
    public static string FormatPseudonymizedKey(string canonicalKey)
    {
        byte[] bytes = StrictUtf8.GetBytes(canonicalKey);
        byte[] hash = SHA256.HashData(bytes);
        return "key:sha256:" + Convert.ToHexStringLower(hash);
    }

    /// <summary>
    /// Resolves the safe setting-key identifier for <c>audit_logs</c> and <c>ILogger</c>
    /// (<c>DEC-P101A-04</c> Option A): returns the canonical key ONLY for explicitly allowlisted,
    /// non-redacted keys; otherwise returns the deterministic SHA-256 pseudonymized token.
    /// </summary>
    public string GetSafeKeyIdentifier(string canonicalKey, bool isRedacted) =>
        !isRedacted && _safeKeyAllowlist.Contains(canonicalKey) && !IsDenylistedIdentifier(canonicalKey)
            ? canonicalKey
            : FormatPseudonymizedKey(canonicalKey);

    /// <summary>
    /// Builds a canonical, redacted audit-state JSON snapshot for a setting value, returning
    /// truthful <c>isRedacted</c> metadata and the <c>DEC-P101A-04</c>-compliant key identifier.
    /// </summary>
    public RedactedSettingAuditSnapshot BuildAuditSnapshot(
        string canonicalKey,
        string settingValue,
        CompanySettingValueType valueType,
        bool forceRedacted)
    {
        bool fullRedaction = forceRedacted || IsStaticallyRedacted(canonicalKey);

        if (fullRedaction)
        {
            string keyToken = FormatPseudonymizedKey(canonicalKey);
            var payload = new
            {
                isRedacted = true,
                settingKey = keyToken,
                value = RedactedPlaceholder,
                valueType = valueType.ToString()
            };

            return new RedactedSettingAuditSnapshot(
                AuditPayloadSerializer.Serialize(payload),
                keyToken,
                IsRedacted: true);
        }

        if (valueType == CompanySettingValueType.Json)
        {
            string canonicalJson = AuditPayloadSerializer.CanonicalizeJson(settingValue);
            using JsonDocument doc = JsonDocument.Parse(canonicalJson);
            (object? sanitizedTree, bool anyNestedRedacted) = RedactJsonElement(doc.RootElement, depth: 0);

            string keyToken = GetSafeKeyIdentifier(canonicalKey, anyNestedRedacted);
            var payload = new
            {
                isRedacted = anyNestedRedacted,
                settingKey = keyToken,
                value = sanitizedTree,
                valueType = valueType.ToString()
            };

            return new RedactedSettingAuditSnapshot(
                AuditPayloadSerializer.Serialize(payload),
                keyToken,
                IsRedacted: anyNestedRedacted);
        }
        else
        {
            string keyToken = GetSafeKeyIdentifier(canonicalKey, isRedacted: false);
            var payload = new
            {
                isRedacted = false,
                settingKey = keyToken,
                value = settingValue,
                valueType = valueType.ToString()
            };

            return new RedactedSettingAuditSnapshot(
                AuditPayloadSerializer.Serialize(payload),
                keyToken,
                IsRedacted: false);
        }
    }

    private static (object? Value, bool AnyRedacted) RedactJsonElement(JsonElement element, int depth)
    {
        if (depth > AuditPayloadSerializer.MaxNestingDepth)
        {
            throw ApplicationValidationException.Create("AUDIT_JSON_MAX_DEPTH_EXCEEDED", "SettingValue");
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return (null, false);
            case JsonValueKind.True:
                return (true, false);
            case JsonValueKind.False:
                return (false, false);
            case JsonValueKind.String:
                return (element.GetString(), false);
            case JsonValueKind.Number:
                return (element.Clone(), false);
            case JsonValueKind.Array:
            {
                List<object?> items = [];
                bool anyRedacted = false;
                foreach (JsonElement item in element.EnumerateArray())
                {
                    (object? childVal, bool childRedacted) = RedactJsonElement(item, depth + 1);
                    items.Add(childVal);
                    anyRedacted |= childRedacted;
                }

                return (items, anyRedacted);
            }
            case JsonValueKind.Object:
            {
                Dictionary<string, object?> map = new(StringComparer.Ordinal);
                bool anyRedacted = false;
                foreach (JsonProperty prop in element.EnumerateObject())
                {
                    if (IsDenylistedIdentifier(prop.Name))
                    {
                        map[prop.Name] = RedactedPlaceholder;
                        anyRedacted = true;
                    }
                    else
                    {
                        (object? childVal, bool childRedacted) = RedactJsonElement(prop.Value, depth + 1);
                        map[prop.Name] = childVal;
                        anyRedacted |= childRedacted;
                    }
                }

                return (map, anyRedacted);
            }
            default:
                throw ApplicationValidationException.Create("SETTING_VALUE_INVALID_JSON", "SettingValue");
        }
    }

    private static bool ContainsEmbeddedUnsafePattern(string canonicalKey)
    {
        if (LongDigitRunRegex().IsMatch(canonicalKey))
        {
            return true;
        }

        string[] parts = canonicalKey.Split(['.', '_'], StringSplitOptions.RemoveEmptyEntries);
        foreach (string part in parts)
        {
            if (PanPatternRegex().IsMatch(part)
                || GstinPatternRegex().IsMatch(part)
                || TanPatternRegex().IsMatch(part))
            {
                return true;
            }
        }

        string collapsed = canonicalKey.Replace(".", string.Empty, StringComparison.Ordinal)
            .Replace("_", string.Empty, StringComparison.Ordinal);

        return PanPatternRegex().IsMatch(collapsed)
            || GstinPatternRegex().IsMatch(collapsed)
            || TanPatternRegex().IsMatch(collapsed);
    }

    private static List<string> TokenizeAsciiIdentifier(string identifier)
    {
        List<string> tokens = [];
        StringBuilder current = new();

        for (int i = 0; i < identifier.Length; i++)
        {
            char c = identifier[i];
            bool isAsciiUpper = c is >= 'A' and <= 'Z';
            bool isAsciiLower = c is >= 'a' and <= 'z';
            bool isAsciiDigit = c is >= '0' and <= '9';

            if (!isAsciiUpper && !isAsciiLower && !isAsciiDigit)
            {
                FlushToken(current, tokens);
                continue;
            }

            if (isAsciiUpper && current.Length > 0)
            {
                char prev = identifier[i - 1];
                bool prevLowerOrDigit = prev is (>= 'a' and <= 'z') or (>= '0' and <= '9');
                bool nextIsLower = i + 1 < identifier.Length && identifier[i + 1] is >= 'a' and <= 'z';
                bool prevIsUpper = prev is >= 'A' and <= 'Z';

                if (prevLowerOrDigit || (prevIsUpper && nextIsLower))
                {
                    FlushToken(current, tokens);
                }
            }

            char folded = isAsciiUpper ? (char)(c + 32) : c;
            current.Append(folded);
        }

        FlushToken(current, tokens);
        return tokens;
    }

    private static void FlushToken(StringBuilder current, List<string> tokens)
    {
        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
            current.Clear();
        }
    }

    [GeneratedRegex("[0-9]{8,}", RegexOptions.CultureInvariant)]
    private static partial Regex LongDigitRunRegex();

    [GeneratedRegex("^[a-z]{5}[0-9]{4}[a-z]$", RegexOptions.CultureInvariant)]
    private static partial Regex PanPatternRegex();

    [GeneratedRegex("^[0-9]{2}[a-z]{5}[0-9]{4}[a-z][0-9a-z]z[0-9a-z]$", RegexOptions.CultureInvariant)]
    private static partial Regex GstinPatternRegex();

    [GeneratedRegex("^[a-z]{4}[0-9]{5}[a-z]$", RegexOptions.CultureInvariant)]
    private static partial Regex TanPatternRegex();
}

