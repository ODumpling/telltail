namespace TellTail.Server;

/// <summary>
/// Serves the built web app (web/ → wwwroot) with client-side routing fallback; the shell and assets are public
/// (the app itself asks the API whether to show setup or login).
/// Unknown /api, /health, /hubs, /ingest, /v1 and /v1development (OTLP) paths stay 404 instead of returning index.html.
/// </summary>
public static class SpaHosting
{
    /// <summary>Static files; call before authorization so assets never need a sign-in.</summary>
    public static WebApplication UseSpaFiles(this WebApplication app)
    {
        app.UseDefaultFiles();
        app.UseStaticFiles();
        return app;
    }

    public static WebApplication MapSpa(this WebApplication app)
    {
        app.MapFallback($"{ApiEndpoints.Prefix}/{{**path}}", () => Results.NotFound()).AllowAnonymous();
        app.MapFallback("/health/{**path}", () => Results.NotFound()).AllowAnonymous();
        app.MapFallback("/hubs/{**path}", () => Results.NotFound()).AllowAnonymous();
        app.MapFallback("/ingest/{**path}", () => Results.NotFound()).AllowAnonymous();
        app.MapFallback($"{OtlpEndpoints.Prefix}/{{**path}}", () => Results.NotFound()).AllowAnonymous();
        app.MapFallback($"{OtlpEndpoints.ProfilesPrefix}/{{**path}}", () => Results.NotFound()).AllowAnonymous();
        app.MapFallbackToFile("index.html").AllowAnonymous();

        return app;
    }
}
