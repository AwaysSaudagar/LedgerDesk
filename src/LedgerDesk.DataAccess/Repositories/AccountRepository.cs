using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Transactions;

namespace LedgerDesk.DataAccess.Repositories;

/// <summary>
/// Dapper-backed repository for <c>accounts</c> with same-transaction structural
/// self-parent and recursive CTE ancestor cycle prevention (<c>DEC-P93B2-05</c>).
/// </summary>
public sealed class AccountRepository : IAccountRepository
{
    private const string SelectColumns = """
        SELECT
            account_id          AS AccountId,
            account_code        AS AccountCode,
            account_name        AS AccountName,
            parent_account_id   AS ParentAccountId,
            account_class       AS AccountClass,
            account_sub_type    AS AccountSubType,
            normal_side         AS NormalSide,
            is_system           AS IsSystem,
            is_active           AS IsActive,
            created_at          AS CreatedAtUtc,
            updated_at          AS UpdatedAtUtc
        FROM accounts
        """;

    private const string SelectByIdSql = SelectColumns + " WHERE account_id = @AccountId;";
    private const string SelectByCodeSql = SelectColumns + " WHERE account_code = @AccountCode;";

    private const string SelectAllActiveOnlySql = SelectColumns + "\n" + """
        WHERE is_active = 1
        ORDER BY account_code ASC, account_id ASC;
        """;

    private const string SelectAllIncludingInactiveSql = SelectColumns + "\n" + """
        ORDER BY account_code ASC, account_id ASC;
        """;

    private const string SelectByClassActiveOnlySql = SelectColumns + "\n" + """
        WHERE account_class = @AccountClass
          AND is_active = 1
        ORDER BY account_code ASC, account_id ASC;
        """;

    private const string SelectByClassIncludingInactiveSql = SelectColumns + "\n" + """
        WHERE account_class = @AccountClass
        ORDER BY account_code ASC, account_id ASC;
        """;

    private const string SelectRootChildrenActiveOnlySql = SelectColumns + "\n" + """
        WHERE parent_account_id IS NULL
          AND is_active = 1
        ORDER BY account_code ASC, account_id ASC;
        """;

    private const string SelectRootChildrenIncludingInactiveSql = SelectColumns + "\n" + """
        WHERE parent_account_id IS NULL
        ORDER BY account_code ASC, account_id ASC;
        """;

    private const string SelectChildrenActiveOnlySql = SelectColumns + "\n" + """
        WHERE parent_account_id = @ParentAccountId
          AND is_active = 1
        ORDER BY account_code ASC, account_id ASC;
        """;

    private const string SelectChildrenIncludingInactiveSql = SelectColumns + "\n" + """
        WHERE parent_account_id = @ParentAccountId
        ORDER BY account_code ASC, account_id ASC;
        """;

    private const string InsertSql = """
        INSERT INTO accounts (
            account_code,
            account_name,
            parent_account_id,
            account_class,
            account_sub_type,
            normal_side,
            is_system,
            is_active,
            created_at,
            updated_at
        )
        VALUES (
            @AccountCode,
            @AccountName,
            @ParentAccountId,
            @AccountClass,
            @AccountSubType,
            @NormalSide,
            @IsSystem,
            @IsActive,
            @CreatedAtUtc,
            @UpdatedAtUtc
        );
        SELECT last_insert_rowid();
        """;

    private const string DetectCycleSql = """
        WITH RECURSIVE ancestors(account_id, parent_account_id) AS (
            SELECT account_id, parent_account_id
            FROM accounts
            WHERE account_id = @CandidateParentId
            UNION ALL
            SELECT a.account_id, a.parent_account_id
            FROM accounts a
            INNER JOIN ancestors anc ON a.account_id = anc.parent_account_id
            WHERE anc.parent_account_id IS NOT NULL
        )
        SELECT 1
        FROM ancestors
        WHERE account_id = @AccountId
        LIMIT 1;
        """;

    private const string UpdateSql = """
        UPDATE accounts
        SET
            account_code        = @AccountCode,
            account_name        = @AccountName,
            parent_account_id   = @ParentAccountId,
            account_class       = @AccountClass,
            account_sub_type    = @AccountSubType,
            normal_side         = @NormalSide,
            is_system           = @IsSystem,
            is_active           = @IsActive,
            updated_at          = @UpdatedAtUtc
        WHERE account_id = @AccountId;
        """;

    private const string SetActiveSql = """
        UPDATE accounts
        SET
            is_active   = @IsActive,
            updated_at  = @UpdatedAtUtc
        WHERE account_id = @AccountId;
        """;

    private readonly SqliteUnitOfWorkFactory _unitOfWorkFactory;

    public AccountRepository(SqliteUnitOfWorkFactory unitOfWorkFactory)
    {
        _unitOfWorkFactory = Guard.NotNull(unitOfWorkFactory);
        DapperRepositoryHelper.EnsureTypeHandlersRegistered();
    }

