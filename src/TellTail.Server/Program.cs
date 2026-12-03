using TellTail.Server;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.AddEventStorage();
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
