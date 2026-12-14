using System.Data;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Connections;
using Microsoft.Data.Sqlite;

namespace LedgerDesk.Persistence.Transactions;

/// <summary>
/// SQLite implementation of <see cref="IUnitOfWork"/> enforcing explicit <c>BEGIN IMMEDIATE</c>
/// write transactions for atomic financial and inventory posting.
/// </summary>
public sealed class SqliteUnitOfWork : IUnitOfWork
{
    private readonly ISqliteConnectionFactory _connectionFactory;
    private readonly string _databasePath;
    private SqliteConnection? _connection;
    private bool _hasActiveTransaction;
    private bool _disposed;

    public SqliteUnitOfWork(ISqliteConnectionFactory connectionFactory)
        : this(connectionFactory, Guard.NotNull(connectionFactory).RegistryDatabasePath)
    {
    }

    public SqliteUnitOfWork(ISqliteConnectionFactory connectionFactory, string databasePath)
    {
        _connectionFactory = Guard.NotNull(connectionFactory);
        _databasePath = Guard.NotNullOrWhiteSpace(databasePath);
    }

    public bool HasActiveTransaction => _hasActiveTransaction;

    public SqliteConnection? ActiveConnection => _connection;

    public async Task BeginImmediateAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_hasActiveTransaction)
        {
            throw new InvalidOperationException("A SQLite transaction is already active on this unit of work.");
        }

        _connection ??= await _connectionFactory
            .OpenConnectionAsync(_databasePath, cancellationToken)
            .ConfigureAwait(false);

        await using SqliteCommand beginCommand = _connection.CreateCommand();
        beginCommand.CommandText = "BEGIN IMMEDIATE;";
        await beginCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        _hasActiveTransaction = true;
    }

    public async Task CommitAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!_hasActiveTransaction || _connection is null)
        {
            throw new InvalidOperationException("No active SQLite transaction to commit.");
        }

        await using SqliteCommand commitCommand = _connection.CreateCommand();
        commitCommand.CommandText = "COMMIT;";
        await commitCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        _hasActiveTransaction = false;
    }

    public async Task RollbackAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!_hasActiveTransaction || _connection is null)
        {
            return;
        }

        await using SqliteCommand rollbackCommand = _connection.CreateCommand();
        rollbackCommand.CommandText = "ROLLBACK;";
        await rollbackCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        _hasActiveTransaction = false;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        if (_hasActiveTransaction && _connection is { State: ConnectionState.Open })
        {
            try
            {
                await RollbackAsync().ConfigureAwait(false);
            }
            catch (SqliteException)
            {
                _hasActiveTransaction = false;
            }
        }

        if (_connection is not null)
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
            _connection = null;
        }

        _disposed = true;
    }
}

