using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Transactions;

namespace LedgerDesk.DataAccess.Repositories;

/// <summary>
/// Strictly append-only Dapper repository for <c>audit_logs</c>.
/// Exposes zero update or delete methods; SQLite triggers enforce <c>AUDIT_IMMUTABLE</c>.
/// </summary>
public sealed class AuditLogRepository : IAuditLogRepository
{
    private const string SelectColumns = """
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
        """;

    private const string SelectByEntitySql = SelectColumns + "\n" + """
        WHERE entity_type = @EntityType
          AND entity_id   = @EntityId
        ORDER BY occurred_at ASC, audit_log_id ASC;
        """;

    private const string SelectRecentSql = SelectColumns + "\n" + """
        ORDER BY occurred_at DESC, audit_log_id DESC
        LIMIT @MaxCount;
        """;

    private const string InsertSql = """
        INSERT INTO audit_logs (
            entity_type,
            entity_id,
            operation,
            occurred_at,
            previous_state_json,
            new_state_json,
            reason,
            operator_id
        )
        VALUES (
            @EntityType,
            @EntityId,
            @Operation,
            @OccurredAtUtc,
            @PreviousStateJson,
            @NewStateJson,
            @Reason,
            @OperatorId
        );
        SELECT last_insert_rowid();
        """;

    private readonly SqliteUnitOfWorkFactory _unitOfWorkFactory;

    public AuditLogRepository(SqliteUnitOfWorkFactory unitOfWorkFactory)
    {
        _unitOfWorkFactory = Guard.NotNull(unitOfWorkFactory);
        DapperRepositoryHelper.EnsureTypeHandlersRegistered();
    }

    public Task<long> AppendAsync(
        IUnitOfWork unitOfWork,
        AuditLogRecord entry,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(entry);
        Guard.NotNullOrWhiteSpace(entry.EntityType);
        Guard.NotNullOrWhiteSpace(entry.EntityId);
        Guard.NotNullOrWhiteSpace(entry.Operation);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "AuditLog.Append",
            requireActiveTransaction: true,
            (ctx, ct) => DapperRepositoryHelper.ExecuteScalarAsync<long>(
                ctx.Connection,
                ctx.Transaction,
                InsertSql,
                entry,
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<AuditLogRecord>> GetByEntityAsync(
        string companyId,
        string entityType,
        string entityId,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNullOrWhiteSpace(entityType);
        Guard.NotNullOrWhiteSpace(entityId);

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "AuditLog.GetByEntity",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<AuditLogRecord>(
                conn,
                transaction: null,
                SelectByEntitySql,
                new { EntityType = entityType, EntityId = entityId },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<AuditLogRecord>> GetByEntityAsync(
        IUnitOfWork unitOfWork,
        string entityType,
        string entityId,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNullOrWhiteSpace(entityType);
        Guard.NotNullOrWhiteSpace(entityId);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "AuditLog.GetByEntity",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<AuditLogRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectByEntitySql,
                new { EntityType = entityType, EntityId = entityId },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<AuditLogRecord>> ListRecentAsync(
        string companyId,
        int maxCount,
        CancellationToken cancellationToken = default)
    {
        ValidateMaxCount(maxCount);

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "AuditLog.ListRecent",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<AuditLogRecord>(
                conn,
                transaction: null,
                SelectRecentSql,
                new { MaxCount = maxCount },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<AuditLogRecord>> ListRecentAsync(
        IUnitOfWork unitOfWork,
        int maxCount,
        CancellationToken cancellationToken = default)
    {
        ValidateMaxCount(maxCount);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "AuditLog.ListRecent",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<AuditLogRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectRecentSql,
                new { MaxCount = maxCount },
                ct),
            cancellationToken);
    }

    private static void ValidateMaxCount(int maxCount)
    {
        if (maxCount <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxCount),
                maxCount,
                "maxCount must be greater than zero.");
        }
    }
}

