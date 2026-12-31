using System.Globalization;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Application.Abstractions.Repositories;
using LedgerDesk.Domain.Accounting;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Mapping;
using LedgerDesk.Persistence.Transactions;
using Microsoft.Data.Sqlite;

namespace LedgerDesk.DataAccess.Repositories;

/// <summary>
/// Dapper-backed repository for <c>document_series</c> implementing <c>PO-1</c>, <c>DEC-P93B3-05</c>,
/// <c>DEC-P93B3-06</c>, the Revision 6 continuous <c>Never</c>-series synchronization-and-allocation algorithm,
/// and <c>UQ-P93B3-03</c> Option 2 reservation preservation.
/// </summary>
public sealed class DocumentSeriesRepository : IDocumentSeriesRepository
{
    private const int MinPaddingLength = 0;
    private const int MaxPaddingLength = 12;

    private const string SelectColumns = """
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
        """;

    private const string SelectByIdSql = SelectColumns + "\nWHERE series_id = @SeriesId;";

    private const string SelectDefaultSql = SelectColumns + "\n" + """
        WHERE financial_year_id = @FinancialYearId
          AND document_type = @DocumentType
          AND is_default = 1
          AND is_active = 1
        LIMIT 1;
        """;

    private const string SelectByFyActiveOnlySql = SelectColumns + "\n" + """
        WHERE financial_year_id = @FinancialYearId
          AND is_active = 1
        ORDER BY document_type ASC, is_default DESC, prefix ASC, series_id ASC;
        """;

    private const string SelectByFyIncludingRetiredSql = SelectColumns + "\n" + """
        WHERE financial_year_id = @FinancialYearId
        ORDER BY document_type ASC, is_active DESC, is_default DESC, prefix ASC, series_id ASC;
        """;

    private const string SelectByFyAndTypeActiveOnlySql = SelectColumns + "\n" + """
        WHERE financial_year_id = @FinancialYearId
          AND document_type = @DocumentType
          AND is_active = 1
        ORDER BY is_default DESC, prefix ASC, series_id ASC;
        """;

    private const string SelectByFyAndTypeIncludingRetiredSql = SelectColumns + "\n" + """
        WHERE financial_year_id = @FinancialYearId
          AND document_type = @DocumentType
        ORDER BY is_active DESC, is_default DESC, prefix ASC, series_id ASC;
        """;

    private const string SelectNeverContinuousCandidateSql = """
        SELECT COALESCE(MAX(next_number), 1)
        FROM document_series
        WHERE document_type = @DocumentType
          AND reset_policy = 'Never';
        """;

    private const string SelectNeverMaxNextNumberSql = """
        SELECT MAX(next_number)
        FROM document_series
        WHERE document_type = @DocumentType
          AND reset_policy = 'Never';
        """;

    private const string SelectNeverSiblingCandidateFloorSql = """
        SELECT COALESCE(MAX(next_number), 1)
        FROM document_series
        WHERE document_type = @DocumentType
          AND reset_policy = 'Never'
          AND series_id <> @SeriesId;
        """;

    private const string InsertSql = """
        INSERT INTO document_series (
            financial_year_id,
            document_type,
            prefix,
            next_number,
            padding_length,
            reset_policy,
            is_default,
            is_active,
            allocated_count,
            created_at,
            updated_at
        )
        VALUES (
            @FinancialYearId,
            @DocumentType,
            @Prefix,
            @NextNumber,
            @PaddingLength,
            @ResetPolicy,
            @IsDefault,
            @IsActive,
            @AllocatedCount,
            @CreatedAtUtc,
            @UpdatedAtUtc
        );
        SELECT last_insert_rowid();
        """;

    private const string UpdateMetadataSql = """
        UPDATE document_series
        SET
            prefix          = @Prefix,
            padding_length  = @PaddingLength,
            reset_policy    = @ResetPolicy,
            updated_at      = @UpdatedAtUtc
        WHERE series_id = @SeriesId
          AND is_active = 1;
        """;

    private const string AdvanceNextNumberSql = """
        UPDATE document_series
        SET
            next_number = @NewNextNumber,
            updated_at  = @UpdatedAtUtc
        WHERE series_id = @SeriesId
          AND is_active = 1
          AND next_number = @ExpectedNextNumber;
        """;

    private const string ClearOtherDefaultsSql = """
        UPDATE document_series
        SET
            is_default  = 0,
            updated_at  = @UpdatedAtUtc
        WHERE financial_year_id = @FinancialYearId
          AND document_type = @DocumentType
          AND is_default = 1
          AND series_id <> @SeriesId;
        """;

