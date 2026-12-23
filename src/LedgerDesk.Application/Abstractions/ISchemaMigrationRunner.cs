using System.Collections.ObjectModel;
using LedgerDesk.Domain.Common;

namespace LedgerDesk.Application.Abstractions;

/// <summary>
/// Identifies which LedgerDesk SQLite database schema family a migration operation targets.
/// </summary>
public enum DatabaseKind
{
    Registry = 0,
    Company = 1
}

/// <summary>
/// Immutable metadata record for an applied schema migration stored in <c>schema_migrations</c>.
/// </summary>
public sealed record AppliedSchemaMigration
{
    public AppliedSchemaMigration(
        int Version,
        string Name,
        string Sha256Checksum,
        string AppVersion,
        DateTimeOffset AppliedAtUtc)
    {
        if (Version <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(Version), Version, "Migration version must be positive.");
        }

        this.Version = Version;
        this.Name = Guard.NotNullOrWhiteSpace(Name).Trim();
        this.Sha256Checksum = Guard.NotNullOrWhiteSpace(Sha256Checksum).Trim();
        this.AppVersion = Guard.NotNullOrWhiteSpace(AppVersion).Trim();
        this.AppliedAtUtc = AppliedAtUtc;
    }

    public int Version { get; }

    public string Name { get; }

    public string Sha256Checksum { get; }

    public string AppVersion { get; }

    public DateTimeOffset AppliedAtUtc { get; }
}

/// <summary>
/// Read-only diagnostic summary of a database's validated schema migration history.
/// </summary>
public sealed record SchemaMigrationStatus
{
    public SchemaMigrationStatus(
        DatabaseKind DatabaseKind,
        int CurrentVersion,
        int LatestAvailableVersion,
        IReadOnlyList<AppliedSchemaMigration> AppliedMigrations)
    {
        if (!Enum.IsDefined(DatabaseKind))
        {
            throw new ArgumentOutOfRangeException(nameof(DatabaseKind), DatabaseKind, "Invalid database kind.");
        }

        if (CurrentVersion < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(CurrentVersion), CurrentVersion, "CurrentVersion cannot be negative.");
        }

        if (LatestAvailableVersion <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(LatestAvailableVersion),
                LatestAvailableVersion,
                "LatestAvailableVersion must be positive.");
        }

        Guard.NotNull(AppliedMigrations);

        this.DatabaseKind = DatabaseKind;
        this.CurrentVersion = CurrentVersion;
        this.LatestAvailableVersion = LatestAvailableVersion;
        this.AppliedMigrations = new ReadOnlyCollection<AppliedSchemaMigration>([.. AppliedMigrations]);
    }

    public DatabaseKind DatabaseKind { get; }

    public int CurrentVersion { get; }

    public int LatestAvailableVersion { get; }

    public bool HasPendingMigrations => CurrentVersion < LatestAvailableVersion;

    public IReadOnlyList<AppliedSchemaMigration> AppliedMigrations { get; }
}

/// <summary>
/// Structured outcome returned after executing a controlled schema migration operation.
/// </summary>
public sealed record SchemaMigrationResult
{
    public SchemaMigrationResult(
        DatabaseKind DatabaseKind,
        int InitialVersion,
        int FinalVersion,
        IReadOnlyList<AppliedSchemaMigration> NewlyAppliedMigrations)
    {
        if (!Enum.IsDefined(DatabaseKind))
        {
            throw new ArgumentOutOfRangeException(nameof(DatabaseKind), DatabaseKind, "Invalid database kind.");
        }

        if (InitialVersion < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(InitialVersion), InitialVersion, "InitialVersion cannot be negative.");
        }

        if (FinalVersion < InitialVersion)
        {
            throw new ArgumentOutOfRangeException(
                nameof(FinalVersion),
                FinalVersion,
                "FinalVersion cannot be less than InitialVersion.");
        }

        Guard.NotNull(NewlyAppliedMigrations);

        this.DatabaseKind = DatabaseKind;
        this.InitialVersion = InitialVersion;
        this.FinalVersion = FinalVersion;
        this.NewlyAppliedMigrations = new ReadOnlyCollection<AppliedSchemaMigration>([.. NewlyAppliedMigrations]);
    }

    public DatabaseKind DatabaseKind { get; }

    public int InitialVersion { get; }

    public int FinalVersion { get; }

    public IReadOnlyList<AppliedSchemaMigration> NewlyAppliedMigrations { get; }
}

