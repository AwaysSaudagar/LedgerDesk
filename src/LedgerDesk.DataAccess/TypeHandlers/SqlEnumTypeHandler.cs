using System.Data;
using Dapper;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Mapping;

namespace LedgerDesk.DataAccess.TypeHandlers;

/// <summary>
/// Dapper type handler binding and materializing persisted <typeparamref name="TEnum"/> columns
/// strictly through <see cref="SqlEnumCodec"/> with zero reflection or case-insensitive fallback
/// (<c>DEC-P93B1-02</c>).
/// </summary>
public sealed class SqlEnumTypeHandler<TEnum> : SqlMapper.TypeHandler<TEnum>
    where TEnum : struct, Enum
{
    public override void SetValue(IDbDataParameter parameter, TEnum value)
    {
        Guard.NotNull(parameter);
        parameter.DbType = DbType.String;
        parameter.Value = SqlEnumCodec.ToSql(value);
    }

    public override TEnum Parse(object value)
    {
        if (value is null || value is DBNull)
        {
            throw new InvalidCastException(
                $"Cannot convert NULL or DBNull into non-nullable enum '{typeof(TEnum).Name}'.");
        }

        if (value is not string text)
        {
            throw new InvalidCastException(
                $"Cannot convert value of type '{value.GetType().FullName}' into enum '{typeof(TEnum).Name}'. Expected SQLite TEXT literal.");
        }

        return SqlEnumCodec.FromSql<TEnum>(text);
    }
}

