using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Core.Events;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary><c>GET /api/properties</c>: autocomplete names and values sampled from the newest events, cached.</summary>
public sealed class PropertyCatalogTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Dictionary<string, string> NoCache = new() { ["Query:Properties:CacheDuration"] = "00:00:00" };

    [Fact]
    public async Task Lists_attribute_paths_resource_keys_and_common_values_from_hot_and_sealed_events()
    {
        await using var server = TellTailFactory.With(NoCache);
        var client = server.CreateAuthenticatedClient();
        await Post(client, """[{ "message": "old", "timestamp": "2026-12-03T09:00:00Z", "http.method": "GET", "Sealed": 1, "resource": { "host.name": "web-1" } }]""");
        await server.Services.GetRequiredService<DuckDbEventStore>().SealAsync(Ct);
        await Post(
            client,
            $$"""
            [
              { "message": "a", "http.method": "POST", "Customer": { "Tier": "gold", "a.b": true }, "Tags": ["x"], "Elapsed": 1.5,
                "Long": "{{new string('x', PropertyCatalog.MaxValueLength + 1)}}", "Lines": "a\nb", "Empty": "", "Missing": null,
                "resource": { "host.name": "web-2", "service.version": "1.2" } },
              { "message": "b", "http.method": "GET", "Customer": { "Tier": "gold" }, "Elapsed": 1.50, "Count": "1.5",
                "resource": { "host.name": "web-2" } }
            ]
            """);

        var catalog = await Get(client);

        Assert.Equal(3, catalog.GetProperty("sampled").GetInt32());
        var attributes = Attributes(catalog);
        // Most common first: http.method is on all three events; GET twice, so before POST.
        Assert.Equal(["http.method"], attributes[0].Path);
        Assert.Equal(["GET", "POST"], attributes[0].Values.Select(v => v.GetString()));
        Assert.Equal(["gold"], Values(attributes, "Customer", "Tier").Select(v => v.GetString()));
        Assert.Equal([true], Values(attributes, "Customer", "a.b").Select(v => v.GetBoolean()));
        Assert.Equal([1.5], Values(attributes, "Elapsed").Select(v => v.GetDouble())); // 1.5 and 1.50 are one value
        Assert.Equal(JsonValueKind.String, Assert.Single(Values(attributes, "Count")).ValueKind);
        Assert.Equal(["1"], Values(attributes, "Sealed").Select(v => v.GetRawText()));
        foreach (var noValues in new[] { "Customer", "Tags", "Long", "Lines", "Empty", "Missing" })
        {
            Assert.Empty(Values(attributes, noValues));
        }

        var resource = catalog.GetProperty("resource").EnumerateArray().ToDictionary(
            r => r.GetProperty("key").GetString()!, r => r.GetProperty("values").EnumerateArray().Select(v => v.GetString()).ToList());
        Assert.Equal(["host.name", "service.version"], resource.Keys);
        Assert.Equal(["web-2", "web-1"], resource["host.name"]);
    }

    [Fact]
    public async Task Samples_only_the_newest_events_and_limits_values_and_properties()
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string>(NoCache) { ["Query:Properties:SampleSize"] = "2" });
        var client = server.CreateAuthenticatedClient();
        var many = string.Join(", ", Enumerable.Range(0, PropertyCatalog.MaxProperties + 10).Select(i => $"\"K{i}\": {i}"));
        await Post(client, """[{ "message": "oldest", "timestamp": "2026-12-03T09:00:00Z", "Old": 1 }]""");
        await Post(client, $$"""[{ "message": "wide", "timestamp": "2026-12-03T10:00:00Z", {{many}} }]""");
        await Post(client, """[{ "message": "newest", "timestamp": "2026-12-03T11:00:00Z", "Aa": 1 }]""");

        var catalog = await Get(client);

        Assert.Equal(2, catalog.GetProperty("sampled").GetInt32());
        var attributes = Attributes(catalog);
        Assert.DoesNotContain(attributes, a => a.Path.SequenceEqual(["Old"]));
        Assert.Equal(PropertyCatalog.MaxProperties, attributes.Count);
        Assert.Contains(attributes, a => a.Path.SequenceEqual(["Aa"])); // ties sort by name
    }

    // Integers beyond 2^53 that round to the same double are different values (TQL compares them exactly).
    [Fact]
    public async Task Lists_large_integers_with_their_own_digits()
    {
        await using var server = TellTailFactory.With(NoCache);
        var client = server.CreateAuthenticatedClient();
        await Post(client, """[{ "message": "m", "N": 9007199254740993 }, { "message": "m", "N": 9007199254740992 }, { "message": "m", "N": 9007199254740993 }]""");

        var values = Values(Attributes(await Get(client)), "N").Select(v => v.GetRawText());

        Assert.Equal(["9007199254740993", "9007199254740992"], values);
    }

    [Fact]
    public async Task Lists_at_most_the_most_common_values_per_property()
    {
        await using var server = TellTailFactory.With(NoCache);
        var client = server.CreateAuthenticatedClient();
        // v0 once, v1 twice, ... v14 fifteen times.
        var events = Enumerable.Range(0, 15).SelectMany(i => Enumerable.Repeat($$"""{ "message": "m", "V": "v{{i}}" }""", i + 1));
        await Post(client, $"[{string.Join(", ", events)}]");

        var values = Values(Attributes(await Get(client)), "V").Select(v => v.GetString());

        Assert.Equal(Enumerable.Range(5, PropertyCatalog.MaxValues).Reverse().Select(i => $"v{i}"), values);
    }

    [Fact]
    public async Task Is_cached_server_side()
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["Query:Properties:CacheDuration"] = "01:00:00" });
        var client = server.CreateAuthenticatedClient();
        await Post(client, """[{ "message": "a", "First": 1 }]""");
        Assert.Single(Attributes(await Get(client)));

        await Post(client, """[{ "message": "b", "Second": 2 }]""");

        Assert.Equal(["First"], Assert.Single(Attributes(await Get(client))).Path);
    }

    [Fact]
    public async Task Needs_a_signed_in_user_or_a_read_key()
    {
        await using var server = new TellTailFactory();
        var admin = server.CreateAuthenticatedClient();
        var anonymous = server.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/properties", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await server.CreateAuthenticatedClient(Data.Users.Role.Viewer).GetAsync("/api/properties", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.SendAsync(WithKey(await CreateKey(admin, "read")), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await anonymous.SendAsync(WithKey(await CreateKey(admin, "ingest")), Ct)).StatusCode);
    }

    private sealed record Attribute(string[] Path, List<JsonElement> Values);

    private static List<Attribute> Attributes(JsonElement catalog) =>
        [.. catalog.GetProperty("attributes").EnumerateArray().Select(a => new Attribute(
            [.. a.GetProperty("path").EnumerateArray().Select(p => p.GetString()!)],
            [.. a.GetProperty("values").EnumerateArray()]))];

    private static List<JsonElement> Values(List<Attribute> attributes, params string[] path) =>
        Assert.Single(attributes, a => a.Path.SequenceEqual(path)).Values;

    private static async Task<JsonElement> Get(HttpClient client)
    {
        var response = await client.GetAsync("/api/properties", Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static async Task Post(HttpClient client, string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/api/ingest/json", content, Ct);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    private static async Task<string> CreateKey(HttpClient admin, string permission)
    {
        var response = await admin.PostAsJsonAsync("/api/apikeys", new { title = permission, permissions = new[] { permission } }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CreatedApiKeyDto>(Ct))!.Token;
    }

    private static HttpRequestMessage WithKey(string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/properties");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }
}
