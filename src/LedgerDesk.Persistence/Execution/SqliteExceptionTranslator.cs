using System.Collections.Frozen;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Domain.Common;
using Microsoft.Data.Sqlite;

namespace LedgerDesk.Persistence.Execution;

/// <summary>
/// Translates <see cref="SqliteException"/> into database-agnostic <see cref="PersistenceException"/>
/// subclasses owned by <c>LedgerDesk.Application</c>.
/// Restricts trigger-abort classification strictly to <c>SQLITE_CONSTRAINT_TRIGGER</c> (1811)
/// matched against the exact 47 canonical schema trigger codes and never leaks raw SQLite messages
/// or unvalidated trigger text into exceptions or logs.
/// </summary>
public static class SqliteExceptionTranslator
{
    private const int SqliteBusy = 5;
    private const int SqliteLocked = 6;
    private const int SqliteReadOnly = 8;
    private const int SqliteIoErr = 10;
    private const int SqliteCorrupt = 11;
    private const int SqliteConstraint = 19;
    private const int SqliteNotADb = 26;

    private const int SqliteConstraintCheck = 275;
    private const int SqliteConstraintForeignKey = 787;
    private const int SqliteConstraintNotNull = 1299;
    private const int SqliteConstraintPrimaryKey = 1555;
    private const int SqliteConstraintTrigger = 1811;
    private const int SqliteConstraintUnique = 2067;

    private static readonly FrozenSet<string> CanonicalTriggerCodeSet = FrozenSet.ToFrozenSet(
        [
            // Payments & Allocations (3)
            "ALLOC_INVALID_PAYMENT",
            "ALLOC_INVALID_VOUCHER",
            "ALLOC_ZERO_CASH_PAYMENT",
            // Audit & Company Identity (2)
            "AUDIT_IMMUTABLE",
            "COMPANY_IDENTITY_IMMUTABLE",
            // Company Provisioning State Registry v2 (6)
            "COMPANY_DIRECT_READY_INSERT_FORBIDDEN",
            "COMPANY_PROVISIONING_INPLACE_UPDATE_FORBIDDEN",
            "COMPANY_PROVISIONING_INVALID_ACTIVATION",
            "COMPANY_PROVISIONING_INVALID_INSERT",
            "COMPANY_PROVISIONING_OPERATION_FORBIDDEN",
            "COMPANY_PROVISIONING_STATE_IMMUTABLE",
            // Document Lifecycle (3)
            "DOC_IMMUTABLE",
            "DOC_INSERT_DRAFT_ONLY",
            "DOC_INVALID_TRANSITION",
            // Financial Years (3)
            "FY_DATE_RANGE",
            "FY_LOCKED",
            "FY_OVERLAP",
            // General Ledger (5)
            "JRN_IMMUTABLE",
            "JRN_INSERT_DRAFT_ONLY",
            "JRN_INVALID_TRANSITION",
            "JRN_MIN_LINES",
            "JRN_UNBALANCED",
            // Migrations (1)
            "MIGRATION_IMMUTABLE",
            // Inventory & FIFO DB-02 (11)
            "STOCK_ALLOC_COST_MISMATCH",
            "STOCK_ALLOC_ITEM_MISMATCH",
            "STOCK_IMMUTABLE",
            "STOCK_LOT_ALLOCATION_MISMATCH",
            "STOCK_LOT_IMMUTABLE",
            "STOCK_LOT_INIT_MISMATCH",
            "STOCK_LOT_INVALID_SOURCE",
            "STOCK_OVER_CONSUMPTION",
            "STOCK_OVER_RESTORATION",
            "STOCK_RETURN_EXCEEDS_CONSUMED",
            "STOCK_RETURN_INVALID_REF",
            // Withholding TAX-03..05 (6)
            "WHT_ALLOC_MISMATCH",
            "WHT_IMMUTABLE",
            "WHT_INSERT_DRAFT_ONLY",
            "WHT_INVALID_TRANSITION",
            "WHT_RULE_EFFECTIVE_DATE_MISMATCH",
            "WHT_RULE_IMMUTABLE",
            // Workspace Operations DB-03 / BKP-13 (7)
            "WOP_ARCHIVE_HASH_REQUIRED",
            "WOP_COMPANY_BIND_INVALID",
            "WOP_COMPANY_IMMUTABLE",
            "WOP_IDENTITY_IMMUTABLE",
            "WOP_INSERT_STAGED_ONLY",
            "WOP_INVALID_TRANSITION",
            "WOP_TERMINAL_IMMUTABLE"
        ],
        StringComparer.Ordinal);

    /// <summary>
    /// Authoritative 47-code set of canonical <c>RAISE(ABORT, '&lt;CODE&gt;: ...')</c> trigger codes
    /// defined in <c>docs/database/registry-schema.sql</c> and <c>docs/database/company-schema.sql</c>.
    /// </summary>
    public static IReadOnlySet<string> CanonicalTriggerCodes => CanonicalTriggerCodeSet;

