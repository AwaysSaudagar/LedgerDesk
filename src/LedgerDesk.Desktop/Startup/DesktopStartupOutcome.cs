using System.Collections.ObjectModel;
using LedgerDesk.Application.Abstractions;
using LedgerDesk.Domain.Common;

namespace LedgerDesk.Desktop.Startup;

/// <summary>
/// Deterministic process exit codes for <c>LedgerDesk.Desktop</c> startup and <c>--smoke-test</c>.
/// </summary>
public static class DesktopExitCodes
{
    public const int Success = 0;
    public const int GeneralStartupError = 1;
    public const int ManualRecoveryRequired = 2;
    public const int RecoveryOrSchemaFailed = 3;
    public const int WorkspaceLockUnavailable = 4;
}

/// <summary>
/// Distinct startup outcome classifications ordered by severity so failed, quarantined, rolled-back,
/// or unresolved deferred recovery states are never misreported as ordinary successful recovery.
/// </summary>
public enum DesktopStartupStatus
{
    Clean = 0,
    CompletedWithRecovery = 1,
    CompletedWithRollback = 2,
    CompletedWithFailedOrQuarantinedBackup = 3,
    DeferredOperationsPending = 4,
    ManualRecoveryRequired = 5,
    RecoveryOrSchemaFailed = 6,
    WorkspaceLockUnavailable = 7,
    GeneralStartupError = 8
}

/// <summary>
/// Visual severity level for shell startup status banners.
/// </summary>
public enum DesktopStartupBannerSeverity
{
    None = 0,
    Info = 1,
    Warning = 2,
    Error = 3
}

/// <summary>
/// Immutable, Persistence-free startup outcome summary consumable by <c>App</c> and
/// <c>MainWindowViewModel</c> without introducing any Persistence, DataAccess, SQLite, or Dapper
/// dependency into WPF Views or ViewModels (<c>ARCH-TEST-04</c>).
/// </summary>
public sealed class DesktopStartupOutcome
{
    private DesktopStartupOutcome(
        DesktopStartupStatus status,
        int exitCode,
        bool canContinueToShell,
        bool registryWasInitialized,
        bool abandonedLockRecovered,
        string diagnosticCode,
        string userMessage,
        DesktopStartupBannerSeverity bannerSeverity,
        int completedCount,
        int rolledBackCount,
        int failedBackupCount,
        int quarantinedBackupCount,
        int deferredCount,
        IReadOnlyList<string> manualRecoveryCompanyIds,
        WorkspaceRecoverySummary? recoverySummary,
        SchemaMigrationStatus? registrySchemaStatus)
    {
        Status = status;
        ExitCode = exitCode;
        CanContinueToShell = canContinueToShell;
        RegistryWasInitialized = registryWasInitialized;
        AbandonedLockRecovered = abandonedLockRecovered;
        DiagnosticCode = Guard.NotNullOrWhiteSpace(diagnosticCode);
        UserMessage = Guard.NotNullOrWhiteSpace(userMessage);
        BannerSeverity = bannerSeverity;
        CompletedCount = completedCount;
        RolledBackCount = rolledBackCount;
        FailedBackupCount = failedBackupCount;
        QuarantinedBackupCount = quarantinedBackupCount;
        DeferredCount = deferredCount;
        ManualRecoveryCompanyIds = new ReadOnlyCollection<string>([.. Guard.NotNull(manualRecoveryCompanyIds)]);
        RecoverySummary = recoverySummary;
        RegistrySchemaStatus = registrySchemaStatus;
    }

    public DesktopStartupStatus Status { get; }

    public int ExitCode { get; }

    public bool CanContinueToShell { get; }

    public bool RegistryWasInitialized { get; }

    public bool AbandonedLockRecovered { get; }

    public string DiagnosticCode { get; }

    public string UserMessage { get; }

    public DesktopStartupBannerSeverity BannerSeverity { get; }

    public int CompletedCount { get; }

