using System.Data;
using System.Globalization;
using System.Text.RegularExpressions;
using Dapper;
using LedgerDesk.Domain.Common;

namespace LedgerDesk.DataAccess.TypeHandlers;

/// <summary>
/// Dapper type handler persisting <see cref="DateOnly"/> strictly as canonical 10-character ISO-8601
/// <c>yyyy-MM-dd</c> <c>TEXT</c> values (<c>CultureInfo.InvariantCulture</c>).
/// </summary>
public sealed class DateOnlyTypeHandler : SqlMapper.TypeHandler<DateOnly>
{
    private const string CanonicalDateFormat = "yyyy-MM-dd";

    public override void SetValue(IDbDataParameter parameter, DateOnly value)
    {
        Guard.NotNull(parameter);
        parameter.DbType = DbType.String;
        parameter.Value = value.ToString(CanonicalDateFormat, CultureInfo.InvariantCulture);
    }

    public override DateOnly Parse(object value)
    {
        if (value is null || value is DBNull)
        {
            throw new InvalidCastException("Cannot convert NULL or DBNull into non-nullable DateOnly.");
        }

        if (value is not string text)
        {
            throw new InvalidCastException(
                $"Cannot convert value of type '{value.GetType().FullName}' into DateOnly. Expected ISO-8601 yyyy-MM-dd TEXT.");
        }

        if (text.Length != 10
            || !DateOnly.TryParseExact(text, CanonicalDateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly parsed))
        {
            throw new FormatException(
                $"Persisted date value '{text}' does not match canonical ISO-8601 '{CanonicalDateFormat}' format.");
        }

        return parsed;
    }
}

/// <summary>
/// Dapper type handler persisting <see cref="DateTimeOffset"/> as UTC ISO-8601 round-trip (<c>"O"</c>)
/// <c>TEXT</c> values and parsing strictly explicit-offset ISO-8601 timestamps normalized to UTC
/// using <see cref="DateTimeStyles.None"/> (<c>DEC-P93B1-03</c>).
/// </summary>
public sealed partial class DateTimeOffsetTypeHandler : SqlMapper.TypeHandler<DateTimeOffset>
{
    public override void SetValue(IDbDataParameter parameter, DateTimeOffset value)
    {
        Guard.NotNull(parameter);
        DateTimeOffset utc = value.ToUniversalTime();
        parameter.DbType = DbType.String;
        parameter.Value = utc.ToString("O", CultureInfo.InvariantCulture);
    }

    public override DateTimeOffset Parse(object value)
    {
        if (value is null || value is DBNull)
        {
            throw new InvalidCastException("Cannot convert NULL or DBNull into non-nullable DateTimeOffset.");
        }

        if (value is not string text)
        {
            throw new InvalidCastException(
                $"Cannot convert value of type '{value.GetType().FullName}' into DateTimeOffset. Expected ISO-8601 UTC/explicit-offset TEXT.");
        }

        // Strict pre-parse validation rejects whitespace, date-only strings, space separators,
        // and timezone-less timestamps independently of machine local timezone.
        if (!ExplicitOffsetIsoTimestampRegex().IsMatch(text))
        {
            throw new FormatException(
                $"Persisted timestamp value '{text}' must be an ISO-8601 timestamp with an explicit 'Z' or '±HH:mm' offset.");
        }

        // DateTimeStyles.None is mandatory for DateTimeOffset (RoundtripKind is not supported for DateTimeOffset).
        if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset parsed))
        {
            throw new FormatException(
                $"Persisted timestamp value '{text}' is not a valid ISO-8601 DateTimeOffset.");
        }

        return parsed.ToUniversalTime();
    }

    [GeneratedRegex(
        @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:Z|[+-]\d{2}:\d{2})$",
        RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitOffsetIsoTimestampRegex();
}

