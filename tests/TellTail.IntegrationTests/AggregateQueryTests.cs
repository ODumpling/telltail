using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary><c>POST /api/query</c>: invalid queries and access. Results are <see cref="StorageConformanceTests{TBackend}"/>.</summary>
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

    // The Events histogram asks for an open end (Opus r4): its bars add up to the events the list pages through, an
    // event stamped after now (a clock running ahead) included; a query without it ends at now (decision 33).
    [Fact]
    public async Task Open_end_counts_what_the_event_list_lists()
    {
        var client = server.CreateAuthenticatedClient();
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
        var client = server.CreateAuthenticatedClient();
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

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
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
