using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TellTail.Data.ApiKeys;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// Browser ingest: public keys (ingest only, bound to their origins, rate limited), CORS preflights for the ingest
/// endpoints, and secret keys left as they were.
/// </summary>
public sealed partial class BrowserIngestTests : IAsyncDisposable
{
    private const string Page = "https://shop.example.com";
    private const string ClientHeader = "X-Test-Client";
    private const string NoLengthHeader = "X-Test-No-Length";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TellTailFactory _server = TellTailFactory.With(
        new Dictionary<string, string> { ["Ingest:RequireApiKey"] = "true", ["Ingest:Browser:MaxBodyBytes"] = "4096" },
        services => services.AddSingleton<IStartupFilter>(new ClientFromHeader()));

    private readonly HttpClient _admin;
    private readonly HttpClient _client;

    public BrowserIngestTests()
    {
        _admin = _server.CreateAuthenticatedClient();
        _client = _server.CreateClient();
    }

    public ValueTask DisposeAsync() => _server.DisposeAsync();

    [Theory]
    [InlineData("""{"title":"x","public":true}""", "allowedOrigins")]
    [InlineData("""{"title":"x","public":true,"allowedOrigins":[]}""", "allowedOrigins")]
    [InlineData("""{"title":"x","public":true,"allowedOrigins":["*"]}""", "allowedOrigins")]
    [InlineData("""{"title":"x","public":true,"allowedOrigins":["https://*"]}""", "allowedOrigins")]
    [InlineData("""{"title":"x","public":true,"allowedOrigins":["null"]}""", "allowedOrigins")]
    [InlineData("""{"title":"x","public":true,"allowedOrigins":["https://*.com"]}""", "allowedOrigins")]
    [InlineData("""{"title":"x","public":true,"allowedOrigins":["https://*.10.0.0.1"]}""", "allowedOrigins")]
    [InlineData("""{"title":"x","public":true,"allowedOrigins":["https://*.github.io"]}""", "allowedOrigins")]
    [InlineData("""{"title":"x","public":true,"allowedOrigins":["https://shop.example.com/app"]}""", "allowedOrigins")]
    [InlineData("""{"title":"x","public":true,"allowedOrigins":["ftp://shop.example.com"]}""", "allowedOrigins")]
    [InlineData("""{"title":"x","public":true,"allowedOrigins":["shop.example.com"]}""", "allowedOrigins")]
    [InlineData("""{"title":"x","public":true,"allowedOrigins":["https://user@shop.example.com"]}""", "allowedOrigins")]
    [InlineData("""{"title":"x","public":true,"allowedOrigins":["https://shop.example.com:99999"]}""", "allowedOrigins")]
    [InlineData("""{"title":"x","public":true,"allowedOrigins":["https://shop.example.com"],"permissions":["ingest","read"]}""", "permissions")]
    [InlineData("""{"title":"x","public":true,"allowedOrigins":["https://shop.example.com"],"permissions":["read"]}""", "permissions")]
    [InlineData("""{"title":"x","public":true,"allowedOrigins":["https://shop.example.com"],"requestsPerMinute":0}""", "requestsPerMinute")]
    [InlineData("""{"title":"x","public":true,"allowedOrigins":["https://shop.example.com"],"clientRequestsPerMinute":2000000}""", "clientRequestsPerMinute")]
    [InlineData("""{"title":"x","allowedOrigins":["https://shop.example.com"]}""", "public")]
    [InlineData("""{"title":"x","public":false,"requestsPerMinute":10}""", "public")]
    public async Task Invalid_public_keys_are_rejected(string body, string field)
    {
        var response = await _admin.PostAsync("/api/apikeys", new StringContent(body, Encoding.UTF8, "application/json"), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.True(problem.GetProperty("errors").TryGetProperty(field, out _), await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task A_public_key_is_ingest_only_with_its_origins_normalized()
    {
        var (key, token) = await CreatePublicKey(
            ["HTTPS://Shop.Example.com/", "https://shop.example.com:443", "http://localhost:5173", "https://*.Example.org", "https://bücher.example"],
            requestsPerMinute: 500);

        Assert.StartsWith("tt_", token);
        Assert.True(key.Public);
        Assert.Equal(["ingest"], key.Permissions);
        Assert.Equal(["https://shop.example.com", "http://localhost:5173", "https://*.example.org", "https://xn--bcher-kva.example"], key.AllowedOrigins);
        Assert.Equal(500, key.RequestsPerMinute);
        Assert.Null(key.ClientRequestsPerMinute);

        var listed = await _admin.GetFromJsonAsync<List<ApiKeyEndpoints.ApiKeyDto>>("/api/apikeys", Ct);
        Assert.Contains(listed!, k => k.Id == key.Id && k.Public && k.AllowedOrigins.Count == 4);
    }

    [Theory]
    [InlineData("/v1/logs")]
    [InlineData("/v1/traces")]
    [InlineData("/ingest/clef")]
    [InlineData("/api/events/raw")]
    [InlineData("/api/ingest/json")]
    [InlineData("/ingest/gelf")]
    [InlineData("/V1/Logs/")]
    public async Task A_preflight_from_an_allowed_origin_is_answered_without_credentials(string path)
    {
        await CreatePublicKey([Page]);

        var response = await Preflight(path, Page, "content-type,authorization");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(Page, Header(response, "Access-Control-Allow-Origin"));
        Assert.Equal("POST", Header(response, "Access-Control-Allow-Methods"));
        var allowed = Header(response, "Access-Control-Allow-Headers")!.Split(',', StringSplitOptions.TrimEntries);
        Assert.Contains("Authorization", allowed);
        Assert.Contains("Content-Type", allowed);
        Assert.Contains("Content-Encoding", allowed);
        Assert.Contains("X-Seq-ApiKey", allowed);
        Assert.Equal("600", Header(response, "Access-Control-Max-Age"));
        Assert.Contains("Origin", response.Headers.Vary);
        Assert.Null(Header(response, "Access-Control-Allow-Credentials"));
    }

    [Theory]
    [InlineData("https://evil.example.net", "POST")]
    [InlineData("https://shop.example.com.evil.net", "POST")]
    [InlineData("http://shop.example.com", "POST")]
    [InlineData("https://shop.example.com:8443", "POST")]
    [InlineData("null", "POST")]
    [InlineData(Page, "PUT")]
    [InlineData(Page, "GET")]
    public async Task A_preflight_from_another_origin_or_for_another_method_is_refused(string origin, string method)
    {
        await CreatePublicKey([Page]);

        var response = await Preflight("/v1/traces", origin, "content-type", method);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Null(Header(response, "Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task Preflights_are_only_answered_for_ingest_endpoints()
    {
        await CreatePublicKey([Page]);

        foreach (var path in new[] { "/api/events", "/api/query", "/api/apikeys", "/v1/metrics", "/api/auth/login" })
        {
            var response = await Preflight(path, Page, "content-type");
            Assert.Null(Header(response, "Access-Control-Allow-Origin"));
            Assert.NotEqual(HttpStatusCode.NoContent, response.StatusCode);
        }
    }

    [Fact]
    public async Task A_preflight_sees_origins_added_changed_and_revoked_at_once()
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await Preflight("/v1/logs", Page, "content-type")).StatusCode);

        var (key, _) = await CreatePublicKey([Page]);
        Assert.Equal(HttpStatusCode.NoContent, (await Preflight("/v1/logs", Page, "content-type")).StatusCode);

        (await _admin.PutAsJsonAsync($"/api/apikeys/{key.Id}/browser", new { allowedOrigins = new[] { "https://other.example.com" } }, Ct)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, (await Preflight("/v1/logs", Page, "content-type")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Preflight("/v1/logs", "https://other.example.com", "content-type")).StatusCode);

        (await _admin.DeleteAsync($"/api/apikeys/{key.Id}", Ct)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, (await Preflight("/v1/logs", "https://other.example.com", "content-type")).StatusCode);
    }

    [Theory]
    [InlineData("https://app.example.com", true)]
    [InlineData("https://a.b.example.com", true)]
    [InlineData("https://APP.example.com", true)]
    [InlineData("https://app.example.com:443", true)]
    [InlineData("https://example.com", false)]
    [InlineData("https://evil-example.com", false)]
    [InlineData("https://evilexample.com", false)]
    [InlineData("https://app.example.com.evil.net", false)]
    [InlineData("http://app.example.com", false)]
    [InlineData("https://app.example.com:8443", false)]
    [InlineData("http://localhost:5173", true)]
    [InlineData("http://localhost", false)]
    [InlineData("http://localhost:5174", false)]
    [InlineData("https://shop.example.com", true)]
    [InlineData("null", false)]
    [InlineData("https://app.example.com/path", false)]
    public async Task A_public_key_only_ingests_from_its_origins(string origin, bool allowed)
    {
        var (_, token) = await CreatePublicKey(["https://*.example.com", "http://localhost:5173", Page]);

        var response = await SendLogs(token, origin);

        if (allowed)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(origin, Header(response, "Access-Control-Allow-Origin"));
            Assert.Contains("Origin", response.Headers.Vary);
        }
        else
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Null(Header(response, "Access-Control-Allow-Origin"));
        }

        Assert.Null(Header(response, "Access-Control-Allow-Credentials"));
    }

    [Theory]
    [InlineData("https://*.example.com", "https://x.example.com", true)]
    [InlineData("https://*.example.com", "https://example.com", false)]
    [InlineData("https://*.example.com", "https://xexample.com", false)]
    [InlineData("https://*.example.com", "https://x-example.com", false)]
    [InlineData("https://*.example.com", "https://x.example.com.", false)]
    [InlineData("https://*.example.com", "https://x.example.co", false)]
    [InlineData("https://*.example.com:8443", "https://x.example.com:8443", true)]
    [InlineData("https://*.example.com:8443", "https://x.example.com", false)]
    [InlineData("http://127.0.0.1:8080", "http://127.0.0.1:8080", true)]
    [InlineData("http://[::1]:8080", "http://[0:0::1]:8080", true)]
    [InlineData("https://shop.example.com", "https://shop.example.com:443", true)]
    [InlineData("https://shop.example.com", "https://shop.example.com:444", false)]
    [InlineData("https://shop.example.com", "https://*.example.com", false)]
    [InlineData("https://shop.example.com", "https://shop.example.com@evil.net", false)]
    [InlineData("https://shop.example.com", "", false)]
    public void Origins_match_exactly_or_as_subdomains(string pattern, string origin, bool matches)
    {
        Assert.True(AllowedOrigins.TryNormalize(pattern, out var normalized, out var error), error);
        Assert.Equal(matches, AllowedOrigins.Allows([normalized], origin));
    }

    // Subdomains of shared hosting and public suffixes belong to different owners: no wildcard directly on one.
    [Theory]
    [InlineData("https://*.github.io", false)]
    [InlineData("https://*.GitHub.io", false)]
    [InlineData("https://*.vercel.app", false)]
    [InlineData("https://*.ngrok-free.app", false)]
    [InlineData("https://*.azurewebsites.net:8443", false)]
    [InlineData("https://*.co.uk", false)]
    [InlineData("http://*.com.au", false)]
    [InlineData("https://shop.github.io", true)]
    [InlineData("https://*.shop.github.io", true)]
    [InlineData("https://shop.co.uk", true)]
    [InlineData("https://*.shop.co.uk", true)]
    [InlineData("https://*.s3.amazonaws.com", false)]
    [InlineData("https://*.app.github.dev", false)]
    [InlineData("https://*.r2.dev", false)]
    [InlineData("https://*.web.core.windows.net", false)]
    [InlineData("https://*.myshopify.com", false)]
    [InlineData("https://*.replit.app", false)]
    [InlineData("https://*.com.mx", false)]
    [InlineData("https://*.co.kr", false)]
    [InlineData("https://*.co.il", false)]
    [InlineData("https://*.notgithub.io", true)]
    [InlineData("https://*.mybucket.s3.amazonaws.com", true)]
    [InlineData("https://*.shop.com.mx", true)]
    public void Wildcards_on_shared_hosts_are_refused(string pattern, bool valid)
    {
        Assert.Equal(valid, AllowedOrigins.TryNormalize(pattern, out _, out var error));
        if (!valid)
        {
            Assert.Contains("shared", error);
        }
    }

    [Fact]
    public async Task A_public_key_without_an_origin_is_refused()
    {
        var (_, token) = await CreatePublicKey([Page]);

        var response = await SendLogs(token, origin: null);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("Origin", (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("detail").GetString());
    }

    [Theory]
    [InlineData("/api/ingest/json", """[{"message":"from a page"}]""", "application/json", HttpStatusCode.OK)]
    [InlineData("/ingest/clef", """{"@t":"2026-12-07T10:00:00Z","@mt":"from a page"}""", "text/plain", HttpStatusCode.Created)]
    [InlineData("/v1/traces", "{}", "application/json", HttpStatusCode.OK)]
    public async Task A_public_key_sends_to_the_http_ingest_endpoints(string path, string body, string contentType, HttpStatusCode expected)
    {
        var (_, token) = await CreatePublicKey([Page]);
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, contentType) };
        request.Headers.Authorization = new("Bearer", token);
        request.Headers.Add("Origin", Page);

        var response = await _client.SendAsync(request, Ct);

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(Page, Header(response, "Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task A_public_key_sends_no_metrics()
    {
        var (_, token) = await CreatePublicKey([Page]);

        var response = await SendTo("/v1/metrics", token, new StringContent("{}", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Null(Header(response, "Access-Control-Allow-Origin"));
        var preflight = await Preflight("/v1/metrics", Page, "content-type");
        Assert.NotEqual(HttpStatusCode.NoContent, preflight.StatusCode);
        Assert.Null(Header(preflight, "Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task A_public_key_sends_no_profiles()
    {
        var (_, token) = await CreatePublicKey([Page]);
        var otlp = new ByteArrayContent(Google.Protobuf.MessageExtensions.ToByteArray(ProfileIngestTests.Request("browser")));
        otlp.Headers.ContentType = new("application/x-protobuf");
        var pprof = new ByteArrayContent(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "cpu.pb.gz")));
        pprof.Headers.ContentType = new("application/octet-stream");

        foreach (var (path, content) in new (string, HttpContent)[] { ("/v1development/profiles", otlp), ("/ingest/pprof", pprof) })
        {
            var response = await SendTo(path, token, content);
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{path}: {response.StatusCode}");
            Assert.Null(Header(response, "Access-Control-Allow-Origin"));
            var preflight = await Preflight(path, Page, "content-type");
            Assert.NotEqual(HttpStatusCode.NoContent, preflight.StatusCode);
            Assert.Null(Header(preflight, "Access-Control-Allow-Origin"));
        }

        var grpc = await Assert.ThrowsAsync<Grpc.Core.RpcException>(() => OtlpGrpcTests.Invoker(_server).AsyncUnaryCall(
            OtlpGrpc.ExportProfiles, null, new(new() { { "authorization", $"Bearer {token}" }, { "origin", Page } }, cancellationToken: Ct),
            ProfileIngestTests.Request("browser")).ResponseAsync);
        Assert.Equal(Grpc.Core.StatusCode.PermissionDenied, grpc.StatusCode);

        var types = await _admin.GetFromJsonAsync<JsonElement>("/api/profiles/types", Ct);
        Assert.Empty(types.GetProperty("types").EnumerateArray());
    }

    [Fact]
    public async Task A_public_key_in_the_query_string_works_too()
    {
        // As navigator.sendBeacon sends it: no headers, a text body.
        var (_, token) = await CreatePublicKey([Page]);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/ingest/clef?apiKey={Uri.EscapeDataString(token)}")
        {
            Content = new StringContent("""{"@t":"2026-12-07T10:00:00Z","@mt":"beacon"}""", Encoding.UTF8, "text/plain"),
        };
        request.Headers.Add("Origin", Page);

        Assert.Equal(HttpStatusCode.Created, (await _client.SendAsync(request, Ct)).StatusCode);
    }

    [Fact]
    public async Task A_public_key_is_refused_on_every_read_endpoint()
    {
        var (_, token) = await CreatePublicKey([Page]);
        var reads = ReadEndpoints(_server).ToList();
        Assert.Contains(reads, r => r is { Method: "GET", Path: "/api/events" });
        Assert.Contains(reads, r => r is { Method: "POST", Path: "/api/query" });

        foreach (var (method, path) in reads)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            request.Headers.Authorization = new("Bearer", token);
            request.Headers.Add("Origin", Page);
            if (method == "POST")
            {
                request.Content = JsonContent.Create(new { query = "select count(*)" });
            }

            var response = await _client.SendAsync(request, Ct);
            Assert.True(response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized, $"{method} {path}: {response.StatusCode}");
            Assert.Null(Header(response, "Access-Control-Allow-Origin"));
        }
    }

    [Fact]
    public async Task A_public_key_never_reads_even_with_sign_in_off()
    {
        await using var open = TellTailFactory.With(new Dictionary<string, string> { ["Auth:Enabled"] = "false" });
        string token;
        await using (var scope = open.Services.CreateAsyncScope())
        {
            (_, token) = await scope.ServiceProvider.GetRequiredService<ApiKeyService>().CreateAsync(
                "page", null, new Dictionary<string, string>(), ApiKeyPermissions.Ingest, new BrowserAccess([Page], null, null), Ct);
        }

        var client = open.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/events", Ct)).StatusCode);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/events");
        request.Headers.Authorization = new("Bearer", token);
        request.Headers.Add("Origin", Page);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(request, Ct)).StatusCode);
    }

    [Fact]
    public async Task A_client_over_its_limit_gets_429_with_retry_after_while_others_go_on()
    {
        var (_, token) = await CreatePublicKey([Page], clientRequestsPerMinute: 2);

        Assert.Equal(HttpStatusCode.OK, (await SendLogs(token, Page, client: "203.0.113.1")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendLogs(token, Page, client: "203.0.113.1")).StatusCode);
        var limited = await SendLogs(token, Page, client: "203.0.113.1");

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.True(limited.Headers.RetryAfter?.Delta >= TimeSpan.FromSeconds(1));
        Assert.Equal(Page, Header(limited, "Access-Control-Allow-Origin"));
        Assert.Equal("Retry-After", Header(limited, "Access-Control-Expose-Headers"));
        Assert.Equal(HttpStatusCode.OK, (await SendLogs(token, Page, client: "203.0.113.2")).StatusCode);

        // An IPv6 client is its /64: a fresh address in it doesn't get a fresh allowance.
        Assert.Equal(HttpStatusCode.OK, (await SendLogs(token, Page, client: "2001:db8:1:2::1")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendLogs(token, Page, client: "2001:db8:1:2::2")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await SendLogs(token, Page, client: "2001:db8:1:2::3")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendLogs(token, Page, client: "2001:db8:1:3::1")).StatusCode);
    }

    [Fact]
    public async Task A_key_over_its_limit_gets_429_from_every_client_and_other_keys_go_on()
    {
        var (_, token) = await CreatePublicKey([Page], requestsPerMinute: 3);
        var (_, other) = await CreatePublicKey([Page]);

        for (var i = 1; i <= 3; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await SendLogs(token, Page, client: $"198.51.100.{i}")).StatusCode);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await SendLogs(token, Page, client: "198.51.100.4")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendLogs(other, Page, client: "198.51.100.4")).StatusCode);
    }

    [Fact]
    public async Task Refused_origins_take_nothing_from_the_limits()
    {
        var (_, token) = await CreatePublicKey([Page], clientRequestsPerMinute: 1);

        Assert.Equal(HttpStatusCode.Forbidden, (await SendLogs(token, "https://evil.example.net")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendLogs(token, origin: null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendLogs(token, Page)).StatusCode);
    }

    [Fact]
    public async Task A_public_key_body_over_the_cap_is_413()
    {
        var (_, token) = await CreatePublicKey([Page]);

        var response = await SendLogs(token, Page, body: $$"""{"resourceLogs":[],"padding":"{{new string('x', 5000)}}"}""");

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal(Page, Header(response, "Access-Control-Allow-Origin"));
    }

    // A small compressed body that decompresses past the cap (4096 bytes here) is refused too, whatever the host: the test
    // server has no request body size feature. 200 KB is under the server's own limits (OTLP 30 MB, GELF 1 MB).
    [Theory]
    [InlineData("/v1/logs", "application/json")]
    [InlineData("/ingest/gelf", "application/json")]
    public async Task A_public_key_body_decompressing_past_the_cap_is_413(string path, string contentType)
    {
        var (_, token) = await CreatePublicKey([Page]);
        var json = $$"""{"version":"1.1","host":"web","short_message":"{{new string('x', 200_000)}}","resourceLogs":[]}""";
        using var compressed = new MemoryStream();
        await using (var gzip = new GZipStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            await gzip.WriteAsync(Encoding.UTF8.GetBytes(json), Ct);
        }

        Assert.True(compressed.Length < 4096, $"{compressed.Length} bytes compressed");
        var content = new ByteArrayContent(compressed.ToArray());
        content.Headers.ContentType = new(contentType);
        content.Headers.ContentEncoding.Add("gzip");

        var response = await SendTo(path, token, content);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal(Page, Header(response, "Access-Control-Allow-Origin"));
    }

    // Without a Content-Length (chunked; here the server drops it) the length can't be checked up front: reading past the
    // cap is refused.
    [Theory]
    [InlineData("/v1/logs", "application/json")]
    [InlineData("/ingest/gelf", "application/json")]
    [InlineData("/ingest/clef", "application/vnd.serilog.clef")]
    [InlineData("/api/ingest/json", "application/json")]
    public async Task A_public_key_body_without_a_length_over_the_cap_is_413(string path, string contentType)
    {
        var (_, token) = await CreatePublicKey([Page]);
        var content = new StringContent($$"""[{"@m":"{{new string('x', 5000)}}"}]""");
        content.Headers.Add(NoLengthHeader, "1");
        content.Headers.ContentType = new(contentType);

        var response = await SendTo(path, token, content);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal(Page, Header(response, "Access-Control-Allow-Origin"));
    }

    // Development throws a bound body's errors past the endpoint (RouteHandlerOptions.ThrowOnBadRequest), where they lose
    // the CORS headers: the JSON endpoint reads its own body, so a page sees its 400 or 413 in every environment.
    [Theory]
    [InlineData(5000, HttpStatusCode.RequestEntityTooLarge)]
    [InlineData(-1, HttpStatusCode.BadRequest)]
    public async Task A_public_key_json_error_keeps_cors_when_bad_requests_throw(int padding, HttpStatusCode expected)
    {
        await using var server = TellTailFactory.With(
            new Dictionary<string, string> { ["Ingest:RequireApiKey"] = "true", ["Ingest:Browser:MaxBodyBytes"] = "4096" },
            services =>
            {
                services.AddSingleton<IStartupFilter>(new ClientFromHeader());
                services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);
            });
        var admin = server.CreateAuthenticatedClient();
        var created = await admin.PostAsJsonAsync("/api/apikeys", new { title = "web shop", @public = true, allowedOrigins = new[] { Page } }, Ct);
        var token = (await created.Content.ReadFromJsonAsync<ApiKeyEndpoints.CreatedApiKey>(Ct))!.Token;
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/ingest/json")
        {
            Content = new StringContent(padding < 0 ? """[{"message":""" : $$"""[{"message":"{{new string('x', padding)}}"}]""", Encoding.UTF8, "application/json"),
        };
        request.Content.Headers.Add(NoLengthHeader, "1");
        request.Headers.Authorization = new("Bearer", token);
        request.Headers.Add("Origin", Page);

        var response = await server.CreateClient().SendAsync(request, Ct);

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(Page, Header(response, "Access-Control-Allow-Origin"));
    }

    // More events than the ingest queue holds is refused by the endpoint while it builds them, so a page sees the 413.
    [Theory]
    [InlineData("/v1/logs", "application/json", """{"resourceLogs":[{"scopeLogs":[{"logRecords":[{"body":{"stringValue":"a"}},{"body":{"stringValue":"b"}},{"body":{"stringValue":"c"}}]}]}]}""")]
    [InlineData("/ingest/clef", "application/vnd.serilog.clef", "{\"@t\":\"2026-12-03T10:00:00Z\",\"@m\":\"a\"}\n{\"@t\":\"2026-12-03T10:00:00Z\",\"@m\":\"b\"}\n{\"@t\":\"2026-12-03T10:00:00Z\",\"@m\":\"c\"}\n")]
    [InlineData("/api/ingest/json", "application/json", """[{"message":"a"},{"message":"b"},{"message":"c"}]""")]
    public async Task A_public_key_request_of_more_events_than_the_queue_holds_is_413_with_cors(string path, string contentType, string body)
    {
        await using var server = TellTailFactory.With(
            new Dictionary<string, string> { ["Ingest:RequireApiKey"] = "true", ["Ingest:QueueCapacity"] = "2" },
            services => services.AddSingleton<IStartupFilter>(new ClientFromHeader()));
        var created = await server.CreateAuthenticatedClient().PostAsJsonAsync(
            "/api/apikeys", new { title = "web shop", @public = true, allowedOrigins = new[] { Page } }, Ct);
        var token = (await created.Content.ReadFromJsonAsync<ApiKeyEndpoints.CreatedApiKey>(Ct))!.Token;
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, contentType) };
        request.Headers.Authorization = new("Bearer", token);
        request.Headers.Add("Origin", Page);

        var response = await server.CreateClient().SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Contains("send at most 2 per request", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(Page, Header(response, "Access-Control-Allow-Origin"));
    }

    // The cap is a public key's: a secret key sends the same bodies.
    [Fact]
    public async Task A_secret_key_body_isnt_capped()
    {
        var created = await _admin.PostAsJsonAsync("/api/apikeys", new { title = "server" }, Ct);
        var token = (await created.Content.ReadFromJsonAsync<ApiKeyEndpoints.CreatedApiKey>(Ct))!.Token;
        var content = new StringContent($$"""{"@t":"2026-01-01T00:00:00Z","@m":"{{new string('x', 5000)}}"}""");
        content.Headers.Add(NoLengthHeader, "1");
        content.Headers.ContentType = new("application/vnd.serilog.clef");

        var response = await SendTo("/ingest/clef", token, content);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task Secret_keys_are_unaffected_and_get_no_cors_headers()
    {
        var created = await _admin.PostAsJsonAsync("/api/apikeys", new { title = "server" }, Ct);
        var token = (await created.Content.ReadFromJsonAsync<ApiKeyEndpoints.CreatedApiKey>(Ct))!.Token;

        foreach (var origin in new[] { Page, null })
        {
            var response = await SendLogs(token, origin, body: $$"""{"resourceLogs":[],"padding":"{{new string('x', 5000)}}"}""");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Null(Header(response, "Access-Control-Allow-Origin"));
        }

        // Nor do requests without a key, or preflights while no public key allows the origin.
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendLogs(token: null, Page)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Preflight("/v1/logs", Page, "authorization")).StatusCode);
    }

    [Fact]
    public async Task Ingest_with_a_public_key_needs_no_csrf_header_even_with_the_sign_in_cookie()
    {
        var (_, token) = await CreatePublicKey([Page]);
        var browser = _server.CreateAuthenticatedClient();
        browser.DefaultRequestHeaders.Remove(UserAuthentication.CsrfHeader);

        Assert.Equal(HttpStatusCode.OK, (await SendLogs(token, Page, http: browser)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsJsonAsync("/api/apikeys", new { title = "csrf" }, Ct)).StatusCode);
    }

    [Fact]
    public async Task Browser_settings_are_saved_for_public_keys_only()
    {
        var (key, token) = await CreatePublicKey([Page]);

        var saved = await _admin.PutAsJsonAsync(
            $"/api/apikeys/{key.Id}/browser",
            new { allowedOrigins = new[] { "https://new.example.com" }, requestsPerMinute = 100, clientRequestsPerMinute = 10 },
            Ct);
        saved.EnsureSuccessStatusCode();
        var dto = (await saved.Content.ReadFromJsonAsync<ApiKeyEndpoints.ApiKeyDto>(Ct))!;
        Assert.Equal(["https://new.example.com"], dto.AllowedOrigins);
        Assert.Equal((100, 10), (dto.RequestsPerMinute, dto.ClientRequestsPerMinute));
        Assert.Equal(HttpStatusCode.Forbidden, (await SendLogs(token, Page)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendLogs(token, "https://new.example.com")).StatusCode);

        Assert.Equal(
            HttpStatusCode.BadRequest,
            (await _admin.PutAsJsonAsync($"/api/apikeys/{key.Id}/browser", new { allowedOrigins = Array.Empty<string>() }, Ct)).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await _admin.PutAsJsonAsync("/api/apikeys/999999/browser", new { allowedOrigins = new[] { Page } }, Ct)).StatusCode);

        var secret = await _admin.PostAsJsonAsync("/api/apikeys", new { title = "server" }, Ct);
        var secretId = (await secret.Content.ReadFromJsonAsync<ApiKeyEndpoints.CreatedApiKey>(Ct))!.ApiKey.Id;
        Assert.Equal(
            HttpStatusCode.Conflict,
            (await _admin.PutAsJsonAsync($"/api/apikeys/{secretId}/browser", new { allowedOrigins = new[] { Page } }, Ct)).StatusCode);

        (await _admin.DeleteAsync($"/api/apikeys/{key.Id}", Ct)).EnsureSuccessStatusCode();
        Assert.Equal(
            HttpStatusCode.Conflict,
            (await _admin.PutAsJsonAsync($"/api/apikeys/{key.Id}/browser", new { allowedOrigins = new[] { Page } }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendLogs(token, "https://new.example.com")).StatusCode);
    }

    [Fact]
    public async Task Only_admins_save_browser_settings()
    {
        var (key, _) = await CreatePublicKey([Page]);
        var editor = _server.CreateAuthenticatedClient(TellTail.Data.Users.Role.Editor);

        var response = await editor.PutAsJsonAsync($"/api/apikeys/{key.Id}/browser", new { allowedOrigins = new[] { "https://evil.example.net" } }, Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    // A key's own origins are parsed once, and again when they change (the key is read from the store each request).
    [Fact]
    public void A_key_s_origins_are_parsed_again_when_they_change()
    {
        var origins = new PublicKeyOrigins(_ => Task.FromResult<IReadOnlyList<string>>([]), TimeProvider.System, NullLogger.Instance);
        var key = new ApiKey { Id = 7, Title = "web shop", TokenHash = "", TokenPrefix = "", IsPublic = true, AllowedOrigins = [Page] };

        Assert.True(origins.KeyAllows(key, Page));
        Assert.False(origins.KeyAllows(key, "https://other.example.com"));

        key = new ApiKey { Id = 7, Title = "web shop", TokenHash = "", TokenPrefix = "", IsPublic = true, AllowedOrigins = ["https://other.example.com"] };
        Assert.False(origins.KeyAllows(key, Page));
        Assert.True(origins.KeyAllows(key, "https://other.example.com"));
    }

    [Fact]
    public async Task Preflight_origins_wait_for_the_first_load_which_fails_without_any_to_keep()
    {
        var (origins, load, _, _) = Origins();
        load.Fail = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => origins.AnyAllowsAsync(Page, Ct));

        load.Fail = false;
        Assert.True(await origins.AnyAllowsAsync(Page, Ct));
        Assert.Equal(2, load.Calls);
    }

    [Fact]
    public async Task Expired_preflight_origins_answer_at_once_while_one_request_reloads_them()
    {
        var (origins, load, time, _) = Origins();
        Assert.True(await origins.AnyAllowsAsync(Page, Ct));

        time.Advance(PublicKeyOrigins.Lifetime + TimeSpan.FromSeconds(1));
        load.Origins = [Other];
        load.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(await origins.AnyAllowsAsync(Page, Ct));
        Assert.True(await origins.AnyAllowsAsync(Page, Ct));
        await Eventually(() => Task.FromResult(load.Calls == 2));

        load.Gate.SetResult();
        await Eventually(async () => await origins.AnyAllowsAsync(Other, Ct));
        Assert.False(await origins.AnyAllowsAsync(Page, Ct));
        Assert.Equal(2, load.Calls);
    }

    [Fact]
    public async Task A_failed_reload_keeps_the_last_origins_and_is_tried_again_once_they_expire()
    {
        var (origins, load, time, warnings) = Origins();
        Assert.True(await origins.AnyAllowsAsync(Page, Ct));

        time.Advance(PublicKeyOrigins.Lifetime + TimeSpan.FromSeconds(1));
        load.Fail = true;
        Assert.True(await origins.AnyAllowsAsync(Page, Ct));
        await Eventually(() => Task.FromResult(warnings.Count == 1));

        // Kept, and not read again before they expire, even once the store is back.
        load.Fail = false;
        load.Origins = [Other];
        Assert.True(await origins.AnyAllowsAsync(Page, Ct));
        Assert.Equal(2, load.Calls);

        time.Advance(PublicKeyOrigins.Lifetime + TimeSpan.FromSeconds(1));
        Assert.True(await origins.AnyAllowsAsync(Page, Ct));
        await Eventually(async () => await origins.AnyAllowsAsync(Other, Ct));
        Assert.Equal(3, load.Calls);
    }

    [Fact]
    public async Task A_key_change_here_reads_the_origins_before_answering_keeping_the_last_if_that_fails()
    {
        var (origins, load, _, warnings) = Origins();
        Assert.True(await origins.AnyAllowsAsync(Page, Ct));

        load.Origins = [Other];
        origins.Invalidate();
        Assert.False(await origins.AnyAllowsAsync(Page, Ct));
        Assert.True(await origins.AnyAllowsAsync(Other, Ct));
        Assert.Equal(2, load.Calls);

        load.Fail = true;
        origins.Invalidate();
        Assert.True(await origins.AnyAllowsAsync(Other, Ct));
        Assert.True(await origins.AnyAllowsAsync(Other, Ct));
        Assert.Equal(3, load.Calls);
        Assert.Equal(1, warnings.Count);
    }

    private const string Other = "https://other.example.com";

    private static (PublicKeyOrigins Origins, OriginStore Load, ManualClock Time, WarningCounter Warnings) Origins()
    {
        var load = new OriginStore();
        var time = new ManualClock();
        var warnings = new WarningCounter();
        return (new PublicKeyOrigins(load.LoadAsync, time, warnings), load, time, warnings);
    }

    private static async Task Eventually(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out.");
            await Task.Delay(10, Ct);
        }
    }

    private async Task<(ApiKeyEndpoints.ApiKeyDto Key, string Token)> CreatePublicKey(
        string[] origins, int? requestsPerMinute = null, int? clientRequestsPerMinute = null)
    {
        var response = await _admin.PostAsJsonAsync(
            "/api/apikeys",
            new { title = "web shop", @public = true, allowedOrigins = origins, requestsPerMinute, clientRequestsPerMinute },
            Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        var created = (await response.Content.ReadFromJsonAsync<ApiKeyEndpoints.CreatedApiKey>(Ct))!;
        return (created.ApiKey, created.Token);
    }

    private Task<HttpResponseMessage> SendLogs(string? token, string? origin, string body = "{}", string? client = null, HttpClient? http = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/logs") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (token is not null)
        {
            request.Headers.Authorization = new("Bearer", token);
        }

        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        if (client is not null)
        {
            request.Headers.Add(ClientHeader, client);
        }

        return (http ?? _client).SendAsync(request, Ct);
    }

    private Task<HttpResponseMessage> SendTo(string path, string token, HttpContent content)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
        request.Headers.Authorization = new("Bearer", token);
        request.Headers.Add("Origin", Page);
        return _client.SendAsync(request, Ct);
    }

    private Task<HttpResponseMessage> Preflight(string path, string origin, string headers, string method = "POST")
    {
        var request = new HttpRequestMessage(HttpMethod.Options, path);
        request.Headers.Add("Origin", origin);
        request.Headers.Add("Access-Control-Request-Method", method);
        request.Headers.Add("Access-Control-Request-Headers", headers);
        return _client.SendAsync(request, Ct);
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values) ? string.Join(",", values) : null;

    /// <summary>Every endpoint that reads with <see cref="UserAuthentication.ReadPolicy"/> (users or read keys), its route values filled in.</summary>
    private static IEnumerable<(string Method, string Path)> ReadEndpoints(TellTailFactory server) =>
        server.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetOrderedMetadata<IAuthorizeData>().Any(a => a.Policy == UserAuthentication.ReadPolicy))
            .SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["GET"])
                .Select(m => (m, "/" + RouteValue().Replace(e.RoutePattern.RawText!.TrimStart('/'), "0123456789abcdef0123456789abcdef"))));

    [GeneratedRegex(@"\{[^}]*\}")]
    private static partial Regex RouteValue();


    /// <summary>The public keys' origins as the store holds them, for <see cref="PublicKeyOrigins"/>: can fail, or wait.</summary>
    private sealed class OriginStore
    {
        private int _calls;

        public volatile bool Fail;

        public volatile string[] Origins = [Page];

        public volatile TaskCompletionSource? Gate;

        public int Calls => Volatile.Read(ref _calls);

        public async Task<IReadOnlyList<string>> LoadAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            if (Gate is { } gate)
            {
                await gate.Task;
            }

            return Fail ? throw new InvalidOperationException("The store is down.") : Origins;
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    private sealed class WarningCounter : ILogger
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Interlocked.Increment(ref _count);
            }
        }
    }

    /// <summary>
    /// Takes the client address from <see cref="ClientHeader"/>, so tests can be different clients, and drops the
    /// Content-Length of a request with <see cref="NoLengthHeader"/> (as a chunked body has none).
    /// </summary>
    private sealed class ClientFromHeader : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((http, nextMiddleware) =>
            {
                if (http.Request.Headers[ClientHeader].ToString() is { Length: > 0 } address)
                {
                    http.Connection.RemoteIpAddress = IPAddress.Parse(address);
                }

                if (http.Request.Headers.ContainsKey(NoLengthHeader))
                {
                    http.Request.ContentLength = null;
                }

                return nextMiddleware(http);
            });
            next(app);
        };
    }
}
