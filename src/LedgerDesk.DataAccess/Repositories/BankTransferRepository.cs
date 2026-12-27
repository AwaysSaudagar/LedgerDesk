using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Mapping;
using LedgerDesk.Persistence.Transactions;

namespace LedgerDesk.DataAccess.Repositories;

/// <summary>
/// Dapper-backed repository owning <c>bank_transfers</c>
/// (<c>DEC-P93C-01</c>, <c>DEC-P93C-05</c>, <c>DEC-P93C1-PO-01</c>).
/// </summary>
/// <remarks>
/// Persistence-only boundary: <see cref="MarkPostedAsync"/> and <see cref="MarkReversedOrCancelledAsync"/>
/// update ONLY the <c>bank_transfers</c> row status and timestamps; they NEVER create General Ledger
/// journals or audit logs.
/// </remarks>
public sealed class BankTransferRepository : IBankTransferRepository
{
    private const string TransferSelectColumns = """
        SELECT
            transfer_id         AS TransferId,
            financial_year_id   AS FinancialYearId,
            transfer_number     AS TransferNumber,
            transfer_date       AS TransferDate,
            from_account_id     AS FromAccountId,
            to_account_id       AS ToAccountId,
            amount_money_scaled AS Amount,
            reference_number    AS ReferenceNumber,
            status              AS Status,
            posted_at           AS PostedAtUtc,
            notes               AS Notes,
            created_at          AS CreatedAtUtc,
            updated_at          AS UpdatedAtUtc
        FROM bank_transfers
        """;

    private const string SelectByIdSql = TransferSelectColumns + "\nWHERE transfer_id = @TransferId;";

    private const string SelectByNumberSql = TransferSelectColumns + "\n" + """
        WHERE financial_year_id = @FinancialYearId
          AND transfer_number = @TransferNumber;
        """;

    private const string SelectByFinancialYearSql = TransferSelectColumns + "\n" + """
        WHERE financial_year_id = @FinancialYearId
          AND (@Status IS NULL OR status = @Status)
        ORDER BY transfer_date ASC, transfer_id ASC;
        """;

    private const string SelectStatusSql = """
        SELECT status
        FROM bank_transfers
        WHERE transfer_id = @TransferId;
        """;

    private const string InsertTransferSql = """
        INSERT INTO bank_transfers (
            financial_year_id,
            transfer_number,
            transfer_date,
            from_account_id,
            to_account_id,
            amount_money_scaled,
            reference_number,
            status,
            posted_at,
            notes,
            created_at,
            updated_at
        )
        VALUES (
            @FinancialYearId,
            @TransferNumber,
            @TransferDate,
            @FromAccountId,
            @ToAccountId,
            @Amount,
            @ReferenceNumber,
            @Status,
            @PostedAtUtc,
            @Notes,
            @CreatedAtUtc,
            @UpdatedAtUtc
        );
        SELECT last_insert_rowid();
        """;

    // Preserves created_at and posted_at.
    private const string UpdateDraftTransferSql = """
        UPDATE bank_transfers
        SET
            financial_year_id   = @FinancialYearId,
            transfer_number     = @TransferNumber,
            transfer_date       = @TransferDate,
            from_account_id     = @FromAccountId,
            to_account_id       = @ToAccountId,
            amount_money_scaled = @Amount,
            reference_number    = @ReferenceNumber,
            status              = @Status,
            notes               = @Notes,
            updated_at          = @UpdatedAtUtc
        WHERE transfer_id = @TransferId;
        """;

    private const string DeleteDraftTransferSql = """
        DELETE FROM bank_transfers
        WHERE transfer_id = @TransferId;
        """;

    private const string MarkPostedSql = """
        UPDATE bank_transfers
        SET
            status      = 'Posted',
            posted_at   = @PostedAtUtc,
            updated_at  = @UpdatedAtUtc
        WHERE transfer_id = @TransferId;
        """;

    // Narrow transition update: preserves posted_at.
    private const string MarkReversedOrCancelledSql = """
        UPDATE bank_transfers
        SET
            status      = @TargetStatus,
            updated_at  = @UpdatedAtUtc
        WHERE transfer_id = @TransferId;
        """;

    private readonly SqliteUnitOfWorkFactory _unitOfWorkFactory;

    public BankTransferRepository(SqliteUnitOfWorkFactory unitOfWorkFactory)
    {
        _unitOfWorkFactory = Guard.NotNull(unitOfWorkFactory);
        DapperRepositoryHelper.EnsureTypeHandlersRegistered();
    }

