using Microsoft.Extensions.Hosting.Systemd;
using Microsoft.Extensions.Hosting.WindowsServices;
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

builder.AddServiceDefaults();
builder.AddEventStorage();
builder.AddIngestPipeline();
builder.AddMetadataStorage();
builder.AddApiKeyAuthentication();

var app = builder.Build();

app.MigrateMetadataStorage();

app.MapDefaultEndpoints();
app.UseAuthentication();
app.UseAuthorization();
app.MapApi();
app.MapSpa();

app.Run();

/// <summary>Entry point; public so integration tests can host it via WebApplicationFactory.</summary>
public partial class Program;
