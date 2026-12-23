using LedgerDesk.Persistence.Security;
using Microsoft.Data.Sqlite;

namespace LedgerDesk.Persistence.Connections;

/// <summary>
/// Infrastructure factory creating validated SQLite connections with explicit separation between:
/// <list type="bullet">
/// <item>Migration/creation read-write opens (<c>ReadWriteCreate</c>, <c>WAL</c>, <c>synchronous = FULL</c>);</item>
/// <item>Runtime existing-database read-write opens (<c>ReadWrite</c>, never creating missing files); and</item>
/// <item>Non-pooled read-only query/verification opens (<c>ReadOnly</c>, <c>Pooling = false</c>, <c>query_only = ON</c>).</item>
/// </list>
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
    /// Opens a <c>ReadWriteCreate</c> connection to <c>registry.db</c> configured with mandatory
    /// read-write PRAGMAs (intended for initial database creation and schema migrations).
    /// </summary>
    Task<SqliteConnection> OpenRegistryConnectionAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens a <c>ReadWriteCreate</c> connection to <c>Companies/&lt;companyId&gt;/company.db</c>
    /// configured with mandatory read-write PRAGMAs (intended for initial creation and migrations).
    /// </summary>
    Task<SqliteConnection> OpenCompanyConnectionAsync(string companyId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens a <c>ReadWrite</c> connection to an ALREADY EXISTING <c>registry.db</c> configured with
    /// mandatory read-write PRAGMAs. Never creates an empty database file if absent.
    /// </summary>
    Task<SqliteConnection> OpenExistingRegistryWriteConnectionAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens a <c>ReadWrite</c> connection to an ALREADY EXISTING <c>Companies/&lt;companyId&gt;/company.db</c>
    /// configured with mandatory read-write PRAGMAs. Never creates an empty database file if absent.
    /// </summary>
    Task<SqliteConnection> OpenExistingCompanyWriteConnectionAsync(
        string companyId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens a <c>ReadWriteCreate</c> connection to a strictly validated canonical workspace database path
    /// (<c>registry.db</c>, <c>Companies/&lt;uuid&gt;/company.db</c>, or <c>.staging/&lt;uuid&gt;/&lt;name&gt;.db</c>).
    /// </summary>
    Task<SqliteConnection> OpenConnectionAsync(string databasePath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Low-level, un-locked, non-pooled read-only primitive for an existing <c>registry.db</c>
    /// (<c>ReadOnly</c>, <c>Pooling = false</c>, <c>query_only = ON</c>; never mutates journal mode).
    /// Direct callers MUST hold <c>IWorkspaceLock</c> or use <c>SqliteUnitOfWorkFactory.OpenRegistryReadOnlySessionAsync</c>.
    /// </summary>
    Task<SqliteConnection> OpenRegistryReadOnlyConnectionAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Low-level, un-locked, non-pooled read-only primitive for an existing company database
    /// (<c>ReadOnly</c>, <c>Pooling = false</c>, <c>query_only = ON</c>; never mutates journal mode).
    /// Direct callers MUST hold <c>IWorkspaceLock</c> or use <c>SqliteUnitOfWorkFactory.OpenCompanyReadOnlySessionAsync</c>.
    /// </summary>
    Task<SqliteConnection> OpenCompanyReadOnlyConnectionAsync(
        string companyId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens a strictly non-pooled, read-only verification connection to an existing canonical workspace
    /// database without creating files or mutating journal mode.
    /// </summary>
    Task<SqliteConnection> OpenReadOnlyVerificationConnectionAsync(
        string databasePath,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates <paramref name="databasePath"/> and clears all pooled SQLite read-write connection
    /// pools associated with that database.
    /// </summary>
    void ClearPool(string databasePath);
}
