using Dapper;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.DataAccess.TypeHandlers;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Execution;
using LedgerDesk.Persistence.Transactions;
using Microsoft.Data.Sqlite;

namespace LedgerDesk.DataAccess.Repositories;

/// <summary>
/// Shared internal Dapper execution helper for company repositories.
/// Centralizes reuse of <see cref="DapperTypeHandlerRegistrar.RegisterAll"/>,
/// Company <see cref="IUnitOfWork"/> validation, locked read-only session execution,
/// and sanitized <see cref="SqliteExceptionTranslator"/> translation.
/// </summary>
internal static class DapperRepositoryHelper
{
    public static void EnsureTypeHandlersRegistered()
    {
        DapperTypeHandlerRegistrar.RegisterAll();
    }

    public static ISqliteTransactionContext GetCompanyTransactionContext(
        IUnitOfWork unitOfWork,
        string operationName,
        bool requireActiveTransaction)
    {
        Guard.NotNull(unitOfWork);
        string safeOperation = Guard.NotNullOrWhiteSpace(operationName);

        if (unitOfWork.DatabaseKind != DatabaseKind.Company || string.IsNullOrWhiteSpace(unitOfWork.CompanyId))
        {
            throw new InvalidOperationException(
                $"Operation '{safeOperation}' requires a Company database unit of work with a valid CompanyId.");
        }

        if (requireActiveTransaction && !unitOfWork.HasActiveTransaction)
        {
            throw new InvalidOperationException(
                $"Write operation '{safeOperation}' requires an active BEGIN IMMEDIATE transaction.");
        }

        ISqliteTransactionContext context = SqliteTransactionContextAccessor.GetRequiredContext(unitOfWork);

        if (!context.HasActiveTransaction || context.Transaction is null)
        {
            string message = requireActiveTransaction
                ? $"Write operation '{safeOperation}' requires an active BEGIN IMMEDIATE transaction."
                : $"Transactional read operation '{safeOperation}' requires an active transaction on the supplied unit of work.";
            throw new InvalidOperationException(message);
        }

        return context;
    }

    public static async Task<T> ExecuteReadOnlyAsync<T>(
        SqliteUnitOfWorkFactory unitOfWorkFactory,
        string companyId,
        string operationName,
        Func<SqliteConnection, CancellationToken, Task<T>> query,
        CancellationToken cancellationToken)
    {
        Guard.NotNull(unitOfWorkFactory);
        Guard.NotNull(query);
        string safeOperation = Guard.NotNullOrWhiteSpace(operationName);

        EnsureTypeHandlersRegistered();

        await using SqliteLockedReadOnlySession session = await unitOfWorkFactory
            .OpenCompanyReadOnlySessionAsync(companyId, cancellationToken)
            .ConfigureAwait(false);

        try
        {
            return await query(session.Connection, cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException ex)
        {
            throw SqliteExceptionTranslator.Translate(ex, DatabaseKind.Company, safeOperation);
        }
    }

    public static async Task<T> ExecuteWithUnitOfWorkAsync<T>(
        IUnitOfWork unitOfWork,
        string operationName,
        bool requireActiveTransaction,
        Func<ISqliteTransactionContext, CancellationToken, Task<T>> work,
        CancellationToken cancellationToken)
    {
        Guard.NotNull(work);
        string safeOperation = Guard.NotNullOrWhiteSpace(operationName);

        EnsureTypeHandlersRegistered();
        ISqliteTransactionContext context = GetCompanyTransactionContext(
            unitOfWork,
            safeOperation,
            requireActiveTransaction);

        try
        {
            return await work(context, cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException ex)
        {
            throw SqliteExceptionTranslator.Translate(ex, DatabaseKind.Company, safeOperation);
        }
    }

    public static async Task ExecuteWithUnitOfWorkAsync(
        IUnitOfWork unitOfWork,
        string operationName,
        bool requireActiveTransaction,
        Func<ISqliteTransactionContext, CancellationToken, Task> work,
        CancellationToken cancellationToken)
    {
        Guard.NotNull(work);
        string safeOperation = Guard.NotNullOrWhiteSpace(operationName);

        EnsureTypeHandlersRegistered();
        ISqliteTransactionContext context = GetCompanyTransactionContext(
            unitOfWork,
            safeOperation,
            requireActiveTransaction);

        try
        {
            await work(context, cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException ex)
        {
            throw SqliteExceptionTranslator.Translate(ex, DatabaseKind.Company, safeOperation);
        }
    }

    public static Task<T?> QuerySingleOrDefaultAsync<T>(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql,
        object? parameters,
        CancellationToken cancellationToken)
    {
        CommandDefinition command = new(
            sql,
            parameters,
            transaction: transaction,
            cancellationToken: cancellationToken);

        return connection.QuerySingleOrDefaultAsync<T>(command);
    }

    public static async Task<IReadOnlyList<T>> QueryListAsync<T>(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql,
        object? parameters,
        CancellationToken cancellationToken)
    {
        CommandDefinition command = new(
            sql,
            parameters,
            transaction: transaction,
            cancellationToken: cancellationToken);

        IEnumerable<T> rows = await connection.QueryAsync<T>(command).ConfigureAwait(false);
        return rows.AsList().AsReadOnly();
    }

    public static Task<T?> ExecuteScalarAsync<T>(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql,
        object? parameters,
        CancellationToken cancellationToken)
    {
        CommandDefinition command = new(
            sql,
            parameters,
            transaction: transaction,
            cancellationToken: cancellationToken);

        return connection.ExecuteScalarAsync<T>(command);
    }

    public static Task<int> ExecuteNonQueryAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql,
        object? parameters,
        CancellationToken cancellationToken)
    {
        CommandDefinition command = new(
            sql,
            parameters,
            transaction: transaction,
            cancellationToken: cancellationToken);

        return connection.ExecuteAsync(command);
    }
}

