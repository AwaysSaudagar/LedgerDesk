using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Domain.Numeric;
using LedgerDesk.Persistence.Mapping;
using LedgerDesk.Persistence.Transactions;

namespace LedgerDesk.DataAccess.Repositories;

/// <summary>
/// Aggregate Dapper-backed repository owning <c>payments</c> and append-only <c>payment_allocations</c>
/// (<c>DEC-P9-05</c> Option A, <c>DEC-P93C-01</c>, <c>DEC-P93C-05</c>, <c>DEC-P93C1-PO-01..02</c>).
/// Intentionally exposes zero delete API for <c>payment_allocations</c>.
/// </summary>
/// <remarks>
/// Persistence-only boundary: <see cref="MarkPostedAsync"/> and <see cref="MarkReversedOrCancelledAsync"/>
/// update ONLY the <c>payments</c> row status and timestamps; they NEVER create General Ledger journals,
/// voucher settlement cache updates, withholding events, or audit logs.
/// </remarks>
public sealed class PaymentRepository : IPaymentRepository
{
    private const string PaymentSelectColumns = """
        SELECT
            payment_id                      AS PaymentId,
            financial_year_id               AS FinancialYearId,
            payment_type                    AS PaymentType,
            payment_number                  AS PaymentNumber,
            payment_date                    AS PaymentDate,
            party_id                        AS PartyId,
            account_id                      AS AccountId,
            payment_mode                    AS PaymentMode,
            reference_number                AS ReferenceNumber,
            amount_money_scaled             AS Amount,
            discount_money_scaled           AS Discount,
            write_off_money_scaled          AS WriteOff,
            withholding_tax_money_scaled    AS WithholdingTax,
            cached_unallocated_money_scaled AS CachedUnallocated,
            status                          AS Status,
            posted_at                       AS PostedAtUtc,
            notes                           AS Notes,
            created_at                      AS CreatedAtUtc,
            updated_at                      AS UpdatedAtUtc
        FROM payments
        """;

    private const string AllocationSelectColumns = """
        SELECT
            allocation_id                   AS AllocationId,
            payment_id                      AS PaymentId,
            voucher_id                      AS VoucherId,
            allocated_money_scaled          AS AllocatedAmount,
            discount_money_scaled           AS DiscountAmount,
            write_off_money_scaled          AS WriteOffAmount,
            allocation_date                 AS AllocationDate,
            is_reversed                     AS IsReversed,
            reversed_at                     AS ReversedAtUtc,
            created_at                      AS CreatedAtUtc
        FROM payment_allocations
        """;

    private const string SelectPaymentByIdSql = PaymentSelectColumns + "\nWHERE payment_id = @PaymentId;";

    private const string SelectPaymentByNumberSql = PaymentSelectColumns + "\n" + """
        WHERE financial_year_id = @FinancialYearId
          AND payment_type = @PaymentType
          AND payment_number = @PaymentNumber;
        """;

    private const string SelectPaymentsByPartySql = PaymentSelectColumns + "\n" + """
        WHERE party_id = @PartyId
          AND (@PaymentType IS NULL OR payment_type = @PaymentType)
          AND (@Status IS NULL OR status = @Status)
        ORDER BY payment_date ASC, payment_id ASC;
        """;

    private const string SelectAllocationsByPaymentActiveOnlySql = AllocationSelectColumns + "\n" + """
        WHERE payment_id = @PaymentId
          AND is_reversed = 0
        ORDER BY allocation_date ASC, allocation_id ASC;
        """;

    private const string SelectAllocationsByPaymentAllSql = AllocationSelectColumns + "\n" + """
        WHERE payment_id = @PaymentId
        ORDER BY allocation_date ASC, allocation_id ASC;
        """;

    private const string SelectAllocationsByVoucherActiveOnlySql = AllocationSelectColumns + "\n" + """
        WHERE voucher_id = @VoucherId
          AND is_reversed = 0
        ORDER BY allocation_date ASC, allocation_id ASC;
        """;

    private const string SelectAllocationsByVoucherAllSql = AllocationSelectColumns + "\n" + """
        WHERE voucher_id = @VoucherId
        ORDER BY allocation_date ASC, allocation_id ASC;
        """;

