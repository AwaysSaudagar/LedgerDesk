using System.Windows;
using LedgerDesk.Desktop.Composition;
using LedgerDesk.Desktop.ViewModels;
using LedgerDesk.Desktop.Views;
using LedgerDesk.Persistence.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using Serilog.Core;

namespace LedgerDesk.Desktop;

/// <summary>
/// WPF application entry point bootstrapping Serilog structured logging and the DI Composition Root.
/// </summary>
public partial class App : System.Windows.Application
{
    private ServiceProvider? _serviceProvider;
    private Logger? _serilogLogger;

    protected override async void OnStartup(StartupEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnStartup(e);

        bool smokeTestMode = e.Args.Any(arg =>
            string.Equals(arg, "--smoke-test", StringComparison.OrdinalIgnoreCase));

        SqliteWorkspaceOptions workspaceOptions = ResolveWorkspaceOptions(e.Args);
        _serilogLogger = LoggingConfiguration.CreateLogger(workspaceOptions);
        Log.Logger = _serilogLogger;

        try
        {
            _serilogLogger.Information(
                "Starting LedgerDesk WPF application. SmokeTestMode={SmokeTestMode}",
                smokeTestMode);

            ServiceCollection services = new();
            services.AddLedgerDeskDesktop(workspaceOptions, _serilogLogger);
            _serviceProvider = services.BuildServiceProvider(new ServiceProviderOptions
            {
                ValidateScopes = true,
                ValidateOnBuild = true
            });

            MainWindow mainWindow = _serviceProvider.GetRequiredService<MainWindow>();
            MainWindow = mainWindow;
            mainWindow.Show();

            if (smokeTestMode)
            {
                if (mainWindow.DataContext is MainWindowViewModel viewModel)
                {
                    await viewModel.RefreshStatusCommand.ExecuteAsync(null).ConfigureAwait(true);
                }

                _serilogLogger.Information("LedgerDesk WPF smoke launch verified cleanly. Shutting down.");
                Shutdown(0);
            }
        }
        catch (Exception ex)
        {
            _serilogLogger.Fatal(ex, "Unhandled exception during LedgerDesk WPF startup.");
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _serilogLogger?.Information("LedgerDesk WPF application exiting with code {ExitCode}.", e.ApplicationExitCode);
            _serviceProvider?.Dispose();
            _serilogLogger?.Dispose();
            Log.CloseAndFlush();
        }
        finally
        {
            base.OnExit(e);
        }
    }

    private static SqliteWorkspaceOptions ResolveWorkspaceOptions(string[] args)
    {
        string? workspaceOverride = GetArgumentValue(args, "--workspace-dir");
        string? logOverride = GetArgumentValue(args, "--log-dir");

        if (!string.IsNullOrWhiteSpace(workspaceOverride))
        {
            return new SqliteWorkspaceOptions(workspaceOverride, logOverride);
        }

        SqliteWorkspaceOptions defaults = SqliteWorkspaceOptions.CreateDefault();
        return string.IsNullOrWhiteSpace(logOverride)
            ? defaults
            : new SqliteWorkspaceOptions(defaults.WorkspaceRootDirectory, logOverride);
    }

    private static string? GetArgumentValue(string[] args, string flagName)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], flagName, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }
}

