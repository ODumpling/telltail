using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace TellTail.IntegrationTests;

/// <summary>
/// <c>Query:MaxRange</c> checks the range a query runs over, so its drilldown's range, opened again, passes it too
/// (GPT Sol r4: an open end was checked against the clock, then ended at now rounded up, past the limit).
/// </summary>
public sealed class QueryRangeTests : IAsyncDisposable
{
    private static readonly DateTimeOffset Clock = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero).AddTicks(5_000); // 12:00:00.0005

    private readonly TellTailFactory _server = TellTailFactory.With(
        new Dictionary<string, string> { ["Query:MaxRange"] = "01:00:00" },
        services => services.AddSingleton<TimeProvider>(new FixedTime(Clock)));

    public async ValueTask DisposeAsync() => await _server.DisposeAsync();

    [Theory]
    [InlineData("select count(*) group by @Level")]
    [InlineData("metric max(cpu) group by host")]
    public async Task A_range_ended_at_now_is_checked_as_it_runs(string query)
    {
        var ct = TestContext.Current.CancellationToken;
        var client = _server.CreateAuthenticatedClient();

        // An hour back from the clock, without an end: it would run to now rounded up to the millisecond, past an hour.
        var tooWide = await client.PostAsJsonAsync("/api/query", new { query, from = Clock.AddHours(-1) }, ct);
        Assert.Equal(HttpStatusCode.BadRequest, tooWide.StatusCode);

        // Within the limit as it runs: the drilldown's range opens again, on the query and on the event list.
        var response = await client.PostAsJsonAsync("/api/query", new { query, from = Clock.AddHours(-1).AddTicks(5_000) }, ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(ct));
        var drilldown = (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("drilldown");
        var from = drilldown.GetProperty("from").GetString()!;
        var to = drilldown.GetProperty("to").GetString()!;
        Assert.Equal(Clock.AddTicks(5_000), DateTimeOffset.Parse(to, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/query", new { query, from, to }, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/events?from={Uri.EscapeDataString(from)}&to={Uri.EscapeDataString(to)}", ct)).StatusCode);
    }

    // A range left open (openEnd) is checked as the event list checks it, against the clock, not now rounded up to the
    // millisecond (GPT Sol r5): the list takes an hour back from 12:00:00.0005, so the histogram's query does too.
    [Theory]
    [InlineData("select count(*) group by time(1m), @Level")]
    [InlineData("metric max(cpu) group by host")]
    public async Task An_open_end_is_checked_against_the_clock_as_the_list_is(string query)
    {
        var ct = TestContext.Current.CancellationToken;
        var client = _server.CreateAuthenticatedClient();
        var from = Clock.AddHours(-1);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/events?from={Uri.EscapeDataString(from.ToString("O", System.Globalization.CultureInfo.InvariantCulture))}", ct)).StatusCode);
        var open = await client.PostAsJsonAsync("/api/query", new { query, from, openEnd = true }, ct);
        Assert.True(open.StatusCode == HttpStatusCode.OK, await open.Content.ReadAsStringAsync(ct));
        Assert.False((await open.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("drilldown").TryGetProperty("to", out _));

        // A step wider is refused, as by the list; and a concrete end is still checked as given.
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/query", new { query, from = from.AddTicks(-1), openEnd = true }, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/query", new { query, from, to = Clock.AddTicks(1), openEnd = true }, ct)).StatusCode);
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
