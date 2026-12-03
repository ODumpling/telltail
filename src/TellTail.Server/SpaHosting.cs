namespace TellTail.Server;

/// <summary>
/// Serves the built web app (web/ → wwwroot) with client-side routing fallback.
/// Unknown /api, /health and /ingest paths stay 404 instead of returning index.html.
/// </summary>
public static class SpaHosting
{
    public static WebApplication MapSpa(this WebApplication app)
    {
        app.UseDefaultFiles();
        app.UseStaticFiles();

        app.MapFallback($"{ApiEndpoints.Prefix}/{{**path}}", () => Results.NotFound());
        app.MapFallback("/health/{**path}", () => Results.NotFound());
        app.MapFallback("/ingest/{**path}", () => Results.NotFound());
        app.MapFallbackToFile("index.html");

        return app;
    }
}