    /// <summary>
    /// Translates <paramref name="exception"/> into a sanitized <see cref="PersistenceException"/>.
    /// Does not attach the raw <see cref="SqliteException"/> as <see cref="Exception.InnerException"/>
    /// so unvalidated SQLite text can never leak via <c>ToString()</c> or structured exception logging.
    /// </summary>
    public static PersistenceException Translate(
        SqliteException exception,
        DatabaseKind? databaseKind = null,
        string? operationName = null)
    {
        Guard.NotNull(exception);

        int errorCode = exception.SqliteErrorCode;
        int extendedCode = exception.SqliteExtendedErrorCode;
        string scopePrefix = FormatScopePrefix(databaseKind, operationName);

        if (errorCode is SqliteBusy or SqliteLocked)
        {
            return new PersistenceBusyException(
                $"{scopePrefix}SQLite database is temporarily busy or locked (code {errorCode}/{extendedCode}).",
                databaseKind,
                operationName,
                errorCode,
                extendedCode);
        }

        if (errorCode == SqliteReadOnly)
        {
            return new PersistenceReadOnlyException(
                $"{scopePrefix}Write operation rejected by read-only SQLite connection or storage (code {errorCode}/{extendedCode}).",
                databaseKind,
                operationName,
                errorCode,
                extendedCode);
        }

        if (errorCode is SqliteCorrupt or SqliteNotADb or SqliteIoErr)
        {
            return new PersistenceCorruptionException(
                $"{scopePrefix}SQLite storage corruption or I/O failure detected (code {errorCode}/{extendedCode}).",
                databaseKind,
                operationName,
                errorCode,
                extendedCode);
        }

        if (errorCode == SqliteConstraint)
        {
            return TranslateConstraintViolation(exception, scopePrefix, databaseKind, operationName, errorCode, extendedCode);
        }

        // Generic SQLITE_ABORT (4) and all other SQLite errors map to generic sanitized PersistenceException.
        return new PersistenceException(
            $"{scopePrefix}SQLite operation failed (code {errorCode}/{extendedCode}).",
            databaseKind,
            operationName,
            errorCode,
            extendedCode,
            isTransient: false);
    }

    private static PersistenceConstraintViolationException TranslateConstraintViolation(
        SqliteException exception,
        string scopePrefix,
        DatabaseKind? databaseKind,
        string? operationName,
        int errorCode,
        int extendedCode)
    {
        if (extendedCode == SqliteConstraintTrigger)
        {
            string? canonicalTriggerCode = ExtractCanonicalTriggerCode(exception.Message);
            string message = canonicalTriggerCode is not null
                ? $"{scopePrefix}Database trigger invariant '{canonicalTriggerCode}' rejected the operation (code {errorCode}/{extendedCode})."
                : $"{scopePrefix}Database trigger invariant rejected the operation (code {errorCode}/{extendedCode}).";

            return new PersistenceConstraintViolationException(
                ConstraintViolationKind.TriggerAbort,
                canonicalTriggerCode,
                message,
                databaseKind,
                operationName,
                errorCode,
                extendedCode);
        }

        ConstraintViolationKind kind = extendedCode switch
        {
            SqliteConstraintUnique or SqliteConstraintPrimaryKey => ConstraintViolationKind.Unique,
            SqliteConstraintForeignKey => ConstraintViolationKind.ForeignKey,
            SqliteConstraintCheck => ConstraintViolationKind.Check,
            SqliteConstraintNotNull => ConstraintViolationKind.NotNull,
            _ => ConstraintViolationKind.Other
        };

        return new PersistenceConstraintViolationException(
            kind,
            triggerCode: null,
            $"{scopePrefix}Database {kind} constraint violation rejected the operation (code {errorCode}/{extendedCode}).",
            databaseKind,
            operationName,
            errorCode,
            extendedCode);
    }

    /// <summary>
    /// Extracts a trigger code ONLY if it matches one of the exact 47 canonical schema trigger codes.
    /// Any unrecognized or arbitrary trigger text returns <c>null</c>.
    /// </summary>
    internal static string? ExtractCanonicalTriggerCode(string? rawSqliteMessage)
    {
        if (string.IsNullOrWhiteSpace(rawSqliteMessage))
        {
            return null;
        }

        // Microsoft.Data.Sqlite formats trigger aborts as: "SQLite Error 19: '<CODE>: <details>'."
        int quoteStart = rawSqliteMessage.IndexOf('\'', StringComparison.Ordinal);
        string candidateSpan = quoteStart >= 0 && quoteStart + 1 < rawSqliteMessage.Length
            ? rawSqliteMessage[(quoteStart + 1)..]
            : rawSqliteMessage;

        int colonIndex = candidateSpan.IndexOf(':', StringComparison.Ordinal);
        if (colonIndex <= 0)
        {
            return null;
        }

        string candidateCode = candidateSpan[..colonIndex].Trim();
        return CanonicalTriggerCodeSet.Contains(candidateCode) ? candidateCode : null;
    }

    private static string FormatScopePrefix(DatabaseKind? databaseKind, string? operationName)
    {
        if (databaseKind is null && string.IsNullOrWhiteSpace(operationName))
        {
            return string.Empty;
        }

        if (databaseKind is not null && !string.IsNullOrWhiteSpace(operationName))
        {
            return $"[{databaseKind}:{operationName}] ";
        }

        return databaseKind is not null
            ? $"[{databaseKind}] "
            : $"[{operationName}] ";
    }
}

