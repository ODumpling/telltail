using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace TellTail.IntegrationTests;

/// <summary>
/// <c>POST /api/query</c> without an end, with and without <c>openEnd</c>, on a store of its own (these ingest, which
/// changed the counts <see cref="AggregateQueryTests"/> reads, in whatever order the tests ran: GPT Sol, Gemini r5).
/// </summary>
public sealed class QueryOpenEndTests : IAsyncDisposable
{
    private readonly TellTailFactory _server = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync() => await _server.DisposeAsync();

    // The Events histogram asks for an open end (Opus r4): its bars add up to the events the list pages through, an
    // event stamped after now (a clock running ahead) included; a query without it ends at now (decision 33).
    [Fact]
    public async Task Open_end_counts_what_the_event_list_lists()
    {
        var client = _server.CreateAuthenticatedClient();
        var run = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        (await client.PostAsJsonAsync(
            "/api/ingest/json",
            new[] { new { timestamp = now.AddMinutes(-5), message = "past", Run = run }, new { timestamp = now.AddHours(2), message = "future", Run = run } },
            Ct)).EnsureSuccessStatusCode();
        var filter = $"run = '{run}'"; // (Posted camelCase.)
        var from = now.AddDays(-1).ToString("O", System.Globalization.CultureInfo.InvariantCulture);

        foreach (var start in new[] { null, from })
        {
            var list = await client.GetFromJsonAsync<JsonElement>(
                $"/api/events?filter={Uri.EscapeDataString(filter)}" + (start is null ? "" : $"&from={Uri.EscapeDataString(start)}"), Ct);
            Assert.Equal(2, list.GetProperty("events").GetArrayLength());

            // The histogram's query, as web/src/lib/histogram.ts writes it.
            var histogram = await QueryAsync(client, new { query = $"select count(*) where ({filter}) group by time(1h), @Level", from = start, openEnd = true });
            Assert.Equal(2, histogram.GetProperty("rows").EnumerateArray().Sum(r => r[2].GetInt32()));
            Assert.False(histogram.GetProperty("drilldown").TryGetProperty("to", out _));

            var bounded = await QueryAsync(client, new { query = $"select count(*) where ({filter})", from = start });
            Assert.Equal("[[1]]", bounded.GetProperty("rows").GetRawText());
        }
    }

    // A start after now without an end (Opus r4): the range ends at its start, empty, never reversed; with an open end
    // it counts what is stamped after the start.
    [Fact]
    public async Task A_start_after_now_without_an_end_is_an_empty_range()
    {
        var client = _server.CreateAuthenticatedClient();
        var run = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        (await client.PostAsJsonAsync("/api/ingest/json", new[] { new { timestamp = now.AddHours(2), message = "future", Run = run } }, Ct)).EnsureSuccessStatusCode();
        var from = now.AddHours(1).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        var query = $"select count(*) where run = '{run}'";

        var result = await QueryAsync(client, new { query, from });
        Assert.Equal("[[0]]", result.GetProperty("rows").GetRawText());
        var drilldown = result.GetProperty("drilldown");
        Assert.Equal(drilldown.GetProperty("from").GetDateTimeOffset(), drilldown.GetProperty("to").GetDateTimeOffset());

        var open = await QueryAsync(client, new { query, from, openEnd = true });
        Assert.Equal("[[1]]", open.GetProperty("rows").GetRawText());
    }

    private static async Task<JsonElement> QueryAsync(HttpClient client, object body)
    {
        var response = await client.PostAsJsonAsync("/api/query", body, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }
}
