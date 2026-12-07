using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary><c>Auth:RequireHttps</c>: plain HTTP is redirected or refused, except for ingest and health probes.</summary>
public sealed class HttpsRequirementTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Plain_http_is_redirected_to_the_https_port()
    {
        await using var factory = TellTailFactory.With(new Dictionary<string, string> { ["Auth:RequireHttps"] = "true", ["HTTPS_PORT"] = "5443" });
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        foreach (var path in new[] { "/", "/events?x=1", "/api/version", "/hubs/tail/negotiate" })
        {
            var response = await client.GetAsync(path, Ct);
            Assert.Equal(HttpStatusCode.TemporaryRedirect, response.StatusCode);
            Assert.Equal(new Uri($"https://localhost:5443{path}"), response.Headers.Location);
        }

        // 307 keeps the method and body: a sign-in is sent again over HTTPS, not dropped.
        var login = await client.PostAsJsonAsync("/api/auth/login", new { userName = "admin", password = "x" }, Ct);
        Assert.Equal(HttpStatusCode.TemporaryRedirect, login.StatusCode);
    }

    // The one https port the server listens on, not counting TellTail's own OTLP/gRPC listener; none when ambiguous.
    [Theory]
    [InlineData(null, new[] { "http://[::]:80", "https://[::]:443" }, null, 443)]
    [InlineData(null, new[] { "http://[::]:80", "https://[::]:443", "https://[::]:4317" }, 4317, 443)]
    [InlineData(null, new[] { "http://[::]:80", "https://[::]:4317" }, 4317, null)]
    [InlineData(null, new[] { "https://[::]:443", "https://[::]:8443" }, null, null)]
    [InlineData(null, new[] { "https://127.0.0.1:443", "https://[::1]:443" }, null, 443)]
    [InlineData("5443", new[] { "https://[::]:443" }, null, 5443)]
    public void The_redirect_port_skips_the_grpc_listener(string? httpsPort, string[] addresses, int? grpcPort, int? expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["HTTPS_PORT"] = httpsPort }).Build();

        Assert.Equal(expected, HttpsRequirement.RedirectPort(configuration, addresses, grpcPort));
    }

    [Fact]
    public async Task Plain_http_is_refused_when_no_https_port_is_known()
    {
        await using var factory = TellTailFactory.With(new Dictionary<string, string> { ["Auth:RequireHttps"] = "true" });
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var response = await client.GetAsync("/api/version", Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("Auth:RequireHttps", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ingest_and_health_probes_stay_on_plain_http()
    {
        await using var factory = TellTailFactory.With(new Dictionary<string, string> { ["Auth:RequireHttps"] = "true" });
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready", Ct)).StatusCode);
        var events = new StringContent("""[{"message":"over http"}]""", Encoding.UTF8, "application/json");
        Assert.True((await client.PostAsync("/api/ingest/json", events, Ct)).IsSuccessStatusCode);
        var clef = new StringContent("""{"@t":"2026-01-01T00:00:00Z","@m":"over http"}""", Encoding.UTF8, "application/vnd.serilog.clef");
        Assert.True((await client.PostAsync("/ingest/clef", clef, Ct)).IsSuccessStatusCode);
        foreach (var path in new[] { "/v1/logs", "/v1/traces", "/v1/metrics" })
        {
            var otlp = new StringContent("{}", Encoding.UTF8, "application/json");
            Assert.True((await client.PostAsync(path, otlp, Ct)).IsSuccessStatusCode, path);
        }
    }

    [Fact]
    public async Task Over_https_the_sign_in_cookie_is_secure_and_hsts_is_sent()
    {
        await using var factory = TellTailFactory.With(new Dictionary<string, string> { ["Auth:RequireHttps"] = "true" });
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://logs.example.test") });
        client.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");

        var setup = await client.PostAsJsonAsync("/api/auth/setup", new { userName = "admin", password = TellTailFactory.AdminPassword }, Ct);

        Assert.Equal(HttpStatusCode.OK, setup.StatusCode);
        var cookie = Assert.Single(setup.Headers.GetValues("Set-Cookie"), c => c.StartsWith(UserAuthentication.CookieName + "=", StringComparison.Ordinal));
        Assert.Contains("; secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("max-age=31536000", Assert.Single(setup.Headers.GetValues("Strict-Transport-Security")), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/events", Ct)).StatusCode);
    }

    [Fact]
    public async Task Off_by_default()
    {
        await using var factory = new TellTailFactory();
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var response = await client.GetAsync("/api/version", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.Contains("Strict-Transport-Security"));
    }
}