    private const string SelectStatusSql = """
        SELECT status
        FROM payments
        WHERE payment_id = @PaymentId;
        """;

    private const string InsertPaymentSql = """
        INSERT INTO payments (
            financial_year_id,
            payment_type,
            payment_number,
            payment_date,
            party_id,
            account_id,
            payment_mode,
            reference_number,
            amount_money_scaled,
            discount_money_scaled,
            write_off_money_scaled,
            withholding_tax_money_scaled,
            cached_unallocated_money_scaled,
            status,
            posted_at,
            notes,
            created_at,
            updated_at
        )
        VALUES (
            @FinancialYearId,
            @PaymentType,
            @PaymentNumber,
            @PaymentDate,
            @PartyId,
            @AccountId,
            @PaymentMode,
            @ReferenceNumber,
            @Amount,
            @Discount,
            @WriteOff,
            @WithholdingTax,
            @CachedUnallocated,
            @Status,
            @PostedAtUtc,
            @Notes,
            @CreatedAtUtc,
            @UpdatedAtUtc
        );
        SELECT last_insert_rowid();
        """;

    // Preserves created_at and posted_at.
    private const string UpdateDraftPaymentSql = """
        UPDATE payments
        SET
            financial_year_id               = @FinancialYearId,
            payment_type                    = @PaymentType,
            payment_number                  = @PaymentNumber,
            payment_date                    = @PaymentDate,
            party_id                        = @PartyId,
            account_id                      = @AccountId,
            payment_mode                    = @PaymentMode,
            reference_number                = @ReferenceNumber,
            amount_money_scaled             = @Amount,
            discount_money_scaled           = @Discount,
            write_off_money_scaled          = @WriteOff,
            withholding_tax_money_scaled    = @WithholdingTax,
            cached_unallocated_money_scaled = @CachedUnallocated,
            status                          = @Status,
            notes                           = @Notes,
            updated_at                      = @UpdatedAtUtc
        WHERE payment_id = @PaymentId;
        """;

    private const string DeleteDraftPaymentSql = """
        DELETE FROM payments
        WHERE payment_id = @PaymentId;
        """;

    private const string MarkPostedSql = """
        UPDATE payments
        SET
            status      = 'Posted',
            posted_at   = @PostedAtUtc,
            updated_at  = @UpdatedAtUtc
        WHERE payment_id = @PaymentId;
        """;

    private const string UpdateCachedUnallocatedSql = """
        UPDATE payments
        SET
            cached_unallocated_money_scaled = @CachedUnallocated,
            updated_at                      = @UpdatedAtUtc
        WHERE payment_id = @PaymentId;
        """;

    // Narrow transition update: preserves posted_at and null-safe account_id.
    private const string MarkReversedOrCancelledSql = """
        UPDATE payments
        SET
            status      = @TargetStatus,
            updated_at  = @UpdatedAtUtc
        WHERE payment_id = @PaymentId;
        """;

    private const string InsertAllocationSql = """
        INSERT INTO payment_allocations (
            payment_id,
            voucher_id,
            allocated_money_scaled,
            discount_money_scaled,
            write_off_money_scaled,
            allocation_date,
            is_reversed,
            reversed_at,
            created_at
        )
        VALUES (
            @PaymentId,
            @VoucherId,
            @AllocatedAmount,
            @DiscountAmount,
            @WriteOffAmount,
            @AllocationDate,
            @IsReversed,
            @ReversedAtUtc,
            @CreatedAtUtc
        );
        SELECT last_insert_rowid();
        """;

    private const string ReverseAllocationSql = """
        UPDATE payment_allocations
        SET
            is_reversed = 1,
            reversed_at = @ReversedAtUtc
        WHERE allocation_id = @AllocationId;
        """;

    private readonly SqliteUnitOfWorkFactory _unitOfWorkFactory;

    public PaymentRepository(SqliteUnitOfWorkFactory unitOfWorkFactory)
    {
        _unitOfWorkFactory = Guard.NotNull(unitOfWorkFactory);
        DapperRepositoryHelper.EnsureTypeHandlersRegistered();
    }

