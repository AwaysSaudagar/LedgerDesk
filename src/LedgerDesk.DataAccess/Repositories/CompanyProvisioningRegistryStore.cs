using Dapper;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Configuration;
using LedgerDesk.Persistence.Connections;
using LedgerDesk.Persistence.Security;
using LedgerDesk.Persistence.Transactions;
using Microsoft.Data.Sqlite;

namespace LedgerDesk.DataAccess.Repositories;

/// <summary>
/// Strictly internal Dapper/SQLite implementation of <see cref="ICompanyProvisioningRegistryStore"/>
/// (<c>DEC-P10-02</c> Option A). Wired privately in <c>ServiceCollectionExtensions</c> solely for
/// <c>CompanyProvisioningService</c> and never registered in <c>IServiceCollection</c>.
/// </summary>
internal sealed class CompanyProvisioningRegistryStore : ICompanyProvisioningRegistryStore
{
    internal static readonly string[] Category3TableNames =
    [
        "company_settings",
        "parties",
        "units",
        "item_categories",
        "tax_rates",
        "withholding_tax_rules",
        "items",
        "item_unit_conversions",
        "expense_categories",
        "vouchers",
        "voucher_lines",
        "voucher_charges",
        "voucher_tax_breakups",
        "payments",
        "payment_allocations",
        "stock_movements",
        "stock_lots",
        "stock_lot_allocations",
        "journal_entries",
        "journal_lines",
        "withholding_events",
        "bank_transfers",
        "stock_adjustments",
        "stock_adjustment_lines"
    ];

    private const string SelectCompanyByIdSql = """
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
        WHERE company_id = @CompanyId;
        """;

    private const string CountConflictingPathOrIdentitySql = """
        SELECT COUNT(1)
        FROM companies
        WHERE (company_id = @CompanyId AND database_path <> @DatabasePath)
           OR (database_path = @DatabasePath AND company_id <> @CompanyId);
        """;

    private const string CountActiveOperationsForCompanySql = """
        SELECT COUNT(1)
        FROM workspace_operations_log
        WHERE (target_company_id = @CompanyId OR company_id = @CompanyId)
          AND state NOT IN ('Completed', 'RolledBack', 'Failed', 'ManualRecoveryRequired');
        """;

    private const string InsertProvisioningSql = """
        INSERT INTO companies (
            company_id,
            company_name,
            database_path,
            created_at,
            updated_at,
            is_active,
            last_opened_at,
            provisioning_state
        )
        VALUES (
            @CompanyId,
            @CompanyName,
            @DatabasePath,
            @CreatedAtUtc,
            @UpdatedAtUtc,
            0,
            NULL,
            @ProvisioningState
        );
        """;

    private const string MarkProvisioningReadySql = """
        UPDATE companies
        SET
            provisioning_state = @ReadyState,
            is_active          = 1,
            updated_at         = @UpdatedAtUtc
        WHERE company_id = @CompanyId
          AND provisioning_state = @ProvisioningState
          AND is_active = 0
          AND last_opened_at IS NULL;
        """;

    private const string SelectCompanyProfileSql = """
        SELECT
            profile_id              AS ProfileId,
            company_name            AS CompanyName,
            trade_name              AS TradeName,
            entity_type             AS EntityType,
            prior_fy_turnover_band  AS PriorFyTurnoverBand,
            address_line1           AS AddressLine1,
            address_line2           AS AddressLine2,
            city                    AS City,
            postal_code             AS PostalCode,
            state_name              AS StateName,
            state_code              AS StateCode,
            country_code            AS CountryCode,
            gst_registration_type   AS GstRegistrationType,
            aato_tier               AS AatoTier,
            gstin                   AS Gstin,
            pan                     AS Pan,
            tan                     AS Tan,
            default_currency_code   AS DefaultCurrencyCode,
            currency_display_scale  AS CurrencyDisplayScale,
            fy_start_month          AS FyStartMonth,
            invoice_display_json    AS InvoiceDisplayJson,
            created_at              AS CreatedAtUtc,
            updated_at              AS UpdatedAtUtc
        FROM company_profile
        WHERE profile_id = 1;
        """;

