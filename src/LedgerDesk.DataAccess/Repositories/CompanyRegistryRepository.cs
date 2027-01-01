using Dapper;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Connections;
using LedgerDesk.Persistence.Transactions;
using Microsoft.Data.Sqlite;

namespace LedgerDesk.DataAccess.Repositories;

/// <summary>
/// Dapper-backed public implementation of <see cref="ICompanyRegistryRepository"/>
/// (<c>DEC-P10-02</c> Option A, <c>DEC-P101D-06</c> Option B).
/// Exposes read-only registry lookups and single-database <see cref="TouchLastOpenedAsync"/>
/// for active <see cref="CompanyProvisioningState.Ready"/> companies only.
/// </summary>
public sealed class CompanyRegistryRepository : ICompanyRegistryRepository
{
    private const string SelectColumns = """
        SELECT
            company_id          AS CompanyId,
            company_name        AS CompanyName,
            database_path       AS DatabasePath,
            created_at          AS CreatedAtUtc,
            updated_at          AS UpdatedAtUtc,
            is_active           AS IsActive,
            last_opened_at      AS LastOpenedAtUtc,
            provisioning_state  AS ProvisioningState
        FROM companies
        """;

    private const string SelectByIdSql = SelectColumns + "\nWHERE company_id = @CompanyId;";

    private const string SelectReadyActiveSql = SelectColumns + "\n" + """
        WHERE provisioning_state = @ReadyState
          AND is_active = 1
        ORDER BY company_name ASC, company_id ASC;
        """;

    private const string SelectReadyAllSql = SelectColumns + "\n" + """
        WHERE provisioning_state = @ReadyState
        ORDER BY company_name ASC, company_id ASC;
        """;

    private const string TouchLastOpenedSql = """
        UPDATE companies
        SET
            last_opened_at = @OpenedAtUtc,
            updated_at     = @OpenedAtUtc
        WHERE company_id = @CompanyId
          AND provisioning_state = @ReadyState
          AND is_active = 1;
        """;

    private readonly ISqliteConnectionFactory _connectionFactory;
    private readonly SqliteUnitOfWorkFactory? _unitOfWorkFactory;

    public CompanyRegistryRepository(
        ISqliteConnectionFactory connectionFactory,
        SqliteUnitOfWorkFactory? unitOfWorkFactory = null)
    {
        _connectionFactory = Guard.NotNull(connectionFactory);
        _unitOfWorkFactory = unitOfWorkFactory;
        DapperRepositoryHelper.EnsureTypeHandlersRegistered();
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

    public async Task<CompanyRegistryRecord?> GetByIdAsync(
        string companyId,
        CancellationToken cancellationToken = default)
    {
        string validatedId = Guard.NotNullOrWhiteSpace(companyId);
        cancellationToken.ThrowIfCancellationRequested();

        if (!_connectionFactory.RegistryDatabaseExists())
        {
            return null;
        }

        if (_unitOfWorkFactory is not null)
        {
            return await DapperRepositoryHelper.ExecuteRegistryReadOnlyAsync(
                    _unitOfWorkFactory,
                    "CompanyRegistry.GetById",
                    (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<CompanyRegistryRecord>(
                        conn,
                        transaction: null,
                        SelectByIdSql,
                        new { CompanyId = validatedId },
                        ct),
                    cancellationToken)
                .ConfigureAwait(false);
        }

        await using SqliteConnection connection = await _connectionFactory
            .OpenRegistryReadOnlyConnectionAsync(cancellationToken)
            .ConfigureAwait(false);

        return await DapperRepositoryHelper.QuerySingleOrDefaultAsync<CompanyRegistryRecord>(
                connection,
                transaction: null,
                SelectByIdSql,
                new { CompanyId = validatedId },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<CompanyRegistryRecord?> GetByIdAsync(
        string companyId,
        IWorkspaceLockHandle heldWorkspaceLock,
        CancellationToken cancellationToken = default)
    {
        string validatedId = Guard.NotNullOrWhiteSpace(companyId);
        Guard.NotNull(heldWorkspaceLock);
        cancellationToken.ThrowIfCancellationRequested();

        if (_unitOfWorkFactory is null)
        {
            throw new InvalidOperationException(
                "CompanyRegistryRepository held-lock GetByIdAsync requires a configured SqliteUnitOfWorkFactory so workspace-lock ownership can be verified.");
        }

        if (!_connectionFactory.RegistryDatabaseExists())
        {
            return null;
        }

        return await DapperRepositoryHelper.ExecuteRegistryReadOnlyWithHeldLockAsync(
                _unitOfWorkFactory,
                heldWorkspaceLock,
                "CompanyRegistry.GetById",
                (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<CompanyRegistryRecord>(
                    conn,
                    transaction: null,
                    SelectByIdSql,
                    new { CompanyId = validatedId },
                    ct),
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<CompanyRegistryRecord>> ListReadyCompaniesAsync(
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!_connectionFactory.RegistryDatabaseExists())
        {
            return [];
        }

        string sql = includeInactive ? SelectReadyAllSql : SelectReadyActiveSql;
        object parameters = new { ReadyState = CompanyProvisioningState.Ready };

        if (_unitOfWorkFactory is not null)
        {
            return await DapperRepositoryHelper.ExecuteRegistryReadOnlyAsync(
                    _unitOfWorkFactory,
                    "CompanyRegistry.ListReadyCompanies",
                    (conn, ct) => DapperRepositoryHelper.QueryListAsync<CompanyRegistryRecord>(
                        conn,
                        transaction: null,
                        sql,
                        parameters,
                        ct),
                    cancellationToken)
                .ConfigureAwait(false);
        }

        await using SqliteConnection connection = await _connectionFactory
            .OpenRegistryReadOnlyConnectionAsync(cancellationToken)
            .ConfigureAwait(false);

        return await DapperRepositoryHelper.QueryListAsync<CompanyRegistryRecord>(
                connection,
                transaction: null,
                sql,
                parameters,
                cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<bool> TouchLastOpenedAsync(
        IUnitOfWork registryUnitOfWork,
        string companyId,
        DateTimeOffset openedAtUtc,
        CancellationToken cancellationToken = default)
    {
        string validatedId = Guard.NotNullOrWhiteSpace(companyId);

        return DapperRepositoryHelper.ExecuteWithRegistryUnitOfWorkAsync(
            registryUnitOfWork,
            "CompanyRegistry.TouchLastOpened",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                        ctx.Connection,
                        ctx.Transaction,
                        TouchLastOpenedSql,
                        new
                        {
                            CompanyId = validatedId,
                            OpenedAtUtc = openedAtUtc.ToUniversalTime(),
                            ReadyState = CompanyProvisioningState.Ready
                        },
                        ct)
                    .ConfigureAwait(false);

                return affected == 1;
            },
            cancellationToken);
    }
}