    public int RolledBackCount { get; }

    public int FailedBackupCount { get; }

    public int QuarantinedBackupCount { get; }

    public int DeferredCount { get; }

    public IReadOnlyList<string> ManualRecoveryCompanyIds { get; }

    public WorkspaceRecoverySummary? RecoverySummary { get; }

    public SchemaMigrationStatus? RegistrySchemaStatus { get; }

    public static DesktopStartupOutcome FromRecoverySummary(
        WorkspaceRecoverySummary summary,
        SchemaMigrationStatus? registrySchemaStatus,
        string logDirectory)
    {
        Guard.NotNull(summary);
        string safeLogDir = string.IsNullOrWhiteSpace(logDirectory) ? "(log directory unavailable)" : logDirectory;

        int completedCount = 0;
        int rolledBackCount = 0;
        int failedBackupCount = 0;
        int quarantinedBackupCount = 0;

        foreach (WorkspaceRecoveryItemResult item in summary.Items)
        {
            switch (item.Outcome)
            {
                case WorkspaceRecoveryOutcome.CompletedFromRecoveredArchive:
                case WorkspaceRecoveryOutcome.CompletedForwardCleanup:
                    completedCount++;
                    break;
                case WorkspaceRecoveryOutcome.RolledBack:
                    rolledBackCount++;
                    break;
                case WorkspaceRecoveryOutcome.Failed:
                    failedBackupCount++;
                    break;
                case WorkspaceRecoveryOutcome.FailedQuarantined:
                    quarantinedBackupCount++;
                    break;
                case WorkspaceRecoveryOutcome.DeferredDestinationUnavailable:
                case WorkspaceRecoveryOutcome.DeferredCleanupRetryRequired:
                case WorkspaceRecoveryOutcome.ManualRecoveryRequired:
                    break;
            }
        }

        int deferredCount = summary.DeferredOperationUuids.Count;

        // Precedence 3: ManualRecoveryRequired (DEC-P95-01 Option A — fail-closed stop, exit code 2, no MainWindow).
        if (summary.HasManualRecoveryRequired)
        {
            string companyList = string.Join(", ", summary.ManualRecoveryRequiredCompanyIds);
            string message =
                $"Manual recovery is required for {summary.ManualRecoveryRequiredCompanyIds.Count} company database(s) ({companyList}). " +
                $"LedgerDesk cannot open the workspace until recovery is resolved. Do NOT delete '.pre-restore' files. See logs in: {safeLogDir}";

            return new DesktopStartupOutcome(
                DesktopStartupStatus.ManualRecoveryRequired,
                DesktopExitCodes.ManualRecoveryRequired,
                canContinueToShell: false,
                summary.RegistryWasInitialized,
                summary.AbandonedLockRecovered,
                "MANUAL_RECOVERY_REQUIRED",
                message,
                DesktopStartupBannerSeverity.Error,
                completedCount,
                rolledBackCount,
                failedBackupCount,
                quarantinedBackupCount,
                deferredCount,
                summary.ManualRecoveryRequiredCompanyIds,
                summary,
                registrySchemaStatus);
        }

        // Precedence 4: DeferredOperationsPending (DEC-P94-08 Option A — continue with prominent warning banner).
        if (summary.HasDeferredOperations)
        {
            string supplemental = BuildSupplementalSummary(completedCount, rolledBackCount, failedBackupCount, quarantinedBackupCount);
            string message =
                $"Startup completed with {deferredCount} deferred workspace operation(s) (external backup drive unavailable or cleanup files locked). " +
                $"Reconnect the external backup drive or clear file locks and restart LedgerDesk.{supplemental}";

            return new DesktopStartupOutcome(
                DesktopStartupStatus.DeferredOperationsPending,
                DesktopExitCodes.Success,
                canContinueToShell: true,
                summary.RegistryWasInitialized,
                summary.AbandonedLockRecovered,
                "DEFERRED_OPERATIONS_PENDING",
                message,
                DesktopStartupBannerSeverity.Warning,
                completedCount,
                rolledBackCount,
                failedBackupCount,
                quarantinedBackupCount,
                deferredCount,
                summary.ManualRecoveryRequiredCompanyIds,
                summary,
                registrySchemaStatus);
        }

        // Precedence 5: CompletedWithFailedOrQuarantinedBackup (never misreport as ordinary successful recovery).
        if (failedBackupCount > 0 || quarantinedBackupCount > 0)
        {
            string code = quarantinedBackupCount > 0 ? "BACKUP_FAILED_QUARANTINED" : "BACKUP_FAILED";
            string message =
                $"Interrupted backup operation(s) did not complete ({failedBackupCount} failed, {quarantinedBackupCount} corrupt artifact(s) moved to '.quarantine'). " +
                "Live company data is intact; please run a fresh backup.";

            return new DesktopStartupOutcome(
                DesktopStartupStatus.CompletedWithFailedOrQuarantinedBackup,
                DesktopExitCodes.Success,
                canContinueToShell: true,
                summary.RegistryWasInitialized,
                summary.AbandonedLockRecovered,
                code,
                message,
                DesktopStartupBannerSeverity.Warning,
                completedCount,
                rolledBackCount,
                failedBackupCount,
                quarantinedBackupCount,
                deferredCount,
                summary.ManualRecoveryRequiredCompanyIds,
                summary,
                registrySchemaStatus);
        }

        // Precedence 6: CompletedWithRollback (interrupted restore rolled back; restore was NOT applied).
        if (rolledBackCount > 0)
        {
            string message =
                $"An interrupted restore was safely rolled back ({rolledBackCount} operation(s)). " +
                "Your previous live company data was preserved; the restore was NOT applied.";

            return new DesktopStartupOutcome(
                DesktopStartupStatus.CompletedWithRollback,
                DesktopExitCodes.Success,
                canContinueToShell: true,
                summary.RegistryWasInitialized,
                summary.AbandonedLockRecovered,
                "RESTORE_ROLLED_BACK",
                message,
                DesktopStartupBannerSeverity.Info,
                completedCount,
                rolledBackCount,
                failedBackupCount,
                quarantinedBackupCount,
                deferredCount,
                summary.ManualRecoveryRequiredCompanyIds,
                summary,
                registrySchemaStatus);
        }

        // Precedence 7: CompletedWithRecovery (true automatic forward completion only).
        if (completedCount > 0)
        {
            string message =
                $"Startup recovery automatically completed {completedCount} interrupted operation(s).";

            return new DesktopStartupOutcome(
                DesktopStartupStatus.CompletedWithRecovery,
                DesktopExitCodes.Success,
                canContinueToShell: true,
                summary.RegistryWasInitialized,
                summary.AbandonedLockRecovered,
                "RECOVERY_COMPLETED",
                message,
                DesktopStartupBannerSeverity.Info,
                completedCount,
                rolledBackCount,
                failedBackupCount,
                quarantinedBackupCount,
                deferredCount,
                summary.ManualRecoveryRequiredCompanyIds,
                summary,
                registrySchemaStatus);
        }

        // Precedence 8: Clean startup (no pending operations).
        string cleanCode = summary.RegistryWasInitialized
            ? "STARTUP_CLEAN_INITIALIZED"
            : "STARTUP_CLEAN_UNINITIALIZED";
        string cleanMessage = summary.RegistryWasInitialized
            ? "Startup crash recovery verified cleanly (no pending operations)."
            : "Offline workspace shell ready (registry not yet initialized).";

        return new DesktopStartupOutcome(
            DesktopStartupStatus.Clean,
            DesktopExitCodes.Success,
            canContinueToShell: true,
            summary.RegistryWasInitialized,
            summary.AbandonedLockRecovered,
            cleanCode,
            cleanMessage,
            DesktopStartupBannerSeverity.None,
            completedCount: 0,
            rolledBackCount: 0,
            failedBackupCount: 0,
            quarantinedBackupCount: 0,
            deferredCount: 0,
            summary.ManualRecoveryRequiredCompanyIds,
            summary,
            registrySchemaStatus);
    }