    public Task<long> CreateDraftAsync(
        IUnitOfWork unitOfWork,
        BankTransferRecord transfer,
        CancellationToken cancellationToken = default)
    {
        ValidateTransfer(transfer);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "BankTransfer.CreateDraft",
            requireActiveTransaction: true,
            (ctx, ct) => DapperRepositoryHelper.ExecuteScalarAsync<long>(
                ctx.Connection,
                ctx.Transaction,
                InsertTransferSql,
                transfer,
                ct),
            cancellationToken);
    }

    public Task<bool> UpdateDraftAsync(
        IUnitOfWork unitOfWork,
        BankTransferRecord transfer,
        CancellationToken cancellationToken = default)
    {
        ValidateTransfer(transfer);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "BankTransfer.UpdateDraft",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (transfer.TransferId <= 0L)
                {
                    return false;
                }

                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    UpdateDraftTransferSql,
                    transfer,
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<bool> DeleteDraftAsync(
        IUnitOfWork unitOfWork,
        long transferId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "BankTransfer.DeleteDraft",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (transferId <= 0L)
                {
                    return false;
                }

                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    DeleteDraftTransferSql,
                    new { TransferId = transferId },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<bool> MarkPostedAsync(
        IUnitOfWork unitOfWork,
        long transferId,
        DateTimeOffset postedAtUtc,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "BankTransfer.MarkPosted",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (transferId <= 0L)
                {
                    return false;
                }

                DocumentStatus? currentStatus = await ReadStatusAsync(ctx, transferId, ct).ConfigureAwait(false);
                if (!currentStatus.HasValue)
                {
                    return false;
                }

                // DEC-P93C1-PO-01: Calling MarkPostedAsync on an already-Posted document must throw.
                if (currentStatus.Value == DocumentStatus.Posted)
                {
                    throw new InvalidOperationException(
                        "Bank transfer is already Posted and cannot be posted again (DEC-P93C1-PO-01).");
                }

                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    MarkPostedSql,
                    new
                    {
                        TransferId = transferId,
                        PostedAtUtc = postedAtUtc,
                        UpdatedAtUtc = updatedAtUtc
                    },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<bool> MarkReversedOrCancelledAsync(
        IUnitOfWork unitOfWork,
        long transferId,
        DocumentStatus targetStatus,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        if (targetStatus is not (DocumentStatus.Reversed or DocumentStatus.Cancelled))
        {
            throw new ArgumentOutOfRangeException(
                nameof(targetStatus),
                targetStatus,
                "Target status must be Reversed or Cancelled.");
        }

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "BankTransfer.MarkReversedOrCancelled",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (transferId <= 0L)
                {
                    return false;
                }

                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    MarkReversedOrCancelledSql,
                    new
                    {
                        TransferId = transferId,
                        TargetStatus = targetStatus,
                        UpdatedAtUtc = updatedAtUtc
                    },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<BankTransferRecord?> GetByIdAsync(
        string companyId,
        long transferId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "BankTransfer.GetById",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<BankTransferRecord>(
                conn,
                transaction: null,
                SelectByIdSql,
                new { TransferId = transferId },
                ct),
            cancellationToken);
    }

    public Task<BankTransferRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long transferId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "BankTransfer.GetById",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<BankTransferRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectByIdSql,
                new { TransferId = transferId },
                ct),
            cancellationToken);
    }

    public Task<BankTransferRecord?> GetByNumberAsync(
        string companyId,
        long financialYearId,
        string transferNumber,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNullOrWhiteSpace(transferNumber);

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "BankTransfer.GetByNumber",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<BankTransferRecord>(
                conn,
                transaction: null,
                SelectByNumberSql,
                new
                {
                    FinancialYearId = financialYearId,
                    TransferNumber = transferNumber
                },
                ct),
            cancellationToken);
    }

    public Task<BankTransferRecord?> GetByNumberAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        string transferNumber,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNullOrWhiteSpace(transferNumber);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "BankTransfer.GetByNumber",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<BankTransferRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectByNumberSql,
                new
                {
                    FinancialYearId = financialYearId,
                    TransferNumber = transferNumber
                },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<BankTransferRecord>> ListByFinancialYearAsync(
        string companyId,
        long financialYearId,
        DocumentStatus? status = null,
        CancellationToken cancellationToken = default)
    {
        string? statusSql = status.HasValue ? SqlEnumCodec.ToSql(status.Value) : null;

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "BankTransfer.ListByFinancialYear",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<BankTransferRecord>(
                conn,
                transaction: null,
                SelectByFinancialYearSql,
                new
                {
                    FinancialYearId = financialYearId,
                    Status = statusSql
                },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<BankTransferRecord>> ListByFinancialYearAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        DocumentStatus? status = null,
        CancellationToken cancellationToken = default)
    {
        string? statusSql = status.HasValue ? SqlEnumCodec.ToSql(status.Value) : null;

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "BankTransfer.ListByFinancialYear",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<BankTransferRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectByFinancialYearSql,
                new
                {
                    FinancialYearId = financialYearId,
                    Status = statusSql
                },
                ct),
            cancellationToken);
    }

    private static async Task<DocumentStatus?> ReadStatusAsync(
        ISqliteTransactionContext ctx,
        long transferId,
        CancellationToken cancellationToken)
    {
        string? statusSql = await DapperRepositoryHelper.ExecuteScalarAsync<string?>(
            ctx.Connection,
            ctx.Transaction,
            SelectStatusSql,
            new { TransferId = transferId },
            cancellationToken).ConfigureAwait(false);

        return statusSql is null ? null : SqlEnumCodec.FromSql<DocumentStatus>(statusSql);
    }

    private static void ValidateTransfer(BankTransferRecord transfer)
    {
        Guard.NotNull(transfer);
        Guard.NotNullOrWhiteSpace(transfer.TransferNumber);
        Guard.NotNull(transfer.Notes);
        _ = SqlEnumCodec.ToSql(transfer.Status);
    }
}