    private const string SetTargetDefaultSql = """
        UPDATE document_series
        SET
            is_default  = 1,
            updated_at  = @UpdatedAtUtc
        WHERE series_id = @SeriesId
          AND is_active = 1;
        """;

    private const string AtomicAllocateUpdateSql = """
        UPDATE document_series
        SET
            next_number     = @PostAllocationNextNumber,
            allocated_count = @NewAllocatedCount,
            updated_at      = @UpdatedAtUtc
        WHERE series_id = @SeriesId
          AND is_active = 1
          AND reset_policy = @ExpectedResetPolicy
          AND next_number = @ExpectedSeriesNextNumber
          AND allocated_count = @ExpectedAllocatedCount;
        """;

    private const string RetireSql = """
        UPDATE document_series
        SET
            is_active   = 0,
            is_default  = 0,
            updated_at  = @UpdatedAtUtc
        WHERE series_id = @SeriesId
          AND is_active = 1;
        """;

    private const string DeleteIfUnusedSql = """
        DELETE FROM document_series
        WHERE series_id = @SeriesId
          AND allocated_count = 0;
        """;

    private readonly SqliteUnitOfWorkFactory _unitOfWorkFactory;

    public DocumentSeriesRepository(SqliteUnitOfWorkFactory unitOfWorkFactory)
    {
        _unitOfWorkFactory = Guard.NotNull(unitOfWorkFactory);
        DapperRepositoryHelper.EnsureTypeHandlersRegistered();
    }

