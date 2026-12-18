using Microsoft.Extensions.Hosting.Systemd;
using Microsoft.Extensions.Hosting.WindowsServices;
using TellTail.Alerts;
using TellTail.Server;

// Startup failures (e.g. a store not reachable) exit with code 1 instead of escaping Main: the runtime's crash
// abort cannot end PID 1 in a container, which then hangs at 100% CPU instead of being restarted.
WebApplication? app = null;
var exitCode = 0;
try
{
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions
    {
        Args = args,
        // Services start in System32 (Windows) or / (systemd); resolve wwwroot and relative paths from the install folder.
        ContentRootPath = WindowsServiceHelpers.IsWindowsService() || SystemdHelpers.IsSystemdService() ? AppContext.BaseDirectory : null,
    });

    // No-ops unless running as a Windows service / systemd unit (Type=notify readiness, journald log format).
    builder.Services.AddWindowsService();
    builder.Services.AddSystemd();

    if (MigrateCommand.Matches(args) || SnapshotCommand.Matches(args))
    {
        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancel.Cancel();
        };
        return MigrateCommand.Matches(args)
            ? await MigrateCommand.RunAsync(args, builder.Configuration, builder.Environment.ContentRootPath, Console.Out, Console.Error, cancel.Token)
            : await SnapshotCommand.RunAsync(args, builder.Configuration, builder.Environment.ContentRootPath, Console.Out, Console.Error, cancel.Token);
    }

    builder.AddServiceDefaults();
    builder.AddCluster();
    builder.AddPlugins();
    builder.AddEventStorage();
    builder.AddIngestPipeline();
    builder.AddSyslogIngest();
    builder.AddGelfIngest();
    builder.AddKafkaIngest();
    builder.AddS3Ingest();
    builder.AddOtlpGrpc();
    builder.AddLiveTail();
    builder.AddMetadataStorage();
    builder.Services.AddAlerts();
    builder.AddHttpChecks();
    builder.AddReports();
    builder.AddRollups();
    builder.AddAssistant();
    builder.AddTemplates();
    builder.AddMetadataBackups();
    builder.AddApiKeyAuthentication();
    builder.AddBrowserIngest();
    builder.AddUserAuthentication();
    builder.AddHttpsRequirement();

    app = builder.Build();

    app.InitializeMetadata();
    app.SecureKeyStorage();

    app.UseHttpsRequirement();
    app.MapDefaultEndpoints();
    app.UseSpaFiles();
    app.UseBrowserIngestPreflight();
    app.UseCsrfProtection();
    app.UseAuthentication();
    // Ends requests no endpoint serves (404, 405) before authorization, so nothing after it sees them: the public key
    // and rate-limit middleware below only act on endpoints. Move it if one of them starts handling such requests.
    app.UseUnservedPaths();
    app.UseAuthorization();
    app.UsePublicApiKeys();
    app.UseRateLimiter();
    app.UseAccessControl();
    app.MapApi();
    app.MapLiveTail();
    app.MapSpa();

    // Not app.Run(): it disposes the host (and its loggers) before the catch below could log.
    try
    {
        await app.StartAsync();
    }
    catch (OperationCanceledException) when (app.Lifetime.ApplicationStopping.IsCancellationRequested)
    {
        // Stopped (service stop, SIGTERM) while still starting: not a crash. Shut down normally below, so a
        // Windows service reports stopped before the process exits (else its recovery restarts it).
    }

    await app.WaitForShutdownAsync();
}
catch (Exception ex) when (ex is not HostAbortedException)
{
    if (app is null)
    {
        Console.Error.WriteLine($"TellTail stopped on an unhandled error: {ex}");
    }
    else
    {
        app.Logger.LogCritical(ex, "TellTail stopped on an unhandled error");
    }

    exitCode = 1;
}
finally
{
    if (app is not null)
    {
        try
        {
            await app.DisposeAsync();
        }
        catch (Exception ex)
        {
            // Not out of Main either (see above). The loggers may be disposed by now, but still write (the console one
            // directly) or drop it.
            try
            {
                app.Logger.LogCritical(Program.ShutdownFailed, ex, "TellTail failed to shut down cleanly");
            }
            catch (Exception)
            {
                Console.Error.WriteLine($"TellTail failed to shut down cleanly: {ex}");
            }

            exitCode = 1;
        }
    }
}

return exitCode;

/// <summary>Entry point; public so integration tests can host it via WebApplicationFactory.</summary>
public partial class Program
{
    /// <summary>Logged (critical) when disposing the app failed: the last thing it logs, nothing is disposed after it.</summary>
    internal static readonly EventId ShutdownFailed = new(2, nameof(ShutdownFailed));
}
