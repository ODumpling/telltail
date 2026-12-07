using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TellTail.Core.Events;
using TellTail.Storage.ClickHouse;

namespace TellTail.IntegrationTests;

/// <summary><c>Query:*</c> limits: timeout, client disconnect, time range and rows, on every read endpoint.</summary>
public abstract partial class StorageConformanceTests<TBackend>
{
    private const string TraceId = "4bf92f3577b34da6a3ce929d0e0e4736";

    private static readonly Batch LimitData =
        """
        [
          { "timestamp": "2026-12-03T10:00:00Z", "message": "a", "traceId": "4bf92f3577b34da6a3ce929d0e0e4736" },
          { "timestamp": "2026-12-03T10:30:00Z", "message": "b" },
          { "timestamp": "2026-12-03T11:00:00Z", "message": "c" }
        ]
        """;

    [Fact]
    public async Task Stops_queries_at_the_timeout_and_keeps_serving()
    {
        var data = Backend.New(new Dictionary<string, string> { ["Query:Timeout"] = "00:00:00.2" }, StalledQueries.Register);
        await Backend.SeedAsync(data, LimitData);
        await AddUsageSignalAsync(data);
        var stalled = data.Server.Services.GetRequiredService<StalledQueries>();
        var reads = ReadRequests(data.Committed.ToArray()[0].Id.ToString()).ToList();
        foreach (var (name, request) in reads)
        {
            using var response = await data.Client.SendAsync(request(), Ct);
            Assert.True(response.StatusCode == HttpStatusCode.ServiceUnavailable, $"{name}: {response.StatusCode}");
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.Equal("query_timeout", problem.GetProperty("code").GetString());
            Assert.Equal("The query ran longer than 200 ms and was stopped. Narrow the time range or the filter, then try again.", problem.GetProperty("detail").GetString());
        }

        // The store refused the cancelled queries and still answers the next ones.
        // A slow runner can take longer than the 200 ms on a cold query, so one that times out is retried.
        stalled.Stalled = false;
        var clickHouse = data.Server.Services.GetService<ClickHouseEventStore>() is not null;
        var limits = data.Server.Services.GetRequiredService<IOptions<QueryLimitOptions>>().Value;
        var timeout = limits.Timeout;
        try
        {
            foreach (var (name, request) in reads)
            {
                // On ClickHouse the service map's query takes 130-230 ms on CI over no spans, nearly all of it analysis and
                // planning (its pipeline ran in 1-7 ms): it answers under a 2 s timeout here, on the same server, while the
                // 200 ms one stopped it above. Each attempt's server time is reported.
                // Rate change runs a dozen queries, a few at a time (the totals and samples, then one per property): 2 s, 5 s on
                // ClickHouse.
                var serviceMap = clickHouse && name == "service map";
                limits.Timeout = name == "rate change" ? TimeSpan.FromSeconds(clickHouse ? 5 : 2) : serviceMap ? TimeSpan.FromSeconds(2) : TimeSpan.FromMilliseconds(200);
                var since = serviceMap ? await ClickHouseQueryLog.NowAsync(data, Ct) : 0;
                HttpStatusCode status;
                var attempts = 0;
                do
                {
                    attempts++;
                    using var response = await data.Client.SendAsync(request(), Ct);
                    status = response.StatusCode;
                }
                while (status == HttpStatusCode.ServiceUnavailable && attempts < 5);

                if (since != 0)
                {
                    await ClickHouseQueryLog.ReportServiceMapAsync(data, since, $"no spans, after a cancelled one ({attempts} attempts, {status})", Ct);
                }

                // No span of the trace looked up is stored (404).
                Assert.True((int)status is >= 200 and < 300 || (name == "traces detail" && status == HttpStatusCode.NotFound), $"{name}: {status}");
            }
        }
        finally
        {
            limits.Timeout = timeout;
        }
    }

    // Usage by signal reads the store only when there is a signal to count.
    private static async Task AddUsageSignalAsync(Dataset data)
    {
        using var created = await data.Client.PostAsJsonAsync("/api/signals", new { title = "Errors", filter = "@Level = 'Error'" }, Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
    }

    [Fact]
    public async Task Cancels_the_query_when_the_client_disconnects()
    {
        var data = Backend.New(services: StalledQueries.Register);
        await Backend.SeedAsync(data, LimitData);
        await AddUsageSignalAsync(data);
        var stalled = data.Server.Services.GetRequiredService<StalledQueries>();

        foreach (var (name, request) in ReadRequests(Guid.Empty.ToString()))
        {
            if (name == "properties")
            {
                // A shared refresh: a caller that leaves doesn't stop it (the timeout does).
                continue;
            }

            var (before, started) = (stalled.Cancelled, stalled.Started);
            using var gone = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var send = data.Client.SendAsync(request(), gone.Token);
            // The client leaves once the query has reached the store (an event lookup checks pins first).
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (stalled.Started == started)
            {
                Assert.True(DateTime.UtcNow < deadline, $"{name}: the query didn't start.");
                await Task.Delay(10, Ct);
            }

            await gone.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);
            while (stalled.Cancelled == before)
            {
                Assert.True(DateTime.UtcNow < deadline, $"{name}: the query wasn't cancelled.");
                await Task.Delay(10, Ct);
            }
        }
    }

