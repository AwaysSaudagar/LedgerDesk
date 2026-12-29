using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Execution;
using LedgerDesk.Persistence.Mapping;
using Microsoft.Data.Sqlite;

namespace LedgerDesk.Persistence.Backup;

/// <summary>
/// Immutable 7-column projection of a row in <c>registry.db</c> table <c>companies</c>,
/// also serialized as <c>registry_entry.json</c> inside <c>.abak</c> archives (<c>DB-REG-7.5.3</c>).
/// </summary>
internal sealed record RegistryCompanyEntry
{
    [JsonPropertyName("company_id")]
    public required string CompanyId { get; init; }

    [JsonPropertyName("company_name")]
    public required string CompanyName { get; init; }

    [JsonPropertyName("database_path")]
    public required string DatabasePath { get; init; }

    [JsonPropertyName("created_at")]
    public required string CreatedAt { get; init; }

    [JsonPropertyName("updated_at")]
    public required string UpdatedAt { get; init; }

    [JsonPropertyName("is_active")]
    public bool IsActive { get; init; } = true;

    [JsonPropertyName("last_opened_at")]
    public string? LastOpenedAt { get; init; }
}

/// <summary>
/// Structured operational metadata serialized inside <c>workspace_operations_log.details_json</c>
/// for deterministic crash recovery across cross-volume <c>.part</c> files, external volume identity,
/// and restore rollback/cleanup retries.
/// </summary>
internal sealed record WorkspaceOperationDetails
{
    [JsonPropertyName("isSameVolume")]
    public bool? IsSameVolume { get; init; }

    [JsonPropertyName("destinationTempPartPath")]
    public string? DestinationTempPartPath { get; init; }

    [JsonPropertyName("destinationVolumeGuid")]
    public string? DestinationVolumeGuid { get; init; }

    [JsonPropertyName("destinationVolumeSerial")]
    public uint? DestinationVolumeSerial { get; init; }

    [JsonPropertyName("hadLiveDatabase")]
    public bool? HadLiveDatabase { get; init; }

    [JsonPropertyName("recoveryAttempts")]
    public int RecoveryAttempts { get; init; }

    [JsonPropertyName("diagnosticCode")]
    public string? DiagnosticCode { get; init; }

    [JsonPropertyName("quarantinePath")]
    public string? QuarantinePath { get; init; }

    [JsonPropertyName("checkpointWarning")]
    public string? CheckpointWarning { get; init; }
}

internal enum JsonPropertyState
{
    Absent = 0,
    ExplicitNull = 1,
    HasValue = 2
}

internal enum OperationDetailsParseFailureKind
{
    None = 0,
    MissingOrWhitespace = 1,
    JsonNull = 2,
    NotJsonObject = 3,
    MalformedJson = 4,
    DuplicateProperty = 5,
    InvalidPropertyNameCasing = 6,
    InvalidPropertyType = 7,
    InvalidFieldValue = 8
}

internal sealed record ParsedOperationDetails(
    WorkspaceOperationDetails Details,
    JsonPropertyState IsSameVolumeState,
    JsonPropertyState DestinationTempPartPathState,
    JsonPropertyState DestinationVolumeGuidState,
    JsonPropertyState DestinationVolumeSerialState,
    JsonPropertyState HadLiveDatabaseState,
    JsonPropertyState RecoveryAttemptsState);

internal sealed record OperationDetailsParseResult(
    bool IsValid,
    ParsedOperationDetails? Parsed,
    OperationDetailsParseFailureKind FailureKind,
    string? DiagnosticCode)
{
    public static OperationDetailsParseResult Success(ParsedOperationDetails parsed) =>
        new(true, parsed, OperationDetailsParseFailureKind.None, null);

    public static OperationDetailsParseResult Failure(
        OperationDetailsParseFailureKind failureKind,
        string diagnosticCode) =>
        new(false, null, failureKind, diagnosticCode);
}

