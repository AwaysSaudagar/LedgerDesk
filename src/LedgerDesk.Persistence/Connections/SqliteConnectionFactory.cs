using System.Globalization;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Configuration;
using LedgerDesk.Persistence.Security;
using Microsoft.Data.Sqlite;

namespace LedgerDesk.Persistence.Connections;

/// <summary>
/// Opens validated file-backed SQLite connections enforcing LedgerDesk workspace path security
/// and separate migration (<c>ReadWriteCreate</c>), runtime (<c>ReadWrite</c>), and non-pooled
/// read-only (<c>ReadOnly</c>, <c>query_only = ON</c>) PRAGMA initialization invariants.
/// </summary>
public sealed class SqliteConnectionFactory : ISqliteConnectionFactory
{
    private const string ReadWritePostWalPragmas =
        "PRAGMA foreign_keys = ON; " +
        "PRAGMA synchronous = FULL; " +
        "PRAGMA temp_store = MEMORY;";

    private const string ReadOnlyVerificationPragmas =
        "PRAGMA foreign_keys = ON; " +
        "PRAGMA busy_timeout = 5000; " +
        "PRAGMA query_only = ON; " +
        "PRAGMA temp_store = MEMORY;";

    private readonly SqliteWorkspaceOptions _options;

    public SqliteConnectionFactory(SqliteWorkspaceOptions options)
    {
        _options = Guard.NotNull(options);
    }

    public WorkspacePathGuard PathGuard => _options.PathGuard;

    public string RegistryDatabasePath => _options.RegistryDatabasePath;

    public string WorkspaceRootDirectory => _options.WorkspaceRootDirectory;

    public string LogDirectory => _options.LogDirectory;

    public bool RegistryDatabaseExists() =>
        _options.PathGuard.SafeFileExists(_options.PathGuard.GetRegistryDatabasePath());

    public bool CompanyDatabaseExists(string companyId) =>
        _options.PathGuard.SafeFileExists(_options.PathGuard.GetCompanyDatabasePath(companyId));

    public string GetCompanyDatabasePath(string companyId) =>
        _options.PathGuard.GetCompanyDatabasePath(companyId);

    public Task<SqliteConnection> OpenRegistryConnectionAsync(CancellationToken cancellationToken = default)
    {
        string registryPath = _options.PathGuard.GetRegistryDatabasePath();
        return OpenReadWriteValidatedAsync(registryPath, createIfMissing: true, cancellationToken);
    }

    public Task<SqliteConnection> OpenCompanyConnectionAsync(
        string companyId,
        CancellationToken cancellationToken = default)
    {
        string companyPath = _options.PathGuard.GetCompanyDatabasePath(companyId);
        return OpenReadWriteValidatedAsync(companyPath, createIfMissing: true, cancellationToken);
    }

    public Task<SqliteConnection> OpenExistingRegistryWriteConnectionAsync(
        CancellationToken cancellationToken = default)
    {
        string registryPath = _options.PathGuard.GetRegistryDatabasePath();
        if (!_options.PathGuard.SafeFileExists(registryPath))
        {
            throw new DatabaseNotReadyException(
                DatabaseKind.Registry,
                currentSchemaVersion: 0,
                expectedSchemaVersion: 1,
                message: "Registry database does not exist; run schema migrations before opening a write connection.");
        }

        return OpenReadWriteValidatedAsync(registryPath, createIfMissing: false, cancellationToken);
    }

    public Task<SqliteConnection> OpenExistingCompanyWriteConnectionAsync(
        string companyId,
        CancellationToken cancellationToken = default)
    {
        string companyPath = _options.PathGuard.GetCompanyDatabasePath(companyId);
        if (!_options.PathGuard.SafeFileExists(companyPath))
        {
            throw new DatabaseNotReadyException(
                DatabaseKind.Company,
                currentSchemaVersion: 0,
                expectedSchemaVersion: 1,
                message: "Company database does not exist; run schema migrations before opening a write connection.");
        }

        return OpenReadWriteValidatedAsync(companyPath, createIfMissing: false, cancellationToken);
    }

    public Task<SqliteConnection> OpenConnectionAsync(
        string databasePath,
        CancellationToken cancellationToken = default)
    {
        string validatedPath = _options.PathGuard.ValidateCanonicalDatabasePath(databasePath);
        return OpenReadWriteValidatedAsync(validatedPath, createIfMissing: true, cancellationToken);
    }

    public Task<SqliteConnection> OpenRegistryReadOnlyConnectionAsync(CancellationToken cancellationToken = default)
    {
        string registryPath = _options.PathGuard.GetRegistryDatabasePath();
        if (!_options.PathGuard.SafeFileExists(registryPath))
        {
            throw new DatabaseNotReadyException(
                DatabaseKind.Registry,
                currentSchemaVersion: 0,
                expectedSchemaVersion: 1,
                message: "Registry database does not exist; run schema migrations before opening a read-only connection.");
        }

        return OpenReadOnlyValidatedAsync(registryPath, cancellationToken);
    }

