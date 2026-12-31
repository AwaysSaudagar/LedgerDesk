using System.Globalization;
using System.Runtime.ExceptionServices;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Configuration;
using LedgerDesk.Persistence.Execution;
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
    private readonly Func<SqliteConnection, CancellationToken, Task>? _onAfterOpenAsync;
    private readonly Func<SqliteConnection, ValueTask>? _disposeConnectionOnFailureAsync;

    public SqliteConnectionFactory(SqliteWorkspaceOptions options)
        : this(options, onAfterOpenAsync: null, disposeConnectionOnFailureAsync: null)
    {
    }

    internal SqliteConnectionFactory(
        SqliteWorkspaceOptions options,
        Func<SqliteConnection, CancellationToken, Task>? onAfterOpenAsync = null,
        Func<SqliteConnection, ValueTask>? disposeConnectionOnFailureAsync = null)
    {
        _options = Guard.NotNull(options);
        _onAfterOpenAsync = onAfterOpenAsync;
        _disposeConnectionOnFailureAsync = disposeConnectionOnFailureAsync;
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
        return OpenReadWriteValidatedAsync(registryPath, createIfMissing: true, DatabaseKind.Registry, cancellationToken);
    }

    public Task<SqliteConnection> OpenCompanyConnectionAsync(
        string companyId,
        CancellationToken cancellationToken = default)
    {
        string companyPath = _options.PathGuard.GetCompanyDatabasePath(companyId);
        return OpenReadWriteValidatedAsync(companyPath, createIfMissing: true, DatabaseKind.Company, cancellationToken);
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

        return OpenReadWriteValidatedAsync(registryPath, createIfMissing: false, DatabaseKind.Registry, cancellationToken);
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

        return OpenReadWriteValidatedAsync(companyPath, createIfMissing: false, DatabaseKind.Company, cancellationToken);
    }

    public Task<SqliteConnection> OpenConnectionAsync(
        string databasePath,
        CancellationToken cancellationToken = default)
    {
        string validatedPath = _options.PathGuard.ValidateCanonicalDatabasePath(databasePath);
        return OpenReadWriteValidatedAsync(validatedPath, createIfMissing: true, databaseKind: null, cancellationToken);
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

        return OpenReadOnlyValidatedAsync(registryPath, DatabaseKind.Registry, cancellationToken);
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

        return OpenReadOnlyValidatedAsync(companyPath, DatabaseKind.Company, cancellationToken);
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

        return OpenReadOnlyValidatedAsync(validatedPath, databaseKind: null, cancellationToken);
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
        DatabaseKind? databaseKind,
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

            if (_onAfterOpenAsync is not null)
            {
                await _onAfterOpenAsync(connection, cancellationToken).ConfigureAwait(false);
            }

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
        catch (Exception primaryFailure)
        {
            await DisposeConnectionOnInitFailureAsync(connection, databaseKind, primaryFailure).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<SqliteConnection> OpenReadOnlyValidatedAsync(
        string validatedPath,
        DatabaseKind? databaseKind,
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

            if (_onAfterOpenAsync is not null)
            {
                await _onAfterOpenAsync(connection, cancellationToken).ConfigureAwait(false);
            }

            await using SqliteCommand pragmaCommand = connection.CreateCommand();
            pragmaCommand.CommandText = ReadOnlyVerificationPragmas;
            await pragmaCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            return connection;
        }
        catch (Exception primaryFailure)
        {
            await DisposeConnectionOnInitFailureAsync(connection, databaseKind, primaryFailure).ConfigureAwait(false);
            throw;
        }
    }

    private async Task DisposeConnectionOnInitFailureAsync(
        SqliteConnection connection,
        DatabaseKind? databaseKind,
        Exception primaryFailure)
    {
        try
        {
            if (_disposeConnectionOnFailureAsync is not null)
            {
                await _disposeConnectionOnFailureAsync(connection).ConfigureAwait(false);
            }
            else
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (Exception disposeFailure)
        {
            Exception sanitizedDisposeFailure = disposeFailure is SqliteException sqliteEx
                ? SqliteExceptionTranslator.Translate(sqliteEx, databaseKind, "ConnectionInitCleanup")
                : disposeFailure;

            throw new AggregateException(
                "SQLite connection initialization failed and connection disposal also failed.",
                primaryFailure,
                sanitizedDisposeFailure);
        }

        ExceptionDispatchInfo.Capture(primaryFailure).Throw();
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
            // DEC-P101A-06.2 Option Pool-C: disable pooling for all factory read-write connections
            // (both runtime ReadWrite and legacy OpenConnectionAsync ReadWriteCreate) so a tainted
            // write connection can never be returned to Microsoft.Data.Sqlite's connection pool.
            Pooling = false,
            ForeignKeys = true
        };
}