    public static DesktopStartupOutcome LockUnavailable(string logDirectory)
    {
        string safeLogDir = string.IsNullOrWhiteSpace(logDirectory) ? "(log directory unavailable)" : logDirectory;
        return new DesktopStartupOutcome(
            DesktopStartupStatus.WorkspaceLockUnavailable,
            DesktopExitCodes.WorkspaceLockUnavailable,
            canContinueToShell: false,
            registryWasInitialized: false,
            abandonedLockRecovered: false,
            "WORKSPACE_LOCK_UNAVAILABLE",
            $"Another LedgerDesk instance or operation is currently using this workspace, or access was denied. Close the other instance and retry. Logs: {safeLogDir}",
            DesktopStartupBannerSeverity.Warning,
            0,
            0,
            0,
            0,
            0,
            [],
            recoverySummary: null,
            registrySchemaStatus: null);
    }

    public static DesktopStartupOutcome RecoveryOrSchemaFailure(string diagnosticCode, string logDirectory)
    {
        string safeCode = string.IsNullOrWhiteSpace(diagnosticCode) ? "RECOVERY_OR_SCHEMA_FAILED" : diagnosticCode.Trim();
        string safeLogDir = string.IsNullOrWhiteSpace(logDirectory) ? "(log directory unavailable)" : logDirectory;
        return new DesktopStartupOutcome(
            DesktopStartupStatus.RecoveryOrSchemaFailed,
            DesktopExitCodes.RecoveryOrSchemaFailed,
            canContinueToShell: false,
            registryWasInitialized: false,
            abandonedLockRecovered: false,
            safeCode,
            $"Workspace startup verification failed ({safeCode}). No workspace files were modified. Inspect logs in: {safeLogDir}",
            DesktopStartupBannerSeverity.Error,
            0,
            0,
            0,
            0,
            0,
            [],
            recoverySummary: null,
            registrySchemaStatus: null);
    }

