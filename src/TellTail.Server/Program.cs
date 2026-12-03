using Microsoft.Extensions.Hosting.Systemd;
using Microsoft.Extensions.Hosting.WindowsServices;
using TellTail.Alerts;
using TellTail.Server;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    // Services start in System32 (Windows) or / (systemd); resolve wwwroot and relative paths from the install folder.
    ContentRootPath = WindowsServiceHelpers.IsWindowsService() || SystemdHelpers.IsSystemdService() ? AppContext.BaseDirectory : null,
});

// No-ops unless running as a Windows service / systemd unit (Type=notify readiness, journald log format).
builder.Services.AddWindowsService();
builder.Services.AddSystemd();

if (MigrateCommand.Matches(args))
{
    using var cancel = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        cancel.Cancel();
    };
    return await MigrateCommand.RunAsync(args, builder.Configuration, builder.Environment.ContentRootPath, Console.Out, Console.Error, cancel.Token);
}

builder.AddServiceDefaults();
builder.AddCluster();
builder.AddEventStorage();
builder.AddIngestPipeline();
builder.AddOtlpGrpc();
builder.AddLiveTail();
builder.AddMetadataStorage();
builder.Services.AddAlerts();
builder.AddApiKeyAuthentication();
builder.AddUserAuthentication();

var app = builder.Build();

app.InitializeMetadata();

app.MapDefaultEndpoints();
app.UseSpaFiles();
app.UseCsrfProtection();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.MapApi();
app.MapLiveTail();
app.MapSpa();

app.Run();
return 0;

/// <summary>Entry point; public so integration tests can host it via WebApplicationFactory.</summary>
public partial class Program;
