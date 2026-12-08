using System.Net;
using System.Net.Http.Json;
using Grpc.AspNetCore.Server;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// Unknown <c>/api</c>, <c>/health</c>, <c>/hubs</c>, <c>/ingest</c> and <c>/v1</c> paths are 404 for every request:
/// CORS preflights too (with or without <c>Origin</c>), which gRPC's catch-all for unknown services used to take (401
/// with an ingest challenge), with keys required or optional, with or without public keys (CORS) and a key or a cookie.
/// </summary>
public sealed class UnknownPathTests : IAsyncDisposable
{
    private const string Page = "https://shop.example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TellTailFactory _server = TellTailFactory.With(new Dictionary<string, string> { ["Ingest:RequireApiKey"] = "true" });

    private readonly HttpClient _admin;

    public UnknownPathTests()
    {
        _admin = _server.CreateAuthenticatedClient();
    }

    public static TheoryData<string> Paths =>
    [
        "/api/nope",
        "/api/nope/deeper",
        "/health/nope",
        "/hubs/nope",
        "/ingest/nope",
        "/v1/unknown",
        "/v1development/nope",
    ];

    public ValueTask DisposeAsync() => _server.DisposeAsync();

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task Unknown_paths_are_404_for_preflights_options_and_gets(string path)
    {
        var token = await CreateKey(_admin, new { title = "ingest", permissions = new[] { "ingest" } });
        await AssertNotFound(_server, _admin, path, token);

        // With CORS on: a public key allows the page.
        await CreateKey(_admin, new { title = "web shop", @public = true, allowedOrigins = new[] { Page } });
        await AssertNotFound(_server, _admin, path, token);
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task Unknown_paths_are_404_with_keys_optional(string path)
    {
        // An unknown key is challenged even while keys are optional, so the catch-all answered it 401.
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["Ingest:RequireApiKey"] = "false" });
        var admin = server.CreateAuthenticatedClient();
        var token = await CreateKey(admin, new { title = "ingest", permissions = new[] { "ingest" } });
        await AssertNotFound(server, admin, path, token);

