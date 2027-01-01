namespace LedgerDesk.Application.Abstractions;

/// <summary>
/// Classification of SQLite integrity and schema constraint violations translated at the
/// persistence boundary without exposing SQLite types into <c>LedgerDesk.Application</c>.
/// </summary>
public enum ConstraintViolationKind
{
    Other = 0,
    Unique = 1,
    ForeignKey = 2,
    Check = 3,
    NotNull = 4,
    TriggerAbort = 5
}

/// <summary>
/// Base database-agnostic persistence exception owned by <c>LedgerDesk.Application</c>.
/// Messages are strictly sanitized and must never include raw SQL parameter values or PII.
/// </summary>
public class PersistenceException : InvalidOperationException
{
    public PersistenceException(
        string message,
        DatabaseKind? databaseKind = null,
        string? operationName = null,
        int? sqliteErrorCode = null,
        int? sqliteExtendedErrorCode = null,
        bool isTransient = false,
        Exception? innerException = null)
        : base(message, innerException)
    {
        DatabaseKind = databaseKind;
        OperationName = operationName;
        SqliteErrorCode = sqliteErrorCode;
        SqliteExtendedErrorCode = sqliteExtendedErrorCode;
        IsTransient = isTransient;
    }

    public DatabaseKind? DatabaseKind { get; }

    public string? OperationName { get; }

    public int? SqliteErrorCode { get; }

    public int? SqliteExtendedErrorCode { get; }

    public bool IsTransient { get; }
}

/// <summary>
/// Raised when a database write violates a schema constraint or canonical database trigger invariant.
/// </summary>
public sealed class PersistenceConstraintViolationException : PersistenceException
{
    public PersistenceConstraintViolationException(
        ConstraintViolationKind violationKind,
        string? triggerCode,
        string message,
        DatabaseKind? databaseKind = null,
        string? operationName = null,
        int? sqliteErrorCode = null,
        int? sqliteExtendedErrorCode = null,
        Exception? innerException = null)
        : base(
            message,
            databaseKind,
            operationName,
            sqliteErrorCode,
            sqliteExtendedErrorCode,
            isTransient: false,
            innerException)
    {
        ViolationKind = violationKind;
        TriggerCode = triggerCode;
    }

    public ConstraintViolationKind ViolationKind { get; }

    /// <summary>
    /// Canonical LedgerDesk schema trigger abort code (from the authoritative schema trigger-code allowlist),
    /// or <c>null</c> for non-trigger constraints and unrecognized trigger messages.
    /// </summary>
    public string? TriggerCode { get; }
}

/// <summary>
/// Raised when SQLite reports transient write/lock contention (<c>SQLITE_BUSY</c> or <c>SQLITE_LOCKED</c>).
/// </summary>
public sealed class PersistenceBusyException : PersistenceException
{
    public PersistenceBusyException(
        string message,
        DatabaseKind? databaseKind = null,
        string? operationName = null,
        int? sqliteErrorCode = null,
        int? sqliteExtendedErrorCode = null,
        Exception? innerException = null)
        : base(
            message,
            databaseKind,
            operationName,
            sqliteErrorCode,
            sqliteExtendedErrorCode,
            isTransient: true,
            innerException)
    {
    }
}

/// <summary>
/// Raised when a write operation is attempted against a read-only SQLite connection or read-only storage.
/// </summary>
public sealed class PersistenceReadOnlyException : PersistenceException
{
    public PersistenceReadOnlyException(
        string message,
        DatabaseKind? databaseKind = null,
        string? operationName = null,
        int? sqliteErrorCode = null,
        int? sqliteExtendedErrorCode = null,
        Exception? innerException = null)
        : base(
            message,
            databaseKind,
            operationName,
            sqliteErrorCode,
            sqliteExtendedErrorCode,
            isTransient: false,
            innerException)
    {
    }
}

/// <summary>
/// Raised when SQLite reports storage corruption or I/O failure
/// (<c>SQLITE_CORRUPT</c>, <c>SQLITE_NOTADB</c>, or <c>SQLITE_IOERR</c>).
/// </summary>
public sealed class PersistenceCorruptionException : PersistenceException
{
    public PersistenceCorruptionException(
        string message,
        DatabaseKind? databaseKind = null,
        string? operationName = null,
        int? sqliteErrorCode = null,
        int? sqliteExtendedErrorCode = null,
        Exception? innerException = null)
        : base(
            message,
            databaseKind,
            operationName,
            sqliteErrorCode,
            sqliteExtendedErrorCode,
            isTransient: false,
            innerException)
    {
    }
}

/// <summary>
/// Raised when a runtime persistence session attempts to open a registry or company database
/// that does not exist, is empty, or has pending schema migrations.
/// </summary>
public sealed class DatabaseNotReadyException : PersistenceException
{
    public DatabaseNotReadyException(
        DatabaseKind databaseKind,
        int currentSchemaVersion,
        int expectedSchemaVersion,
        string message,
        string? operationName = null,
        Exception? innerException = null)
        : base(
            message,
            databaseKind,
            operationName,
            sqliteErrorCode: null,
            sqliteExtendedErrorCode: null,
            isTransient: false,
            innerException)
    {
        CurrentSchemaVersion = currentSchemaVersion;
        ExpectedSchemaVersion = expectedSchemaVersion;
    }

    public int CurrentSchemaVersion { get; }

    public int ExpectedSchemaVersion { get; }
}

