using LedgerDesk.Persistence.Security;
using Microsoft.Data.Sqlite;

namespace LedgerDesk.Persistence.Connections;

/// <summary>
/// Infrastructure factory creating validated SQLite connections with separate read-write
/// (<c>WAL</c>, <c>foreign_keys = ON</c>, <c>synchronous = FULL</c>, <c>busy_timeout = 5000</c>, <c>temp_store = MEMORY</c>)
/// and non-pooled read-only verification (<c>ReadOnly</c>, <c>Pooling = false</c>, <c>query_only = ON</c>,
/// <c>foreign_keys = ON</c>, <c>busy_timeout = 5000</c>, <c>temp_store = MEMORY</c>) initialization paths.
/// </summary>
public interface ISqliteConnectionFactory
{
    WorkspacePathGuard PathGuard { get; }

    string RegistryDatabasePath { get; }

    string WorkspaceRootDirectory { get; }

    string LogDirectory { get; }

    /// <summary>
    /// Validates the registry database path through <see cref="WorkspacePathGuard"/> before checking existence.
    /// </summary>
    bool RegistryDatabaseExists();

    /// <summary>
    /// Validates <paramref name="companyId"/> (UUID v4) and its derived path through
    /// <see cref="WorkspacePathGuard"/> before checking existence.
    /// </summary>
    bool CompanyDatabaseExists(string companyId);

    /// <summary>
    /// Resolves and validates the canonical company database path for <paramref name="companyId"/>.
    /// </summary>
    string GetCompanyDatabasePath(string companyId);

    /// <summary>
    /// Opens a read-write connection to <c>registry.db</c> configured with mandatory read-write PRAGMAs.
    /// </summary>
    Task<SqliteConnection> OpenRegistryConnectionAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens a read-write connection to <c>Companies/&lt;companyId&gt;/company.db</c> configured with
    /// mandatory read-write PRAGMAs.
    /// </summary>
    Task<SqliteConnection> OpenCompanyConnectionAsync(string companyId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens a read-write connection to a strictly validated canonical workspace database path
    /// (<c>registry.db</c>, <c>Companies/&lt;uuid&gt;/company.db</c>, or <c>.staging/&lt;uuid&gt;/&lt;name&gt;.db</c>).
    /// </summary>
    Task<SqliteConnection> OpenConnectionAsync(string databasePath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens a strictly non-pooled, read-only verification connection to an existing canonical workspace
    /// database without creating files or mutating journal mode.
    /// </summary>
    Task<SqliteConnection> OpenReadOnlyVerificationConnectionAsync(
        string databasePath,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates <paramref name="databasePath"/> and clears its SQLite connection pool.
    /// </summary>
    void ClearPool(string databasePath);
}