    public static DesktopStartupOutcome GeneralError(string diagnosticCode, string? logDirectory)
    {
        string safeCode = string.IsNullOrWhiteSpace(diagnosticCode) ? "STARTUP_UNEXPECTED_ERROR" : diagnosticCode.Trim();
        string logHint = string.IsNullOrWhiteSpace(logDirectory)
            ? string.Empty
            : $" See logs in: {logDirectory}";
        return new DesktopStartupOutcome(
            DesktopStartupStatus.GeneralStartupError,
            DesktopExitCodes.GeneralStartupError,
            canContinueToShell: false,
            registryWasInitialized: false,
            abandonedLockRecovered: false,
            safeCode,
            $"LedgerDesk failed to start safely ({safeCode}).{logHint}",
            DesktopStartupBannerSeverity.Error,
            0,
            0,
            0,
            0,
            0,
            [],
            recoverySummary: null,
            registrySchemaStatus: null);
    }

    private static string BuildSupplementalSummary(
        int completedCount,
        int rolledBackCount,
        int failedBackupCount,
        int quarantinedBackupCount)
    {
        List<string> notes = [];
        if (completedCount > 0)
        {
            notes.Add($"{completedCount} recovered");
        }

        if (rolledBackCount > 0)
        {
            notes.Add($"{rolledBackCount} rolled back");
        }

        if (failedBackupCount > 0)
        {
            notes.Add($"{failedBackupCount} backup failed");
        }

        if (quarantinedBackupCount > 0)
        {
            notes.Add($"{quarantinedBackupCount} corrupt backup quarantined");
        }

        return notes.Count == 0 ? string.Empty : $" Additional outcomes: {string.Join(", ", notes)}.";
    }
}