    public Task<long> CreateDraftAsync(
        IUnitOfWork unitOfWork,
        PaymentRecord payment,
        CancellationToken cancellationToken = default)
    {
        ValidatePayment(payment);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Payment.CreateDraft",
            requireActiveTransaction: true,
            (ctx, ct) => DapperRepositoryHelper.ExecuteScalarAsync<long>(
                ctx.Connection,
                ctx.Transaction,
                InsertPaymentSql,
                payment,
                ct),
            cancellationToken);
    }

    public Task<bool> UpdateDraftAsync(
        IUnitOfWork unitOfWork,
        PaymentRecord payment,
        CancellationToken cancellationToken = default)
    {
        ValidatePayment(payment);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Payment.UpdateDraft",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (payment.PaymentId <= 0L)
                {
                    return false;
                }

                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    UpdateDraftPaymentSql,
                    payment,
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<bool> DeleteDraftAsync(
        IUnitOfWork unitOfWork,
        long paymentId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Payment.DeleteDraft",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (paymentId <= 0L)
                {
                    return false;
                }

                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    DeleteDraftPaymentSql,
                    new { PaymentId = paymentId },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<bool> MarkPostedAsync(
        IUnitOfWork unitOfWork,
        long paymentId,
        DateTimeOffset postedAtUtc,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Payment.MarkPosted",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (paymentId <= 0L)
                {
                    return false;
                }

                DocumentStatus? currentStatus = await ReadStatusAsync(ctx, paymentId, ct).ConfigureAwait(false);
                if (!currentStatus.HasValue)
                {
                    return false;
                }

                // DEC-P93C1-PO-01: Calling MarkPostedAsync on an already-Posted document must throw.
                if (currentStatus.Value == DocumentStatus.Posted)
                {
                    throw new InvalidOperationException(
                        "Payment is already Posted and cannot be posted again (DEC-P93C1-PO-01).");
                }

                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    MarkPostedSql,
                    new
                    {
                        PaymentId = paymentId,
                        PostedAtUtc = postedAtUtc,
                        UpdatedAtUtc = updatedAtUtc
                    },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<bool> UpdateCachedUnallocatedAsync(
        IUnitOfWork unitOfWork,
        long paymentId,
        Money cachedUnallocated,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Payment.UpdateCachedUnallocated",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (paymentId <= 0L)
                {
                    return false;
                }

                DocumentStatus? currentStatus = await ReadStatusAsync(ctx, paymentId, ct).ConfigureAwait(false);
                if (!currentStatus.HasValue)
                {
                    return false;
                }

                // DEC-P93C1-PO-02: Reject Draft and Validated payments with InvalidOperationException;
                // allow Posted (subject to SQLite constraints) and let Reversed/Cancelled hit DOC_IMMUTABLE triggers.
                if (currentStatus.Value is DocumentStatus.Draft or DocumentStatus.Validated)
                {
                    throw new InvalidOperationException(
                        $"Cached unallocated amount cannot be updated while payment status is '{currentStatus.Value}' (DEC-P93C1-PO-02).");
                }

                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    UpdateCachedUnallocatedSql,
                    new
                    {
                        PaymentId = paymentId,
                        CachedUnallocated = cachedUnallocated,
                        UpdatedAtUtc = updatedAtUtc
                    },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<bool> MarkReversedOrCancelledAsync(
        IUnitOfWork unitOfWork,
        long paymentId,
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
            "Payment.MarkReversedOrCancelled",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (paymentId <= 0L)
                {
                    return false;
                }

                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    MarkReversedOrCancelledSql,
                    new
                    {
                        PaymentId = paymentId,
                        TargetStatus = targetStatus,
                        UpdatedAtUtc = updatedAtUtc
                    },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<long> AddAllocationAsync(
        IUnitOfWork unitOfWork,
        PaymentAllocationRecord allocation,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(allocation);

        if (allocation.IsReversed || allocation.ReversedAtUtc.HasValue)
        {
            throw new ArgumentException(
                "New payment allocations must be created as non-reversed with ReversedAtUtc = null.",
                nameof(allocation));
        }

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Payment.AddAllocation",
            requireActiveTransaction: true,
            (ctx, ct) => DapperRepositoryHelper.ExecuteScalarAsync<long>(
                ctx.Connection,
                ctx.Transaction,
                InsertAllocationSql,
                allocation,
                ct),
            cancellationToken);
    }

    public Task<bool> ReverseAllocationAsync(
        IUnitOfWork unitOfWork,
        long allocationId,
        DateTimeOffset reversedAtUtc,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Payment.ReverseAllocation",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                if (allocationId <= 0L)
                {
                    return false;
                }

                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    ReverseAllocationSql,
                    new
                    {
                        AllocationId = allocationId,
                        ReversedAtUtc = reversedAtUtc
                    },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<PaymentRecord?> GetByIdAsync(
        string companyId,
        long paymentId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "Payment.GetById",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<PaymentRecord>(
                conn,
                transaction: null,
                SelectPaymentByIdSql,
                new { PaymentId = paymentId },
                ct),
            cancellationToken);
    }

    public Task<PaymentRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long paymentId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Payment.GetById",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<PaymentRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectPaymentByIdSql,
                new { PaymentId = paymentId },
                ct),
            cancellationToken);
    }

    public Task<PaymentAggregateRecord?> GetAggregateByIdAsync(
        string companyId,
        long paymentId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "Payment.GetAggregateById",
            async (conn, ct) =>
            {
                PaymentRecord? payment = await DapperRepositoryHelper.QuerySingleOrDefaultAsync<PaymentRecord>(
                    conn,
                    transaction: null,
                    SelectPaymentByIdSql,
                    new { PaymentId = paymentId },
                    ct).ConfigureAwait(false);

                if (payment is null)
                {
                    return null;
                }

                IReadOnlyList<PaymentAllocationRecord> allocations = await DapperRepositoryHelper.QueryListAsync<PaymentAllocationRecord>(
                    conn,
                    transaction: null,
                    SelectAllocationsByPaymentAllSql,
                    new { PaymentId = paymentId },
                    ct).ConfigureAwait(false);

                return new PaymentAggregateRecord(payment, allocations);
            },
            cancellationToken);
    }

    public Task<PaymentAggregateRecord?> GetAggregateByIdAsync(
        IUnitOfWork unitOfWork,
        long paymentId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Payment.GetAggregateById",
            requireActiveTransaction: false,
            async (ctx, ct) =>
            {
                PaymentRecord? payment = await DapperRepositoryHelper.QuerySingleOrDefaultAsync<PaymentRecord>(
                    ctx.Connection,
                    ctx.Transaction,
                    SelectPaymentByIdSql,
                    new { PaymentId = paymentId },
                    ct).ConfigureAwait(false);

                if (payment is null)
                {
                    return null;
                }

                IReadOnlyList<PaymentAllocationRecord> allocations = await DapperRepositoryHelper.QueryListAsync<PaymentAllocationRecord>(
                    ctx.Connection,
                    ctx.Transaction,
                    SelectAllocationsByPaymentAllSql,
                    new { PaymentId = paymentId },
                    ct).ConfigureAwait(false);

                return new PaymentAggregateRecord(payment, allocations);
            },
            cancellationToken);
    }

    public Task<PaymentRecord?> GetByNumberAsync(
        string companyId,
        long financialYearId,
        PaymentType paymentType,
        string paymentNumber,
        CancellationToken cancellationToken = default)
    {
        _ = SqlEnumCodec.ToSql(paymentType);
        Guard.NotNullOrWhiteSpace(paymentNumber);

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "Payment.GetByNumber",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<PaymentRecord>(
                conn,
                transaction: null,
                SelectPaymentByNumberSql,
                new
                {
                    FinancialYearId = financialYearId,
                    PaymentType = paymentType,
                    PaymentNumber = paymentNumber
                },
                ct),
            cancellationToken);
    }

    public Task<PaymentRecord?> GetByNumberAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        PaymentType paymentType,
        string paymentNumber,
        CancellationToken cancellationToken = default)
    {
        _ = SqlEnumCodec.ToSql(paymentType);
        Guard.NotNullOrWhiteSpace(paymentNumber);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Payment.GetByNumber",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<PaymentRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectPaymentByNumberSql,
                new
                {
                    FinancialYearId = financialYearId,
                    PaymentType = paymentType,
                    PaymentNumber = paymentNumber
                },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<PaymentRecord>> ListByPartyAsync(
        string companyId,
        long partyId,
        PaymentType? paymentType = null,
        DocumentStatus? status = null,
        CancellationToken cancellationToken = default)
    {
        string? paymentTypeSql = paymentType.HasValue ? SqlEnumCodec.ToSql(paymentType.Value) : null;
        string? statusSql = status.HasValue ? SqlEnumCodec.ToSql(status.Value) : null;

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "Payment.ListByParty",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<PaymentRecord>(
                conn,
                transaction: null,
                SelectPaymentsByPartySql,
                new
                {
                    PartyId = partyId,
                    PaymentType = paymentTypeSql,
                    Status = statusSql
                },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<PaymentRecord>> ListByPartyAsync(
        IUnitOfWork unitOfWork,
        long partyId,
        PaymentType? paymentType = null,
        DocumentStatus? status = null,
        CancellationToken cancellationToken = default)
    {
        string? paymentTypeSql = paymentType.HasValue ? SqlEnumCodec.ToSql(paymentType.Value) : null;
        string? statusSql = status.HasValue ? SqlEnumCodec.ToSql(status.Value) : null;

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Payment.ListByParty",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<PaymentRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectPaymentsByPartySql,
                new
                {
                    PartyId = partyId,
                    PaymentType = paymentTypeSql,
                    Status = statusSql
                },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<PaymentAllocationRecord>> ListAllocationsByPaymentAsync(
        string companyId,
        long paymentId,
        bool includeReversed = false,
        CancellationToken cancellationToken = default)
    {
        string sql = includeReversed ? SelectAllocationsByPaymentAllSql : SelectAllocationsByPaymentActiveOnlySql;

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "Payment.ListAllocationsByPayment",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<PaymentAllocationRecord>(
                conn,
                transaction: null,
                sql,
                new { PaymentId = paymentId },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<PaymentAllocationRecord>> ListAllocationsByPaymentAsync(
        IUnitOfWork unitOfWork,
        long paymentId,
        bool includeReversed = false,
        CancellationToken cancellationToken = default)
    {
        string sql = includeReversed ? SelectAllocationsByPaymentAllSql : SelectAllocationsByPaymentActiveOnlySql;

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Payment.ListAllocationsByPayment",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<PaymentAllocationRecord>(
                ctx.Connection,
                ctx.Transaction,
                sql,
                new { PaymentId = paymentId },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<PaymentAllocationRecord>> ListAllocationsByVoucherAsync(
        string companyId,
        long voucherId,
        bool includeReversed = false,
        CancellationToken cancellationToken = default)
    {
        string sql = includeReversed ? SelectAllocationsByVoucherAllSql : SelectAllocationsByVoucherActiveOnlySql;

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "Payment.ListAllocationsByVoucher",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<PaymentAllocationRecord>(
                conn,
                transaction: null,
                sql,
                new { VoucherId = voucherId },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<PaymentAllocationRecord>> ListAllocationsByVoucherAsync(
        IUnitOfWork unitOfWork,
        long voucherId,
        bool includeReversed = false,
        CancellationToken cancellationToken = default)
    {
        string sql = includeReversed ? SelectAllocationsByVoucherAllSql : SelectAllocationsByVoucherActiveOnlySql;

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "Payment.ListAllocationsByVoucher",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<PaymentAllocationRecord>(
                ctx.Connection,
                ctx.Transaction,
                sql,
                new { VoucherId = voucherId },
                ct),
            cancellationToken);
    }

    private static async Task<DocumentStatus?> ReadStatusAsync(
        ISqliteTransactionContext ctx,
        long paymentId,
        CancellationToken cancellationToken)
    {
        string? statusSql = await DapperRepositoryHelper.ExecuteScalarAsync<string?>(
            ctx.Connection,
            ctx.Transaction,
            SelectStatusSql,
            new { PaymentId = paymentId },
            cancellationToken).ConfigureAwait(false);

        return statusSql is null ? null : SqlEnumCodec.FromSql<DocumentStatus>(statusSql);
    }

    private static void ValidatePayment(PaymentRecord payment)
    {
        Guard.NotNull(payment);
        Guard.NotNullOrWhiteSpace(payment.PaymentNumber);
        Guard.NotNull(payment.Notes);
        _ = SqlEnumCodec.ToSql(payment.PaymentType);
        _ = SqlEnumCodec.ToSql(payment.PaymentMode);
        _ = SqlEnumCodec.ToSql(payment.Status);
    }
}

