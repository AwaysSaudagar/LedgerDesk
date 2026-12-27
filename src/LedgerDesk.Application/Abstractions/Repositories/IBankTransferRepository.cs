using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Numeric;

namespace LedgerDesk.Application.Abstractions.Repositories;

/// <summary>
/// Immutable 13-column persistence record for an internal contra transfer row in <c>bank_transfers</c>
/// (<c>DEC-P93C-01</c>, <c>DEC-P93C-05</c>).
/// </summary>
public sealed record BankTransferRecord
{
    public long TransferId { get; init; }

    public long FinancialYearId { get; init; }

    public required string TransferNumber { get; init; }

    public required DateOnly TransferDate { get; init; }

    public long FromAccountId { get; init; }

    public long ToAccountId { get; init; }

    public required Money Amount { get; init; }

    public string? ReferenceNumber { get; init; }

    public DocumentStatus Status { get; init; } = DocumentStatus.Draft;

    public DateTimeOffset? PostedAtUtc { get; init; }

    public string Notes { get; init; } = string.Empty;

    public required DateTimeOffset CreatedAtUtc { get; init; }

    public required DateTimeOffset UpdatedAtUtc { get; init; }
}

/// <summary>
/// Repository contract owning <c>bank_transfers</c> in a company SQLite database
/// (<c>DEC-P93C-01</c>, <c>DEC-P93C-05</c>, <c>DEC-P93C1-PO-01</c>).
/// </summary>
/// <remarks>
/// Persistence-only boundary: <see cref="MarkPostedAsync"/> and <see cref="MarkReversedOrCancelledAsync"/>
/// execute narrow operational row-status updates ONLY and NEVER generate General Ledger journals or audit logs.
/// </remarks>
public interface IBankTransferRepository : IRepository
{
    Task<long> CreateDraftAsync(
        IUnitOfWork unitOfWork,
        BankTransferRecord transfer,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates a <c>Draft</c> or <c>Validated</c> bank transfer inside the caller's active transaction,
    /// preserving <c>created_at</c> and <c>posted_at</c>.
    /// </summary>
    Task<bool> UpdateDraftAsync(
        IUnitOfWork unitOfWork,
        BankTransferRecord transfer,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteDraftAsync(
        IUnitOfWork unitOfWork,
        long transferId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes the narrow persistence status transition to <c>Posted</c> ONLY (zero GL side effects).
    /// Throws <see cref="InvalidOperationException"/> if the transfer is already <c>Posted</c> (<c>DEC-P93C1-PO-01</c>).
    /// </summary>
    Task<bool> MarkPostedAsync(
        IUnitOfWork unitOfWork,
        long transferId,
        DateTimeOffset postedAtUtc,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes the narrow persistence status transition to <c>Reversed</c> or <c>Cancelled</c> ONLY
    /// (zero GL side effects), preserving <c>posted_at</c>.
    /// </summary>
    Task<bool> MarkReversedOrCancelledAsync(
        IUnitOfWork unitOfWork,
        long transferId,
        DocumentStatus targetStatus,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default);

    Task<BankTransferRecord?> GetByIdAsync(
        string companyId,
        long transferId,
        CancellationToken cancellationToken = default);

    Task<BankTransferRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long transferId,
        CancellationToken cancellationToken = default);

    Task<BankTransferRecord?> GetByNumberAsync(
        string companyId,
        long financialYearId,
        string transferNumber,
        CancellationToken cancellationToken = default);

    Task<BankTransferRecord?> GetByNumberAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        string transferNumber,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<BankTransferRecord>> ListByFinancialYearAsync(
        string companyId,
        long financialYearId,
        DocumentStatus? status = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<BankTransferRecord>> ListByFinancialYearAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        DocumentStatus? status = null,
        CancellationToken cancellationToken = default);
}

