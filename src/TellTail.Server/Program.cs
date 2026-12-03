using TellTail.Server;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.AddEventStorage();

var app = builder.Build();

app.MapDefaultEndpoints();
app.MapApi();
app.MapSpa();

app.Run();

/// <summary>Entry point; public so integration tests can host it via WebApplicationFactory.</summary>
public partial class Program;