    private const string SelectAllAccountsSql = """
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
        ORDER BY account_code ASC, account_id ASC;
        """;

    private const string SelectAllFinancialYearsSql = """
        SELECT
            financial_year_id   AS FinancialYearId,
            label               AS Label,
            start_date          AS StartDate,
            end_date            AS EndDate,
            status              AS Status,
            lock_date           AS LockDate,
            is_default          AS IsDefault,
            created_at          AS CreatedAtUtc,
            updated_at          AS UpdatedAtUtc
        FROM financial_years
        ORDER BY financial_year_id ASC;
        """;

    private const string SelectAllDocumentSeriesSql = """
        SELECT
            series_id           AS SeriesId,
            financial_year_id   AS FinancialYearId,
            document_type       AS DocumentType,
            prefix              AS Prefix,
            next_number         AS NextNumber,
            padding_length      AS PaddingLength,
            reset_policy        AS ResetPolicy,
            is_default          AS IsDefault,
            is_active           AS IsActive,
            allocated_count     AS AllocatedCount,
            created_at          AS CreatedAtUtc,
            updated_at          AS UpdatedAtUtc
        FROM document_series
        ORDER BY document_type ASC, series_id ASC;
        """;

    private const string SelectAllAuditLogsSql = """
        SELECT
            audit_log_id        AS AuditLogId,
            entity_type         AS EntityType,
            entity_id           AS EntityId,
            operation           AS Operation,
            occurred_at         AS OccurredAtUtc,
            previous_state_json AS PreviousStateJson,
            new_state_json      AS NewStateJson,
            reason              AS Reason,
            operator_id         AS OperatorId
        FROM audit_logs
        ORDER BY audit_log_id ASC;
        """;

    private readonly SqliteWorkspaceOptions _options;
    private readonly ISqliteConnectionFactory _connectionFactory;
    private readonly SqliteUnitOfWorkFactory _unitOfWorkFactory;

    public CompanyProvisioningRegistryStore(
        SqliteWorkspaceOptions options,
        ISqliteConnectionFactory connectionFactory,
        SqliteUnitOfWorkFactory unitOfWorkFactory)
    {
        _options = Guard.NotNull(options);
        _connectionFactory = Guard.NotNull(connectionFactory);
        _unitOfWorkFactory = Guard.NotNull(unitOfWorkFactory);
        DapperRepositoryHelper.EnsureTypeHandlersRegistered();
    }

    public bool RegistryDatabaseExists() => _connectionFactory.RegistryDatabaseExists();

    public bool CompanyDatabaseExists(string companyId)
    {
        string dbPath = _options.PathGuard.GetCompanyDatabasePath(companyId);
        return _options.PathGuard.SafeFileExists(dbPath);
    }

    public string GetExpectedRelativeDatabasePath(string companyId)
    {
        string validatedId = WorkspacePathGuard.ValidateCompanyId(companyId);
        return $"Companies/{validatedId}/company.db";
    }