        await CreateKey(admin, new { title = "web shop", @public = true, allowedOrigins = new[] { Page } });
        await AssertNotFound(server, admin, path, token);
    }

    [Fact]
    public void Grpc_catch_alls_are_marked_for_the_preflight_policy()
    {
        // gRPC adds the global catch-all with the first MapGrpcService call only, so this fails if another gRPC
        // service is mapped before OtlpGrpcService (the global one would miss the marker and the ingest policy).
        var catchAlls = _server.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.GetParameter("unimplementedMethod") is not null)
            .ToList();

        // {unimplementedService}/{unimplementedMethod}, then {service}/{unimplementedMethod} for each OTLP service.
        Assert.Single(catchAlls, e => e.RoutePattern.GetParameter("unimplementedService") is not null);
        Assert.Equal(5, catchAlls.Count);
        Assert.All(catchAlls, e =>
        {
            Assert.NotNull(e.Metadata.GetMetadata<OtlpGrpc.UnimplementedPreflightPolicy.Unimplemented>());
            Assert.Empty(e.Metadata.OfType<GrpcMethodMetadata>());
        });
    }

    [Theory]
    [InlineData("/v1/logs")]
    [InlineData("/ingest/clef")]
    public async Task Preflights_to_ingest_endpoints_are_still_answered(string path)
    {
        var anonymous = _server.CreateClient();
        Assert.Equal(HttpStatusCode.Forbidden, (await anonymous.SendAsync(Preflight(path, "POST"), Ct)).StatusCode);

        await CreateKey(_admin, new { title = "web shop", @public = true, allowedOrigins = new[] { Page } });

        var response = await anonymous.SendAsync(Preflight(path, "POST"), Ct);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(Page, Header(response, "Access-Control-Allow-Origin"));
        Assert.Equal("POST", Header(response, "Access-Control-Allow-Methods"));
    }

    public static TheoryData<string> WebAppPaths => ["/", "/events", "/foo/bar", "/nope.Service/Method", "/a/b/c", "/missing.js"];

    [Theory]
    [MemberData(nameof(WebAppPaths))]
    public async Task Web_app_paths_answer_anonymous_clients_as_signed_in_ones(string path)
    {
        // No endpoint takes these (the web app serves GET and HEAD), so they fell to the sign-in policy: 401.
        // With CORS on (a public key allows the page), so a preflight answered here could carry its headers.
        await CreateKey(_admin, new { title = "web shop", @public = true, allowedOrigins = new[] { Page } });
        var anonymous = _server.CreateClient();
        foreach (var (kind, method, preflight) in new[]
        {
            ("GET", HttpMethod.Get, false),
            ("HEAD", HttpMethod.Head, false),
            ("OPTIONS", HttpMethod.Options, false),
            ("preflight", HttpMethod.Options, true),
            ("POST", HttpMethod.Post, false),
            ("DELETE", HttpMethod.Delete, false),
        })
        {
            HttpRequestMessage Request() => preflight ? Preflight(path, "POST") : new HttpRequestMessage(method, path);
            var signedIn = await _admin.SendAsync(Request(), Ct);
            var response = await anonymous.SendAsync(Request(), Ct);
            Assert.True(response.StatusCode == signedIn.StatusCode, $"{kind} {path}: {(int)response.StatusCode}, signed in {(int)signedIn.StatusCode}");
            Assert.NotEqual(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Empty(response.Headers.WwwAuthenticate);
            Assert.Null(Header(response, "Access-Control-Allow-Origin"));

            var expected = (kind, path) switch
            {
                ("GET" or "HEAD", "/missing.js") => HttpStatusCode.NotFound,
                ("GET" or "HEAD", _) => HttpStatusCode.OK,
                // Two segments: gRPC's global catch-all for unknown services is a candidate, so routing finds no endpoint.
                (_, "/foo/bar" or "/nope.Service/Method") => HttpStatusCode.NotFound,
                _ => HttpStatusCode.MethodNotAllowed,
            };
            Assert.True(response.StatusCode == expected, $"{kind} {path}: {(int)response.StatusCode}, expected {(int)expected}");
            if (expected == HttpStatusCode.MethodNotAllowed)
            {
                Assert.Equal(["GET", "HEAD"], response.Content.Headers.Allow);
            }
        }
    }

    [Theory]
    [InlineData("POST", "application/grpc", HttpStatusCode.NotFound)]
    [InlineData("POST", "application/grpc+proto", HttpStatusCode.NotFound)]
    [InlineData("POST", "Application/GRPC; charset=utf-8", HttpStatusCode.NotFound)]
    [InlineData("POST", "application/grpcish", HttpStatusCode.MethodNotAllowed)]
    [InlineData("POST", "application/grpc-web", HttpStatusCode.MethodNotAllowed)]
    [InlineData("PUT", "application/grpc", HttpStatusCode.MethodNotAllowed)]
    [InlineData("POST", "application/json", HttpStatusCode.MethodNotAllowed)]
    public async Task A_grpc_call_to_a_web_app_path_is_404(string method, string contentType, HttpStatusCode expected)
    {
        // 404 reads as Unimplemented to a gRPC client (405 as Unknown); only a gRPC POST gets it.
        foreach (var (who, client) in new[] { ("anonymous", _server.CreateClient()), ("signed in", _admin) })
        {
            var request = new HttpRequestMessage(new HttpMethod(method), "/events") { Content = new ByteArrayContent([]) };
            request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            var response = await client.SendAsync(request, Ct);
            Assert.True(response.StatusCode == expected, $"{method} {contentType} ({who}): {(int)response.StatusCode}");
        }
    }

    [Fact]
    public async Task Endpoints_still_need_a_sign_in_or_a_key()
    {
        var anonymous = _server.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/dashboards", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("/api/dashboards", new { title = "x" }, Ct)).StatusCode);

        // gRPC's routes are the only ones at the root besides the web app's. They reach gRPC endpoints with the ingest policy
        // (keys required here), not routing's 405 or no endpoint: Export for any method or content type, the catch-all for
        // unknown services on a gRPC POST.
        var export = "/" + OtlpGrpc.ExportLogs.FullName.TrimStart('/');
        foreach (var (method, path, contentType) in new[]
        {
            (HttpMethod.Post, export, "application/json"),
            (HttpMethod.Put, export, "application/grpc"),
            (HttpMethod.Post, "/foo/bar", "application/grpc"),
        })
        {
            var request = new HttpRequestMessage(method, path) { Content = new ByteArrayContent([]) };
            request.Content.Headers.ContentType = new(contentType);
            var response = await anonymous.SendAsync(request, Ct);
            Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"{method} {path} {contentType}: {(int)response.StatusCode}");
        }
    }

    private static async Task AssertNotFound(TellTailFactory server, HttpClient admin, string path, string token)
    {
        var anonymous = server.CreateClient();
        var readKey = await CreateKey(admin, new { title = "reader " + Guid.NewGuid().ToString("N"), permissions = new[] { "read" } });
        foreach (var (who, client, key) in new (string, HttpClient, string?)[]
        {
            ("anonymous", anonymous, null),
            ("ingest key", anonymous, token),
            ("read key", anonymous, readKey),
            ("unknown key", anonymous, "tt_not_a_key"),
            ("cookie", admin, null),
        })
        {
            foreach (var (kind, request) in new[]
            {
                ("preflight POST", Preflight(path, "POST")),
                ("preflight GET", Preflight(path, "GET")),
                ("preflight without Origin", Preflight(path, "POST", origin: null)),
                ("OPTIONS", new HttpRequestMessage(HttpMethod.Options, path)),
                ("GET", new HttpRequestMessage(HttpMethod.Get, path)),
            })
            {
                if (key is not null)
                {
                    request.Headers.Authorization = new("Bearer", key);
                }

                var response = await client.SendAsync(request, Ct);
                Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{kind} {path} ({who}): {(int)response.StatusCode}");
                Assert.Null(Header(response, "Access-Control-Allow-Origin"));
                Assert.Empty(response.Headers.WwwAuthenticate);
            }
        }
    }

    private static async Task<string> CreateKey(HttpClient admin, object body)
    {
        var response = await admin.PostAsJsonAsync("/api/apikeys", body, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<ApiKeyEndpoints.CreatedApiKey>(Ct))!.Token;
    }

    private static HttpRequestMessage Preflight(string path, string method, string? origin = Page)
    {
        var request = new HttpRequestMessage(HttpMethod.Options, path);
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        request.Headers.Add("Access-Control-Request-Method", method);
        request.Headers.Add("Access-Control-Request-Headers", "content-type");
        return request;
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values) ? string.Join(",", values) : null;
}