    public Task<long> CreateAsync(
        IUnitOfWork unitOfWork,
        AccountRecord account,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(account);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Account.Create",
            requireActiveTransaction: true,
            (ctx, ct) => DapperRepositoryHelper.ExecuteScalarAsync<long>(
                ctx.Connection,
                ctx.Transaction,
                InsertSql,
                account,
                ct),
            cancellationToken);
    }

    public Task<bool> UpdateAsync(
        IUnitOfWork unitOfWork,
        AccountRecord account,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(account);

        if (account.ParentAccountId.HasValue && account.ParentAccountId.Value == account.AccountId)
        {
            throw new InvalidOperationException(
                "Account cannot be assigned as its own parent.");
        }

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Account.Update",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (account.AccountId <= 0)
                {
                    return false;
                }

                // Run ancestor cycle check inside the exact same active BEGIN IMMEDIATE transaction
                // as the UPDATE so concurrent writers cannot interleave and failed checks never mutate rows.
                if (account.ParentAccountId.HasValue)
                {
                    long? cycleDetected = await DapperRepositoryHelper.ExecuteScalarAsync<long?>(
                        ctx.Connection,
                        ctx.Transaction,
                        DetectCycleSql,
                        new
                        {
                            AccountId = account.AccountId,
                            CandidateParentId = account.ParentAccountId.Value
                        },
                        ct).ConfigureAwait(false);

                    if (cycleDetected.HasValue)
                    {
                        throw new InvalidOperationException(
                            "Updating parent_account_id would introduce a cycle in the account hierarchy.");
                    }
                }

                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    UpdateSql,
                    account,
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<bool> SetActiveAsync(
        IUnitOfWork unitOfWork,
        long accountId,
        bool isActive,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Account.SetActive",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    SetActiveSql,
                    new
                    {
                        AccountId = accountId,
                        IsActive = isActive,
                        UpdatedAtUtc = updatedAtUtc
                    },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<AccountRecord?> GetByIdAsync(
        string companyId,
        long accountId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "Account.GetById",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<AccountRecord>(
                conn,
                transaction: null,
                SelectByIdSql,
                new { AccountId = accountId },
                ct),
            cancellationToken);
    }

    public Task<AccountRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long accountId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Account.GetById",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<AccountRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectByIdSql,
                new { AccountId = accountId },
                ct),
            cancellationToken);
    }

    public Task<AccountRecord?> GetByCodeAsync(
        string companyId,
        string accountCode,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNullOrWhiteSpace(accountCode);

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "Account.GetByCode",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<AccountRecord>(
                conn,
                transaction: null,
                SelectByCodeSql,
                new { AccountCode = accountCode },
                ct),
            cancellationToken);
    }

    public Task<AccountRecord?> GetByCodeAsync(
        IUnitOfWork unitOfWork,
        string accountCode,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNullOrWhiteSpace(accountCode);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Account.GetByCode",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<AccountRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectByCodeSql,
                new { AccountCode = accountCode },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<AccountRecord>> ListAllAsync(
        string companyId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        string sql = includeInactive ? SelectAllIncludingInactiveSql : SelectAllActiveOnlySql;

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "Account.ListAll",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<AccountRecord>(
                conn,
                transaction: null,
                sql,
                parameters: null,
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<AccountRecord>> ListAllAsync(
        IUnitOfWork unitOfWork,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        string sql = includeInactive ? SelectAllIncludingInactiveSql : SelectAllActiveOnlySql;

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Account.ListAll",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<AccountRecord>(
                ctx.Connection,
                ctx.Transaction,
                sql,
                parameters: null,
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<AccountRecord>> ListByClassAsync(
        string companyId,
        AccountClass accountClass,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        string sql = includeInactive ? SelectByClassIncludingInactiveSql : SelectByClassActiveOnlySql;

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "Account.ListByClass",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<AccountRecord>(
                conn,
                transaction: null,
                sql,
                new { AccountClass = accountClass },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<AccountRecord>> ListByClassAsync(
        IUnitOfWork unitOfWork,
        AccountClass accountClass,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        string sql = includeInactive ? SelectByClassIncludingInactiveSql : SelectByClassActiveOnlySql;

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Account.ListByClass",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<AccountRecord>(
                ctx.Connection,
                ctx.Transaction,
                sql,
                new { AccountClass = accountClass },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<AccountRecord>> ListChildrenAsync(
        string companyId,
        long? parentAccountId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        (string sql, object? parameters) = BuildChildrenQuery(parentAccountId, includeInactive);

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "Account.ListChildren",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<AccountRecord>(
                conn,
                transaction: null,
                sql,
                parameters,
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<AccountRecord>> ListChildrenAsync(
        IUnitOfWork unitOfWork,
        long? parentAccountId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        (string sql, object? parameters) = BuildChildrenQuery(parentAccountId, includeInactive);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Account.ListChildren",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<AccountRecord>(
                ctx.Connection,
                ctx.Transaction,
                sql,
                parameters,
                ct),
            cancellationToken);
    }

    private static (string Sql, object? Parameters) BuildChildrenQuery(long? parentAccountId, bool includeInactive)
    {
        if (!parentAccountId.HasValue)
        {
            return (
                includeInactive ? SelectRootChildrenIncludingInactiveSql : SelectRootChildrenActiveOnlySql,
                null);
        }

        return (
            includeInactive ? SelectChildrenIncludingInactiveSql : SelectChildrenActiveOnlySql,
            new { ParentAccountId = parentAccountId.Value });
    }
}

