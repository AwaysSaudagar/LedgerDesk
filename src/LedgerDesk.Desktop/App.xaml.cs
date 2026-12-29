using System.Diagnostics;
using System.Windows;
using LedgerDesk.Desktop.Composition;
using LedgerDesk.Desktop.Startup;
using LedgerDesk.Desktop.ViewModels;
using LedgerDesk.Desktop.Views;
using LedgerDesk.Persistence.Configuration;
using LedgerDesk.Persistence.Connections;
using LedgerDesk.Persistence.Security;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using Serilog.Core;

namespace LedgerDesk.Desktop;

/// <summary>
/// WPF application entry point bootstrapping structured logging, DI Composition Root,
/// mandatory fail-closed startup crash recovery, deterministic <c>--smoke-test</c>,
/// and five-step shutdown disposal.
/// </summary>
public partial class App : System.Windows.Application
{
    private CancellationTokenSource? _shutdownCts;
    private DesktopLaunchOptions? _launchOptions;
    private ServiceProvider? _serviceProvider;
    private Logger? _serilogLogger;
    private int _isShuttingDown;

    protected override async void OnStartup(StartupEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnStartup(e);

        // Preserve explicit exit codes if startup fails before MainWindow is created.
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        bool smokeTestHint = e.Args.Any(static arg =>
            string.Equals(arg, "--smoke-test", StringComparison.OrdinalIgnoreCase));

        CancellationTokenSource shutdownCts = new();
        _shutdownCts = shutdownCts;

        try
        {
            _launchOptions = DesktopLaunchOptions.Parse(e.Args);
            SqliteWorkspaceOptions workspaceOptions = _launchOptions.ResolveWorkspaceOptions();
            _serilogLogger = LoggingConfiguration.CreateLogger(workspaceOptions);
            Log.Logger = _serilogLogger;

            _serilogLogger.Information(
                "Starting LedgerDesk WPF application. SmokeTestMode={SmokeTestMode} EphemeralWorkspace={EphemeralWorkspace}",
                _launchOptions.SmokeTestMode,
                _launchOptions.OwnsEphemeralWorkspace);

            ServiceCollection services = new();
            services.AddLedgerDeskDesktop(
                workspaceOptions,
                _serilogLogger,
                _launchOptions.StartupLockTimeoutOverride);

            _serviceProvider = services.BuildServiceProvider(new ServiceProviderOptions
            {
                ValidateScopes = true,
                ValidateOnBuild = true
            });

            if (_launchOptions.SmokeTestMode)
            {
                ServiceCollectionExtensions.VerifySmokeTestComposition(_serviceProvider);
            }

            DesktopStartupCoordinator startupCoordinator = _serviceProvider.GetRequiredService<DesktopStartupCoordinator>();
            DesktopStartupOutcome startupOutcome = await startupCoordinator
                .ExecuteStartupAsync(shutdownCts.Token)
                .ConfigureAwait(true);

            if (Volatile.Read(ref _isShuttingDown) != 0)
            {
                return;
            }

            if (!startupOutcome.CanContinueToShell)
            {
                HandleBlockedStartup(startupOutcome, _launchOptions.SmokeTestMode);
                Shutdown(startupOutcome.ExitCode);
                return;
            }

            if (_launchOptions.SmokeTestMode)
            {
                if (_launchOptions.OwnsEphemeralWorkspace)
                {
                    ISqliteConnectionFactory connectionFactory = _serviceProvider.GetRequiredService<ISqliteConnectionFactory>();
                    if (startupOutcome.RegistryWasInitialized || connectionFactory.RegistryDatabaseExists())
                    {
                        throw new InvalidOperationException(
                            "Bare --smoke-test must not auto-create or initialize registry.db (DEC-P95-02).");
                    }
                }

                // Headless smoke-test: verify ViewModel diagnostics without flashing MainWindow or triggering Loaded double-refresh.
                MainWindowViewModel smokeViewModel = _serviceProvider.GetRequiredService<MainWindowViewModel>();
                smokeViewModel.ApplyStartupOutcome(startupOutcome);
                await smokeViewModel.RefreshStatusCommand.ExecuteAsync(shutdownCts.Token).ConfigureAwait(true);

                if (!smokeViewModel.IsReady)
                {
                    throw new InvalidOperationException("MainWindowViewModel failed to reach ready state during --smoke-test.");
                }

                _serilogLogger.Information(
                    "LedgerDesk WPF smoke test verified cleanly. Status={Status} Code={DiagnosticCode}",
                    startupOutcome.Status,
                    startupOutcome.DiagnosticCode);
                Shutdown(DesktopExitCodes.Success);
                return;
            }

            MainWindow mainWindow = _serviceProvider.GetRequiredService<MainWindow>();
            if (mainWindow.DataContext is MainWindowViewModel viewModel)
            {
                viewModel.ApplyStartupOutcome(startupOutcome);
            }

            MainWindow = mainWindow;
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            mainWindow.Show();
        }
        catch (OperationCanceledException) when (Volatile.Read(ref _isShuttingDown) != 0)
        {
            // Application is already shutting down cleanly.
        }
        catch (Exception ex)
        {
            string code = ex switch
            {
                ArgumentException => "CLI_INVALID_ARGUMENTS",
                UnsafeWorkspacePathException => "WORKSPACE_UNSAFE_PATH",
                _ => "STARTUP_UNEXPECTED_ERROR"
            };

            string? logDir = _serviceProvider?.GetService<SqliteWorkspaceOptions>()?.LogDirectory;
            DesktopStartupOutcome failureOutcome = DesktopStartupOutcome.GeneralError(code, logDir);

            if (_serilogLogger is not null)
            {
                _serilogLogger.Fatal(
                    "LedgerDesk WPF startup halted with failure code {FailureCode} ({ExceptionType}).",
                    code,
                    ex.GetType().Name);
            }
            else
            {
                Trace.TraceError($"LedgerDesk WPF startup failed before logging initialization ({code}: {ex.GetType().Name}).");
                Console.Error.WriteLine($"LedgerDesk startup failed ({code}).");
            }

            bool isSmokeTest = _launchOptions?.SmokeTestMode ?? smokeTestHint;
            HandleBlockedStartup(failureOutcome, isSmokeTest);
            Shutdown(failureOutcome.ExitCode);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            // Step 1: Stop new application database operations and cancel active startup/diagnostics tokens.
            Interlocked.Exchange(ref _isShuttingDown, 1);
            CancellationTokenSource? shutdownCts = Interlocked.Exchange(ref _shutdownCts, null);
            if (shutdownCts is not null)
            {
                try
                {
                    shutdownCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Already disposed.
                }
                finally
                {
                    shutdownCts.Dispose();
                }
            }

            // Step 2: Dispose owned DI services before clearing SQLite connection pools.
            ServiceProvider? provider = Interlocked.Exchange(ref _serviceProvider, null);
            provider?.Dispose();

            // Step 3: Clear SQLite connection pools AFTER service disposal so no live service can reopen handles.
            SqliteConnection.ClearAllPools();

            // Step 4: Flush and dispose Serilog (releases ledgerdesk-*.log file handles).
            Logger? logger = Interlocked.Exchange(ref _serilogLogger, null);
            logger?.Information("LedgerDesk WPF application exiting with code {ExitCode}.", e.ApplicationExitCode);
            logger?.Dispose();
            Log.CloseAndFlush();

            // Step 5: Delete ONLY an application-owned ephemeral --smoke-test directory after DB & log handles close.
            DesktopLaunchOptions.TryCleanupEphemeralWorkspace(_launchOptions);
        }
        finally
        {
            base.OnExit(e);
        }
    }

    private void HandleBlockedStartup(DesktopStartupOutcome outcome, bool smokeTestMode)
    {
        if (smokeTestMode)
        {
            _serilogLogger?.Warning(
                "LedgerDesk --smoke-test exiting with fail-closed code {ExitCode}. Status={Status} Code={DiagnosticCode}",
                outcome.ExitCode,
                outcome.Status,
                outcome.DiagnosticCode);
            return;
        }

        string title = outcome.Status switch
        {
            DesktopStartupStatus.WorkspaceLockUnavailable => "LedgerDesk — Workspace In Use",
            DesktopStartupStatus.ManualRecoveryRequired => "LedgerDesk — Manual Recovery Required",
            DesktopStartupStatus.RecoveryOrSchemaFailed => "LedgerDesk — Workspace Startup Error",
            _ => "LedgerDesk — Startup Error"
        };

        MessageBoxImage icon = outcome.Status == DesktopStartupStatus.WorkspaceLockUnavailable
            ? MessageBoxImage.Warning
            : MessageBoxImage.Error;

        MessageBox.Show(outcome.UserMessage, title, MessageBoxButton.OK, icon);
    }
}

