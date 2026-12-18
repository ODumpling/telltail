using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Alerts.Anomaly;
using TellTail.Data;

namespace TellTail.IntegrationTests;

/// <summary>
/// How anomaly baselines read history under the limits: a range with more rows than one query returns is read again in
/// halves, history past <c>Alerts:Anomaly:MaxRows</c> per series is left out (and what is left out is never learned as 0;
/// a series counts as reaching back the lookback only if at least two weeks were read), a rule's chart reads only its
/// chosen group, a capped read keeps the largest groups, and a <c>Query:MaxRange</c> too short to learn from refuses anomaly rules.
/// </summary>
public sealed class AnomalyHistoryTests
{
    // The end of the history: a whole hour, in the past.
    private static readonly DateTimeOffset End = AnomalyHistory.Floor(DateTimeOffset.UtcNow, TimeSpan.FromHours(1)).AddHours(-1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static TellTailFactory Server(params (string Key, string Value)[] settings)
    {
        var all = AlertTests.Settings();
        foreach (var (key, value) in settings)
        {
            all[key] = value;
        }

        return TellTailFactory.With(all);
    }

    private static async Task Ingest(TellTailFactory server, IEnumerable<object> events)
    {
        foreach (var chunk in events.Chunk(5000))
        {
            (await server.CreateClient().PostAsJsonAsync("/api/ingest/json", chunk, Ct)).EnsureSuccessStatusCode();
        }
    }

    private static IEnumerable<object> Events(string service, int count, DateTimeOffset at) =>
        Enumerable.Range(0, count).Select(i => (object)new { timestamp = at.AddSeconds(i * 5), message = $"request {i}", service });

    private static async Task<int> Create(HttpClient client, string query, string window, string minHistory = "7d")
    {
        var response = await client.PostAsJsonAsync("/api/alerts", new
        {
            title = "Unusual traffic",
            query,
            window,
            interval = "1m",
            suppressFor = "0s",
            anomaly = new { sensitivity = 3, direction = "both", minHistory },
        }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
    }

    private static async Task Learn(TellTailFactory server, int id, DateTimeOffset at)
    {
        using var scope = server.Services.CreateScope();
        Assert.True(await scope.ServiceProvider.GetRequiredService<AnomalyBaselines>().RefreshAsync(id, at, Ct));
    }

    private static async Task<List<Data.Alerts.AlertBaseline>> Baselines(TellTailFactory server, int id)
    {
        using var scope = server.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().AlertBaselines.AsNoTracking()
            .Where(b => b.RuleId == id).OrderBy(b => b.Name).ToListAsync(Ct);
    }

    [Fact]
    public async Task History_cut_short_is_learned_from_what_was_read_and_the_chart_reads_one_group()
    {
        // 24 days of 2 requests per 10 minutes for three services; each refresh reads at most 1000 rows per series,
        // 300 per query.
        await using var server = Server(("Alerts:Anomaly:MaxRows", "1000"), ("Query:MaxRows", "300"));
        var client = server.CreateAuthenticatedClient();
        var events = new List<object>();
        for (var at = End.AddDays(-24); at < End; at = at.AddMinutes(10))
        {
            foreach (var service in new[] { "api", "db", "web" })
            {
                events.AddRange(Events(service, 2, at));
            }
        }

        await Ingest(server, events);
        var ungrouped = await Create(client, "@Service = 'api'", "10m", "10d");
        var grouped = await Create(client, "select count(*) group by @Service", "10m", "10d");
        var wide = await Create(client, "@Service = 'api'", "25m", "10d");
        foreach (var id in new[] { ungrouped, grouped, wide })
        {
            await Learn(server, id, End);
        }

        // The older history was left out: each series is learned only from about its last 1000 windows (a grouped rule
        // reads 1000 rows for each of its groups), not as windows without events back to the lookback, so 2 is expected
        // wherever anything is. 1000 10m windows (and the rest of the last range read) are under 9 days: that is all a series
        // has, short of the rule's least history (10d), so it is learning, and stays so however long it waits.
        var single = Assert.Single(await Baselines(server, ungrouped));
        var groups = await Baselines(server, grouped);
        Assert.Equal(3, groups.Count);
        foreach (var baseline in groups.Append(single))
        {
            Assert.InRange(baseline.Samples, 900, 1300);
            Assert.All(baseline.Slots.Expected.Where(e => e is not null), e => Assert.Equal(2.0, e));
            Assert.True(baseline.Shortened);
            Assert.InRange(baseline.ComputedAt - baseline.LearnedFrom, TimeSpan.FromDays(6), TimeSpan.FromDays(9));
            Assert.Equal(baseline.LearnedFrom, baseline.HistoryFrom);
        }

        foreach (var id in new[] { ungrouped, grouped })
        {
            var learning = (await client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct)).GetProperty("anomaly").GetProperty("baseline");
            Assert.Equal("learning", learning.GetProperty("status").GetString());
            Assert.True(learning.GetProperty("shortened").GetBoolean());
            Assert.True(learning.GetProperty("learnedFrom").GetDateTimeOffset() > End.AddDays(-9));
        }

        // 1000 25m windows (with the rest of the last range, 1200) are over 17 days, more than two weeks: every hour of the
        // week learned from two, so the series counts as reaching back the whole lookback, and is ready.
        var wideBaseline = Assert.Single(await Baselines(server, wide));
        Assert.True(wideBaseline.Shortened);
        Assert.Equal(AnomalyHistory.Floor(End.AddDays(-28), TimeSpan.FromMinutes(25)), wideBaseline.HistoryFrom);
        Assert.InRange(wideBaseline.ComputedAt - wideBaseline.LearnedFrom, TimeSpan.FromDays(14), TimeSpan.FromDays(22));
        var ready = (await client.GetFromJsonAsync<JsonElement>($"/api/alerts/{wide}", Ct)).GetProperty("anomaly").GetProperty("baseline");
        Assert.Equal("ready", ready.GetProperty("status").GetString());

        // The chart of one group over 7 days: 1008 windows, read for that group alone (all three would be past its 1000
        // rows). It says the series' history was cut short, and why it is learning.
        var chart = await client.GetFromJsonAsync<JsonElement>($"/api/alerts/{grouped}/anomaly?days=7", Ct);
        Assert.Equal("@Service = api", chart.GetProperty("groups")[0].GetProperty("name").GetString());
        Assert.Equal("learning", chart.GetProperty("status").GetString());
        Assert.True(chart.GetProperty("shortened").GetBoolean());
        Assert.Contains("Alerts:Anomaly:MaxRows", chart.GetProperty("message").GetString());
        Assert.Equal(groups[0].LearnedFrom, chart.GetProperty("learnedFrom").GetDateTimeOffset());
        var points = chart.GetProperty("points");
        Assert.Equal(1008, points.GetProperty("values").GetArrayLength());
        Assert.Equal(2, points.GetProperty("values")[0].GetDouble());
        Assert.All(points.GetProperty("expected").EnumerateArray().Where(e => e.ValueKind != JsonValueKind.Null), e => Assert.Equal(2, e.GetDouble()));
        Assert.DoesNotContain(points.GetProperty("anomalies").EnumerateArray(), a => a.GetBoolean());
    }

    [Fact]
    public async Task A_range_with_more_rows_than_a_query_returns_is_read_in_halves()
    {
        // Three services for three days: 3 rows an hour, 40 rows a query, so the first range (40 hours) is halved twice.
        await using var server = Server(("Query:MaxRows", "40"));
        var client = server.CreateAuthenticatedClient();
        var counts = new Dictionary<string, int> { ["api"] = 4, ["db"] = 6, ["web"] = 2 };
        var events = new List<object>();
        for (var at = End.AddDays(-3); at < End; at = at.AddHours(1))
        {
            foreach (var (service, count) in counts)
            {
                events.AddRange(Events(service, count, at));
            }
        }

        await Ingest(server, events);
        var id = await Create(client, "select count(*) group by @Service", "1h");
        await Learn(server, id, End);

        // Every hour of every group was read: none is short of a window or learned as 0.
        var baselines = await Baselines(server, id);
        Assert.Equal(["@Service = api", "@Service = db", "@Service = web"], baselines.Select(b => b.Name));
        foreach (var baseline in baselines)
        {
            Assert.Equal(72, baseline.Samples);
            var expected = counts[baseline.Name!["@Service = ".Length..]];

            // Three days: an hour has values from two weekdays or two weekend days for some hours of the week only.
            Assert.Contains(baseline.Slots.Expected, e => e is not null);
            Assert.All(baseline.Slots.Expected.Where(e => e is not null), e => Assert.Equal(expected, e));
        }
    }

    [Fact]
    public async Task Anomaly_rules_need_two_days_of_history_to_learn_from()
    {
        await using var server = Server(("Query:MaxRange", "1.00:00:00"));
        var client = server.CreateAuthenticatedClient();
        var response = await client.PostAsJsonAsync("/api/alerts", new
        {
            title = "Unusual traffic",
            query = "@Service = 'api'",
            window = "1h",
            interval = "1m",
            suppressFor = "0s",
            anomaly = new { sensitivity = 3 },
        }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var errors = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors");
        Assert.Contains("Query:MaxRange", errors.GetProperty("anomaly")[0].GetString());

        var preview = await client.PostAsJsonAsync("/api/alerts/preview", new { query = "@Service = 'api'", window = "1h" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, preview.StatusCode);
    }

    [Fact]
    public async Task A_group_with_a_value_per_event_keeps_few_series_and_reads_few_rows()
    {
        // Grouped by a value new on every event (a request id), an event a minute for two days: 10 groups per 10m bucket,
        // 2880 in all. A read keeps at most twice Alerts:MaxGroupsPerRule series (the rows of groups first seen after
        // those are left out) and stops at Alerts:Anomaly:MaxReadRows rows in all, so it holds neither every group nor
        // every row however many the store has.
        await using var server = Server(
            ("Alerts:MaxGroupsPerRule", "3"), ("Alerts:Anomaly:MaxRows", "1000"), ("Alerts:Anomaly:MaxReadRows", "1000"), ("Query:MaxRows", "100"));
        await Ingest(server, Enumerable.Range(0, 2 * 24 * 60).Select(i => (object)new
        {
            timestamp = End.AddDays(-2).AddMinutes(i),
            message = "request",
            requestId = $"r{i}",
        }));

        using var scope = server.Services.CreateScope();
        var query = AnomalyQuery.Resolve("select count(*) group by requestId", [], Query.ComputedFields.Empty);
        var learned = await scope.ServiceProvider.GetRequiredService<AnomalyBaselines>().LearnAsync(query, TellTail.Core.Access.AccessScope.Unrestricted, TimeSpan.FromMinutes(10), End, 3, 1, Ct);
        Assert.InRange(learned.Read.Series.Count, 3, 6);
        Assert.Equal(3, learned.Series.Count);
        Assert.True(learned.Read.Capped && learned.Capped && learned.Read.Shortened);

        // About 1000 rows (100 buckets of 10) read: from under a day back, not the two days the store has.
        Assert.InRange(learned.Read.To - learned.Read.From, TimeSpan.FromHours(12), TimeSpan.FromHours(24));
    }

    [Fact]
    public async Task A_capped_read_keeps_the_largest_groups_whatever_order_they_come_in()
    {
        // Twenty quiet services (an event an hour, but thirty in the first and last) and two busy ones (twenty an hour) over
        // two days, two series kept (twice Alerts:MaxGroupsPerRule): the busy ones, not the first two the store returns.
        await using var server = Server(("Alerts:MaxGroupsPerRule", "1"));
        await Ingest(server, Enumerable.Range(0, 48).SelectMany(h =>
            Enumerable.Range(0, 20).SelectMany(i => Events($"a{i:00}", h is 0 or 47 ? 30 : 1, End.AddHours(h - 48)))
                .Concat(Events("z1", 20, End.AddHours(h - 48))).Concat(Events("z2", 20, End.AddHours(h - 48)))));

        using var scope = server.Services.CreateScope();
        var query = AnomalyQuery.Resolve("select count(*) group by @Service", [], Query.ComputedFields.Empty);
        var learned = await scope.ServiceProvider.GetRequiredService<AnomalyBaselines>().LearnAsync(query, TellTail.Core.Access.AccessScope.Unrestricted, TimeSpan.FromHours(1), End, 1, 1, Ct);
        Assert.True(learned.Read.Capped);
        Assert.Equal(["@Service = z1", "@Service = z2"], learned.Read.Series.Select(s => s.Key!.Name).Order());
    }
}
