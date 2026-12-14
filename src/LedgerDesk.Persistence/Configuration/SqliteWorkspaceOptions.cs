using LedgerDesk.Domain.Common;

namespace LedgerDesk.Persistence.Configuration;

/// <summary>
/// Immutable local workspace directory configuration for SQLite databases and structured logs.
/// </summary>
public sealed class SqliteWorkspaceOptions
{
    public SqliteWorkspaceOptions(string workspaceRootDirectory, string? logDirectory = null)
    {
        WorkspaceRootDirectory = Path.GetFullPath(Guard.NotNullOrWhiteSpace(workspaceRootDirectory));
        LogDirectory = string.IsNullOrWhiteSpace(logDirectory)
            ? Path.Combine(WorkspaceRootDirectory, "Logs")
            : Path.GetFullPath(logDirectory);
        RegistryDatabasePath = Path.Combine(WorkspaceRootDirectory, "registry.db");
    }

    public string WorkspaceRootDirectory { get; }

    public string LogDirectory { get; }

    public string RegistryDatabasePath { get; }

    public static SqliteWorkspaceOptions CreateDefault()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string root = Path.Combine(localAppData, LedgerDeskConstants.ApplicationName);
        return new SqliteWorkspaceOptions(root);
    }
}

