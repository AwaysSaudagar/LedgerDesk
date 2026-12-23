using Dapper;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Connections;
using Microsoft.Data.Sqlite;

namespace LedgerDesk.DataAccess.Repositories;

/// <summary>
/// Dapper-backed implementation of <see cref="ICompanyRegistryRepository"/>.
/// All filesystem probes and database connections flow strictly through <see cref="ISqliteConnectionFactory"/>
/// and <c>WorkspacePathGuard</c>.
/// </summary>
public sealed class CompanyRegistryRepository : ICompanyRegistryRepository
{
    private readonly ISqliteConnectionFactory _connectionFactory;

    public CompanyRegistryRepository(ISqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = Guard.NotNull(connectionFactory);
    }

    public string WorkspaceRootDirectory => _connectionFactory.WorkspaceRootDirectory;

    public string LogDirectory => _connectionFactory.LogDirectory;

    public Task<bool> IsRegistryInitializedAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool exists = _connectionFactory.RegistryDatabaseExists();
        return Task.FromResult(exists);
    }

    public async Task<int> GetRegisteredCompanyCountAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!_connectionFactory.RegistryDatabaseExists())
        {
            return 0;
        }

        await using SqliteConnection connection = await _connectionFactory
            .OpenReadOnlyVerificationConnectionAsync(_connectionFactory.RegistryDatabasePath, cancellationToken)
            .ConfigureAwait(false);

        const string tableCheckSql =
            "SELECT COUNT(1) FROM sqlite_master WHERE type = 'table' AND name = 'companies';";
        int hasTable = await connection
            .ExecuteScalarAsync<int>(new CommandDefinition(tableCheckSql, cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        if (hasTable == 0)
        {
            return 0;
        }

        const string countSql = "SELECT COUNT(1) FROM companies WHERE is_active = 1;";
        return await connection
            .ExecuteScalarAsync<int>(new CommandDefinition(countSql, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
    }
}
