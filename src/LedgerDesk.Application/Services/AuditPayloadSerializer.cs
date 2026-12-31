using System.Buffers;
using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Domain.Common;
using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Application.Services;

/// <summary>
/// Deterministic, culture-independent canonical UTF-8 JSON serializer for audit payloads (<c>DEC-P101A-02</c>).
/// Enforces recursive ordinal property sorting, duplicate-property rejection, exact <see cref="decimal"/>
/// canonicalization without floating-point conversion, and strict nesting-depth and byte-size guardrails.
/// </summary>
public static class AuditPayloadSerializer
{
    public const int MaxNestingDepth = 32;
    public const int MaxInputBytes = 256 * 1024;
    public const int MaxOutputBytes = 256 * 1024;
    public const int MaxExplicitExponentMagnitude = 1_000;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly UInt128 DecimalMaxMantissa = new(0x0000_0000_FFFF_FFFFUL, 0xFFFF_FFFF_FFFF_FFFFUL);

    public static byte[] SerializeToUtf8Bytes(object? payload)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(
            buffer,
            new JsonWriterOptions
            {
                Indented = false,
                Encoder = JavaScriptEncoder.Default,
                SkipValidation = false
            }))
        {
            HashSet<object> activeAncestors = new(ReferenceEqualityComparer.Instance);
            WriteValue(writer, payload, depth: 0, activeAncestors);
            writer.Flush();
        }

        if (buffer.WrittenCount > MaxOutputBytes)
        {
            throw ApplicationValidationException.Create("AUDIT_JSON_PAYLOAD_TOO_LARGE", "Payload");
        }

        return buffer.WrittenSpan.ToArray();
    }

    public static string Serialize(object? payload)
    {
        byte[] utf8 = SerializeToUtf8Bytes(payload);
        return StrictUtf8.GetString(utf8);
    }

    public static string CanonicalizeJson(string rawJson)
    {
        if (rawJson is null)
        {
            throw ApplicationValidationException.Create("AUDIT_JSON_MALFORMED", "Payload");
        }

        ValidateUtf16Surrogates(rawJson);

        int byteCount;
        try
        {
            byteCount = StrictUtf8.GetByteCount(rawJson);
        }
        catch (EncoderFallbackException)
        {
            throw ApplicationValidationException.Create("AUDIT_JSON_INVALID_UNICODE", "Payload");
        }

        if (byteCount > MaxInputBytes)
        {
            throw ApplicationValidationException.Create("AUDIT_JSON_PAYLOAD_TOO_LARGE", "Payload");
        }

        byte[] inputBytes = StrictUtf8.GetBytes(rawJson);
        ValidateRawJsonStructureAndDuplicateKeys(inputBytes);

        using JsonDocument doc = ParseStrictDocument(inputBytes);
        return Serialize(doc.RootElement);
    }

    internal static void ValidateUtf16Surrogates(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                {
                    throw ApplicationValidationException.Create("AUDIT_JSON_INVALID_UNICODE", "Payload");
                }

                i++;
            }
            else if (char.IsLowSurrogate(c))
            {
                throw ApplicationValidationException.Create("AUDIT_JSON_INVALID_UNICODE", "Payload");
            }
        }
    }

    private static void ValidateRawJsonStructureAndDuplicateKeys(byte[] utf8Bytes)
    {
        try
        {
            Utf8JsonReader reader = new(
                utf8Bytes,
                new JsonReaderOptions
                {
                    AllowTrailingCommas = false,
                    CommentHandling = JsonCommentHandling.Disallow,
                    MaxDepth = MaxNestingDepth
                });

            Stack<HashSet<string>> objectKeyScopes = new();
            int currentDepth = 0;
            bool hasRootToken = false;

            while (reader.Read())
            {
                hasRootToken = true;
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                        currentDepth++;
                        if (currentDepth > MaxNestingDepth)
                        {
                            throw ApplicationValidationException.Create("AUDIT_JSON_MAX_DEPTH_EXCEEDED", "Payload");
                        }

                        objectKeyScopes.Push(new HashSet<string>(StringComparer.Ordinal));
                        break;

                    case JsonTokenType.EndObject:
                        currentDepth--;
                        if (objectKeyScopes.Count > 0)
                        {
                            objectKeyScopes.Pop();
                        }

                        break;

                    case JsonTokenType.StartArray:
                        currentDepth++;
                        if (currentDepth > MaxNestingDepth)
                        {
                            throw ApplicationValidationException.Create("AUDIT_JSON_MAX_DEPTH_EXCEEDED", "Payload");
                        }

                        break;

                    case JsonTokenType.EndArray:
                        currentDepth--;
                        break;

                    case JsonTokenType.PropertyName:
                    {
                        string propName = reader.GetString()!;
                        ValidateUtf16Surrogates(propName);
                        if (objectKeyScopes.Count > 0 && !objectKeyScopes.Peek().Add(propName))
                        {
                            throw ApplicationValidationException.Create("AUDIT_JSON_DUPLICATE_PROPERTY", "Payload");
                        }

                        break;
                    }

                    case JsonTokenType.String:
                    {
                        string strVal = reader.GetString()!;
                        ValidateUtf16Surrogates(strVal);
                        break;
                    }
                }
            }

            if (!hasRootToken)
            {
                throw ApplicationValidationException.Create("AUDIT_JSON_MALFORMED", "Payload");
            }
        }
        catch (ApplicationValidationException)
        {
            throw;
        }
        catch (JsonException ex)
        {
            if (ex.Message.Contains("depth", StringComparison.OrdinalIgnoreCase))
            {
                throw ApplicationValidationException.Create("AUDIT_JSON_MAX_DEPTH_EXCEEDED", "Payload");
            }

            throw ApplicationValidationException.Create("AUDIT_JSON_MALFORMED", "Payload");
        }
    }

    private static JsonDocument ParseStrictDocument(byte[] utf8Bytes)
    {
        try
        {
            return JsonDocument.Parse(
                utf8Bytes,
                new JsonDocumentOptions
                {
                    AllowTrailingCommas = false,
                    CommentHandling = JsonCommentHandling.Disallow,
                    MaxDepth = MaxNestingDepth
                });
        }
        catch (JsonException ex)
        {
            if (ex.Message.Contains("depth", StringComparison.OrdinalIgnoreCase))
            {
                throw ApplicationValidationException.Create("AUDIT_JSON_MAX_DEPTH_EXCEEDED", "Payload");
            }

            throw ApplicationValidationException.Create("AUDIT_JSON_MALFORMED", "Payload");
        }
    }

    private static void WriteValue(Utf8JsonWriter writer, object? value, int depth, HashSet<object> activeAncestors)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }

        switch (value)
        {
            case JsonDocument doc:
                WriteJsonElement(writer, doc.RootElement, depth);
                return;
            case JsonElement element:
                WriteJsonElement(writer, element, depth);
                return;
            case string str:
                ValidateUtf16Surrogates(str);
                writer.WriteStringValue(str);
                return;
            case bool b:
                writer.WriteBooleanValue(b);
                return;
            case sbyte sb:
                writer.WriteNumberValue(sb);
                return;
            case byte by:
                writer.WriteNumberValue(by);
                return;
            case short s:
                writer.WriteNumberValue(s);
                return;
            case ushort us:
                writer.WriteNumberValue(us);
                return;
            case int i:
                writer.WriteNumberValue(i);
                return;
            case uint ui:
                writer.WriteNumberValue(ui);
                return;
            case long l:
                writer.WriteNumberValue(l);
                return;
            case ulong ul:
                writer.WriteNumberValue(ul);
                return;
            case decimal dec:
                writer.WriteRawValue(FormatCanonicalDecimal(dec), skipInputValidation: false);
                return;
            case Money money:
                writer.WriteRawValue(FormatCanonicalDecimal(money.ToDecimal()), skipInputValidation: false);
                return;
            case Quantity qty:
                writer.WriteRawValue(FormatCanonicalDecimal(qty.ToDecimal()), skipInputValidation: false);
                return;
            case PercentageRate rate:
                writer.WriteRawValue(FormatCanonicalDecimal(rate.ScaledValue / (decimal)LedgerDeskConstants.RateScale), skipInputValidation: false);
                return;
            case TaxAmount tax:
                WriteTaxAmount(writer, tax, depth);
                return;
            case float f:
                throw ApplicationValidationException.Create(
                    float.IsFinite(f) ? "AUDIT_JSON_UNSUPPORTED_NUMERIC_TYPE" : "AUDIT_JSON_NON_FINITE_NUMBER",
                    "Payload");
            case double d:
                throw ApplicationValidationException.Create(
                    double.IsFinite(d) ? "AUDIT_JSON_UNSUPPORTED_NUMERIC_TYPE" : "AUDIT_JSON_NON_FINITE_NUMBER",
                    "Payload");
            case DateOnly dateOnly:
                writer.WriteStringValue(dateOnly.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                return;
            case DateTimeOffset dto:
                writer.WriteStringValue(dto.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture));
                return;
            case DateTime:
                throw ApplicationValidationException.Create("AUDIT_JSON_UNSUPPORTED_TYPE", "Payload");
            case Guid guid:
                writer.WriteStringValue(guid.ToString("D", CultureInfo.InvariantCulture));
                return;
            case Enum enumVal:
            {
                Type enumType = enumVal.GetType();
                if (!Enum.IsDefined(enumType, enumVal))
                {
                    throw ApplicationValidationException.Create("AUDIT_JSON_INVALID_ENUM", "Payload");
                }

                string name = Enum.GetName(enumType, enumVal)
                    ?? throw ApplicationValidationException.Create("AUDIT_JSON_INVALID_ENUM", "Payload");
                writer.WriteStringValue(name);
                return;
            }
        }

        Type runtimeType = value.GetType();

        // Reject known non-serializable / infrastructure CLR types explicitly.
        if (typeof(Delegate).IsAssignableFrom(runtimeType)
            || typeof(Type).IsAssignableFrom(runtimeType)
            || typeof(Stream).IsAssignableFrom(runtimeType)
            || typeof(MemberInfo).IsAssignableFrom(runtimeType)
            || runtimeType == typeof(IntPtr)
            || runtimeType == typeof(UIntPtr)
            || runtimeType == typeof(Half)
            || runtimeType == typeof(System.Numerics.Complex)
            || runtimeType == typeof(TimeSpan)
            || runtimeType == typeof(TimeOnly))
        {
            throw ApplicationValidationException.Create("AUDIT_JSON_UNSUPPORTED_TYPE", "Payload");
        }

        int nextDepth = depth + 1;
        if (nextDepth > MaxNestingDepth)
        {
            throw ApplicationValidationException.Create("AUDIT_JSON_MAX_DEPTH_EXCEEDED", "Payload");
        }

        bool isReferenceType = !runtimeType.IsValueType;
        if (isReferenceType && !activeAncestors.Add(value))
        {
            throw ApplicationValidationException.Create("AUDIT_JSON_CYCLE_DETECTED", "Payload");
        }

        try
        {
            if (TryWriteDictionary(writer, value, nextDepth, activeAncestors))
            {
                return;
            }

            if (value is IEnumerable enumerable)
            {
                writer.WriteStartArray();
                foreach (object? item in enumerable)
                {
                    WriteValue(writer, item, nextDepth, activeAncestors);
                }

                writer.WriteEndArray();
                return;
            }

            WriteClrObject(writer, value, runtimeType, nextDepth, activeAncestors);
        }
        finally
        {
            if (isReferenceType)
            {
                activeAncestors.Remove(value);
            }
        }
    }

    private static void WriteTaxAmount(Utf8JsonWriter writer, TaxAmount tax, int depth)
    {
        if (depth + 1 > MaxNestingDepth)
        {
            throw ApplicationValidationException.Create("AUDIT_JSON_MAX_DEPTH_EXCEEDED", "Payload");
        }

        writer.WriteStartObject();
        writer.WritePropertyName("additionalCess");
        writer.WriteRawValue(FormatCanonicalDecimal(tax.AdditionalCess.ToDecimal()), skipInputValidation: false);
        writer.WritePropertyName("cess");
        writer.WriteRawValue(FormatCanonicalDecimal(tax.Cess.ToDecimal()), skipInputValidation: false);
        writer.WritePropertyName("cgst");
        writer.WriteRawValue(FormatCanonicalDecimal(tax.Cgst.ToDecimal()), skipInputValidation: false);
        writer.WritePropertyName("igst");
        writer.WriteRawValue(FormatCanonicalDecimal(tax.Igst.ToDecimal()), skipInputValidation: false);
        writer.WritePropertyName("sgst");
        writer.WriteRawValue(FormatCanonicalDecimal(tax.Sgst.ToDecimal()), skipInputValidation: false);
        writer.WriteEndObject();
    }

    private static bool TryWriteDictionary(
        Utf8JsonWriter writer,
        object value,
        int depth,
        HashSet<object> activeAncestors)
    {
        List<KeyValuePair<string, object?>>? entries = null;

        if (value is IDictionary nonGenericDict)
        {
            entries = [];
            foreach (DictionaryEntry de in nonGenericDict)
            {
                if (de.Key is not string key)
                {
                    throw ApplicationValidationException.Create("AUDIT_JSON_UNSUPPORTED_TYPE", "Payload");
                }

                ValidateUtf16Surrogates(key);
                entries.Add(new KeyValuePair<string, object?>(key, de.Value));
            }
        }
        else
        {
            Type runtimeType = value.GetType();
            Type? readOnlyDictInterface = runtimeType
                .GetInterfaces()
                .FirstOrDefault(static i =>
                    i.IsGenericType
                    && i.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>));

            if (readOnlyDictInterface is not null)
            {
                Type[] genericArgs = readOnlyDictInterface.GetGenericArguments();
                if (genericArgs[0] != typeof(string))
                {
                    throw ApplicationValidationException.Create("AUDIT_JSON_UNSUPPORTED_TYPE", "Payload");
                }

                entries = [];
                foreach (object? item in (IEnumerable)value)
                {
                    if (item is null)
                    {
                        continue;
                    }

                    Type kvpType = item.GetType();
                    string key = (string)kvpType.GetProperty("Key")!.GetValue(item)!;
                    object? val = kvpType.GetProperty("Value")!.GetValue(item);
                    ValidateUtf16Surrogates(key);
                    entries.Add(new KeyValuePair<string, object?>(key, val));
                }
            }
        }

        if (entries is null)
        {
            return false;
        }

        entries.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Key, b.Key));

        for (int i = 1; i < entries.Count; i++)
        {
            if (StringComparer.Ordinal.Equals(entries[i - 1].Key, entries[i].Key))
            {
                throw ApplicationValidationException.Create("AUDIT_JSON_DUPLICATE_PROPERTY", "Payload");
            }
        }

        writer.WriteStartObject();
        foreach (KeyValuePair<string, object?> entry in entries)
        {
            writer.WritePropertyName(entry.Key);
            WriteValue(writer, entry.Value, depth, activeAncestors);
        }

        writer.WriteEndObject();
        return true;
    }

    private static void WriteClrObject(
        Utf8JsonWriter writer,
        object value,
        Type runtimeType,
        int depth,
        HashSet<object> activeAncestors)
    {
        PropertyInfo[] properties = runtimeType
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(static p => p.CanRead && p.GetIndexParameters().Length == 0 && p.GetMethod is { IsStatic: false })
            .OrderBy(static p => p.Name, StringComparer.Ordinal)
            .ToArray();

        if (properties.Length == 0 && runtimeType != typeof(object))
        {
            throw ApplicationValidationException.Create("AUDIT_JSON_UNSUPPORTED_TYPE", "Payload");
        }

        writer.WriteStartObject();
        foreach (PropertyInfo prop in properties)
        {
            ValidateUtf16Surrogates(prop.Name);
            writer.WritePropertyName(prop.Name);
            object? propVal = prop.GetValue(value);
            WriteValue(writer, propVal, depth, activeAncestors);
        }

        writer.WriteEndObject();
    }

    private static void WriteJsonElement(Utf8JsonWriter writer, JsonElement element, int depth)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                writer.WriteNullValue();
                return;

            case JsonValueKind.True:
                writer.WriteBooleanValue(true);
                return;

            case JsonValueKind.False:
                writer.WriteBooleanValue(false);
                return;

            case JsonValueKind.String:
            {
                string s = element.GetString()!;
                ValidateUtf16Surrogates(s);
                writer.WriteStringValue(s);
                return;
            }

            case JsonValueKind.Number:
            {
                string canonical = CanonicalizeJsonNumberToken(element.GetRawText());
                writer.WriteRawValue(canonical, skipInputValidation: false);
                return;
            }

            case JsonValueKind.Array:
            {
                int nextDepth = depth + 1;
                if (nextDepth > MaxNestingDepth)
                {
                    throw ApplicationValidationException.Create("AUDIT_JSON_MAX_DEPTH_EXCEEDED", "Payload");
                }

                writer.WriteStartArray();
                foreach (JsonElement item in element.EnumerateArray())
                {
                    WriteJsonElement(writer, item, nextDepth);
                }

                writer.WriteEndArray();
                return;
            }

            case JsonValueKind.Object:
            {
                int nextDepth = depth + 1;
                if (nextDepth > MaxNestingDepth)
                {
                    throw ApplicationValidationException.Create("AUDIT_JSON_MAX_DEPTH_EXCEEDED", "Payload");
                }

                List<JsonProperty> props = [];
                HashSet<string> seen = new(StringComparer.Ordinal);
                foreach (JsonProperty prop in element.EnumerateObject())
                {
                    ValidateUtf16Surrogates(prop.Name);
                    if (!seen.Add(prop.Name))
                    {
                        throw ApplicationValidationException.Create("AUDIT_JSON_DUPLICATE_PROPERTY", "Payload");
                    }

                    props.Add(prop);
                }

                props.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));

                writer.WriteStartObject();
                foreach (JsonProperty prop in props)
                {
                    writer.WritePropertyName(prop.Name);
                    WriteJsonElement(writer, prop.Value, nextDepth);
                }

                writer.WriteEndObject();
                return;
            }

            default:
                throw ApplicationValidationException.Create("AUDIT_JSON_MALFORMED", "Payload");
        }
    }

    internal static string FormatCanonicalDecimal(decimal value)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(value, bits);

        UInt128 mantissa = ((UInt128)(uint)bits[2] << 64)
            | ((UInt128)(uint)bits[1] << 32)
            | (uint)bits[0];

        if (mantissa == UInt128.Zero)
        {
            return "0";
        }

        bool isNegative = (bits[3] & unchecked((int)0x8000_0000)) != 0;
        int scale = (bits[3] >> 16) & 0x7F;

        while (scale > 0 && (mantissa % 10) == 0)
        {
            mantissa /= 10;
            scale--;
        }

        string digits = mantissa.ToString(CultureInfo.InvariantCulture);
        return FormatPlainDecimalFromDigits(isNegative, digits, scale);
    }

    internal static string CanonicalizeJsonNumberToken(string rawToken)
    {
        if (string.IsNullOrEmpty(rawToken))
        {
            throw ApplicationValidationException.Create("AUDIT_JSON_INVALID_NUMBER", "Payload");
        }

        int pos = 0;
        bool isNegative = false;
        if (rawToken[pos] == '-')
        {
            isNegative = true;
            pos++;
            if (pos >= rawToken.Length)
            {
                throw ApplicationValidationException.Create("AUDIT_JSON_INVALID_NUMBER", "Payload");
            }
        }

        int intStart = pos;
        if (rawToken[pos] == '0')
        {
            pos++;
            if (pos < rawToken.Length && rawToken[pos] is >= '0' and <= '9')
            {
                throw ApplicationValidationException.Create("AUDIT_JSON_INVALID_NUMBER", "Payload");
            }
        }
        else if (rawToken[pos] is >= '1' and <= '9')
        {
            while (pos < rawToken.Length && rawToken[pos] is >= '0' and <= '9')
            {
                pos++;
            }
        }
        else
        {
            throw ApplicationValidationException.Create("AUDIT_JSON_INVALID_NUMBER", "Payload");
        }

        ReadOnlySpan<char> intPart = rawToken.AsSpan(intStart, pos - intStart);
        ReadOnlySpan<char> fracPart = ReadOnlySpan<char>.Empty;

        if (pos < rawToken.Length && rawToken[pos] == '.')
        {
            pos++;
            int fracStart = pos;
            while (pos < rawToken.Length && rawToken[pos] is >= '0' and <= '9')
            {
                pos++;
            }

            if (pos == fracStart)
            {
                throw ApplicationValidationException.Create("AUDIT_JSON_INVALID_NUMBER", "Payload");
            }

            fracPart = rawToken.AsSpan(fracStart, pos - fracStart);
        }

        int explicitExponent = 0;
        if (pos < rawToken.Length && rawToken[pos] is 'e' or 'E')
        {
            pos++;
            if (pos >= rawToken.Length)
            {
                throw ApplicationValidationException.Create("AUDIT_JSON_INVALID_NUMBER", "Payload");
            }

            bool expNegative = false;
            if (rawToken[pos] == '-')
            {
                expNegative = true;
                pos++;
            }
            else if (rawToken[pos] == '+')
            {
                pos++;
            }

            int expStart = pos;
            while (pos < rawToken.Length && rawToken[pos] is >= '0' and <= '9')
            {
                pos++;
            }

            if (pos == expStart)
            {
                throw ApplicationValidationException.Create("AUDIT_JSON_INVALID_NUMBER", "Payload");
            }

            ReadOnlySpan<char> expSpan = rawToken.AsSpan(expStart, pos - expStart);
            if (!long.TryParse(expSpan, NumberStyles.None, CultureInfo.InvariantCulture, out long expMag)
                || expMag > MaxExplicitExponentMagnitude)
            {
                throw ApplicationValidationException.Create("AUDIT_JSON_NUMERIC_OUT_OF_RANGE", "Payload");
            }

            explicitExponent = (int)(expNegative ? -expMag : expMag);
        }

        if (pos != rawToken.Length)
        {
            throw ApplicationValidationException.Create("AUDIT_JSON_INVALID_NUMBER", "Payload");
        }

        // Combine intPart + fracPart and strip leading and trailing zeros with exact exponent adjustment.
        StringBuilder rawDigitsBuilder = new(intPart.Length + fracPart.Length);
        rawDigitsBuilder.Append(intPart);
        rawDigitsBuilder.Append(fracPart);
        string combined = rawDigitsBuilder.ToString();

        int firstNonZero = 0;
        while (firstNonZero < combined.Length && combined[firstNonZero] == '0')
        {
            firstNonZero++;
        }

        if (firstNonZero == combined.Length)
        {
            return "0";
        }

        int lastNonZero = combined.Length - 1;
        while (lastNonZero > firstNonZero && combined[lastNonZero] == '0')
        {
            lastNonZero--;
        }

        int trailingZerosStripped = (combined.Length - 1) - lastNonZero;
        long effectiveExponent = (long)explicitExponent - fracPart.Length + trailingZerosStripped;
        string sigDigits = combined.Substring(firstNonZero, lastNonZero - firstNonZero + 1);

        if (effectiveExponent < -28)
        {
            throw ApplicationValidationException.Create("AUDIT_JSON_NUMERIC_OUT_OF_RANGE", "Payload");
        }

        int scale = effectiveExponent < 0 ? (int)(-effectiveExponent) : 0;
        int intZeros = effectiveExponent > 0 ? (int)effectiveExponent : 0;

        if (sigDigits.Length + intZeros > 29)
        {
            throw ApplicationValidationException.Create("AUDIT_JSON_NUMERIC_OUT_OF_RANGE", "Payload");
        }

        string unscaledDigits = intZeros > 0
            ? sigDigits + new string('0', intZeros)
            : sigDigits;

        if (!UInt128.TryParse(unscaledDigits, NumberStyles.None, CultureInfo.InvariantCulture, out UInt128 mantissa)
            || mantissa > DecimalMaxMantissa)
        {
            throw ApplicationValidationException.Create("AUDIT_JSON_NUMERIC_OUT_OF_RANGE", "Payload");
        }

        return FormatPlainDecimalFromDigits(isNegative, unscaledDigits, scale);
    }

    private static string FormatPlainDecimalFromDigits(bool isNegative, string digits, int scale)
    {
        if (scale == 0)
        {
            return isNegative ? "-" + digits : digits;
        }

        StringBuilder sb = new(digits.Length + scale + 3);
        if (isNegative)
        {
            sb.Append('-');
        }

        if (digits.Length <= scale)
        {
            sb.Append("0.");
            sb.Append('0', scale - digits.Length);
            sb.Append(digits);
        }
        else
        {
            int split = digits.Length - scale;
            sb.Append(digits, 0, split);
            sb.Append('.');
            sb.Append(digits, split, scale);
        }

        return sb.ToString();
    }
}

