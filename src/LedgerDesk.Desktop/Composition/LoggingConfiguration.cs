using System.Globalization;
using System.IO;
using LedgerDesk.Domain.Common;
using LedgerDesk.Persistence.Configuration;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace LedgerDesk.Desktop.Composition;

/// <summary>
/// Configures local structured rolling-file logging via Serilog.
/// Never logs credentials, secrets, or sensitive customer financial payloads.
/// </summary>
public static class LoggingConfiguration
{
    public static Logger CreateLogger(SqliteWorkspaceOptions options)
    {
        Guard.NotNull(options);
        Directory.CreateDirectory(options.LogDirectory);

        string logFilePattern = Path.Combine(options.LogDirectory, "ledgerdesk-.log");

        return new LoggerConfiguration()
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .Enrich.WithProperty("Application", LedgerDeskConstants.ApplicationName)
            .WriteTo.Debug(
                outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {SourceContext} {Message:lj}{NewLine}{Exception}",
                formatProvider: CultureInfo.InvariantCulture)
            .WriteTo.File(
                path: logFilePattern,
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14,
                shared: false,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] [{SourceContext}] {Message:lj}{NewLine}{Exception}",
                formatProvider: CultureInfo.InvariantCulture)
            .CreateLogger();
    }
}

