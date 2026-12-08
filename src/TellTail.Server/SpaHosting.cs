namespace TellTail.Server;

/// <summary>
/// Serves the built web app (web/ → wwwroot) with client-side routing fallback; the shell and assets are public
/// (the app itself asks the API whether to show setup or login).
/// Unknown /api, /health, /hubs, /ingest, /v1 and /v1development (OTLP) paths stay 404 instead of returning index.html.
/// </summary>
public static class SpaHosting
{
    // Routing's endpoint for a path whose endpoints don't take the request's method (HttpMethodMatcherPolicy); it
    // answers 405 with Allow and carries no metadata.
    private const string MethodNotAllowedEndpoint = "405 HTTP Method Not Supported";

    /// <summary>Static files; call before authorization so assets never need a sign-in.</summary>
    public static WebApplication UseSpaFiles(this WebApplication app)
    {
        app.UseDefaultFiles();
        app.UseStaticFiles();
        return app;
    }

    /// <summary>
    /// Answers requests no endpoint serves the same for everyone, before authorization: 404 when nothing matched (a
    /// missing file such as <c>/app.js</c>), and routing's 405 for a method the web app doesn't take (it serves
    /// <c>GET</c> and <c>HEAD</c>), <c>OPTIONS</c> and CORS preflights included (a gRPC call: 404, so Unimplemented).
    /// Without an endpoint policy they fell to the sign-in fallback policy, and anonymous clients got 401.
    /// </summary>
    /// <remarks>
    /// Unknown <c>/api</c>, <c>/health</c>, <c>/hubs</c>, <c>/ingest</c> and OTLP paths never get here: their 404
    /// fallbacks (<see cref="MapSpa"/>) take every method.
    /// </remarks>
    public static WebApplication UseUnservedPaths(this WebApplication app)
    {
        app.Use((context, next) =>
        {
            var endpoint = context.GetEndpoint();
            if (endpoint is null)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return Task.CompletedTask;
            }

            if (!IsMethodNotAllowed(endpoint))
            {
                return next(context);
            }

            // A gRPC call (OTLP/gRPC turned off) gets 404, which gRPC clients read as Unimplemented; 405 reads as Unknown.
            if (context.Request.ContentType?.StartsWith("application/grpc", StringComparison.OrdinalIgnoreCase) == true)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return Task.CompletedTask;
            }

            return endpoint.RequestDelegate!(context);
        });
        return app;
    }

    internal static bool IsMethodNotAllowed(Endpoint endpoint) =>
        endpoint is not RouteEndpoint && endpoint.RequestDelegate is not null && endpoint.Metadata.Count == 0
        && endpoint.DisplayName == MethodNotAllowedEndpoint;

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
