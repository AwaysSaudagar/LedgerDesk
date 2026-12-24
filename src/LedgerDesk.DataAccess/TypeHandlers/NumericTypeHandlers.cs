using System.Data;
using Dapper;
using LedgerDesk.Domain.Common;
using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.DataAccess.TypeHandlers;

/// <summary>
/// Strict exact-<see cref="long"/> extraction shared by LedgerDesk scaled numeric Dapper handlers.
/// Rejects <see cref="float"/>, <see cref="double"/> (SQLite <c>REAL</c>), <see cref="decimal"/>,
/// <see cref="string"/>, <see cref="bool"/>, <see langword="null"/>, and <see cref="DBNull"/> so
/// hidden rounding or scale ambiguity can never occur at the persistence boundary (<c>NUM-RULE-01</c>).
/// </summary>
internal static class SqliteScaledInt64Conversion
{
    public static long ExtractExactInt64(object? value, string targetTypeName)
    {
        if (value is null || value is DBNull)
        {
            throw new InvalidCastException(
                $"Cannot convert NULL or DBNull into non-nullable {targetTypeName}.");
        }

        return value switch
        {
            long l => l,
            int i => i,
            short s => s,
            sbyte sb => sb,
            byte b => b,
            ushort us => us,
            uint ui => ui,
            ulong ul => checked((long)ul),
            _ => throw new InvalidCastException(
                $"Cannot convert value of type '{value.GetType().FullName}' into {targetTypeName}. " +
                "Persisted scaled numeric columns must store exact 64-bit SQLite INTEGER ticks.")
        };
    }
}

/// <summary>
/// Dapper type handler persisting <see cref="Money"/> as exact 10,000-scaled signed 64-bit SQLite
/// <c>INTEGER</c> ticks (<c>*_money_scaled</c>; <c>NUM-SPEC-7.5.2 §1</c>).
/// </summary>
public sealed class MoneyTypeHandler : SqlMapper.TypeHandler<Money>
{
    public override void SetValue(IDbDataParameter parameter, Money value)
    {
        Guard.NotNull(parameter);
        parameter.DbType = DbType.Int64;
        parameter.Value = value.ScaledValue;
    }

    public override Money Parse(object value)
    {
        long scaled = SqliteScaledInt64Conversion.ExtractExactInt64(value, nameof(Money));
        return Money.FromScaled(scaled);
    }
}

/// <summary>
/// Dapper type handler persisting <see cref="Quantity"/> as exact 10,000-scaled signed 64-bit SQLite
/// <c>INTEGER</c> ticks (<c>*_quantity_scaled</c>; <c>NUM-SPEC-7.5.2 §1</c>).
/// </summary>
public sealed class QuantityTypeHandler : SqlMapper.TypeHandler<Quantity>
{
    public override void SetValue(IDbDataParameter parameter, Quantity value)
    {
        Guard.NotNull(parameter);
        parameter.DbType = DbType.Int64;
        parameter.Value = value.ScaledValue;
    }

    public override Quantity Parse(object value)
    {
        long scaled = SqliteScaledInt64Conversion.ExtractExactInt64(value, nameof(Quantity));
        return Quantity.FromScaled(scaled);
    }
}

/// <summary>
/// Dapper type handler persisting <see cref="PercentageRate"/> as exact 10,000-scaled non-negative
/// 64-bit SQLite <c>INTEGER</c> ticks (<c>*_percentage_scaled</c>; <c>NUM-SPEC-7.5.2 §1</c>).
/// </summary>
public sealed class PercentageRateTypeHandler : SqlMapper.TypeHandler<PercentageRate>
{
    public override void SetValue(IDbDataParameter parameter, PercentageRate value)
    {
        Guard.NotNull(parameter);
        parameter.DbType = DbType.Int64;
        parameter.Value = value.ScaledValue;
    }

    public override PercentageRate Parse(object value)
    {
        long scaled = SqliteScaledInt64Conversion.ExtractExactInt64(value, nameof(PercentageRate));
        return PercentageRate.FromScaled(scaled);
    }
}

