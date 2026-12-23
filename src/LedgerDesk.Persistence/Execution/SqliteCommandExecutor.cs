using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Domain.Common;
using LedgerDesk.Domain.Numeric;
using LedgerDesk.Persistence.Transactions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LedgerDesk.Persistence.Execution;

/// <summary>
/// Centralized parameterized SQLite command executor for <c>LedgerDesk.Persistence</c>.
/// Binds supplied values strictly through <see cref="SqliteParameter"/> instances (converting
/// <see cref="Money"/>, <see cref="Quantity"/>, and <see cref="PercentageRate"/> to exact
/// <see cref="long"/> scaled ticks, rejecting <see cref="float"/> and <see cref="double"/>),
/// translates <see cref="SqliteException"/> through <see cref="SqliteExceptionTranslator"/>, and
/// emits strictly sanitized telemetry without raw SQL text, parameter values, or PII.
/// </summary>
/// <remarks>
/// Security boundary note: This executor binds supplied parameter values through SQLite parameters
/// and validates parameter names, but cannot globally prevent SQL injection if a caller interpolates
/// untrusted data into <c>parameterizedSql</c> before calling it. Callers MUST pass static
/// parameterized SQL constants exclusively.
/// </remarks>
public sealed partial class SqliteCommandExecutor
{
    private readonly ILogger<SqliteCommandExecutor> _logger;

    public SqliteCommandExecutor(ILogger<SqliteCommandExecutor>? logger = null)
    {
        _logger = logger ?? NullLogger<SqliteCommandExecutor>.Instance;
    }

    public async Task<int> ExecuteNonQueryAsync(
        ISqliteTransactionContext transactionContext,
        string operationName,
        string parameterizedSql,
        IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(transactionContext);
        string safeOperation = ValidateOperationName(operationName);
        string sql = ValidateSql(parameterizedSql);

        if (!transactionContext.HasActiveTransaction)
        {
            throw new InvalidOperationException(
                $"Write operation '{safeOperation}' requires an active BEGIN IMMEDIATE transaction.");
        }

        long startTimestamp = Stopwatch.GetTimestamp();
        try
        {
            await using SqliteCommand command = transactionContext.CreateCommand(sql);
            BindParameters(command, parameters);

            int affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            LogSuccessIfEnabled(transactionContext.DatabaseKind, safeOperation, hasActiveTransaction: true, startTimestamp);

            return affected;
        }
        catch (SqliteException ex)
        {
            PersistenceException translated = SqliteExceptionTranslator.Translate(
                ex,
                transactionContext.DatabaseKind,
                safeOperation);
            LogTranslatedFailureIfEnabled(translated, startTimestamp);
            throw translated;
        }
    }

    public async Task<T?> ExecuteScalarAsync<T>(
        ISqliteTransactionContext transactionContext,
        string operationName,
        string parameterizedSql,
        IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(transactionContext);
        string safeOperation = ValidateOperationName(operationName);
        string sql = ValidateSql(parameterizedSql);

        long startTimestamp = Stopwatch.GetTimestamp();
        try
        {
            await using SqliteCommand command = transactionContext.CreateCommand(sql);
            BindParameters(command, parameters);

            object? raw = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            T? converted = ConvertScalarResult<T>(raw);

            LogSuccessIfEnabled(
                transactionContext.DatabaseKind,
                safeOperation,
                transactionContext.HasActiveTransaction,
                startTimestamp);

            return converted;
        }
        catch (SqliteException ex)
        {
            PersistenceException translated = SqliteExceptionTranslator.Translate(
                ex,
                transactionContext.DatabaseKind,
                safeOperation);
            LogTranslatedFailureIfEnabled(translated, startTimestamp);
            throw translated;
        }
    }

    public async Task<T?> ExecuteScalarAsync<T>(
        SqliteLockedReadOnlySession readOnlySession,
        string operationName,
        string parameterizedSql,
        IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(readOnlySession);
        string safeOperation = ValidateOperationName(operationName);
        string sql = ValidateSql(parameterizedSql);

        long startTimestamp = Stopwatch.GetTimestamp();
        try
        {
            await using SqliteCommand command = readOnlySession.Connection.CreateCommand();
            command.CommandText = sql;
            BindParameters(command, parameters);

            object? raw = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            T? converted = ConvertScalarResult<T>(raw);

            LogSuccessIfEnabled(readOnlySession.DatabaseKind, safeOperation, hasActiveTransaction: false, startTimestamp);

            return converted;
        }
        catch (SqliteException ex)
        {
            PersistenceException translated = SqliteExceptionTranslator.Translate(
                ex,
                readOnlySession.DatabaseKind,
                safeOperation);
            LogTranslatedFailureIfEnabled(translated, startTimestamp);
            throw translated;
        }
    }

