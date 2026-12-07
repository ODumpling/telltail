using System.Net;
using System.Net.Http.Json;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// Unknown <c>/api</c>, <c>/health</c>, <c>/hubs</c>, <c>/ingest</c> and <c>/v1</c> paths are 404 for every request:
/// CORS preflights too, which gRPC's catch-all for unknown services used to take (401 with an ingest challenge), with
/// keys required, with or without public keys (CORS) and a key or a cookie.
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
        var token = await CreateKey(new { title = "ingest", permissions = new[] { "ingest" } });
        await AssertNotFound(path, token);

        // With CORS on: a public key allows the page.
        await CreateKey(new { title = "web shop", @public = true, allowedOrigins = new[] { Page } });
        await AssertNotFound(path, token);
    }

    [Theory]
    [InlineData("/v1/logs")]
    [InlineData("/ingest/clef")]
    public async Task Preflights_to_ingest_endpoints_are_still_answered(string path)
    {
        var anonymous = _server.CreateClient();
        Assert.Equal(HttpStatusCode.Forbidden, (await anonymous.SendAsync(Preflight(path, "POST"), Ct)).StatusCode);

        await CreateKey(new { title = "web shop", @public = true, allowedOrigins = new[] { Page } });

        var response = await anonymous.SendAsync(Preflight(path, "POST"), Ct);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(Page, Header(response, "Access-Control-Allow-Origin"));
        Assert.Equal("POST", Header(response, "Access-Control-Allow-Methods"));
    }

    private async Task AssertNotFound(string path, string token)
    {
        var anonymous = _server.CreateClient();
        foreach (var (who, client, key) in new (string, HttpClient, string?)[]
        {
            ("anonymous", anonymous, null),
            ("ingest key", anonymous, token),
            ("unknown key", anonymous, "tt_not_a_key"),
            ("cookie", _admin, null),
        })
        {
            foreach (var (kind, request) in new[]
            {
                ("preflight POST", Preflight(path, "POST")),
                ("preflight GET", Preflight(path, "GET")),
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

    private async Task<string> CreateKey(object body)
    {
        var response = await _admin.PostAsJsonAsync("/api/apikeys", body, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<ApiKeyEndpoints.CreatedApiKey>(Ct))!.Token;
    }

    private static HttpRequestMessage Preflight(string path, string method)
    {
        var request = new HttpRequestMessage(HttpMethod.Options, path);
        request.Headers.Add("Origin", Page);
        request.Headers.Add("Access-Control-Request-Method", method);
        request.Headers.Add("Access-Control-Request-Headers", "content-type");
        return request;
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values) ? string.Join(",", values) : null;
}