    public bool IsCanonicalCompanyDatabasePathValid(string companyId, string databasePath)
    {
        try
        {
            string expectedRel = GetExpectedRelativeDatabasePath(companyId);
            if (!string.Equals(databasePath, expectedRel, StringComparison.Ordinal))
            {
                return false;
            }

            string canonicalFullPath = _options.PathGuard.GetCompanyDatabasePath(companyId);
            string revalidated = _options.PathGuard.ValidateCanonicalDatabasePath(canonicalFullPath);
            return string.Equals(canonicalFullPath, revalidated, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is UnsafeWorkspacePathException or ArgumentException)
        {
            return false;
        }
    }

    public Task<CompanyRegistryRecord?> GetCompanyReadOnlyAsync(
        string companyId,
        IWorkspaceLockHandle heldWorkspaceLock,
        CancellationToken cancellationToken = default)
    {
        string validatedId = WorkspacePathGuard.ValidateCompanyId(companyId);

        return DapperRepositoryHelper.ExecuteRegistryReadOnlyWithHeldLockAsync(
            _unitOfWorkFactory,
            heldWorkspaceLock,
            "CompanyProvisioning.GetCompanyReadOnly",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<CompanyRegistryRecord>(
                conn,
                transaction: null,
                SelectCompanyByIdSql,
                new { CompanyId = validatedId },
                ct),
            cancellationToken);
    }

    public Task<bool> HasConflictingCompanyPathOrIdentityReadOnlyAsync(
        string companyId,
        string expectedRelativeDatabasePath,
        IWorkspaceLockHandle heldWorkspaceLock,
        CancellationToken cancellationToken = default)
    {
        string validatedId = WorkspacePathGuard.ValidateCompanyId(companyId);

        return DapperRepositoryHelper.ExecuteRegistryReadOnlyWithHeldLockAsync(
            _unitOfWorkFactory,
            heldWorkspaceLock,
            "CompanyProvisioning.CheckConflictingIdentity",
            async (conn, ct) =>
            {
                long count = await DapperRepositoryHelper.ExecuteScalarAsync<long>(
                        conn,
                        transaction: null,
                        CountConflictingPathOrIdentitySql,
                        new { CompanyId = validatedId, DatabasePath = expectedRelativeDatabasePath },
                        ct)
                    .ConfigureAwait(false);
                return count > 0L;
            },
            cancellationToken);
    }

    public Task<bool> HasActiveWorkspaceOperationForCompanyReadOnlyAsync(
        string companyId,
        IWorkspaceLockHandle heldWorkspaceLock,
        CancellationToken cancellationToken = default)
    {
        string validatedId = WorkspacePathGuard.ValidateCompanyId(companyId);

        return DapperRepositoryHelper.ExecuteRegistryReadOnlyWithHeldLockAsync(
            _unitOfWorkFactory,
            heldWorkspaceLock,
            "CompanyProvisioning.CheckActiveWorkspaceOperations",
            async (conn, ct) =>
            {
                long count = await DapperRepositoryHelper.ExecuteScalarAsync<long>(
                        conn,
                        transaction: null,
                        CountActiveOperationsForCompanySql,
                        new { CompanyId = validatedId },
                        ct)
                    .ConfigureAwait(false);
                return count > 0L;
            },
            cancellationToken);
    }

    public Task<CompanyProvisioningInspectionSnapshot> InspectCompanyDatabaseReadOnlyAsync(
        string companyId,
        IWorkspaceLockHandle heldWorkspaceLock,
        CancellationToken cancellationToken = default)
    {
        string validatedId = WorkspacePathGuard.ValidateCompanyId(companyId);

        return DapperRepositoryHelper.ExecuteCompanyReadOnlyWithHeldLockAsync(
            _unitOfWorkFactory,
            validatedId,
            heldWorkspaceLock,
            "CompanyProvisioning.InspectCompanyReadOnly",
            async (conn, ct) =>
            {
                bool integrityPassed = await VerifyIntegrityCheckAsync(conn, ct).ConfigureAwait(false);
                bool foreignKeyPassed = await VerifyForeignKeyCheckAsync(conn, ct).ConfigureAwait(false);

                CompanyProfileRecord? profile = await DapperRepositoryHelper
                    .QuerySingleOrDefaultAsync<CompanyProfileRecord>(
                        conn,
                        transaction: null,
                        SelectCompanyProfileSql,
                        parameters: null,
                        ct)
                    .ConfigureAwait(false);

                IReadOnlyList<AccountRecord> accounts = await DapperRepositoryHelper
                    .QueryListAsync<AccountRecord>(
                        conn,
                        transaction: null,
                        SelectAllAccountsSql,
                        parameters: null,
                        ct)
                    .ConfigureAwait(false);

                IReadOnlyList<FinancialYearRecord> financialYears = await DapperRepositoryHelper
                    .QueryListAsync<FinancialYearRecord>(
                        conn,
                        transaction: null,
                        SelectAllFinancialYearsSql,
                        parameters: null,
                        ct)
                    .ConfigureAwait(false);

                IReadOnlyList<DocumentSeriesRecord> documentSeries = await DapperRepositoryHelper
                    .QueryListAsync<DocumentSeriesRecord>(
                        conn,
                        transaction: null,
                        SelectAllDocumentSeriesSql,
                        parameters: null,
                        ct)
                    .ConfigureAwait(false);

                IReadOnlyList<AuditLogRecord> auditLogs = await DapperRepositoryHelper
                    .QueryListAsync<AuditLogRecord>(
                        conn,
                        transaction: null,
                        SelectAllAuditLogsSql,
                        parameters: null,
                        ct)
                    .ConfigureAwait(false);

                Dictionary<string, long> category3Counts = new(Category3TableNames.Length, StringComparer.Ordinal);
                foreach (string tableName in Category3TableNames)
                {
                    string countSql = $"SELECT COUNT(1) FROM {tableName};";
                    long rowCount = await DapperRepositoryHelper.ExecuteScalarAsync<long>(
                            conn,
                            transaction: null,
                            countSql,
                            parameters: null,
                            ct)
                        .ConfigureAwait(false);
                    category3Counts.Add(tableName, rowCount);
                }

                return new CompanyProvisioningInspectionSnapshot
                {
                    IntegrityCheckPassed = integrityPassed,
                    ForeignKeyCheckPassed = foreignKeyPassed,
                    CompanyProfile = profile,
                    Accounts = accounts,
                    FinancialYears = financialYears,
                    DocumentSeries = documentSeries,
                    AllAuditLogs = auditLogs,
                    Category3TableRowCounts = category3Counts
                };
            },
            cancellationToken);
    }

    public Task CreateProvisioningAsync(
        IUnitOfWork registryUnitOfWork,
        string companyId,
        string companyName,
        string databasePath,
        DateTimeOffset createdAtUtc,
        CancellationToken cancellationToken = default)
    {
        string validatedId = WorkspacePathGuard.ValidateCompanyId(companyId);
        string validatedName = Guard.NotNullOrWhiteSpace(companyName);
        string validatedPath = Guard.NotNullOrWhiteSpace(databasePath);
        DateTimeOffset utc = createdAtUtc.ToUniversalTime();

        return DapperRepositoryHelper.ExecuteWithRegistryUnitOfWorkAsync(
            registryUnitOfWork,
            "CompanyProvisioning.CreateProvisioning",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                        ctx.Connection,
                        ctx.Transaction,
                        InsertProvisioningSql,
                        new
                        {
                            CompanyId = validatedId,
                            CompanyName = validatedName,
                            DatabasePath = validatedPath,
                            CreatedAtUtc = utc,
                            UpdatedAtUtc = utc,
                            ProvisioningState = CompanyProvisioningState.Provisioning
                        },
                        ct)
                    .ConfigureAwait(false);

                if (affected != 1)
                {
                    throw new InvalidOperationException(
                        $"Expected to insert exactly 1 Provisioning company row, but inserted {affected}.");
                }
            },
            cancellationToken);
    }

    public Task<bool> MarkProvisioningReadyAsync(
        IUnitOfWork registryUnitOfWork,
        string companyId,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        string validatedId = WorkspacePathGuard.ValidateCompanyId(companyId);

        return DapperRepositoryHelper.ExecuteWithRegistryUnitOfWorkAsync(
            registryUnitOfWork,
            "CompanyProvisioning.MarkProvisioningReady",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                        ctx.Connection,
                        ctx.Transaction,
                        MarkProvisioningReadySql,
                        new
                        {
                            CompanyId = validatedId,
                            ReadyState = CompanyProvisioningState.Ready,
                            ProvisioningState = CompanyProvisioningState.Provisioning,
                            UpdatedAtUtc = updatedAtUtc.ToUniversalTime()
                        },
                        ct)
                    .ConfigureAwait(false);

                return affected == 1;
            },
            cancellationToken);
    }

    private static async Task<bool> VerifyIntegrityCheckAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<string> results = await DapperRepositoryHelper
            .QueryListAsync<string>(
                connection,
                transaction: null,
                "PRAGMA integrity_check;",
                parameters: null,
                cancellationToken)
            .ConfigureAwait(false);

        return results.Count == 1
            && string.Equals(results[0], "ok", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<bool> VerifyForeignKeyCheckAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA foreign_key_check;";
        await using SqliteDataReader reader = await cmd
            .ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);

        return !await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    }
}