    public Task<SqliteConnection> OpenCompanyReadOnlyConnectionAsync(
        string companyId,
        CancellationToken cancellationToken = default)
    {
        string companyPath = _options.PathGuard.GetCompanyDatabasePath(companyId);
        if (!_options.PathGuard.SafeFileExists(companyPath))
        {
            throw new DatabaseNotReadyException(
                DatabaseKind.Company,
                currentSchemaVersion: 0,
                expectedSchemaVersion: 1,
                message: "Company database does not exist; run schema migrations before opening a read-only connection.");
        }

        return OpenReadOnlyValidatedAsync(companyPath, cancellationToken);
    }

    public Task<SqliteConnection> OpenReadOnlyVerificationConnectionAsync(
        string databasePath,
        CancellationToken cancellationToken = default)
    {
        string validatedPath = _options.PathGuard.ValidateCanonicalDatabasePath(databasePath);
        if (!_options.PathGuard.SafeFileExists(validatedPath))
        {
            throw new FileNotFoundException(
                $"Cannot open read-only verification connection because database file does not exist: '{validatedPath}'.",
                validatedPath);
        }

        return OpenReadOnlyValidatedAsync(validatedPath, cancellationToken);
    }

    public void ClearPool(string databasePath)
    {
        string validatedPath = _options.PathGuard.ValidateCanonicalDatabasePath(databasePath);

        // Clear both ReadWriteCreate (migration) and ReadWrite (runtime) connection pools.
        ClearSinglePool(validatedPath, SqliteOpenMode.ReadWriteCreate);
        ClearSinglePool(validatedPath, SqliteOpenMode.ReadWrite);
    }

    private async Task<SqliteConnection> OpenReadWriteValidatedAsync(
        string validatedPath,
        bool createIfMissing,
        CancellationToken cancellationToken)
    {
        if (createIfMissing)
        {
            string? directory = Path.GetDirectoryName(validatedPath);
            if (!string.IsNullOrEmpty(directory))
            {
                _options.PathGuard.EnsureDirectoryWithinWorkspace(directory);
            }
        }

        SqliteOpenMode openMode = createIfMissing
            ? SqliteOpenMode.ReadWriteCreate
            : SqliteOpenMode.ReadWrite;

        SqliteConnectionStringBuilder builder = CreateReadWriteConnectionStringBuilder(validatedPath, openMode);

        SqliteConnection connection = new(builder.ToString());
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            await using (SqliteCommand timeoutCommand = connection.CreateCommand())
            {
                timeoutCommand.CommandText = "PRAGMA busy_timeout = 5000;";
                await timeoutCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (SqliteCommand walCommand = connection.CreateCommand())
            {
                walCommand.CommandText = "PRAGMA journal_mode = WAL;";
                string? activeMode = Convert.ToString(
                    await walCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                    CultureInfo.InvariantCulture);

                if (!string.Equals(activeMode, "wal", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"SQLite failed to enable WAL journal mode for '{validatedPath}'. Active journal_mode: '{activeMode}'.");
                }
            }

            await using (SqliteCommand pragmaCommand = connection.CreateCommand())
            {
                pragmaCommand.CommandText = ReadWritePostWalPragmas;
                await pragmaCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<SqliteConnection> OpenReadOnlyValidatedAsync(
        string validatedPath,
        CancellationToken cancellationToken)
    {
        // Non-pooled, strictly ReadOnly, NEVER immutable=1 (which would ignore uncheckpointed -wal frames),
        // and NEVER executes PRAGMA journal_mode = WAL.
        SqliteConnectionStringBuilder builder = new()
        {
            DataSource = validatedPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            ForeignKeys = true
        };

        SqliteConnection connection = new(builder.ToString());
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            await using SqliteCommand pragmaCommand = connection.CreateCommand();
            pragmaCommand.CommandText = ReadOnlyVerificationPragmas;
            await pragmaCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static void ClearSinglePool(string validatedPath, SqliteOpenMode openMode)
    {
        SqliteConnectionStringBuilder builder = CreateReadWriteConnectionStringBuilder(validatedPath, openMode);
        using SqliteConnection poolKeyConnection = new(builder.ToString());
        SqliteConnection.ClearPool(poolKeyConnection);
    }

    private static SqliteConnectionStringBuilder CreateReadWriteConnectionStringBuilder(
        string validatedPath,
        SqliteOpenMode openMode) =>
        new()
        {
            DataSource = validatedPath,
            Mode = openMode,
            Pooling = true,
            ForeignKeys = true
        };
}