    public Task<long> CreateAsync(
        IUnitOfWork unitOfWork,
        DocumentSeriesRecord series,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(series);
        Guard.NotNull(series.Prefix);
        ValidateEnumValues(series.DocumentType, series.ResetPolicy);
        ValidatePaddingLength(series.PaddingLength);

        if (series.NextNumber < 1L)
        {
            throw new ArgumentOutOfRangeException(
                nameof(series),
                series.NextNumber,
                "Document series NextNumber must be at least 1.");
        }

        if (series.AllocatedCount != 0L)
        {
            throw new ArgumentOutOfRangeException(
                nameof(series),
                series.AllocatedCount,
                "A newly created document series must start with AllocatedCount equal to 0.");
        }

        if (!series.IsActive && series.IsDefault)
        {
            throw new InvalidOperationException(
                "A retired/inactive document series cannot be created as default.");
        }

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "DocumentSeries.Create",
            requireActiveTransaction: true,
            (ctx, ct) => DapperRepositoryHelper.ExecuteScalarAsync<long>(
                ctx.Connection,
                ctx.Transaction,
                InsertSql,
                series,
                ct),
            cancellationToken);
    }

    public Task<bool> UpdateMetadataAsync(
        IUnitOfWork unitOfWork,
        long seriesId,
        string prefix,
        int paddingLength,
        DocumentSeriesResetPolicy resetPolicy,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(prefix);
        ValidatePaddingLength(paddingLength);
        _ = SqlEnumCodec.ToSql(resetPolicy);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "DocumentSeries.UpdateMetadata",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                DocumentSeriesRecord? current = await DapperRepositoryHelper.QuerySingleOrDefaultAsync<DocumentSeriesRecord>(
                    ctx.Connection,
                    ctx.Transaction,
                    SelectByIdSql,
                    new { SeriesId = seriesId },
                    ct).ConfigureAwait(false);

                if (current is null)
                {
                    return false;
                }

                if (!current.IsActive)
                {
                    throw new InvalidOperationException(
                        "Cannot modify metadata of a retired/inactive document series.");
                }

                if (resetPolicy != current.ResetPolicy)
                {
                    await EnsureSeriesCanDeleteOrChangePolicyAsync(
                        ctx,
                        current,
                        operationDescription: "change reset policy of",
                        ct).ConfigureAwait(false);
                }

                // Validate formatted-number collision for the resulting effective next candidate BEFORE updating.
                long effectiveCandidate;
                if (resetPolicy == DocumentSeriesResetPolicy.Never)
                {
                    long groupCandidate = await DapperRepositoryHelper.ExecuteScalarAsync<long>(
                        ctx.Connection,
                        ctx.Transaction,
                        SelectNeverContinuousCandidateSql,
                        new { DocumentType = current.DocumentType },
                        ct).ConfigureAwait(false);

                    effectiveCandidate = Math.Max(current.NextNumber, groupCandidate);
                }
                else
                {
                    effectiveCandidate = current.NextNumber;
                }

                string nextFormatted = FormatDocumentNumber(prefix, effectiveCandidate, paddingLength);
                bool hasCollision = await HasIssuedDocumentCollisionAsync(
                    ctx,
                    current.DocumentType,
                    current.FinancialYearId,
                    resetPolicy,
                    nextFormatted,
                    ct).ConfigureAwait(false);

                if (hasCollision)
                {
                    throw new InvalidOperationException(
                        "Updating document series metadata would collide with an existing issued document number.");
                }

                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    UpdateMetadataSql,
                    new
                    {
                        SeriesId = seriesId,
                        Prefix = prefix,
                        PaddingLength = paddingLength,
                        ResetPolicy = resetPolicy,
                        UpdatedAtUtc = updatedAtUtc
                    },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<bool> AdvanceNextNumberAsync(
        IUnitOfWork unitOfWork,
        long seriesId,
        long newNextNumber,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        if (newNextNumber < 1L)
        {
            throw new ArgumentOutOfRangeException(
                nameof(newNextNumber),
                newNextNumber,
                "Document series next_number must be at least 1.");
        }

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "DocumentSeries.AdvanceNextNumber",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                DocumentSeriesRecord? current = await DapperRepositoryHelper.QuerySingleOrDefaultAsync<DocumentSeriesRecord>(
                    ctx.Connection,
                    ctx.Transaction,
                    SelectByIdSql,
                    new { SeriesId = seriesId },
                    ct).ConfigureAwait(false);

                if (current is null)
                {
                    return false;
                }

                if (!current.IsActive)
                {
                    throw new InvalidOperationException(
                        "Cannot advance next_number on a retired/inactive document series.");
                }

                if (newNextNumber < current.NextNumber)
                {
                    throw new InvalidOperationException(
                        "Document series next_number cannot decrease.");
                }

                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    AdvanceNextNumberSql,
                    new
                    {
                        SeriesId = seriesId,
                        NewNextNumber = newNextNumber,
                        UpdatedAtUtc = updatedAtUtc,
                        ExpectedNextNumber = current.NextNumber
                    },
                    ct).ConfigureAwait(false);

                if (affected != 1)
                {
                    throw new InvalidOperationException(
                        "Document series advancement failed optimistic row-guard verification.");
                }

                return true;
            },
            cancellationToken);
    }

    public Task<bool> SetDefaultAsync(
        IUnitOfWork unitOfWork,
        long seriesId,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "DocumentSeries.SetDefault",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                // Verify target exists and is active BEFORE clearing any sibling default.
                DocumentSeriesRecord? target = await DapperRepositoryHelper.QuerySingleOrDefaultAsync<DocumentSeriesRecord>(
                    ctx.Connection,
                    ctx.Transaction,
                    SelectByIdSql,
                    new { SeriesId = seriesId },
                    ct).ConfigureAwait(false);

                if (target is null)
                {
                    return false;
                }

                if (!target.IsActive)
                {
                    throw new InvalidOperationException(
                        "Cannot set a retired/inactive document series as default.");
                }

                await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    ClearOtherDefaultsSql,
                    new
                    {
                        FinancialYearId = target.FinancialYearId,
                        DocumentType = target.DocumentType,
                        SeriesId = seriesId,
                        UpdatedAtUtc = updatedAtUtc
                    },
                    ct).ConfigureAwait(false);

                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    SetTargetDefaultSql,
                    new
                    {
                        SeriesId = seriesId,
                        UpdatedAtUtc = updatedAtUtc
                    },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<AllocatedDocumentNumberRecord?> AllocateNextNumberAsync(
        IUnitOfWork unitOfWork,
        long seriesId,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "DocumentSeries.AllocateNextNumber",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                // Step 1: Load and validate selected series inside caller's active BEGIN IMMEDIATE tx.
                DocumentSeriesRecord? selected = await DapperRepositoryHelper.QuerySingleOrDefaultAsync<DocumentSeriesRecord>(
                    ctx.Connection,
                    ctx.Transaction,
                    SelectByIdSql,
                    new { SeriesId = seriesId },
                    ct).ConfigureAwait(false);

                if (selected is null)
                {
                    return null;
                }

                if (!selected.IsActive)
                {
                    throw new InvalidOperationException(
                        "Cannot allocate a document number from a retired/inactive document series.");
                }

                // Step 2: Determine effective candidate sequence (zero SQL arithmetic).
                long effectiveCandidate;
                if (selected.ResetPolicy == DocumentSeriesResetPolicy.Never)
                {
                    long? maxNeverCandidate = await DapperRepositoryHelper.ExecuteScalarAsync<long?>(
                        ctx.Connection,
                        ctx.Transaction,
                        SelectNeverMaxNextNumberSql,
                        new { DocumentType = selected.DocumentType },
                        ct).ConfigureAwait(false);

                    if (!maxNeverCandidate.HasValue || maxNeverCandidate.Value < selected.NextNumber)
                    {
                        throw new InvalidOperationException(
                            "Never-series continuous candidate invariant violated during allocation.");
                    }

                    effectiveCandidate = maxNeverCandidate.Value;
                }
                else
                {
                    effectiveCandidate = selected.NextNumber;
                }

                // Step 3: Fail-closed Int64 overflow guards BEFORE any arithmetic or mutation.
                if (effectiveCandidate == long.MaxValue)
                {
                    throw new InvalidOperationException(
                        "Document series sequence exhausted at Int64.MaxValue; no safely allocatable sequence remains.");
                }

                if (selected.AllocatedCount == long.MaxValue)
                {
                    throw new InvalidOperationException(
                        "Document series allocation counter exhausted at Int64.MaxValue.");
                }

                long allocatedSequence = effectiveCandidate;
                long postAllocationNextNumber = checked(allocatedSequence + 1L);
                long newAllocatedCount = checked(selected.AllocatedCount + 1L);

                // Step 4: Format candidate document number and verify collision BEFORE updating.
                string formattedNumber = FormatDocumentNumber(
                    selected.Prefix,
                    allocatedSequence,
                    selected.PaddingLength);

                bool hasCollision = await HasIssuedDocumentCollisionAsync(
                    ctx,
                    selected.DocumentType,
                    selected.FinancialYearId,
                    selected.ResetPolicy,
                    formattedNumber,
                    ct).ConfigureAwait(false);

                if (hasCollision)
                {
                    throw new InvalidOperationException(
                        "Allocated document number collides with an existing issued document.");
                }

                // Step 5: Single atomic, optimistically guarded UPDATE on the selected row.
                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    AtomicAllocateUpdateSql,
                    new
                    {
                        PostAllocationNextNumber = postAllocationNextNumber,
                        NewAllocatedCount = newAllocatedCount,
                        UpdatedAtUtc = updatedAtUtc,
                        SeriesId = selected.SeriesId,
                        ExpectedResetPolicy = selected.ResetPolicy,
                        ExpectedSeriesNextNumber = selected.NextNumber,
                        ExpectedAllocatedCount = selected.AllocatedCount
                    },
                    ct).ConfigureAwait(false);

                if (affected != 1)
                {
                    throw new InvalidOperationException(
                        "Atomic document series allocation failed exact single-row guard verification.");
                }

                return new AllocatedDocumentNumberRecord(
                    selected.SeriesId,
                    allocatedSequence,
                    formattedNumber);
            },
            cancellationToken);
    }

    public Task<bool> RetireAsync(
        IUnitOfWork unitOfWork,
        long seriesId,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "DocumentSeries.Retire",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    RetireSql,
                    new
                    {
                        SeriesId = seriesId,
                        UpdatedAtUtc = updatedAtUtc
                    },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<bool> DeleteIfUnusedAsync(
        IUnitOfWork unitOfWork,
        long seriesId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "DocumentSeries.DeleteIfUnused",
            requireActiveTransaction: true,
            async (ctx, ct) =>
            {
                DocumentSeriesRecord? current = await DapperRepositoryHelper.QuerySingleOrDefaultAsync<DocumentSeriesRecord>(
                    ctx.Connection,
                    ctx.Transaction,
                    SelectByIdSql,
                    new { SeriesId = seriesId },
                    ct).ConfigureAwait(false);

                if (current is null)
                {
                    return false;
                }

                await EnsureSeriesCanDeleteOrChangePolicyAsync(
                    ctx,
                    current,
                    operationDescription: "physically delete",
                    ct).ConfigureAwait(false);

                int affected = await DapperRepositoryHelper.ExecuteNonQueryAsync(
                    ctx.Connection,
                    ctx.Transaction,
                    DeleteIfUnusedSql,
                    new { SeriesId = seriesId },
                    ct).ConfigureAwait(false);

                return affected > 0;
            },
            cancellationToken);
    }

    public Task<DocumentSeriesRecord?> GetByIdAsync(
        string companyId,
        long seriesId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "DocumentSeries.GetById",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<DocumentSeriesRecord>(
                conn,
                transaction: null,
                SelectByIdSql,
                new { SeriesId = seriesId },
                ct),
            cancellationToken);
    }

    public Task<DocumentSeriesRecord?> GetByIdAsync(
        IUnitOfWork unitOfWork,
        long seriesId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "DocumentSeries.GetById",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<DocumentSeriesRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectByIdSql,
                new { SeriesId = seriesId },
                ct),
            cancellationToken);
    }

    public Task<DocumentSeriesRecord?> GetDefaultAsync(
        string companyId,
        long financialYearId,
        DocumentSeriesType documentType,
        CancellationToken cancellationToken = default)
    {
        _ = SqlEnumCodec.ToSql(documentType);

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "DocumentSeries.GetDefault",
            (conn, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<DocumentSeriesRecord>(
                conn,
                transaction: null,
                SelectDefaultSql,
                new
                {
                    FinancialYearId = financialYearId,
                    DocumentType = documentType
                },
                ct),
            cancellationToken);
    }

    public Task<DocumentSeriesRecord?> GetDefaultAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        DocumentSeriesType documentType,
        CancellationToken cancellationToken = default)
    {
        _ = SqlEnumCodec.ToSql(documentType);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "DocumentSeries.GetDefault",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QuerySingleOrDefaultAsync<DocumentSeriesRecord>(
                ctx.Connection,
                ctx.Transaction,
                SelectDefaultSql,
                new
                {
                    FinancialYearId = financialYearId,
                    DocumentType = documentType
                },
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<DocumentSeriesRecord>> ListByFinancialYearAsync(
        string companyId,
        long financialYearId,
        DocumentSeriesType? documentType = null,
        bool includeRetired = false,
        CancellationToken cancellationToken = default)
    {
        if (documentType.HasValue)
        {
            _ = SqlEnumCodec.ToSql(documentType.Value);
        }

        string sql = SelectListByFySql(documentType, includeRetired);
        object parameters = documentType.HasValue
            ? new { FinancialYearId = financialYearId, DocumentType = documentType.Value }
            : new { FinancialYearId = financialYearId };

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "DocumentSeries.ListByFinancialYear",
            (conn, ct) => DapperRepositoryHelper.QueryListAsync<DocumentSeriesRecord>(
                conn,
                transaction: null,
                sql,
                parameters,
                ct),
            cancellationToken);
    }

    public Task<IReadOnlyList<DocumentSeriesRecord>> ListByFinancialYearAsync(
        IUnitOfWork unitOfWork,
        long financialYearId,
        DocumentSeriesType? documentType = null,
        bool includeRetired = false,
        CancellationToken cancellationToken = default)
    {
        if (documentType.HasValue)
        {
            _ = SqlEnumCodec.ToSql(documentType.Value);
        }

        string sql = SelectListByFySql(documentType, includeRetired);
        object parameters = documentType.HasValue
            ? new { FinancialYearId = financialYearId, DocumentType = documentType.Value }
            : new { FinancialYearId = financialYearId };

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "DocumentSeries.ListByFinancialYear",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.QueryListAsync<DocumentSeriesRecord>(
                ctx.Connection,
                ctx.Transaction,
                sql,
                parameters,
                ct),
            cancellationToken);
    }

    public Task<long> GetNextContinuousSequenceAsync(
        string companyId,
        DocumentSeriesType documentType,
        CancellationToken cancellationToken = default)
    {
        _ = SqlEnumCodec.ToSql(documentType);

        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "DocumentSeries.GetNextContinuousSequence",
            (conn, ct) => DapperRepositoryHelper.ExecuteScalarAsync<long>(
                conn,
                transaction: null,
                SelectNeverContinuousCandidateSql,
                new { DocumentType = documentType },
                ct),
            cancellationToken);
    }

    public Task<long> GetNextContinuousSequenceAsync(
        IUnitOfWork unitOfWork,
        DocumentSeriesType documentType,
        CancellationToken cancellationToken = default)
    {
        _ = SqlEnumCodec.ToSql(documentType);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "DocumentSeries.GetNextContinuousSequence",
            requireActiveTransaction: false,
            (ctx, ct) => DapperRepositoryHelper.ExecuteScalarAsync<long>(
                ctx.Connection,
                ctx.Transaction,
                SelectNeverContinuousCandidateSql,
                new { DocumentType = documentType },
                ct),
            cancellationToken);
    }

    public Task<DocumentSeriesUsageSummaryRecord?> GetUsageSummaryAsync(
        string companyId,
        long seriesId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteReadOnlyAsync(
            _unitOfWorkFactory,
            companyId,
            "DocumentSeries.GetUsageSummary",
            (conn, ct) => BuildUsageSummaryAsync(conn, transaction: null, seriesId, ct),
            cancellationToken);
    }

    public Task<DocumentSeriesUsageSummaryRecord?> GetUsageSummaryAsync(
        IUnitOfWork unitOfWork,
        long seriesId,
        CancellationToken cancellationToken = default)
    {
        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "DocumentSeries.GetUsageSummary",
            requireActiveTransaction: false,
            (ctx, ct) => BuildUsageSummaryAsync(ctx.Connection, ctx.Transaction, seriesId, ct),
            cancellationToken);
    }

    public Task<bool> HasIssuedDocumentCollisionAsync(
        IUnitOfWork unitOfWork,
        DocumentSeriesType documentType,
        long financialYearId,
        DocumentSeriesResetPolicy resetPolicy,
        string formattedNumber,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(formattedNumber);
        ValidateEnumValues(documentType, resetPolicy);

        return DapperRepositoryHelper.ExecuteWithUnitOfWorkAsync(
            unitOfWork,
            "DocumentSeries.HasIssuedDocumentCollision",
            requireActiveTransaction: false,
            (ctx, ct) => HasIssuedDocumentCollisionCoreAsync(
                ctx.Connection,
                ctx.Transaction,
                documentType,
                financialYearId,
                resetPolicy,
                formattedNumber,
                ct),
            cancellationToken);
    }

    private static async Task<DocumentSeriesUsageSummaryRecord?> BuildUsageSummaryAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long seriesId,
        CancellationToken ct)
    {
        DocumentSeriesRecord? current = await DapperRepositoryHelper.QuerySingleOrDefaultAsync<DocumentSeriesRecord>(
            connection,
            transaction,
            SelectByIdSql,
            new { SeriesId = seriesId },
            ct).ConfigureAwait(false);

        if (current is null)
        {
            return null;
        }

        bool hasHistoricalOrIndeterminateUsage = await HasHistoricalOrIndeterminateUsageCoreAsync(
            connection,
            transaction,
            current,
            ct).ConfigureAwait(false);

        bool hasNeverReservationAboveSiblings = false;
        if (current.ResetPolicy == DocumentSeriesResetPolicy.Never && current.NextNumber > 1L)
        {
            long siblingCandidateFloor = await DapperRepositoryHelper.ExecuteScalarAsync<long>(
                connection,
                transaction,
                SelectNeverSiblingCandidateFloorSql,
                new
                {
                    DocumentType = current.DocumentType,
                    SeriesId = current.SeriesId
                },
                ct).ConfigureAwait(false);

            hasNeverReservationAboveSiblings = current.NextNumber > siblingCandidateFloor;
        }

        long effectiveNextCandidate;
        if (current.ResetPolicy == DocumentSeriesResetPolicy.Never)
        {
            long groupCandidate = await DapperRepositoryHelper.ExecuteScalarAsync<long>(
                connection,
                transaction,
                SelectNeverContinuousCandidateSql,
                new { DocumentType = current.DocumentType },
                ct).ConfigureAwait(false);

            effectiveNextCandidate = Math.Max(current.NextNumber, groupCandidate);
        }
        else
        {
            effectiveNextCandidate = current.NextNumber;
        }

        string effectiveNextFormattedNumber = FormatDocumentNumber(
            current.Prefix,
            effectiveNextCandidate,
            current.PaddingLength);

        bool hasEffectiveCandidateCollision = await HasIssuedDocumentCollisionCoreAsync(
            connection,
            transaction,
            current.DocumentType,
            current.FinancialYearId,
            current.ResetPolicy,
            effectiveNextFormattedNumber,
            ct).ConfigureAwait(false);

        return new DocumentSeriesUsageSummaryRecord
        {
            SeriesId = current.SeriesId,
            AllocatedCount = current.AllocatedCount,
            HasHistoricalOrIndeterminateUsage = hasHistoricalOrIndeterminateUsage,
            HasNeverReservationAboveSiblings = hasNeverReservationAboveSiblings,
            EffectiveNextCandidate = effectiveNextCandidate,
            EffectiveNextFormattedNumber = effectiveNextFormattedNumber,
            HasEffectiveCandidateCollision = hasEffectiveCandidateCollision
        };
    }

    private static async Task EnsureSeriesCanDeleteOrChangePolicyAsync(
        ISqliteTransactionContext ctx,
        DocumentSeriesRecord current,
        string operationDescription,
        CancellationToken ct)
    {
        // Guard 1: Allocated count > 0 (post-0002 allocations or pre-0002 conservative historical marker).
        if (current.AllocatedCount > 0L)
        {
            throw new InvalidOperationException(
                $"Cannot {operationDescription} document series because it has recorded usage (allocated_count > 0); retire it instead.");
        }

        // Guard 2: Historical issued-document lookup (fail closed on prefix match or indeterminate empty prefix).
        bool hasHistoricalOrIndeterminateUsage = await HasHistoricalOrIndeterminateUsageAsync(
            ctx,
            current,
            ct).ConfigureAwait(false);

        if (hasHistoricalOrIndeterminateUsage)
        {
            throw new InvalidOperationException(
                $"Cannot {operationDescription} document series because matching or indeterminate historical documents exist; retire it instead.");
        }

        // Guard 3 (UQ-P93B3-03 Option 2 — binding):
        // Preserve manually advanced unused Never-series reservations strictly exceeding the sibling candidate floor.
        if (current.ResetPolicy == DocumentSeriesResetPolicy.Never && current.NextNumber > 1L)
        {
            long siblingCandidateFloor = await DapperRepositoryHelper.ExecuteScalarAsync<long>(
                ctx.Connection,
                ctx.Transaction,
                SelectNeverSiblingCandidateFloorSql,
                new
                {
                    DocumentType = current.DocumentType,
                    SeriesId = current.SeriesId
                },
                ct).ConfigureAwait(false);

            if (current.NextNumber > siblingCandidateFloor)
            {
                throw new InvalidOperationException(
                    $"Cannot {operationDescription} Never document series because its manually advanced reservation exceeds sibling Never series; retire it instead.");
            }
        }
    }

    private static Task<bool> HasIssuedDocumentCollisionAsync(
        ISqliteTransactionContext ctx,
        DocumentSeriesType documentType,
        long financialYearId,
        DocumentSeriesResetPolicy resetPolicy,
        string formattedNumber,
        CancellationToken ct) =>
        HasIssuedDocumentCollisionCoreAsync(
            ctx.Connection,
            ctx.Transaction,
            documentType,
            financialYearId,
            resetPolicy,
            formattedNumber,
            ct);

    private static async Task<bool> HasIssuedDocumentCollisionCoreAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        DocumentSeriesType documentType,
        long financialYearId,
        DocumentSeriesResetPolicy resetPolicy,
        string formattedNumber,
        CancellationToken ct)
    {
        (string tableName, string numberColumn, string? typeFilterColumn) = ResolveIssuedDocumentTarget(
            documentType,
            forCollisionCheck: true);

        bool fyScoped = resetPolicy == DocumentSeriesResetPolicy.PerFinancialYear;
        string sql = BuildCollisionSql(tableName, numberColumn, typeFilterColumn, fyScoped);

        long? exists = await DapperRepositoryHelper.ExecuteScalarAsync<long?>(
            connection,
            transaction,
            sql,
            new
            {
                FinancialYearId = financialYearId,
                DocumentType = SqlEnumCodec.ToSql(documentType),
                FormattedNumber = formattedNumber
            },
            ct).ConfigureAwait(false);

        return exists.HasValue;
    }

    private static Task<bool> HasHistoricalOrIndeterminateUsageAsync(
        ISqliteTransactionContext ctx,
        DocumentSeriesRecord series,
        CancellationToken ct) =>
        HasHistoricalOrIndeterminateUsageCoreAsync(
            ctx.Connection,
            ctx.Transaction,
            series,
            ct);

    private static async Task<bool> HasHistoricalOrIndeterminateUsageCoreAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        DocumentSeriesRecord series,
        CancellationToken ct)
    {
        (string tableName, string numberColumn, string? typeFilterColumn) = ResolveIssuedDocumentTarget(
            series.DocumentType,
            forCollisionCheck: false);

        bool fyScoped = series.ResetPolicy == DocumentSeriesResetPolicy.PerFinancialYear;
        bool hasNonEmptyPrefix = series.Prefix.Length > 0;
        string sql = BuildHistoricalUsageSql(tableName, numberColumn, typeFilterColumn, fyScoped, hasNonEmptyPrefix);

        long? exists = await DapperRepositoryHelper.ExecuteScalarAsync<long?>(
            connection,
            transaction,
            sql,
            new
            {
                FinancialYearId = series.FinancialYearId,
                DocumentType = SqlEnumCodec.ToSql(series.DocumentType),
                Prefix = series.Prefix
            },
            ct).ConfigureAwait(false);

        return exists.HasValue;
    }

    private static (string TableName, string NumberColumn, string? TypeFilterColumn) ResolveIssuedDocumentTarget(
        DocumentSeriesType documentType,
        bool forCollisionCheck)
    {
        return documentType switch
        {
            DocumentSeriesType.Sale
            or DocumentSeriesType.Purchase
            or DocumentSeriesType.SalesReturn
            or DocumentSeriesType.PurchaseReturn
            or DocumentSeriesType.Expense => ("vouchers", "voucher_number", "voucher_type"),

            DocumentSeriesType.Receipt
            or DocumentSeriesType.Payment => ("payments", "payment_number", "payment_type"),

            DocumentSeriesType.ContraTransfer => ("bank_transfers", "transfer_number", null),

            DocumentSeriesType.StockAdjustment => ("stock_adjustments", "adjustment_number", null),

            // journal_entries UNIQUE(financial_year_id, entry_number) spans ALL source_type values;
            // omitting source_type filter for both collision and fail-closed usage guarantees safety.
            DocumentSeriesType.ManualJournal => ("journal_entries", "entry_number", forCollisionCheck ? null : null),

            _ => throw new ArgumentOutOfRangeException(nameof(documentType), documentType, "Unsupported document series type.")
        };
    }

    private static string BuildCollisionSql(
        string tableName,
        string numberColumn,
        string? typeFilterColumn,
        bool fyScoped)
    {
        List<string> conditions = [$"{numberColumn} = @FormattedNumber"];
        if (typeFilterColumn is not null)
        {
            conditions.Add($"{typeFilterColumn} = @DocumentType");
        }

        if (fyScoped)
        {
            conditions.Add("financial_year_id = @FinancialYearId");
        }

        return $"SELECT 1 FROM {tableName} WHERE {string.Join(" AND ", conditions)} LIMIT 1;";
    }

    private static string BuildHistoricalUsageSql(
        string tableName,
        string numberColumn,
        string? typeFilterColumn,
        bool fyScoped,
        bool hasNonEmptyPrefix)
    {
        List<string> conditions = [];
        if (typeFilterColumn is not null)
        {
            conditions.Add($"{typeFilterColumn} = @DocumentType");
        }

        if (fyScoped)
        {
            conditions.Add("financial_year_id = @FinancialYearId");
        }

        // Exact case-sensitive ordinal prefix match via substr() avoids SQLite's case-insensitive
        // ASCII LIKE and wildcard-escaping pitfalls. When prefix is empty, any row in scope
        // makes provenance indeterminate and therefore fails closed.
        if (hasNonEmptyPrefix)
        {
            conditions.Add($"substr({numberColumn}, 1, length(@Prefix)) = @Prefix");
        }

        string whereClause = conditions.Count > 0
            ? $" WHERE {string.Join(" AND ", conditions)}"
            : string.Empty;

        return $"SELECT 1 FROM {tableName}{whereClause} LIMIT 1;";
    }

    private static string FormatDocumentNumber(string prefix, long sequenceNumber, int paddingLength)
    {
        string formattedSequence = paddingLength == 0
            ? sequenceNumber.ToString(CultureInfo.InvariantCulture)
            : sequenceNumber.ToString("D" + paddingLength.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

        return string.Concat(prefix, formattedSequence);
    }

    private static string SelectListByFySql(DocumentSeriesType? documentType, bool includeRetired)
    {
        return (documentType.HasValue, includeRetired) switch
        {
            (false, false) => SelectByFyActiveOnlySql,
            (false, true) => SelectByFyIncludingRetiredSql,
            (true, false) => SelectByFyAndTypeActiveOnlySql,
            (true, true) => SelectByFyAndTypeIncludingRetiredSql
        };
    }

    private static void ValidatePaddingLength(int paddingLength)
    {
        if (paddingLength < MinPaddingLength || paddingLength > MaxPaddingLength)
        {
            throw new ArgumentOutOfRangeException(
                nameof(paddingLength),
                paddingLength,
                $"PaddingLength must be between {MinPaddingLength} and {MaxPaddingLength}.");
        }
    }

    private static void ValidateEnumValues(DocumentSeriesType documentType, DocumentSeriesResetPolicy resetPolicy)
    {
        _ = SqlEnumCodec.ToSql(documentType);
        _ = SqlEnumCodec.ToSql(resetPolicy);
    }
}

