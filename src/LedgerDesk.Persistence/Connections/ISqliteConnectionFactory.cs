using Microsoft.Data.Sqlite;

namespace LedgerDesk.Persistence.Connections;

/// <summary>
/// Infrastructure factory creating SQLite connections configured with LedgerDesk mandatory PRAGMAs
/// (<c>WAL</c>, <c>foreign_keys = ON</c>, <c>synchronous = FULL</c>, <c>busy_timeout = 5000</c>).
/// </summary>
public interface ISqliteConnectionFactory
{
    string RegistryDatabasePath { get; }

    string WorkspaceRootDirectory { get; }

    string LogDirectory { get; }

    Task<SqliteConnection> OpenConnectionAsync(string databasePath, CancellationToken cancellationToken = default);
}