    [Fact]
    public async Task Rejects_time_ranges_wider_than_the_maximum()
    {
        var data = Backend.New(new Dictionary<string, string> { ["Query:MaxRange"] = "01:00:00" });
        await Backend.SeedAsync(data, LimitData);
        const string within = "from=2026-12-03T10:00:00Z&to=2026-12-03T11:00:00Z";
        const string wider = "from=2026-12-03T10:00:00Z&to=2026-12-03T11:00:01Z";

        Assert.Equal(2, (await data.PageAsync("?" + within)).Events.Count);
        Assert.Equal(HttpStatusCode.OK, (await data.Client.GetAsync("/api/traces/service-map?" + within, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await data.Client.GetAsync("/api/traces/service-map", Ct)).StatusCode);
        foreach (var query in new[] { "", "?" + wider, "?to=2026-12-03T11:00:00Z", "?from=2026-01-01T00:00:00Z" })
        {
            await AssertRangeTooLargeAsync(await data.Client.GetAsync("/api/events" + query, Ct));
            await AssertRangeTooLargeAsync(await data.Client.GetAsync("/api/events/export?format=json&" + query.TrimStart('?'), Ct));
            await AssertRangeTooLargeAsync(await data.Client.GetAsync("/api/events/patterns" + query, Ct));
            await AssertRangeTooLargeAsync(await data.Client.PostAsJsonAsync("/api/query", new { query = "select count(*)", from = Param(query, "from"), to = Param(query, "to") }, Ct));
            await AssertRangeTooLargeAsync(await data.Client.GetAsync("/api/traces" + query, Ct));

            // Profiles have no default range: an open end is checked like the events'.
            foreach (var path in ProfilePaths)
            {
                await AssertRangeTooLargeAsync(await data.Client.GetAsync(path + "&" + query.TrimStart('?'), Ct));
            }

            if (query.Contains("from=", StringComparison.Ordinal))
            {
                // The service map and service performance default to the hour before to (Query:MaxRange when shorter).
                await AssertRangeTooLargeAsync(await data.Client.GetAsync("/api/traces/service-map" + query, Ct));
                foreach (var path in ServicePerformancePaths)
                {
                    await AssertRangeTooLargeAsync(await data.Client.GetAsync(path + query, Ct));
                }

                // Usage defaults to the last 24 hours, or Query:MaxRange when shorter.
                await AssertRangeTooLargeAsync(await data.Client.GetAsync("/api/admin/storage/usage?by=time&" + query.TrimStart('?'), Ct));
            }
        }

        // An invalid filter is reported before the range.
        var invalid = await data.Client.GetAsync("/api/events?filter=%40Level%20%3D", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.True((await invalid.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").TryGetProperty("filter", out _));

        var count = await data.Client.PostAsJsonAsync("/api/query", new { query = "select count(*)", from = "2026-12-03T10:00:00Z", to = "2026-12-03T11:00:00Z" }, Ct);
        Assert.Equal("[[2]]", (await count.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("rows").GetRawText());

        foreach (var path in ServicePerformancePaths)
        {
            Assert.Equal(HttpStatusCode.OK, (await data.Client.GetAsync(path + "?" + within, Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await data.Client.GetAsync(path, Ct)).StatusCode);
        }

        foreach (var path in ProfilePaths)
        {
            Assert.Equal(HttpStatusCode.OK, (await data.Client.GetAsync(path + "&" + within, Ct)).StatusCode);
        }

        // Rate change: from the earlier window's start to the later one's end (the default baseline is the window before).
        var rateChange = "/api/events/rate-change?from=2026-12-03T10:30:00Z&to=2026-12-03T11:00:00Z";
        Assert.Equal(HttpStatusCode.OK, (await data.Client.GetAsync(rateChange, Ct)).StatusCode);
        await AssertRangeTooLargeAsync(await data.Client.GetAsync("/api/events/rate-change?" + within, Ct));
        await AssertRangeTooLargeAsync(await data.Client.GetAsync(rateChange + "&baselineFrom=2026-12-03T09:00:00Z&baselineTo=2026-12-03T09:30:00Z", Ct));

        // Lookups by id and autocomplete aren't ranged.
        var first = (await data.PageAsync("?" + within)).Events[0];
        Assert.Equal(HttpStatusCode.OK, (await data.Client.GetAsync($"/api/events/{first.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await data.Client.GetAsync("/api/properties", Ct)).StatusCode);

        static async Task AssertRangeTooLargeAsync(HttpResponseMessage response)
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.Equal("range_too_large", problem.GetProperty("code").GetString());
            Assert.Equal("Queries can cover at most 1 hour. Pick a shorter time range.", problem.GetProperty("detail").GetString());
        }

        static string? Param(string query, string name) =>
            query.TrimStart('?').Split('&').Select(p => p.Split('=')).Where(p => p[0] == name).Select(p => p[1]).FirstOrDefault();
    }

    [Fact]
    public async Task Caps_rows_at_the_maximum()
    {
        var data = Backend.New(new Dictionary<string, string> { ["Query:MaxRows"] = "2" });
        await Backend.SeedAsync(data, LimitData);

        var page = await data.PageAsync("?limit=100");
        Assert.Equal(["c", "b"], page.Events.Select(e => e.Message));
        Assert.Equal(["a"], (await data.PageAsync("?limit=100&after=" + Uri.EscapeDataString(page.Next!))).Events.Select(e => e.Message));

        var export = await data.Client.GetStringAsync("/api/events/export?format=json&limit=100", Ct);
        Assert.Equal(["c", "b"], JsonDocument.Parse(export).RootElement.EnumerateArray().Select(e => e.GetProperty("message").GetString()));

        var response = await data.Client.PostAsJsonAsync("/api/query", new { query = "select count(*) group by time(30m)", limit = 100 }, Ct);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(2, result.GetProperty("rows").GetArrayLength());
        Assert.True(result.GetProperty("truncated").GetBoolean());
    }

    private static readonly string[] ServicePerformancePaths =
        ["/api/traces/services", "/api/traces/services/api/operations", "/api/traces/services/api/latency", "/api/traces/services/api/series"];

    private static readonly string[] ProfilePaths =
        ["/api/profiles/types?", "/api/profiles/flamegraph?type=cpu:nanoseconds", "/api/profiles/series?type=cpu:nanoseconds"];

    /// <summary>One request per read endpoint (fresh each time: a request message is sent once).</summary>
    private static IEnumerable<(string Name, Func<HttpRequestMessage> Request)> ReadRequests(string eventId) =>
    [
        ("events", () => new HttpRequestMessage(HttpMethod.Get, "/api/events?filter=" + Uri.EscapeDataString("@Message = 'a'"))),
        ("event", () => new HttpRequestMessage(HttpMethod.Get, $"/api/events/{eventId}")),
        ("export", () => new HttpRequestMessage(HttpMethod.Get, "/api/events/export?format=csv&filter=" + Uri.EscapeDataString("@Message = 'a'"))),
        ("event patterns", () => new HttpRequestMessage(HttpMethod.Get, "/api/events/patterns?filter=" + Uri.EscapeDataString("@Message != 'z'"))),
        ("query", () => new HttpRequestMessage(HttpMethod.Post, "/api/query") { Content = JsonContent.Create(new { query = "select count(*) group by time(1h)" }) }),
        ("properties", () => new HttpRequestMessage(HttpMethod.Get, "/api/properties")),
        ("rate change", () => new HttpRequestMessage(HttpMethod.Get, "/api/events/rate-change?from=2026-12-03T10:30:00Z&to=2026-12-03T11:00:00Z")),
        ("traces list", () => new HttpRequestMessage(HttpMethod.Get, "/api/traces")),
        ("traces detail", () => new HttpRequestMessage(HttpMethod.Get, $"/api/traces/{TraceId}")),
        ("service map", () => new HttpRequestMessage(HttpMethod.Get, "/api/traces/service-map")),
        ("storage usage", () => new HttpRequestMessage(HttpMethod.Get, "/api/admin/storage/usage?by=service")),
        ("storage usage by signal", () => new HttpRequestMessage(HttpMethod.Get, "/api/admin/storage/usage?by=signal")),
        ("service performance", () => new HttpRequestMessage(HttpMethod.Get, "/api/traces/services")),
        ("service operations", () => new HttpRequestMessage(HttpMethod.Get, "/api/traces/services/api/operations")),
        ("service latency", () => new HttpRequestMessage(HttpMethod.Get, "/api/traces/services/api/latency?operation=GET")),
        ("service series", () => new HttpRequestMessage(HttpMethod.Get, "/api/traces/services/api/series")),
        ("profile types", () => new HttpRequestMessage(HttpMethod.Get, "/api/profiles/types")),
        ("flame graph", () => new HttpRequestMessage(HttpMethod.Get, "/api/profiles/flamegraph?type=cpu:nanoseconds")),
        ("profile series", () => new HttpRequestMessage(HttpMethod.Get, "/api/profiles/series?type=cpu:nanoseconds&from=2026-12-03T10:00:00Z")),
    ];
}