/// <summary>
/// Narrow internal <c>Microsoft.Data.Sqlite</c> journal helper managing <c>workspace_operations_log</c>
/// and narrowly scoped <c>companies</c> read/upsert operations inside <c>registry.db</c>
/// (<c>DB-REG-7.5.3</c>, <c>DEC-P94-01</c>, <c>DEC-P94-05</c>).
/// </summary>
internal static class WorkspaceOperationsJournal
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = false,
        WriteIndented = false
    };

    private static readonly JsonDocumentOptions StrictJsonDocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow
    };

    private static readonly HashSet<string> KnownPropertiesOrdinal = new(StringComparer.Ordinal)
    {
        "isSameVolume",
        "destinationTempPartPath",
        "destinationVolumeGuid",
        "destinationVolumeSerial",
        "hadLiveDatabase",
        "recoveryAttempts",
        "diagnosticCode",
        "quarantinePath",
        "checkpointWarning"
    };

    private static readonly HashSet<string> KnownPropertiesIgnoreCase = new(
        KnownPropertiesOrdinal,
        StringComparer.OrdinalIgnoreCase);

    public static string SerializeDetails(WorkspaceOperationDetails details)
    {
        Guard.NotNull(details);
        return JsonSerializer.Serialize(details, JsonOptions);
    }

    /// <summary>
    /// Strictly parses <c>workspace_operations_log.details_json</c> in a single <see cref="JsonDocument"/> pass,
    /// explicitly distinguishing property absence, explicit JSON <c>null</c>, valid typed values, and invalid token
    /// types without ever fabricating default values on missing, blank, null, or malformed input.
    /// Rejects exact and case-variant duplicate property names and miscased known property names while preserving
    /// forward compatibility with genuinely unknown future additive properties.
    /// </summary>
    public static OperationDetailsParseResult TryParseDetails(string? detailsJson)
    {
        if (string.IsNullOrWhiteSpace(detailsJson))
        {
            return OperationDetailsParseResult.Failure(
                OperationDetailsParseFailureKind.MissingOrWhitespace,
                "RECOVERY_DETAILS_MISSING_OR_BLANK");
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(detailsJson, StrictJsonDocumentOptions);
        }
        catch (JsonException)
        {
            return OperationDetailsParseResult.Failure(
                OperationDetailsParseFailureKind.MalformedJson,
                "RECOVERY_DETAILS_MALFORMED_JSON");
        }

        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Null)
            {
                return OperationDetailsParseResult.Failure(
                    OperationDetailsParseFailureKind.JsonNull,
                    "RECOVERY_DETAILS_JSON_NULL");
            }

            if (root.ValueKind != JsonValueKind.Object)
            {
                return OperationDetailsParseResult.Failure(
                    OperationDetailsParseFailureKind.NotJsonObject,
                    "RECOVERY_DETAILS_NOT_JSON_OBJECT");
            }

            HashSet<string> seenNamesIgnoreCase = new(StringComparer.OrdinalIgnoreCase);

            bool? isSameVolume = null;
            JsonPropertyState isSameVolumeState = JsonPropertyState.Absent;

            string? destinationTempPartPath = null;
            JsonPropertyState destinationTempPartPathState = JsonPropertyState.Absent;

            string? destinationVolumeGuid = null;
            JsonPropertyState destinationVolumeGuidState = JsonPropertyState.Absent;

            uint? destinationVolumeSerial = null;
            JsonPropertyState destinationVolumeSerialState = JsonPropertyState.Absent;

            bool? hadLiveDatabase = null;
            JsonPropertyState hadLiveDatabaseState = JsonPropertyState.Absent;

            int recoveryAttempts = 0;
            JsonPropertyState recoveryAttemptsState = JsonPropertyState.Absent;

            string? diagnosticCode = null;
            string? quarantinePath = null;
            string? checkpointWarning = null;

            foreach (JsonProperty prop in root.EnumerateObject())
            {
                if (!seenNamesIgnoreCase.Add(prop.Name))
                {
                    return OperationDetailsParseResult.Failure(
                        OperationDetailsParseFailureKind.DuplicateProperty,
                        "RECOVERY_DETAILS_DUPLICATE_PROPERTY");
                }

                if (!KnownPropertiesOrdinal.Contains(prop.Name))
                {
                    if (KnownPropertiesIgnoreCase.Contains(prop.Name))
                    {
                        return OperationDetailsParseResult.Failure(
                            OperationDetailsParseFailureKind.InvalidPropertyNameCasing,
                            "RECOVERY_DETAILS_INVALID_PROPERTY_CASING");
                    }

                    // Permit genuinely unknown future additive properties with no case-variant collision.
                    continue;
                }

                JsonElement value = prop.Value;
                switch (prop.Name)
                {
                    case "isSameVolume":
                        if (value.ValueKind == JsonValueKind.Null)
                        {
                            isSameVolumeState = JsonPropertyState.ExplicitNull;
                        }
                        else if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        {
                            isSameVolume = value.GetBoolean();
                            isSameVolumeState = JsonPropertyState.HasValue;
                        }
                        else
                        {
                            return OperationDetailsParseResult.Failure(
                                OperationDetailsParseFailureKind.InvalidPropertyType,
                                "RECOVERY_DETAILS_INVALID_PROPERTY_TYPE");
                        }

                        break;

                    case "destinationTempPartPath":
                        if (value.ValueKind == JsonValueKind.Null)
                        {
                            destinationTempPartPathState = JsonPropertyState.ExplicitNull;
                        }
                        else if (value.ValueKind == JsonValueKind.String)
                        {
                            string? text = value.GetString();
                            if (string.IsNullOrWhiteSpace(text))
                            {
                                return OperationDetailsParseResult.Failure(
                                    OperationDetailsParseFailureKind.InvalidFieldValue,
                                    "RECOVERY_DETAILS_INVALID_TEMP_PART_PATH");
                            }

                            destinationTempPartPath = text;
                            destinationTempPartPathState = JsonPropertyState.HasValue;
                        }
                        else
                        {
                            return OperationDetailsParseResult.Failure(
                                OperationDetailsParseFailureKind.InvalidPropertyType,
                                "RECOVERY_DETAILS_INVALID_PROPERTY_TYPE");
                        }

                        break;

                    case "destinationVolumeGuid":
                        if (value.ValueKind == JsonValueKind.Null)
                        {
                            destinationVolumeGuidState = JsonPropertyState.ExplicitNull;
                        }
                        else if (value.ValueKind == JsonValueKind.String)
                        {
                            string? text = value.GetString();
                            if (string.IsNullOrWhiteSpace(text))
                            {
                                return OperationDetailsParseResult.Failure(
                                    OperationDetailsParseFailureKind.InvalidFieldValue,
                                    "RECOVERY_DETAILS_INVALID_VOLUME_GUID");
                            }

                            destinationVolumeGuid = text;
                            destinationVolumeGuidState = JsonPropertyState.HasValue;
                        }
                        else
                        {
                            return OperationDetailsParseResult.Failure(
                                OperationDetailsParseFailureKind.InvalidPropertyType,
                                "RECOVERY_DETAILS_INVALID_PROPERTY_TYPE");
                        }

                        break;

                    case "destinationVolumeSerial":
                        if (value.ValueKind == JsonValueKind.Null)
                        {
                            destinationVolumeSerialState = JsonPropertyState.ExplicitNull;
                        }
                        else if (value.ValueKind == JsonValueKind.Number
                            && value.TryGetUInt32(out uint serial))
                        {
                            destinationVolumeSerial = serial;
                            destinationVolumeSerialState = JsonPropertyState.HasValue;
                        }
                        else
                        {
                            return OperationDetailsParseResult.Failure(
                                OperationDetailsParseFailureKind.InvalidPropertyType,
                                "RECOVERY_DETAILS_INVALID_PROPERTY_TYPE");
                        }

                        break;

                    case "hadLiveDatabase":
                        if (value.ValueKind == JsonValueKind.Null)
                        {
                            hadLiveDatabaseState = JsonPropertyState.ExplicitNull;
                        }
                        else if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        {
                            hadLiveDatabase = value.GetBoolean();
                            hadLiveDatabaseState = JsonPropertyState.HasValue;
                        }
                        else
                        {
                            return OperationDetailsParseResult.Failure(
                                OperationDetailsParseFailureKind.InvalidPropertyType,
                                "RECOVERY_DETAILS_INVALID_PROPERTY_TYPE");
                        }

                        break;

                    case "recoveryAttempts":
                        if (value.ValueKind == JsonValueKind.Null)
                        {
                            recoveryAttemptsState = JsonPropertyState.ExplicitNull;
                        }
                        else if (value.ValueKind == JsonValueKind.Number
                            && value.TryGetInt32(out int attempts))
                        {
                            if (attempts < 0)
                            {
                                return OperationDetailsParseResult.Failure(
                                    OperationDetailsParseFailureKind.InvalidFieldValue,
                                    "RECOVERY_DETAILS_INVALID_RECOVERY_ATTEMPTS");
                            }

                            recoveryAttempts = attempts;
                            recoveryAttemptsState = JsonPropertyState.HasValue;
                        }
                        else
                        {
                            return OperationDetailsParseResult.Failure(
                                OperationDetailsParseFailureKind.InvalidPropertyType,
                                "RECOVERY_DETAILS_INVALID_PROPERTY_TYPE");
                        }

                        break;

                    case "diagnosticCode":
                        if (value.ValueKind == JsonValueKind.Null)
                        {
                            diagnosticCode = null;
                        }
                        else if (value.ValueKind == JsonValueKind.String)
                        {
                            diagnosticCode = value.GetString();
                        }
                        else
                        {
                            return OperationDetailsParseResult.Failure(
                                OperationDetailsParseFailureKind.InvalidPropertyType,
                                "RECOVERY_DETAILS_INVALID_PROPERTY_TYPE");
                        }

                        break;

                    case "quarantinePath":
                        if (value.ValueKind == JsonValueKind.Null)
                        {
                            quarantinePath = null;
                        }
                        else if (value.ValueKind == JsonValueKind.String)
                        {
                            quarantinePath = value.GetString();
                        }
                        else
                        {
                            return OperationDetailsParseResult.Failure(
                                OperationDetailsParseFailureKind.InvalidPropertyType,
                                "RECOVERY_DETAILS_INVALID_PROPERTY_TYPE");
                        }

                        break;

                    case "checkpointWarning":
                        if (value.ValueKind == JsonValueKind.Null)
                        {
                            checkpointWarning = null;
                        }
                        else if (value.ValueKind == JsonValueKind.String)
                        {
                            checkpointWarning = value.GetString();
                        }
                        else
                        {
                            return OperationDetailsParseResult.Failure(
                                OperationDetailsParseFailureKind.InvalidPropertyType,
                                "RECOVERY_DETAILS_INVALID_PROPERTY_TYPE");
                        }

                        break;
                }
            }

            WorkspaceOperationDetails details = new()
            {
                IsSameVolume = isSameVolume,
                DestinationTempPartPath = destinationTempPartPath,
                DestinationVolumeGuid = destinationVolumeGuid,
                DestinationVolumeSerial = destinationVolumeSerial,
                HadLiveDatabase = hadLiveDatabase,
                RecoveryAttempts = recoveryAttempts,
                DiagnosticCode = diagnosticCode,
                QuarantinePath = quarantinePath,
                CheckpointWarning = checkpointWarning
            };

            return OperationDetailsParseResult.Success(new ParsedOperationDetails(
                details,
                isSameVolumeState,
                destinationTempPartPathState,
                destinationVolumeGuidState,
                destinationVolumeSerialState,
                hadLiveDatabaseState,
                recoveryAttemptsState));
        }
    }

    public static string FormatUtcTimestamp(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    public static DateTimeOffset ParseUtcTimestamp(string value)
    {
        string raw = Guard.NotNullOrWhiteSpace(value).Trim();
        if (!HasExplicitTimezoneOffset(raw)
            || !DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset parsed))
        {
            throw new FormatException($"Invalid ISO-8601 UTC timestamp '{raw}' in registry database.");
        }

        return parsed.ToUniversalTime();
    }

    public static async Task<RegistryCompanyEntry?> ReadCompanyAsync(
        SqliteConnection connection,
        string companyId,
        CancellationToken cancellationToken)
    {
        try
        {
            await using SqliteCommand cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT
                    company_id,
                    company_name,
                    database_path,
                    created_at,
                    updated_at,
                    is_active,
                    last_opened_at
                FROM companies
                WHERE company_id = @CompanyId;
                """;
            cmd.Parameters.AddWithValue("@CompanyId", companyId);

            await using SqliteDataReader reader = await cmd
                .ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);

            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            return new RegistryCompanyEntry
            {
                CompanyId = reader.GetString(0),
                CompanyName = reader.GetString(1),
                DatabasePath = reader.GetString(2),
                CreatedAt = reader.GetString(3),
                UpdatedAt = reader.GetString(4),
                IsActive = reader.GetInt64(5) != 0L,
                LastOpenedAt = reader.IsDBNull(6) ? null : reader.GetString(6)
            };
        }
        catch (SqliteException ex)
        {
            throw SqliteExceptionTranslator.Translate(ex, DatabaseKind.Registry, "ReadCompany");
        }
    }

    public static async Task<long> InsertStagedOperationAsync(
        SqliteConnection connection,
        WorkspaceOperationRecord operation,
        CancellationToken cancellationToken)
    {
        Guard.NotNull(operation);

        try
        {
            await using SqliteTransaction tx = await BeginImmediateAsync(connection, cancellationToken)
                .ConfigureAwait(false);
            try
            {
                await using SqliteCommand cmd = connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO workspace_operations_log (
                        operation_uuid,
                        company_id,
                        target_company_id,
                        operation_type,
                        state,
                        archive_sha256,
                        staging_rel_path,
                        pre_restore_rel_path,
                        destination_archive_path,
                        details_json,
                        started_at,
                        updated_at
                    )
                    VALUES (
                        @OperationUuid,
                        @CompanyId,
                        @TargetCompanyId,
                        @OperationType,
                        @State,
                        @ArchiveSha256,
                        @StagingRelPath,
                        @PreRestoreRelPath,
                        @DestinationArchivePath,
                        @DetailsJson,
                        @StartedAt,
                        @UpdatedAt
                    );
                    SELECT last_insert_rowid();
                    """;

                cmd.Parameters.AddWithValue("@OperationUuid", operation.OperationUuid);
                cmd.Parameters.AddWithValue("@CompanyId", (object?)operation.CompanyId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@TargetCompanyId", operation.TargetCompanyId);
                cmd.Parameters.AddWithValue("@OperationType", SqlEnumCodec.ToSql(operation.OperationType));
                cmd.Parameters.AddWithValue("@State", SqlEnumCodec.ToSql(operation.State));
                cmd.Parameters.AddWithValue("@ArchiveSha256", (object?)operation.ArchiveSha256 ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@StagingRelPath", operation.StagingRelPath);
                cmd.Parameters.AddWithValue("@PreRestoreRelPath", (object?)operation.PreRestoreRelPath ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@DestinationArchivePath", (object?)operation.DestinationArchivePath ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@DetailsJson", operation.DetailsJson);
                cmd.Parameters.AddWithValue("@StartedAt", FormatUtcTimestamp(operation.StartedAtUtc));
                cmd.Parameters.AddWithValue("@UpdatedAt", FormatUtcTimestamp(operation.UpdatedAtUtc));

                object? scalar = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                long operationId = Convert.ToInt64(scalar, CultureInfo.InvariantCulture);

                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                return operationId;
            }
            catch
            {
                await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        catch (SqliteException ex)
        {
            throw SqliteExceptionTranslator.Translate(ex, DatabaseKind.Registry, "InsertStagedOperation");
        }
    }

    public static async Task TransitionOperationAsync(
        SqliteConnection connection,
        string operationUuid,
        WorkspaceOperationState targetState,
        string detailsJson,
        DateTimeOffset updatedAtUtc,
        string? archiveSha256 = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await using SqliteTransaction tx = await BeginImmediateAsync(connection, cancellationToken)
                .ConfigureAwait(false);
            try
            {
                await using SqliteCommand cmd = connection.CreateCommand();
                cmd.Transaction = tx;

                if (archiveSha256 is not null)
                {
                    cmd.CommandText = """
                        UPDATE workspace_operations_log
                        SET
                            state = @State,
                            archive_sha256 = COALESCE(archive_sha256, @ArchiveSha256),
                            details_json = @DetailsJson,
                            updated_at = @UpdatedAt
                        WHERE operation_uuid = @OperationUuid;
                        """;
                    cmd.Parameters.AddWithValue("@ArchiveSha256", archiveSha256);
                }
                else
                {
                    cmd.CommandText = """
                        UPDATE workspace_operations_log
                        SET
                            state = @State,
                            details_json = @DetailsJson,
                            updated_at = @UpdatedAt
                        WHERE operation_uuid = @OperationUuid;
                        """;
                }

                cmd.Parameters.AddWithValue("@OperationUuid", operationUuid);
                cmd.Parameters.AddWithValue("@State", SqlEnumCodec.ToSql(targetState));
                cmd.Parameters.AddWithValue("@DetailsJson", detailsJson);
                cmd.Parameters.AddWithValue("@UpdatedAt", FormatUtcTimestamp(updatedAtUtc));

                int affected = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                if (affected != 1)
                {
                    throw new InvalidOperationException(
                        $"Expected to transition exactly 1 workspace_operations_log row for '{operationUuid}', but updated {affected}.");
                }

                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        catch (SqliteException ex)
        {
            throw SqliteExceptionTranslator.Translate(ex, DatabaseKind.Registry, $"TransitionOperation.{targetState}");
        }
    }

    /// <summary>
    /// Atomically escalates a recoverable Restore operation to <see cref="WorkspaceOperationState.ManualRecoveryRequired"/>
    /// inside one <c>BEGIN IMMEDIATE</c> transaction while preserving <c>details_json</c> bit-for-bit verbatim
    /// (<c>PO-SC-01</c> Option A, <c>PO-SC-02</c> Option A).
    /// Performs two trigger-compliant steps (<c>LiveBackedUp/TargetReplaced -&gt; RollbackInProgress -&gt; ManualRecoveryRequired</c>)
    /// atomically when required by Registry v1's <c>trg_workspace_ops_transition_guard</c>, and a direct single step
    /// for <see cref="WorkspaceOperationState.RollbackInProgress"/> and <see cref="WorkspaceOperationState.RegistryCommitted"/>.
    /// </summary>
    public static async Task EscalateToManualRecoveryPreservingDetailsAsync(
        SqliteConnection connection,
        string operationUuid,
        WorkspaceOperationState currentState,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        if (currentState is not (WorkspaceOperationState.LiveBackedUp
            or WorkspaceOperationState.TargetReplaced
            or WorkspaceOperationState.RollbackInProgress
            or WorkspaceOperationState.RegistryCommitted))
        {
            throw new InvalidOperationException(
                $"State '{currentState}' cannot safely transition to ManualRecoveryRequired under Registry v1.");
        }

        string updatedAtSql = FormatUtcTimestamp(updatedAtUtc);

        try
        {
            await using SqliteTransaction tx = await BeginImmediateAsync(connection, cancellationToken)
                .ConfigureAwait(false);
            try
            {
                if (currentState is WorkspaceOperationState.LiveBackedUp or WorkspaceOperationState.TargetReplaced)
                {
                    await ExecuteStateTransitionPreservingDetailsAsync(
                            connection,
                            tx,
                            operationUuid,
                            expectedCurrentState: currentState,
                            targetState: WorkspaceOperationState.RollbackInProgress,
                            updatedAtSql,
                            cancellationToken)
                        .ConfigureAwait(false);

                    await ExecuteStateTransitionPreservingDetailsAsync(
                            connection,
                            tx,
                            operationUuid,
                            expectedCurrentState: WorkspaceOperationState.RollbackInProgress,
                            targetState: WorkspaceOperationState.ManualRecoveryRequired,
                            updatedAtSql,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    await ExecuteStateTransitionPreservingDetailsAsync(
                            connection,
                            tx,
                            operationUuid,
                            expectedCurrentState: currentState,
                            targetState: WorkspaceOperationState.ManualRecoveryRequired,
                            updatedAtSql,
                            cancellationToken)
                        .ConfigureAwait(false);
                }

                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        catch (SqliteException ex)
        {
            throw SqliteExceptionTranslator.Translate(ex, DatabaseKind.Registry, "EscalateToManualRecovery");
        }
    }

    private static async Task ExecuteStateTransitionPreservingDetailsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string operationUuid,
        WorkspaceOperationState expectedCurrentState,
        WorkspaceOperationState targetState,
        string updatedAtSql,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            UPDATE workspace_operations_log
            SET
                state = @TargetState,
                updated_at = @UpdatedAt
            WHERE operation_uuid = @OperationUuid
              AND state = @ExpectedState;
            """;
        cmd.Parameters.AddWithValue("@OperationUuid", operationUuid);
        cmd.Parameters.AddWithValue("@ExpectedState", SqlEnumCodec.ToSql(expectedCurrentState));
        cmd.Parameters.AddWithValue("@TargetState", SqlEnumCodec.ToSql(targetState));
        cmd.Parameters.AddWithValue("@UpdatedAt", updatedAtSql);

        int affected = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (affected != 1)
        {
            throw new InvalidOperationException(
                $"Expected to transition exactly 1 workspace_operations_log row for '{operationUuid}' from '{expectedCurrentState}' to '{targetState}', but updated {affected}.");
        }
    }

    /// <summary>
    /// Executes the single atomic <c>BEGIN IMMEDIATE</c> commit point for Restore:
    /// (1) upserts the <c>companies</c> row preserving immutable identity columns
    /// (<c>company_id</c>, <c>database_path</c>, <c>created_at</c>), and
    /// (2) binds <c>workspace_operations_log.company_id = target_company_id</c> and transitions
    /// <c>state = 'RegistryCommitted'</c> (<c>BKP-SPEC-7.5.3 §4.2</c>).
    /// </summary>
    public static async Task CommitRestoreRegistryAsync(
        SqliteConnection connection,
        RegistryCompanyEntry company,
        string operationUuid,
        string detailsJson,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken)
    {
        Guard.NotNull(company);
        string updatedAtSql = FormatUtcTimestamp(updatedAtUtc);

        try
        {
            await using SqliteTransaction tx = await BeginImmediateAsync(connection, cancellationToken)
                .ConfigureAwait(false);
            try
            {
                await using (SqliteCommand upsertCmd = connection.CreateCommand())
                {
                    upsertCmd.Transaction = tx;
                    upsertCmd.CommandText = """
                        INSERT INTO companies (
                            company_id,
                            company_name,
                            database_path,
                            created_at,
                            updated_at,
                            is_active,
                            last_opened_at
                        )
                        VALUES (
                            @CompanyId,
                            @CompanyName,
                            @DatabasePath,
                            @CreatedAt,
                            @UpdatedAt,
                            @IsActive,
                            @LastOpenedAt
                        )
                        ON CONFLICT(company_id) DO UPDATE SET
                            company_name   = excluded.company_name,
                            updated_at     = excluded.updated_at,
                            is_active      = excluded.is_active,
                            last_opened_at = excluded.last_opened_at;
                        """;

                    upsertCmd.Parameters.AddWithValue("@CompanyId", company.CompanyId);
                    upsertCmd.Parameters.AddWithValue("@CompanyName", company.CompanyName);
                    upsertCmd.Parameters.AddWithValue("@DatabasePath", company.DatabasePath);
                    upsertCmd.Parameters.AddWithValue("@CreatedAt", company.CreatedAt);
                    upsertCmd.Parameters.AddWithValue("@UpdatedAt", updatedAtSql);
                    upsertCmd.Parameters.AddWithValue("@IsActive", company.IsActive ? 1L : 0L);
                    upsertCmd.Parameters.AddWithValue("@LastOpenedAt", (object?)company.LastOpenedAt ?? DBNull.Value);

                    await upsertCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await using (SqliteCommand commitOpCmd = connection.CreateCommand())
                {
                    commitOpCmd.Transaction = tx;
                    commitOpCmd.CommandText = """
                        UPDATE workspace_operations_log
                        SET
                            company_id   = target_company_id,
                            state        = 'RegistryCommitted',
                            details_json = @DetailsJson,
                            updated_at   = @UpdatedAt
                        WHERE operation_uuid = @OperationUuid;
                        """;
                    commitOpCmd.Parameters.AddWithValue("@OperationUuid", operationUuid);
                    commitOpCmd.Parameters.AddWithValue("@DetailsJson", detailsJson);
                    commitOpCmd.Parameters.AddWithValue("@UpdatedAt", updatedAtSql);

                    int affected = await commitOpCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    if (affected != 1)
                    {
                        throw new InvalidOperationException(
                            $"Expected to commit exactly 1 workspace_operations_log row for '{operationUuid}', but updated {affected}.");
                    }
                }

                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        catch (SqliteException ex)
        {
            throw SqliteExceptionTranslator.Translate(ex, DatabaseKind.Registry, "CommitRestoreRegistry");
        }
    }

    public static async Task<IReadOnlyList<WorkspaceOperationRecord>> ListNonTerminalOperationsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        try
        {
            await using SqliteCommand cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT
                    operation_id,
                    operation_uuid,
                    company_id,
                    target_company_id,
                    operation_type,
                    state,
                    archive_sha256,
                    staging_rel_path,
                    pre_restore_rel_path,
                    destination_archive_path,
                    details_json,
                    started_at,
                    updated_at
                FROM workspace_operations_log
                WHERE state NOT IN ('Completed', 'RolledBack', 'Failed', 'ManualRecoveryRequired')
                ORDER BY operation_id ASC;
                """;

            return await ReadOperationListAsync(cmd, cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException ex)
        {
            throw SqliteExceptionTranslator.Translate(ex, DatabaseKind.Registry, "ListNonTerminalOperations");
        }
    }

    public static async Task<WorkspaceOperationRecord?> GetOperationByUuidAsync(
        SqliteConnection connection,
        string operationUuid,
        CancellationToken cancellationToken)
    {
        try
        {
            await using SqliteCommand cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT
                    operation_id,
                    operation_uuid,
                    company_id,
                    target_company_id,
                    operation_type,
                    state,
                    archive_sha256,
                    staging_rel_path,
                    pre_restore_rel_path,
                    destination_archive_path,
                    details_json,
                    started_at,
                    updated_at
                FROM workspace_operations_log
                WHERE operation_uuid = @OperationUuid;
                """;
            cmd.Parameters.AddWithValue("@OperationUuid", operationUuid);

            IReadOnlyList<WorkspaceOperationRecord> list = await ReadOperationListAsync(cmd, cancellationToken)
                .ConfigureAwait(false);
            return list.Count == 0 ? null : list[0];
        }
        catch (SqliteException ex)
        {
            throw SqliteExceptionTranslator.Translate(ex, DatabaseKind.Registry, "GetOperationByUuid");
        }
    }

    public static async Task<IReadOnlyList<string>> ListManualRecoveryRequiredCompanyIdsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        try
        {
            await using SqliteCommand cmd = connection.CreateCommand();
            // A company requires manual recovery if its latest operation_id is in ManualRecoveryRequired.
            cmd.CommandText = """
                SELECT w.target_company_id
                FROM workspace_operations_log w
                WHERE w.operation_id = (
                    SELECT MAX(w2.operation_id)
                    FROM workspace_operations_log w2
                    WHERE w2.target_company_id = w.target_company_id
                )
                  AND w.state = 'ManualRecoveryRequired'
                ORDER BY w.target_company_id ASC;
                """;

            List<string> ids = [];
            await using SqliteDataReader reader = await cmd
                .ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                ids.Add(reader.GetString(0));
            }

            return ids.AsReadOnly();
        }
        catch (SqliteException ex)
        {
            throw SqliteExceptionTranslator.Translate(ex, DatabaseKind.Registry, "ListManualRecoveryCompanyIds");
        }
    }

    private static async Task<IReadOnlyList<WorkspaceOperationRecord>> ReadOperationListAsync(
        SqliteCommand cmd,
        CancellationToken cancellationToken)
    {
        List<WorkspaceOperationRecord> rows = [];
        await using SqliteDataReader reader = await cmd
            .ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new WorkspaceOperationRecord
            {
                OperationId = reader.GetInt64(0),
                OperationUuid = reader.GetString(1),
                CompanyId = reader.IsDBNull(2) ? null : reader.GetString(2),
                TargetCompanyId = reader.GetString(3),
                OperationType = SqlEnumCodec.FromSql<WorkspaceOperationType>(reader.GetString(4)),
                State = SqlEnumCodec.FromSql<WorkspaceOperationState>(reader.GetString(5)),
                ArchiveSha256 = reader.IsDBNull(6) ? null : reader.GetString(6),
                StagingRelPath = reader.GetString(7),
                PreRestoreRelPath = reader.IsDBNull(8) ? null : reader.GetString(8),
                DestinationArchivePath = reader.IsDBNull(9) ? null : reader.GetString(9),
                DetailsJson = reader.GetString(10),
                StartedAtUtc = ParseUtcTimestamp(reader.GetString(11)),
                UpdatedAtUtc = ParseUtcTimestamp(reader.GetString(12))
            });
        }

        return rows.AsReadOnly();
    }

    private static Task<SqliteTransaction> BeginImmediateAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SqliteTransaction tx = connection.BeginTransaction(System.Data.IsolationLevel.Unspecified, deferred: false);
        return Task.FromResult(tx);
    }

    private static bool HasExplicitTimezoneOffset(string raw)
    {
        if (raw.EndsWith('Z'))
        {
            return true;
        }

        if (raw.Length >= 6)
        {
            char sign = raw[^6];
            return (sign == '+' || sign == '-')
                && char.IsAsciiDigit(raw[^5])
                && char.IsAsciiDigit(raw[^4])
                && raw[^3] == ':'
                && char.IsAsciiDigit(raw[^2])
                && char.IsAsciiDigit(raw[^1]);
        }

        return false;
    }
}

