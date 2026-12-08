using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>
/// <c>POST /api/query</c>: invalid queries and access. Results are <see cref="StorageConformanceTests{TBackend}"/>. Nothing
/// here ingests: the read key's count of the shared store is 0 whatever order the tests run in (tests that ingest are in
/// <see cref="QueryOpenEndTests"/>, with a store of their own).
/// </summary>
public sealed class AggregateQueryTests(TellTailFactory server) : IClassFixture<TellTailFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("select count(*) group by time(5)", "bucket width", 30, 1)]
    [InlineData("@Level = 'Error'", "Aggregate queries start with select", 0, 6)]
    [InlineData("", "Enter a query", 0, 0)]
    public async Task Invalid_query_is_400_with_position(string query, string message, int position, int length)
    {
        var response = await server.CreateAuthenticatedClient().PostAsJsonAsync("/api/query", new { query }, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Contains(message, problem.GetProperty("errors").GetProperty("query")[0].GetString(), StringComparison.Ordinal);
        Assert.Equal(position, problem.GetProperty("position").GetInt32());
        Assert.Equal(length, problem.GetProperty("length").GetInt32());
    }

    [Fact]
    public async Task Events_api_rejects_a_select_as_filter()
    {
        var response = await server.CreateAuthenticatedClient().GetAsync("/api/events?filter=" + Uri.EscapeDataString("select count(*)"), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("not a filter", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Api_key_with_read_permission_can_query()
    {
        var created = await (await server.CreateAuthenticatedClient().PostAsJsonAsync("/api/apikeys", new { title = "reader", permissions = new[] { "read" } }, Ct))
            .Content.ReadFromJsonAsync<JsonElement>(Ct);
        using var client = server.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/query") { Content = JsonContent.Create(new { query = "select count(*)" }) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", created.GetProperty("token").GetString());

        var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("[[0]]", (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("rows").GetRawText());
    }

}

/// <summary>Aggregates only read the segments that overlap the time range.</summary>
public sealed class AggregatePruningTests : IAsyncDisposable
{
    private readonly TellTailFactory _server = new();

    public async ValueTask DisposeAsync() => await _server.DisposeAsync();

    [Fact]
    public async Task Segments_outside_the_range_are_not_read()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = _server.CreateAuthenticatedClient();
        var store = _server.Services.GetRequiredService<DuckDbEventStore>();
        var old = await Seal(client, store, "2026-12-01T10:00:00Z", ct);
        await Seal(client, store, "2026-12-03T10:00:00Z", ct);

        // Reading a segment whose file is gone fails, so a successful query proves it was skipped.
        File.Delete(Path.Combine(_server.DataPath, old.Path));
        var response = await client.PostAsJsonAsync("/api/query", new { query = "select count(*)", from = "2026-12-02T00:00:00Z" }, ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("[[1]]", (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("rows").GetRawText());
    }

    private static async Task<SegmentInfo> Seal(HttpClient client, DuckDbEventStore store, string timestamp, CancellationToken ct)
    {
        (await client.PostAsJsonAsync("/api/ingest/json", new[] { new { timestamp, message = "x" } }, ct)).EnsureSuccessStatusCode();
        return (await store.SealAsync(ct))!;
    }
}
