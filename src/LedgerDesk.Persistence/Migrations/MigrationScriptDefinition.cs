using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Domain.Common;

namespace LedgerDesk.Persistence.Migrations;

/// <summary>
/// Immutable, checksum-verified SQLite schema migration script definition.
/// </summary>
public sealed partial class MigrationScriptDefinition
{
    private const string Registry0001ResourceName =
        "LedgerDesk.Persistence.Migrations.Scripts.Registry.0001_InitialRegistrySchema.sql";

    private const string Registry0002ResourceName =
        "LedgerDesk.Persistence.Migrations.Scripts.Registry.0002_CompanyProvisioningState.sql";

    private const string Company0001ResourceName =
        "LedgerDesk.Persistence.Migrations.Scripts.Company.0001_InitialCompanySchema.sql";

    private const string Company0002ResourceName =
        "LedgerDesk.Persistence.Migrations.Scripts.Company.0002_DocumentSeriesLifecycle.sql";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public MigrationScriptDefinition(
        DatabaseKind databaseKind,
        int version,
        string name,
        string rawSql)
    {
        if (!Enum.IsDefined(databaseKind))
        {
            throw new ArgumentOutOfRangeException(nameof(databaseKind), databaseKind, "Invalid database kind.");
        }

        if (version <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(version), version, "Migration version must be positive.");
        }

        string validatedName = Guard.NotNullOrWhiteSpace(name).Trim();
        string normalizedSql = NormalizeSql(Guard.NotNullOrWhiteSpace(rawSql));
        AssertNoConnectionLevelPragmas(normalizedSql, validatedName);

        DatabaseKind = databaseKind;
        Version = version;
        Name = validatedName;
        NormalizedSql = normalizedSql;
        Sha256Checksum = ComputeSha256Checksum(normalizedSql);
    }

    public DatabaseKind DatabaseKind { get; }

    public int Version { get; }

    public string Name { get; }

    public string NormalizedSql { get; }

    public string Sha256Checksum { get; }

    /// <summary>
    /// Normalizes SQL script text to LF line endings and strips any leading UTF-8 BOM.
    /// </summary>
    public static string NormalizeSql(string rawSql)
    {
        Guard.NotNull(rawSql);
        return rawSql
            .TrimStart('\uFEFF')
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
    }

    /// <summary>
    /// Computes the deterministic 64-character lowercase SHA-256 digest of UTF-8 (no BOM) bytes
    /// for normalized LF SQL text.
    /// </summary>
    public static string ComputeSha256Checksum(string normalizedSql)
    {
        Guard.NotNull(normalizedSql);
        byte[] bytes = Utf8NoBom.GetBytes(normalizedSql);
        byte[] hash = SHA256.HashData(bytes);
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>
    /// Applies the approved DEC-P9-02 transformation from an authoritative schema document in
    /// <c>docs/database/*.sql</c> into a transactional migration script: normalizes to LF without BOM
    /// and strips the five connection-level PRAGMAs managed by <c>SqliteConnectionFactory</c>.
    /// </summary>
    public static string TransformAuthoritativeSchemaDocument(string rawDocumentSql)
    {
        string normalized = NormalizeSql(Guard.NotNull(rawDocumentSql));
        string[] lines = normalized.Split('\n');
        List<string> kept = new(lines.Length);

        foreach (string line in lines)
        {
            if (ConnectionLevelPragmaRegex().IsMatch(line))
            {
                continue;
            }

            kept.Add(line);
        }

        return string.Join('\n', kept);
    }

    /// <summary>
    /// Loads the authoritative embedded migration manifest for <paramref name="databaseKind"/>.
    /// </summary>
    public static IReadOnlyList<MigrationScriptDefinition> LoadBuiltInManifest(DatabaseKind databaseKind)
    {
        return databaseKind switch
        {
            DatabaseKind.Registry =>
            [
                LoadEmbeddedResource(
                    DatabaseKind.Registry,
                    version: 1,
                    name: "0001_InitialRegistrySchema",
                    resourceName: Registry0001ResourceName),
                LoadEmbeddedResource(
                    DatabaseKind.Registry,
                    version: 2,
                    name: "0002_CompanyProvisioningState",
                    resourceName: Registry0002ResourceName)
            ],
            DatabaseKind.Company =>
            [
                LoadEmbeddedResource(
                    DatabaseKind.Company,
                    version: 1,
                    name: "0001_InitialCompanySchema",
                    resourceName: Company0001ResourceName),
                LoadEmbeddedResource(
                    DatabaseKind.Company,
                    version: 2,
                    name: "0002_DocumentSeriesLifecycle",
                    resourceName: Company0002ResourceName)
            ],
            _ => throw new ArgumentOutOfRangeException(nameof(databaseKind), databaseKind, "Unsupported database kind.")
        };
    }

    internal static void ValidateManifestContiguity(
        DatabaseKind databaseKind,
        IReadOnlyList<MigrationScriptDefinition> manifest)
    {
        Guard.NotNull(manifest);
        if (manifest.Count == 0)
        {
            throw new SchemaMigrationException(
                $"Registered migration manifest for {databaseKind} cannot be empty.");
        }

        for (int i = 0; i < manifest.Count; i++)
        {
            MigrationScriptDefinition entry = Guard.NotNull(manifest[i]);
            if (entry.DatabaseKind != databaseKind)
            {
                throw new SchemaMigrationException(
                    $"Manifest entry '{entry.Name}' targets {entry.DatabaseKind} instead of {databaseKind}.");
            }

            int expectedVersion = i + 1;
            if (entry.Version != expectedVersion)
            {
                throw new SchemaMigrationException(
                    $"Registered {databaseKind} migration manifest must be contiguous from version 1. Expected version {expectedVersion}, found {entry.Version}.");
            }
        }
    }

    private static MigrationScriptDefinition LoadEmbeddedResource(
        DatabaseKind databaseKind,
        int version,
        string name,
        string resourceName)
    {
        Assembly assembly = typeof(MigrationScriptDefinition).Assembly;
        using Stream? stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new SchemaMigrationException(
                $"Embedded migration resource '{resourceName}' was not found in '{assembly.GetName().Name}'.");

        using StreamReader reader = new(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: true);
        string sql = reader.ReadToEnd();
        return new MigrationScriptDefinition(databaseKind, version, name, sql);
    }

    private static void AssertNoConnectionLevelPragmas(string normalizedSql, string scriptName)
    {
        string[] lines = normalizedSql.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            if (ConnectionLevelPragmaRegex().IsMatch(lines[i]))
            {
                throw new SchemaMigrationException(
                    $"Migration script '{scriptName}' contains a forbidden connection-level PRAGMA on line {i + 1}: '{lines[i].Trim()}'.");
            }
        }
    }

    [GeneratedRegex(
        @"^\s*PRAGMA\s+(foreign_keys|journal_mode|synchronous|busy_timeout|temp_store)\s*=",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConnectionLevelPragmaRegex();
}

