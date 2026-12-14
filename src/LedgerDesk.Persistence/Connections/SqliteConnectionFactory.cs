using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Configuration;
using Microsoft.Data.Sqlite;

namespace LedgerDesk.Persistence.Connections;

/// <summary>
/// Opens file-backed SQLite connections enforcing LedgerDesk persistence invariants.
/// </summary>
public sealed class SqliteConnectionFactory : ISqliteConnectionFactory
{
    private readonly SqliteWorkspaceOptions _options;

    public SqliteConnectionFactory(SqliteWorkspaceOptions options)
    {
        _options = Guard.NotNull(options);
    }

    public string RegistryDatabasePath => _options.RegistryDatabasePath;

    public string WorkspaceRootDirectory => _options.WorkspaceRootDirectory;

    public string LogDirectory => _options.LogDirectory;

    public async Task<SqliteConnection> OpenConnectionAsync(
        string databasePath,
        CancellationToken cancellationToken = default)
    {
        string normalizedPath = Path.GetFullPath(Guard.NotNullOrWhiteSpace(databasePath));
        string? directory = Path.GetDirectoryName(normalizedPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        SqliteConnectionStringBuilder builder = new()
        {
            DataSource = normalizedPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
            ForeignKeys = true
        };

        SqliteConnection connection = new(builder.ToString());
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            await using SqliteCommand pragmaCommand = connection.CreateCommand();
            pragmaCommand.CommandText =
                "PRAGMA journal_mode = WAL; " +
                "PRAGMA foreign_keys = ON; " +
                "PRAGMA synchronous = FULL; " +
                "PRAGMA busy_timeout = 5000;";
            await pragmaCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}

