using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TellTail.Core.Cluster;
using TellTail.Data.Users;
using TellTail.Server;
using static TellTail.Server.HttpCheckEndpoints;

namespace TellTail.IntegrationTests;

/// <summary>
/// HTTP checks (<c>/api/http-checks</c>, <see cref="HttpCheckRunner"/>, <see cref="HttpCheckScheduler"/>): Editors manage
/// them, every run is an event searchable with TQL, outcomes are told apart, the address guard applies to every
/// connection, header values are write-only, and only the leader runs checks on their schedule. Targets are local
/// Kestrel servers.
/// </summary>
public sealed class HttpCheckTests : IAsyncLifetime
{
    private static readonly Dictionary<string, string> Manual = new()
    {
        ["HttpChecks:Enabled"] = "false",
        ["HttpChecks:AllowLoopback"] = "true",
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private CheckTarget _target = null!;

    public async ValueTask InitializeAsync() => _target = await CheckTarget.StartAsync();

    public async ValueTask DisposeAsync()
    {
        await _target.DisposeAsync();
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task Editors_manage_checks_and_viewers_see_them_without_secrets()
    {
        await using var server = TellTailFactory.With(Manual);
        var editor = server.CreateAuthenticatedClient(Role.Editor);
        var viewer = server.CreateAuthenticatedClient(Role.Viewer);

        var created = await CreateAsync(editor, new
        {
            name = " Login API ",
            url = _target.Url + "/echo#top",
            method = "post",
            headers = new[] { new { name = "Authorization", value = "Bearer check-secret-token" }, new { name = "X-Env", value = "prod" } },
            body = """{"user":"body-only"}""",
            intervalSeconds = 30,
            timeoutSeconds = 5,
            expectedStatus = "200, 204-205",
            expectedBody = "probe",
            properties = new Dictionary<string, string> { ["Team"] = "identity" },
        });
        Assert.Equal(
            ("Login API", _target.Url + "/echo", "POST", "200,204-205", 30, 5, true, 1),
            (created.Name, created.Url, created.Method, created.ExpectedStatus, created.IntervalSeconds, created.TimeoutSeconds, created.Enabled, created.Version));
        Assert.Equal(["Authorization", "X-Env"], created.HeaderNames);
        Assert.Equal("""{"user":"body-only"}""", created.Body);
        Assert.Null(created.LastRun);

        // Viewers read, without header values or the body; they can't change or run checks.
        var listed = await viewer.GetStringAsync("/api/http-checks", Ct);
        Assert.DoesNotContain("check-secret-token", listed, StringComparison.Ordinal);
        Assert.DoesNotContain("body-only", listed, StringComparison.Ordinal);
        var seen = Assert.Single((await viewer.GetFromJsonAsync<List<HttpCheckDto>>("/api/http-checks", Ct))!);
        Assert.Equal((null, true), (seen.Body, seen.HasBody));
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/http-checks", new { name = "x", url = _target.Url }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync($"/api/http-checks/{created.Id}/run", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.DeleteAsync($"/api/http-checks/{created.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync($"/api/http-checks/{created.Id}", Ct)).StatusCode);

        // A header sent without a value keeps its saved value; one left out is removed.
        var updated = await editor.PutAsJsonAsync(
            $"/api/http-checks/{created.Id}",
            new { name = "Login API", url = _target.Url + "/echo", method = "POST", headers = new[] { new { name = "authorization", value = (string?)null } }, body = "{}", version = 1 },
            Ct);
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.Equal(["authorization"], (await updated.Content.ReadFromJsonAsync<HttpCheckDto>(Ct))!.HeaderNames);
        var run = await RunAsync(editor, created.Id);
        Assert.True(run.Success, run.Error);
        Assert.Equal("Bearer check-secret-token", _target.Requests.Last().Headers["Authorization"]);

        // An edit from an older version is refused.
        var stale = await editor.PutAsJsonAsync($"/api/http-checks/{created.Id}", new { name = "Login API", url = _target.Url, version = 1 }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        // Names are unique, ignoring case.
        var taken = await editor.PostAsJsonAsync("/api/http-checks", new { name = "login api", url = _target.Url }, Ct);
        Assert.Contains("Another check has this name.", await taken.Content.ReadAsStringAsync(Ct));

        Assert.Equal(HttpStatusCode.NoContent, (await editor.DeleteAsync($"/api/http-checks/{created.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await editor.GetAsync($"/api/http-checks/{created.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await editor.PostAsync($"/api/http-checks/{created.Id}/run", null, Ct)).StatusCode);
    }

    [Theory]
    [InlineData("url", "ftp://example.com/")]
    [InlineData("url", "http://user:pass@example.com/")]
    [InlineData("url", "http://169.254.169.254/latest")]
    [InlineData("method", "DELETE")]
    [InlineData("intervalSeconds", 5)]
    [InlineData("intervalSeconds", 86_401)]
    [InlineData("timeoutSeconds", 0)]
    [InlineData("timeoutSeconds", 61)]
    [InlineData("expectedStatus", "2xx")]
    [InlineData("expectedStatus", "299-200")]
    [InlineData("expectedStatus", "600")]
    [InlineData("body", "only with POST")]
    [InlineData("headers", "Host")]
    [InlineData("headers", "Bad Header")]
    [InlineData("properties", "Outcome")]
    [InlineData("expectedBody", "(unclosed")]
    [InlineData("contentType", "not a type")]
    public async Task Invalid_settings_are_refused_per_field(string field, object value)
    {
        await using var server = TellTailFactory.With(Manual);
        var editor = server.CreateAuthenticatedClient(Role.Editor);
        var body = new Dictionary<string, object?> { ["name"] = "Bad", ["url"] = "http://example.com/" };
        switch (field)
        {
            case "headers":
                body["headers"] = new[] { new { name = value, value = "x" } };
                break;
            case "properties":
                body["properties"] = new Dictionary<string, object> { [(string)value] = "x" };
                break;
            case "expectedBody":
                (body["expectedBody"], body["expectedBodyIsRegex"]) = (value, true);
                break;
            case "contentType":
                (body["method"], body["body"], body["contentType"]) = ("POST", "{}", value);
                break;
            default:
                body[field] = value;
                break;
        }

        var response = await editor.PostAsJsonAsync("/api/http-checks", body, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var errors = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors");
        Assert.True(errors.TryGetProperty(field, out _), $"{field}: {errors}");
    }

    [Fact]
    public async Task A_timeout_longer_than_the_interval_is_refused()
    {
        await using var server = TellTailFactory.With(Manual);
        var response = await server.CreateAuthenticatedClient().PostAsJsonAsync(
            "/api/http-checks", new { name = "x", url = "http://example.com/", intervalSeconds = 10, timeoutSeconds = 20 }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("no longer than the interval", await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Each_run_is_an_event_with_its_outcome()
    {
        await using var server = TellTailFactory.With(Manual);
        var admin = server.CreateAuthenticatedClient();
        var refused = $"http://127.0.0.1:{FreePort()}/";

        var cases = new (string Name, object Check, bool Success, string Outcome, int? Status)[]
        {
            ("ok", new { url = _target.Url + "/ok", expectedBody = "healthy", properties = new Dictionary<string, string> { ["Team"] = "ops" } }, true, "ok", 200),
            ("regex", new { url = _target.Url + "/ok", expectedBody = "status: (healthy|degraded)", expectedBodyIsRegex = true }, true, "ok", 200),
            ("head", new { url = _target.Url + "/ok", method = "HEAD" }, true, "ok", 200),
            ("down", new { url = _target.Url + "/fail" }, false, "status", 503),
            ("accepts 503", new { url = _target.Url + "/fail", expectedStatus = "500-599" }, true, "ok", 503),
            ("wrong body", new { url = _target.Url + "/ok", expectedBody = "ready" }, false, "body", 200),
            ("slow", new { url = _target.Url + "/slow", timeoutSeconds = 1 }, false, "timeout", null),
            ("refused", new { url = refused }, false, "connect", null),
            ("no such host", new { url = "http://telltail-check.invalid/" }, false, "dns", null),
        };

        foreach (var (name, check, success, outcome, status) in cases)
        {
            var id = (await CreateAsync(admin, Merge(new { name }, check))).Id;
            var result = await RunAsync(admin, id);
            Assert.True((success, outcome, status) == (result.Success, result.Outcome, result.StatusCode), $"{name}: {result.Outcome} {result.StatusCode} {result.Error}");
            Assert.Equal(success, result.Error is null);

            var e = Assert.Single(await EventsAsync(admin, $"CheckName = '{name}'"));
            Assert.Equal(success ? "Information" : "Error", e.Level);
            Assert.Equal(HttpCheckRunner.Service, e.Service);
            Assert.Equal(success ? HttpCheckRunner.SuccessTemplate : HttpCheckRunner.FailureTemplate, e.MessageTemplate);
            Assert.Equal(
                (id, name, name == "head" ? "HEAD" : "GET", success, outcome),
                (e.Attributes["CheckId"].GetInt32(), e.Attributes["CheckName"].GetString(), e.Attributes["Method"].GetString(),
                    e.Attributes["Success"].GetBoolean(), e.Attributes["Outcome"].GetString()));
            Assert.Equal(status, e.Attributes.TryGetValue("StatusCode", out var code) ? code.GetInt32() : null);
            Assert.True(e.Attributes["DurationMs"].GetInt32() >= 0);
            Assert.Equal(!success, e.Attributes.ContainsKey("Error"));
            Assert.False(e.Attributes.ContainsKey("CertificateExpiresInDays"));
        }

        var ok = Assert.Single(await EventsAsync(admin, "CheckName = 'ok'"));
        Assert.Equal("ops", ok.Attributes["Team"].GetString());
        Assert.Matches(@"^HTTP check ok OK: 200 in \d+ ms$", ok.Message);
        Assert.Equal("HTTP check down failed (status): Expected status 200-299, got 503.", Assert.Single(await EventsAsync(admin, "CheckName = 'down'")).Message);

        // TQL finds the failures; the list shows each check's latest result.
        Assert.Equal(["down", "no such host", "refused", "slow", "wrong body"], (await EventsAsync(admin, "@Service = 'telltail.httpcheck' and Success = false"))
            .Select(e => e.Attributes["CheckName"].GetString()).Order());
        var checks = (await admin.GetFromJsonAsync<List<HttpCheckDto>>("/api/http-checks", Ct))!;
        var down = checks.Single(c => c.Name == "down").LastRun!;
        Assert.Equal((false, "status", 503), (down.Success, down.Outcome, down.StatusCode));
        Assert.Equal("Expected status 200-299, got 503.", down.Error);
        Assert.True(checks.Single(c => c.Name == "ok").LastRun!.Success);
    }

    [Fact]
    public async Task Redirects_are_followed_only_when_asked_and_headers_stay_on_the_origin()
    {
        await using var server = TellTailFactory.With(Manual);
        var admin = server.CreateAuthenticatedClient();
        var secret = new[] { new { name = "X-Secret", value = "origin-only" } };

        var notFollowed = await CreateAsync(admin, new { name = "plain", url = _target.Url + "/redirect" });
        var result = await RunAsync(admin, notFollowed.Id);
        Assert.Equal(("status", 302), (result.Outcome, result.StatusCode));

        var followed = await CreateAsync(admin, new { name = "followed", url = _target.Url + "/redirect", followRedirects = true, headers = secret });
        result = await RunAsync(admin, followed.Id);
        Assert.Equal((true, 200), (result.Success, result.StatusCode));
        Assert.Equal("origin-only", _target.Requests.Last(r => r.Path == "/echo").Headers["X-Secret"]);

        // Another origin (localhost, not 127.0.0.1) doesn't get the check's headers.
        var away = await CreateAsync(admin, new { name = "away", url = _target.Url + "/redirect-away", followRedirects = true, headers = secret });
        Assert.True((await RunAsync(admin, away.Id)).Success);
        var request = _target.Requests.Last(r => r.Path == "/echo");
        Assert.StartsWith("localhost:", request.Host, StringComparison.Ordinal);
        Assert.False(request.Headers.ContainsKey("X-Secret"));

        var loop = await CreateAsync(admin, new { name = "loop", url = _target.Url + "/loop", followRedirects = true });
        result = await RunAsync(admin, loop.Id);
        Assert.Equal(("redirect", "More than 5 redirects."), (result.Outcome, result.Error));

        // POST becomes GET after a 303.
        var post = await CreateAsync(admin, new { name = "post", url = _target.Url + "/see-other", method = "POST", body = "{}", followRedirects = true });
        Assert.True((await RunAsync(admin, post.Id)).Success);
        Assert.Equal("GET", _target.Requests.Last(r => r.Path == "/echo").Method);
    }

    [Fact]
    public async Task Addresses_the_guard_blocks_fail_the_run_with_the_reason()
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["HttpChecks:Enabled"] = "false" });
        var admin = server.CreateAuthenticatedClient();

        // An IP address is checked when saving; a name when connecting (and on every redirect hop).
        var refused = await admin.PostAsJsonAsync("/api/http-checks", new { name = "ip", url = _target.Url + "/ok" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("HttpChecks:AllowLoopback", await refused.Content.ReadAsStringAsync(Ct));

        var check = await CreateAsync(admin, new { name = "local", url = $"http://localhost:{new Uri(_target.Url).Port}/ok" });
        var result = await RunAsync(admin, check.Id);
        Assert.Equal((false, "blocked", null), (result.Success, result.Outcome, result.StatusCode));
        Assert.Contains("set HttpChecks:AllowLoopback to allow it", result.Error);
        Assert.Equal("blocked", Assert.Single(await EventsAsync(admin, "CheckName = 'local'")).Attributes["Outcome"].GetString());
        Assert.DoesNotContain(_target.Requests, r => r.Path == "/ok");
    }

    [Fact]
    public async Task Untrusted_certificates_fail_with_tls_and_report_the_expiry()
    {
        await using var tls = await CheckTarget.StartAsync(https: true);
        await using var server = TellTailFactory.With(Manual);
        var admin = server.CreateAuthenticatedClient();

        var check = await CreateAsync(admin, new { name = "self-signed", url = tls.Url + "/ok" });
        var result = await RunAsync(admin, check.Id);
        Assert.Equal((false, "tls"), (result.Success, result.Outcome));
        Assert.Contains("isn't trusted", result.Error);
        Assert.InRange(result.CertificateExpiresInDays!.Value, 28, 30);
        var e = Assert.Single(await EventsAsync(admin, "CheckName = 'self-signed' and CertificateExpiresInDays < 31"));
        Assert.Equal("tls", e.Attributes["Outcome"].GetString());
    }

    [Fact]
    public async Task Only_the_leader_runs_checks_on_their_interval()
    {
        var election = new GatedLeaderElection();
        await using var server = TellTailFactory.With(
            new Dictionary<string, string> { ["HttpChecks:AllowLoopback"] = "true", ["HttpChecks:RefreshInterval"] = "00:00:00.200" },
            services => services.AddSingleton<ILeaderElection>(election));
        var admin = server.CreateAuthenticatedClient();
        await CreateAsync(admin, new { name = "scheduled", url = _target.Url + "/ok", intervalSeconds = 10, timeoutSeconds = 2 });
        await CreateAsync(admin, new { name = "off", url = _target.Url + "/fail", enabled = false });

        // Not the leader: nothing runs (a first run comes within 5 seconds).
        await Task.Delay(TimeSpan.FromSeconds(6), Ct);
        Assert.Empty(_target.Requests);

        election.Lead();
        await WaitUntilAsync(async () => (await EventsAsync(admin, "CheckName = 'scheduled'")).Count >= 2, TimeSpan.FromSeconds(30));
        Assert.Empty(await EventsAsync(admin, "CheckName = 'off'"));
        Assert.NotNull((await admin.GetFromJsonAsync<List<HttpCheckDto>>("/api/http-checks", Ct))!.Single(c => c.Name == "scheduled").LastRun);
    }

    private static async Task<HttpCheckDto> CreateAsync(HttpClient client, object check)
    {
        var response = await client.PostAsJsonAsync("/api/http-checks", check, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<HttpCheckDto>(Ct))!;
    }

    private static async Task<HttpCheckRunDto> RunAsync(HttpClient client, int id)
    {
        var response = await client.PostAsync($"/api/http-checks/{id}/run", null, Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<HttpCheckRunDto>(Ct))!;
    }

    private static async Task<List<EventDto>> EventsAsync(HttpClient client, string filter) =>
        (await client.GetFromJsonAsync<EventPageDto>($"/api/events?filter={Uri.EscapeDataString(filter)}", Ct))!.Events;

    private static Dictionary<string, object?> Merge(object a, object b)
    {
        var merged = JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(a))!;
        foreach (var (key, value) in JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(b))!)
        {
            merged[key] = value;
        }

        return merged;
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting");
            await Task.Delay(200, Ct);
        }
    }

    /// <summary>Leads only once <see cref="Lead"/> is called.</summary>
    private sealed class GatedLeaderElection : ILeaderElection
    {
        private readonly TaskCompletionSource _leading = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Lead() => _leading.TrySetResult();

        public async ValueTask<CancellationToken> WaitForLeadershipAsync(CancellationToken cancellationToken)
        {
            await _leading.Task.WaitAsync(cancellationToken);
            return CancellationToken.None;
        }
    }

    /// <summary>A local server checks run against, recording the requests it gets.</summary>
    private sealed class CheckTarget : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private CheckTarget(WebApplication app) => _app = app;

        public ConcurrentQueue<Seen> Requests { get; } = new();

        public string Url { get; private set; } = "";

        public static async Task<CheckTarget> StartAsync(bool https = false)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrelHttpsConfiguration();
            builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0, listen =>
            {
                if (https)
                {
                    listen.UseHttps(SelfSigned());
                }
            }));
            var app = builder.Build();
            var target = new CheckTarget(app);
            app.Use(async (http, next) =>
            {
                target.Requests.Enqueue(new Seen(
                    http.Request.Method, http.Request.Path, http.Request.Host.Value ?? "",
                    http.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase)));
                await next(http);
            });
            app.MapMethods("/ok", ["GET", "HEAD"], () => Results.Text("status: healthy"));
            app.MapGet("/fail", () => Results.Text("down", statusCode: 503));
            app.MapGet("/slow", async (CancellationToken ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
                return Results.Text("late");
            });
            app.MapGet("/redirect", () => Results.Redirect("/echo"));
            app.MapGet("/redirect-away", (HttpContext http) => Results.Redirect($"http://localhost:{http.Connection.LocalPort}/echo"));
            app.MapGet("/loop", () => Results.Redirect("/loop"));
            app.MapPost("/see-other", (HttpContext http) =>
            {
                http.Response.Headers.Location = "/echo";
                return Results.StatusCode(303);
            });
            app.MapMethods("/echo", ["GET", "POST"], () => Results.Text("probe"));
            await app.StartAsync();
            var port = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()).Port;
            target.Url = $"{(https ? "https" : "http")}://127.0.0.1:{port}";
            return target;
        }

        public async ValueTask DisposeAsync() => await _app.DisposeAsync();

        private static X509Certificate2 SelfSigned()
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=telltail-check-test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(names.Build());
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));

            // Windows' TLS stack needs a key it can load: round-trip through PKCS#12.
            return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null);
        }
    }

    private sealed record Seen(string Method, string Path, string Host, Dictionary<string, string> Headers);
}
