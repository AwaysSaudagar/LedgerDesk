using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Security;

namespace LedgerDesk.Persistence.Configuration;

/// <summary>
/// Immutable local workspace directory configuration for SQLite databases and structured logs,
/// validated at construction time through <see cref="WorkspacePathGuard"/>.
/// </summary>
public sealed class SqliteWorkspaceOptions
{
    public SqliteWorkspaceOptions(string workspaceRootDirectory, string? logDirectory = null)
    {
        PathGuard = new WorkspacePathGuard(workspaceRootDirectory);
        WorkspaceRootDirectory = PathGuard.WorkspaceRootDirectory;

        LogDirectory = string.IsNullOrWhiteSpace(logDirectory)
            ? WorkspacePathGuard.ValidateLocalDirectoryPath(Path.Combine(WorkspaceRootDirectory, "Logs"))
            : WorkspacePathGuard.ValidateLocalDirectoryPath(logDirectory);

        RegistryDatabasePath = PathGuard.GetRegistryDatabasePath();
        CompaniesDirectory = Path.Combine(WorkspaceRootDirectory, WorkspacePathGuard.CompaniesFolderName);
        BackupsDirectory = Path.Combine(WorkspaceRootDirectory, WorkspacePathGuard.BackupsFolderName);
        StagingDirectory = Path.Combine(WorkspaceRootDirectory, WorkspacePathGuard.StagingFolderName);
        PreRestoreDirectory = Path.Combine(WorkspaceRootDirectory, WorkspacePathGuard.PreRestoreFolderName);
        QuarantineDirectory = Path.Combine(WorkspaceRootDirectory, WorkspacePathGuard.QuarantineFolderName);
    }

    public WorkspacePathGuard PathGuard { get; }

    public string WorkspaceRootDirectory { get; }

    public string LogDirectory { get; }

    public string RegistryDatabasePath { get; }

    public string CompaniesDirectory { get; }

    public string BackupsDirectory { get; }

    public string StagingDirectory { get; }

    public string PreRestoreDirectory { get; }

    public string QuarantineDirectory { get; }

    public static SqliteWorkspaceOptions CreateDefault()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string root = Path.Combine(localAppData, LedgerDeskConstants.ApplicationName);
        return new SqliteWorkspaceOptions(root);
    }
}
