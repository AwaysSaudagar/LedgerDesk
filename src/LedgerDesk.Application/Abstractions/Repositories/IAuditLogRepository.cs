namespace LedgerDesk.Application.Abstractions.Repositories;

/// <summary>
/// Immutable persistence record for an append-only row in <c>audit_logs</c>.
/// </summary>
public sealed record AuditLogRecord
{
    public long AuditLogId { get; init; }

    public required string EntityType { get; init; }

    public required string EntityId { get; init; }

    public required string Operation { get; init; }

    public required DateTimeOffset OccurredAtUtc { get; init; }

    public string? PreviousStateJson { get; init; }

    public string? NewStateJson { get; init; }

    public string? Reason { get; init; }

    public string? OperatorId { get; init; }
}

/// <summary>
/// Strictly append-only repository contract for <c>audit_logs</c> in a company SQLite database.
/// Exposes no update or delete operations; database triggers additionally enforce immutability.
/// </summary>
public interface IAuditLogRepository : IRepository
{
    Task<long> AppendAsync(
        IUnitOfWork unitOfWork,
        AuditLogRecord entry,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AuditLogRecord>> GetByEntityAsync(
        string companyId,
        string entityType,
        string entityId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AuditLogRecord>> GetByEntityAsync(
        IUnitOfWork unitOfWork,
        string entityType,
        string entityId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AuditLogRecord>> ListRecentAsync(
        string companyId,
        int maxCount,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AuditLogRecord>> ListRecentAsync(
        IUnitOfWork unitOfWork,
        int maxCount,
        CancellationToken cancellationToken = default);
}

