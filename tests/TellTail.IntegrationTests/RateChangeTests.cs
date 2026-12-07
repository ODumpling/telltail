using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace TellTail.IntegrationTests;

/// <summary>
/// <c>GET /api/events/rate-change</c>: validation, access and the row cap. What it ranks, on every store, is
/// <see cref="StorageConformanceTests{TBackend}"/> (RateChange); timeouts, cancellation and the range limit are there
/// too (Limits).
/// </summary>
public sealed class RateChangeTests(TellTailFactory factory) : IClassFixture<TellTailFactory>
{
    private const string Spike = "from=2026-12-03T12:00:00Z&to=2026-12-03T13:00:00Z";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly HttpClient _client = factory.CreateAuthenticatedClient();

    [Theory]
    [InlineData("", "from", "Give the spike window's from and to.")]
    [InlineData("from=2026-12-03T12:00:00Z", "from", "Give the spike window's from and to.")]
    [InlineData("from=2026-12-03T12:00:00Z&to=2026-12-03T12:00:00Z", "from", "From must be before to.")]
    [InlineData(Spike + "&baselineFrom=2026-12-03T10:00:00Z", "baselineFrom", "Give both baselineFrom and baselineTo, or neither for the window just before from.")]
    [InlineData(Spike + "&baselineFrom=2026-12-03T11:00:00Z&baselineTo=2026-12-03T10:00:00Z", "baselineFrom", "BaselineFrom must be before baselineTo.")]
    [InlineData("from=0001-01-01T00:10:00Z&to=0001-01-01T01:00:00Z", "baselineFrom", "There is no window as long before from; give baselineFrom and baselineTo.")]
    [InlineData(Spike + "&limit=0", "limit", "The limit must be from 1 to 100.")]
    [InlineData(Spike + "&limit=101", "limit", "The limit must be from 1 to 100.")]
    public async Task Invalid_requests_are_400(string query, string key, string message)
    {
        var response = await _client.GetAsync("/api/events/rate-change?" + query, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(message, problem.GetProperty("errors").GetProperty(key)[0].GetString());
    }

    [Fact]
    public async Task An_invalid_filter_is_400_with_a_position()
    {
        var response = await _client.GetAsync($"/api/events/rate-change?{Spike}&filter={Uri.EscapeDataString("Elapsed > ")}", Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.True(problem.GetProperty("errors").TryGetProperty("filter", out _));
        Assert.True(problem.TryGetProperty("position", out _));
    }

    [Fact]
    public async Task Anonymous_is_401_and_a_read_only_api_key_can_analyse()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().GetAsync("/api/events/rate-change?" + Spike, Ct)).StatusCode);

        var created = await _client.PostAsJsonAsync("/api/apikeys", new { title = "rate reader", permissions = new[] { "read" } }, Ct);
        var token = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("token").GetString();
        var reader = factory.CreateClient();
        reader.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync("/api/events/rate-change?" + Spike, Ct)).StatusCode);
    }

    [Fact]
    public async Task Caps_values_at_the_row_limit()
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["Query:MaxRows"] = "2" });
        var client = server.CreateAuthenticatedClient();
        var events = string.Join(",", Enumerable.Range(0, 6).Select(i =>
            $$"""{ "timestamp": "2026-12-03T12:{{i:00}}:00Z", "message": "m", "Shard": "s{{i % 3}}" }"""));
        (await client.PostAsync("/api/ingest/json", new StringContent($"[{events}]", Encoding.UTF8, "application/json"), Ct)).EnsureSuccessStatusCode();

        var result = await client.GetFromJsonAsync<JsonElement>("/api/events/rate-change?" + Spike, Ct);

        // @Level Information, @EventType and Shard's three values all rose from nothing; two are returned.
        Assert.Equal(2, result.GetProperty("changes").GetArrayLength());
        Assert.True(result.GetProperty("truncated").GetBoolean());
    }
}