/// <summary>
/// Application-owned abstraction for inspecting and applying versioned SQLite schema migrations
/// under exclusive workspace lock ownership.
/// </summary>
public interface ISchemaMigrationRunner
{
    /// <summary>
    /// Inspects and validates the complete migration history of the workspace registry database
    /// in read-only mode without creating or mutating the database.
    /// </summary>
    Task<SchemaMigrationStatus> InspectRegistrySchemaAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Inspects and validates the complete migration history of a company database in read-only mode
    /// without creating or mutating the database.
    /// </summary>
    Task<SchemaMigrationStatus> InspectCompanySchemaAsync(
        string companyId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Acquires the workspace lock and applies pending registry migrations one version per atomic step.
    /// </summary>
    Task<SchemaMigrationResult> MigrateRegistryAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies pending registry migrations one version per atomic step under an already-held
    /// exclusive workspace lock. The caller MUST retain <paramref name="heldWorkspaceLock"/> for the
    /// entire duration of the call and MUST NOT dispose it concurrently.
    /// </summary>
    Task<SchemaMigrationResult> MigrateRegistryAsync(
        IWorkspaceLockHandle heldWorkspaceLock,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Acquires the workspace lock and applies pending migrations for <paramref name="companyId"/>
    /// one version per atomic step.
    /// </summary>
    Task<SchemaMigrationResult> MigrateCompanyAsync(
        string companyId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies pending migrations for <paramref name="companyId"/> one version per atomic step under
    /// an already-held exclusive workspace lock. The caller MUST retain
    /// <paramref name="heldWorkspaceLock"/> for the entire duration of the call and MUST NOT dispose
    /// it concurrently.
    /// </summary>
    Task<SchemaMigrationResult> MigrateCompanyAsync(
        string companyId,
        IWorkspaceLockHandle heldWorkspaceLock,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Base exception for fail-closed schema migration failures.
/// </summary>
public class SchemaMigrationException : InvalidOperationException
{
    public SchemaMigrationException(string message)
        : base(message)
    {
    }

    public SchemaMigrationException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Raised when an existing database has invalid, non-contiguous, unknown, unversioned-with-objects,
/// or name-mismatched migration history.
/// </summary>
public sealed class MigrationHistoryInvalidException : SchemaMigrationException
{
    public MigrationHistoryInvalidException(string message)
        : base(message)
    {
    }

    public MigrationHistoryInvalidException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Raised when a database records a schema version newer than the application's registered manifest.
/// </summary>
public sealed class IncompatibleSchemaVersionException : SchemaMigrationException
{
    public IncompatibleSchemaVersionException(
        DatabaseKind databaseKind,
        int databaseVersion,
        int maxSupportedVersion,
        string message)
        : base(message)
    {
        DatabaseKind = databaseKind;
        DatabaseVersion = databaseVersion;
        MaxSupportedVersion = maxSupportedVersion;
    }

    public DatabaseKind DatabaseKind { get; }

    public int DatabaseVersion { get; }

    public int MaxSupportedVersion { get; }
}

/// <summary>
/// Raised when an already-applied migration's stored SHA-256 checksum diverges from the registered
/// embedded migration manifest.
/// </summary>
public sealed class MigrationChecksumMismatchException : SchemaMigrationException
{
    public MigrationChecksumMismatchException(
        int version,
        string expectedChecksum,
        string actualChecksum,
        string message)
        : base(message)
    {
        Version = version;
        ExpectedChecksum = expectedChecksum;
        ActualChecksum = actualChecksum;
    }

    public int Version { get; }

    public string ExpectedChecksum { get; }

    public string ActualChecksum { get; }
}

/// <summary>
/// Raised when pre-commit integrity, foreign-key, or snapshot verification fails and the migration
/// transaction is rolled back.
/// </summary>
public sealed class MigrationVerificationException : SchemaMigrationException
{
    public MigrationVerificationException(string message)
        : base(message)
    {
    }

    public MigrationVerificationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Raised when independent read-only post-commit verification fails after a migration commit,
/// triggering live-bundle quarantine and verified snapshot restoration.
/// </summary>
public sealed class MigrationPostCommitVerificationException : SchemaMigrationException
{
    public MigrationPostCommitVerificationException(
        int failedTargetVersion,
        int expectedRestoredVersion,
        bool recoverySucceeded,
        bool manualRecoveryRequired,
        string? quarantineDirectory,
        string? stagingDirectory,
        string message,
        Exception? innerException = null)
        : base(message, innerException)
    {
        FailedTargetVersion = failedTargetVersion;
        ExpectedRestoredVersion = expectedRestoredVersion;
        RecoverySucceeded = recoverySucceeded;
        ManualRecoveryRequired = manualRecoveryRequired;
        QuarantineDirectory = quarantineDirectory;
        StagingDirectory = stagingDirectory;
    }

    public int FailedTargetVersion { get; }

    public int ExpectedRestoredVersion { get; }

    public bool RecoverySucceeded { get; }

    public bool ManualRecoveryRequired { get; }

    public string? QuarantineDirectory { get; }

    public string? StagingDirectory { get; }
}
