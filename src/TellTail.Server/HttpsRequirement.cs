using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Extensions;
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

        // Read on first use: the server's addresses are known once it listens.
        var redirectPort = new Lazy<int?>(() => RedirectPort(
            app.Configuration,
            app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses ?? [],
            app.Services.GetService<OtlpGrpc.OtlpGrpcListener>()?.Port));
        app.UseWhen(http => !IsExempt(http), https =>
        {
            https.UseHsts();
            https.Use(async (http, next) =>
            {
                if (!http.Request.IsHttps && http.Request.Host.HasValue && redirectPort.Value is { } port)
                {
                    var request = http.Request;
                    var host = port == 443 ? new HostString(request.Host.Host) : new HostString(request.Host.Host, port);
                    http.Response.Redirect(UriHelper.BuildAbsolute("https", host, request.PathBase, request.Path, request.QueryString), permanent: false, preserveMethod: true);
                    return;
                }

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

    /// <summary>
    /// The HTTPS port to redirect to: <c>HTTPS_PORT</c> (or <c>ANCM_HTTPS_PORT</c>), else the one https port the server
    /// listens on, not counting TellTail's own OTLP/gRPC listener (it serves no pages); none when there are several.
    /// </summary>
    public static int? RedirectPort(IConfiguration configuration, IEnumerable<string> addresses, int? grpcPort)
    {
        if (int.TryParse(configuration["HTTPS_PORT"] ?? configuration["ANCM_HTTPS_PORT"], out var configured))
        {
            return configured;
        }

        var ports = addresses.Select(BindingAddress.Parse).Where(a => OtlpGrpc.IsHttps(a) && a.Port != grpcPort).Select(a => a.Port).Distinct().ToList();
        return ports.Count == 1 ? ports[0] : null;
    }

    /// <summary>Whether <c>Auth:RequireHttps</c> is on.</summary>
    internal static bool RequiresHttps(IConfiguration configuration) =>
        configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>()?.RequireHttps == true;

    private static bool IsExempt(HttpContext http) =>
        ApiKeyAuthentication.IsIngestEndpoint(http) || http.Request.Path.StartsWithSegments("/health");
}
