using Microsoft.Extensions.Options;

namespace TellTail.Server;

/// <summary>
/// <c>Auth:RequireHttps</c>: plain-HTTP requests are redirected to HTTPS (or refused when no HTTPS port is known),
/// HTTPS responses carry HSTS, and the sign-in cookies are only ever sent over HTTPS. Ingest (API keys, the cleartext
/// gRPC listener) and health probes are exempt: they never use the sign-in cookie.
/// </summary>
/// <remarks>
/// Behind a TLS-terminating proxy, TellTail sees HTTPS only with <c>ASPNETCORE_FORWARDEDHEADERS_ENABLED=true</c>;
/// otherwise every request looks like plain HTTP and is refused.
/// </remarks>
public static class HttpsRequirement
{
    public static IHostApplicationBuilder AddHttpsRequirement(this IHostApplicationBuilder builder)
    {
        if (RequiresHttps(builder.Configuration))
        {
            builder.Services.AddHsts(hsts => hsts.MaxAge = TimeSpan.FromDays(365));
        }

        return builder;
    }

    public static WebApplication UseHttpsRequirement(this WebApplication app)
    {
        if (!app.Services.GetRequiredService<IOptions<AuthOptions>>().Value.RequireHttps)
        {
            return app;
        }

        app.UseWhen(http => !IsExempt(http), https =>
        {
            https.UseHsts();
            // Redirects when it knows the HTTPS port (HTTPS_PORT, ASPNETCORE_HTTPS_PORTS or an https URL); else passes on.
            https.UseHttpsRedirection();
            https.Use(async (http, next) =>
            {
                if (!http.Request.IsHttps)
                {
                    await TypedResults.Problem(
                        statusCode: StatusCodes.Status403Forbidden,
                        title: "HTTPS required",
                        detail: "This server takes requests over HTTPS only (Auth:RequireHttps).").ExecuteAsync(http);
                    return;
                }

                await next(http);
            });
        });
        return app;
    }

    /// <summary>Whether <c>Auth:RequireHttps</c> is on.</summary>
    internal static bool RequiresHttps(IConfiguration configuration) =>
        configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>()?.RequireHttps == true;

    private static bool IsExempt(HttpContext http) =>
        ApiKeyAuthentication.IsIngestEndpoint(http) || http.Request.Path.StartsWithSegments("/health");
}
