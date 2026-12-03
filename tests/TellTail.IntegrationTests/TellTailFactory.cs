using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace TellTail.IntegrationTests;

/// <summary>
/// Hosts the server in-memory with a throwaway web root holding a stub index.html,
/// so SPA hosting is testable without building web/, and a data folder in a temp dir.
/// Ingest API keys are optional unless <see cref="RequireApiKey"/> is set.
/// </summary>
public class TellTailFactory : WebApplicationFactory<Program>
{
    public const string IndexMarker = "<!-- telltail-test-index -->";

    private readonly string _webRoot = Directory.CreateTempSubdirectory("telltail-wwwroot-").FullName;
    private readonly bool _ownsDataPath;

    public TellTailFactory()
        : this(Directory.CreateTempSubdirectory("telltail-data-").FullName, ownsDataPath: true)
    {
    }

    /// <summary>Uses an existing data folder (left in place on dispose), e.g. to simulate a restart.</summary>
    public static TellTailFactory WithDataPath(string dataPath, bool requireApiKey = false) =>
        new(dataPath, ownsDataPath: false) { RequireApiKey = requireApiKey };

    private TellTailFactory(string dataPath, bool ownsDataPath)
    {
        DataPath = dataPath;
        _ownsDataPath = ownsDataPath;
        File.WriteAllText(Path.Combine(_webRoot, "index.html"), $"<!doctype html><html><body>{IndexMarker}</body></html>");
    }

    public string DataPath { get; }

    public bool RequireApiKey { get; init; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseWebRoot(_webRoot);
        builder.UseSetting("Storage:DataPath", DataPath);
        builder.UseSetting("Ingest:RequireApiKey", RequireApiKey ? "true" : "false");
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing)
        {
            return;
        }

        Directory.Delete(_webRoot, recursive: true);
        if (_ownsDataPath)
        {
            Directory.Delete(DataPath, recursive: true);
        }
    }
}
