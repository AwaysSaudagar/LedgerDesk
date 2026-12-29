using System.Globalization;
using System.IO;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Configuration;

namespace LedgerDesk.Desktop.Startup;

/// <summary>
/// Immutable, strictly validated command-line launch options for <c>LedgerDesk.Desktop</c>.
/// Guarantees that bare <c>--smoke-test</c> automatically provisions an isolated ephemeral workspace
/// under <c>%TEMP%</c> and never touches <c>%LocalAppData%\LedgerDesk</c>.
/// </summary>
public sealed class DesktopLaunchOptions
{
    public const int MinLockTimeoutMilliseconds = 1;
    public const int MaxLockTimeoutMilliseconds = 300_000;

    private DesktopLaunchOptions(
        bool smokeTestMode,
        string? explicitWorkspaceDirectory,
        string? explicitLogDirectory,
        TimeSpan? startupLockTimeoutOverride,
        string? ephemeralWorkspaceRoot)
    {
        SmokeTestMode = smokeTestMode;
        ExplicitWorkspaceDirectory = explicitWorkspaceDirectory;
        ExplicitLogDirectory = explicitLogDirectory;
        StartupLockTimeoutOverride = startupLockTimeoutOverride;
        EphemeralWorkspaceRoot = ephemeralWorkspaceRoot;
    }

    public bool SmokeTestMode { get; }

    public string? ExplicitWorkspaceDirectory { get; }

    public string? ExplicitLogDirectory { get; }

    public TimeSpan? StartupLockTimeoutOverride { get; }

    public string? EphemeralWorkspaceRoot { get; }

    public bool OwnsEphemeralWorkspace => EphemeralWorkspaceRoot is not null;

    public static DesktopLaunchOptions Parse(string[] args)
    {
        Guard.NotNull(args);

        bool smokeTestMode = false;
        string? workspaceDir = null;
        string? logDir = null;
        TimeSpan? lockTimeoutOverride = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.IsNullOrWhiteSpace(arg))
            {
                throw new ArgumentException("Command-line arguments cannot contain empty or whitespace entries.", nameof(args));
            }

            if (string.Equals(arg, "--smoke-test", StringComparison.OrdinalIgnoreCase))
            {
                smokeTestMode = true;
                continue;
            }

            if (string.Equals(arg, "--workspace-dir", StringComparison.OrdinalIgnoreCase))
            {
                if (workspaceDir is not null)
                {
                    throw new ArgumentException("Duplicate '--workspace-dir' argument supplied.", nameof(args));
                }

                workspaceDir = ReadRequiredFlagValue(args, ref i, "--workspace-dir");
                continue;
            }

            if (string.Equals(arg, "--log-dir", StringComparison.OrdinalIgnoreCase))
            {
                if (logDir is not null)
                {
                    throw new ArgumentException("Duplicate '--log-dir' argument supplied.", nameof(args));
                }

                logDir = ReadRequiredFlagValue(args, ref i, "--log-dir");
                continue;
            }

            if (string.Equals(arg, "--lock-timeout-ms", StringComparison.OrdinalIgnoreCase))
            {
                if (lockTimeoutOverride is not null)
                {
                    throw new ArgumentException("Duplicate '--lock-timeout-ms' argument supplied.", nameof(args));
                }

                string rawTimeout = ReadRequiredFlagValue(args, ref i, "--lock-timeout-ms");
                if (!int.TryParse(rawTimeout, NumberStyles.None, CultureInfo.InvariantCulture, out int timeoutMs)
                    || timeoutMs < MinLockTimeoutMilliseconds
                    || timeoutMs > MaxLockTimeoutMilliseconds)
                {
                    throw new ArgumentException(
                        $"Invalid '--lock-timeout-ms' value. Expected an integer between {MinLockTimeoutMilliseconds} and {MaxLockTimeoutMilliseconds}.",
                        nameof(args));
                }

                lockTimeoutOverride = TimeSpan.FromMilliseconds(timeoutMs);
                continue;
            }

            throw new ArgumentException("Unrecognized command-line argument supplied.", nameof(args));
        }

        string? ephemeralRoot = smokeTestMode && workspaceDir is null
            ? Path.Combine(Path.GetTempPath(), $"LedgerDesk_SmokeTest_{Guid.NewGuid():N}")
            : null;

        return new DesktopLaunchOptions(
            smokeTestMode,
            workspaceDir,
            logDir,
            lockTimeoutOverride,
            ephemeralRoot);
    }

    public SqliteWorkspaceOptions ResolveWorkspaceOptions()
    {
        if (ExplicitWorkspaceDirectory is not null)
        {
            return new SqliteWorkspaceOptions(ExplicitWorkspaceDirectory, ExplicitLogDirectory);
        }

        if (EphemeralWorkspaceRoot is not null)
        {
            Directory.CreateDirectory(EphemeralWorkspaceRoot);
            return new SqliteWorkspaceOptions(EphemeralWorkspaceRoot, ExplicitLogDirectory);
        }

        SqliteWorkspaceOptions defaults = SqliteWorkspaceOptions.CreateDefault();
        return ExplicitLogDirectory is null
            ? defaults
            : new SqliteWorkspaceOptions(defaults.WorkspaceRootDirectory, ExplicitLogDirectory);
    }

    /// <summary>
    /// Deletes ONLY an application-owned ephemeral <c>--smoke-test</c> workspace directory created by
    /// this process. Never deletes caller-supplied <c>--workspace-dir</c>, <c>--log-dir</c>, or
    /// <c>%LocalAppData%\LedgerDesk</c>.
    /// </summary>
    public static void TryCleanupEphemeralWorkspace(DesktopLaunchOptions? launchOptions)
    {
        if (launchOptions is not { SmokeTestMode: true, OwnsEphemeralWorkspace: true }
            || string.IsNullOrWhiteSpace(launchOptions.EphemeralWorkspaceRoot))
        {
            return;
        }

        try
        {
            if (Directory.Exists(launchOptions.EphemeralWorkspaceRoot))
            {
                Directory.Delete(launchOptions.EphemeralWorkspaceRoot, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of temp smoke-test directory only.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup of temp smoke-test directory only.
        }
    }

    private static string ReadRequiredFlagValue(string[] args, ref int index, string flagName)
    {
        if (index + 1 >= args.Length)
        {
            throw new ArgumentException($"Missing value for command-line flag '{flagName}'.", nameof(args));
        }

        string value = args[++index];
        if (string.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal))
        {
            throw new ArgumentException($"Missing or invalid value for command-line flag '{flagName}'.", nameof(args));
        }

        return value;
    }
}