    public async Task<IReadOnlyList<T>> ExecuteQueryAsync<T>(
        ISqliteTransactionContext transactionContext,
        string operationName,
        string parameterizedSql,
        Func<SqliteDataReader, T> rowMapper,
        IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(transactionContext);
        Guard.NotNull(rowMapper);
        string safeOperation = ValidateOperationName(operationName);
        string sql = ValidateSql(parameterizedSql);

        long startTimestamp = Stopwatch.GetTimestamp();
        try
        {
            await using SqliteCommand command = transactionContext.CreateCommand(sql);
            BindParameters(command, parameters);

            List<T> rows = [];
            await using SqliteDataReader reader = await command
                .ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(rowMapper(reader));
            }

            LogSuccessIfEnabled(
                transactionContext.DatabaseKind,
                safeOperation,
                transactionContext.HasActiveTransaction,
                startTimestamp);

            return rows;
        }
        catch (SqliteException ex)
        {
            PersistenceException translated = SqliteExceptionTranslator.Translate(
                ex,
                transactionContext.DatabaseKind,
                safeOperation);
            LogTranslatedFailureIfEnabled(translated, startTimestamp);
            throw translated;
        }
    }

    public async Task<IReadOnlyList<T>> ExecuteQueryAsync<T>(
        SqliteLockedReadOnlySession readOnlySession,
        string operationName,
        string parameterizedSql,
        Func<SqliteDataReader, T> rowMapper,
        IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(readOnlySession);
        Guard.NotNull(rowMapper);
        string safeOperation = ValidateOperationName(operationName);
        string sql = ValidateSql(parameterizedSql);

        long startTimestamp = Stopwatch.GetTimestamp();
        try
        {
            await using SqliteCommand command = readOnlySession.Connection.CreateCommand();
            command.CommandText = sql;
            BindParameters(command, parameters);

            List<T> rows = [];
            await using SqliteDataReader reader = await command
                .ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(rowMapper(reader));
            }

            LogSuccessIfEnabled(readOnlySession.DatabaseKind, safeOperation, hasActiveTransaction: false, startTimestamp);

            return rows;
        }
        catch (SqliteException ex)
        {
            PersistenceException translated = SqliteExceptionTranslator.Translate(
                ex,
                readOnlySession.DatabaseKind,
                safeOperation);
            LogTranslatedFailureIfEnabled(translated, startTimestamp);
            throw translated;
        }
    }

    internal static void BindParameters(
        SqliteCommand command,
        IReadOnlyDictionary<string, object?>? parameters)
    {
        if (parameters is null || parameters.Count == 0)
        {
            return;
        }

        foreach ((string name, object? value) in parameters)
        {
            if (string.IsNullOrWhiteSpace(name) || !ValidParameterNameRegex().IsMatch(name))
            {
                throw new ArgumentException(
                    $"Invalid SQLite parameter name '{name}'. Parameter names must start with '$' or '@' followed by an identifier.",
                    nameof(parameters));
            }

            object dbValue = ConvertParameterValue(name, value);
            command.Parameters.AddWithValue(name, dbValue);
        }
    }

    private static object ConvertParameterValue(string parameterName, object? value)
    {
        return value switch
        {
            null => DBNull.Value,
            float or double => throw new ArgumentException(
                $"Floating-point parameter '{parameterName}' is prohibited by LedgerDesk numeric policy (NUM-RULE-01). Use Money, Quantity, PercentageRate, or exact integer types.",
                nameof(value)),
            decimal => throw new ArgumentException(
                $"Raw decimal parameter '{parameterName}' is prohibited at the SQLite persistence boundary. Convert explicitly to Money, Quantity, or PercentageRate before binding.",
                nameof(value)),
            Money money => money.ScaledValue,
            Quantity quantity => quantity.ScaledValue,
            PercentageRate rate => rate.ScaledValue,
            DateOnly dateOnly => dateOnly.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            DateTimeOffset dto => dto.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            bool flag => flag ? 1L : 0L,
            long or int or short or byte or sbyte or ushort or uint => Convert.ToInt64(value, CultureInfo.InvariantCulture),
            string text => text,
            byte[] bytes => bytes,
            _ => throw new ArgumentException(
                $"Unsupported SQLite parameter type '{value.GetType().Name}' for parameter '{parameterName}'.",
                nameof(value))
        };
    }

    private static T? ConvertScalarResult<T>(object? raw)
    {
        if (raw is null || raw is DBNull)
        {
            return default;
        }

        Type targetType = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);

        if (targetType == typeof(Money))
        {
            long scaled = Convert.ToInt64(raw, CultureInfo.InvariantCulture);
            return (T)(object)Money.FromScaled(scaled);
        }

        if (targetType == typeof(Quantity))
        {
            long scaled = Convert.ToInt64(raw, CultureInfo.InvariantCulture);
            return (T)(object)Quantity.FromScaled(scaled);
        }

        if (targetType == typeof(PercentageRate))
        {
            long scaled = Convert.ToInt64(raw, CultureInfo.InvariantCulture);
            return (T)(object)PercentageRate.FromScaled(scaled);
        }

        if (targetType == typeof(DateOnly))
        {
            string text = Convert.ToString(raw, CultureInfo.InvariantCulture) ?? string.Empty;
            return (T)(object)DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        if (targetType == typeof(DateTimeOffset))
        {
            string text = Convert.ToString(raw, CultureInfo.InvariantCulture) ?? string.Empty;
            return (T)(object)DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        }

        if (targetType == typeof(bool))
        {
            return (T)(object)(Convert.ToInt64(raw, CultureInfo.InvariantCulture) != 0L);
        }

        if (targetType == typeof(string))
        {
            return (T)(object)(Convert.ToString(raw, CultureInfo.InvariantCulture) ?? string.Empty);
        }

        return (T)Convert.ChangeType(raw, targetType, CultureInfo.InvariantCulture);
    }

    private static string ValidateOperationName(string operationName) =>
        Guard.NotNullOrWhiteSpace(operationName).Trim();

    private static string ValidateSql(string parameterizedSql) =>
        Guard.NotNullOrWhiteSpace(parameterizedSql);

    private static long ElapsedMs(long startTimestamp) =>
        (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;

    private void LogSuccessIfEnabled(
        DatabaseKind databaseKind,
        string operationName,
        bool hasActiveTransaction,
        long startTimestamp)
    {
        if (!_logger.IsEnabled(LogLevel.Debug))
        {
            return;
        }

        long elapsedMs = ElapsedMs(startTimestamp);
        LogCommandSucceeded(_logger, databaseKind, operationName, hasActiveTransaction, elapsedMs);
    }

    private void LogTranslatedFailureIfEnabled(PersistenceException translated, long startTimestamp)
    {
        if (!_logger.IsEnabled(LogLevel.Warning))
        {
            return;
        }

        string? triggerCode = translated is PersistenceConstraintViolationException constraintEx
            ? constraintEx.TriggerCode
            : null;
        long elapsedMs = ElapsedMs(startTimestamp);

        LogCommandFailed(
            _logger,
            translated.DatabaseKind,
            translated.OperationName ?? "Unknown",
            translated.SqliteErrorCode,
            translated.SqliteExtendedErrorCode,
            triggerCode ?? "None",
            elapsedMs);
    }

    [LoggerMessage(
        EventId = 2101,
        Level = LogLevel.Debug,
        Message = "SQLite command completed. DatabaseKind={DatabaseKind}, Operation={OperationName}, HasActiveTransaction={HasActiveTransaction}, ElapsedMs={ElapsedMs}")]
    private static partial void LogCommandSucceeded(
        ILogger logger,
        DatabaseKind databaseKind,
        string operationName,
        bool hasActiveTransaction,
        long elapsedMs);

    [LoggerMessage(
        EventId = 2102,
        Level = LogLevel.Warning,
        Message = "SQLite command failed. DatabaseKind={DatabaseKind}, Operation={OperationName}, SqliteCode={SqliteErrorCode}, SqliteExtendedCode={SqliteExtendedErrorCode}, TriggerCode={TriggerCode}, ElapsedMs={ElapsedMs}")]
    private static partial void LogCommandFailed(
        ILogger logger,
        DatabaseKind? databaseKind,
        string operationName,
        int? sqliteErrorCode,
        int? sqliteExtendedErrorCode,
        string triggerCode,
        long elapsedMs);

    [GeneratedRegex(@"^[\$@][A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidParameterNameRegex();
}

