using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Core.Events;
using TellTail.Core.Rollups;
using TellTail.Query;
using TellTail.Query.Rollups;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// Rollups through <c>POST /api/query</c>: a query a rollup answers gives the result the events give, over aligned and
/// unaligned ranges, an open end and all time, with the rollup's buckets built over the whole data, part of it (the rest
/// read from the events), and again after late events.
/// </summary>
public abstract partial class StorageConformanceTests<TBackend>
{
    // Built a day after the data: every bucket of it is closed.
    private static readonly DateTimeOffset RollupsBuiltAt = DateTimeOffset.Parse("2026-11-03T00:00:00Z", CultureInfo.InvariantCulture);

    private static readonly Batch[] RollupData = [RollupBatch(0, 20), RollupBatch(20, 40), RollupBatch(40, 60)];

    private static readonly (string Name, string Query, string Interval)[] RollupDefinitions =
    [
        ("levels", "select count(*), count(Elapsed), sum(Elapsed), avg(Elapsed), min(Elapsed), max(Elapsed) group by @Service, @Level", "5m"),
        ("errors", "select count(*), sum(Bytes) where @Level = 'Error' group by Http.Route", "1h"),
        ("buckets", "select count(*) group by Elapsed / 100, @Resource.host", "15m"),
        ("status", "select count(*), max(Bytes) group by Status, @Resource.host", "10m"),
        ("types", "select sum(@EventType + 1), min(@EventType + 1), max(@EventType + 1), avg(@EventType + 1)", "30m"),
    ];

    // From, to: aligned, unaligned, open-ended (to: now) and all time.
    private static readonly (string? From, string? To)[] RollupRanges =
    [
        ("2026-11-02T00:00:00Z", "2026-11-02T06:00:00Z"),
        ("2026-11-02T00:07:30Z", "2026-11-02T05:52:10Z"),
        ("2026-11-01T22:13:00Z", null),
        (null, null),
    ];

    [Theory]
    [InlineData("select count(*)", true)]
    [InlineData("select count(*) group by @Service", true)]
    [InlineData("select count(*), count(Elapsed), sum(Elapsed), avg(Elapsed), min(Elapsed), max(Elapsed) group by @Service, @Level", true)]
    [InlineData("select avg(Elapsed), count(*) group by time(1h), @Level", true)]
    [InlineData("select count(*) where @Service = 'api' group by @Level", true)]
    [InlineData("select count(*) where @Service in ['api', 'web'] and not (@Level = 'Debug') group by time(30m)", true)]
    [InlineData("select count(*) where @Level >= 'Warning' group by @Service", true)]
    [InlineData("select count(*) where @Service = null group by @Level", true)]
    [InlineData("select count(*) group by @Service having count(*) > 15", true)]
    [InlineData("select count(*), max(Elapsed) group by @Level order by max(Elapsed) limit 2", true)]
    [InlineData("select count(*), sum(Bytes) where @Level = 'Error' group by Http.Route", true)]
    [InlineData("select sum(Bytes) where @Level = 'Error'", true)]
    [InlineData("select count(*) group by Elapsed / 100", true)]
    [InlineData("select count(*) where @Resource.host = 'h1' group by Elapsed / 100, time(1h)", true)]
    [InlineData("select count(*), max(Bytes) group by Status", true)]
    [InlineData("select count(*) where Elapsed > 100", false)]
    [InlineData("select count(distinct @Service)", false)]
    [InlineData("select count(*) group by time(7m)", false)]
    [InlineData("select count(*) where @Message = 'a1'", false)]
    [InlineData("select sum(Bytes) group by @Service", false)]
    public async Task Rollups_give_the_events_result(string query, bool fromRollup)
    {
        var data = await RollupDatasetAsync();
        foreach (var (from, to) in RollupRanges)
        {
            await AssertRollupResultAsync(data, query, from, to, fromRollup);
        }
    }

    // A piped query that asks what a select a rollup answers does (a filter and where stages, then stats) reads it, with
    // any stages of the stats rows after it; any other reads the events.
    [Theory]
    [InlineData("| stats count(*)", true)]
    [InlineData("| stats count(*) by @Service", true)]
    [InlineData("| stats count(*) as n, avg(Elapsed) as avg_ms, min(Elapsed) by @Service as service, @Level | sort avg_ms desc, service | limit 3", true)]
    [InlineData("@Service = 'api' | stats count(*), max(Elapsed) by time(1h), @Level", true)]
    [InlineData("@Service in ['api', 'web'] | where not (@Level = 'Debug') | stats count(*) by time(30m) | sort count(*) desc", true)]
    [InlineData("@Level = 'Error' | stats count(*), sum(Bytes) by Http.Route", true)]
    [InlineData("| where @Level = 'Error' | stats sum(Bytes) as bytes | where bytes > 0 | eval kb = bytes / 1024 | fields kb, bytes", true)]
    [InlineData("| stats count(*) by Elapsed / 100 as tens | where tens >= 2 | eval twice = count(*) * 2 | fields tens, twice", true)]
    [InlineData("| where @Resource.host = 'h1' | stats count(*) by Elapsed / 100 as tens, time(1h)", true)]
    [InlineData("| stats count(*) by @Service | where count(*) > 15", true)]
    [InlineData("| stats sum(@EventType + 1), min(@EventType + 1), max(@EventType + 1), avg(@EventType + 1)", true)]
    [InlineData("| where Elapsed > 100 | stats count(*)", false)]
    [InlineData("| eval s = @Service | stats count(*) by s", false)]
    [InlineData("| eval e = Elapsed | stats count(*) by @Service", false)]
    [InlineData("@Level = 'Error' | parse @Message 'a(\\d)' as n | stats count(*) by @Service", false)]
    [InlineData("| stats count(*) by time(7m)", false)]
    [InlineData("| stats count(distinct @Service)", false)]
    [InlineData("@Service = 'api' | fields @Timestamp, @Level, @Message", false)]
    public async Task Piped_rollups_give_the_events_result(string query, bool fromRollup)
    {
        var data = await RollupDatasetAsync();
        foreach (var (from, to) in RollupRanges)
        {
            await AssertRollupResultAsync(data, query, from, to, fromRollup);
        }
    }

    // Over a range without events (aligned, or with ends the events answer): what the events give for none, also where a
    // store gives 0 for a number expression's sum, minimum or maximum of no rows.
    [Theory]
    [InlineData("select sum(@EventType + 1), min(@EventType + 1), max(@EventType + 1), avg(@EventType + 1)")]
    [InlineData("select sum(@EventType + 1) group by time(1h)")]
    [InlineData("select count(*), sum(Elapsed), min(Elapsed), avg(Elapsed) where @Service = 'none'")]
    [InlineData("| stats sum(@EventType + 1) as s, min(@EventType + 1), avg(@EventType + 1) | eval t = s + 1")]
    [InlineData("@Service = 'none' | stats count(*), sum(Elapsed), avg(Elapsed) by @Level")]
    public async Task Rollups_of_no_events_give_the_events_result(string query)
    {
        var data = await RollupDatasetAsync();
        await AssertRollupResultAsync(data, query, "2026-11-02T12:00:00Z", "2026-11-02T18:00:00Z", fromRollup: true);
        await AssertRollupResultAsync(data, query, "2026-11-02T12:07:00Z", "2026-11-02T17:53:00Z", fromRollup: true);
    }

    // Each rollup lists its size: a row per bucket and group the events give (wherever the store keeps them), and the
    // bytes they take; none of these is large.
    [Fact]
    public async Task Rollups_list_their_size()
    {
        var data = await RollupDatasetAsync();
        var rollups = (await data.Client.GetFromJsonAsync<JsonElement>("/api/rollups", Ct)).EnumerateArray().ToDictionary(r => r.GetProperty("name").GetString()!);
        Assert.All(rollups.Values, r => Assert.True(r.GetProperty("rows").GetInt64() > 0 && r.GetProperty("bytes").GetInt64() > 0 && !r.GetProperty("large").GetBoolean(), r.GetRawText()));
        var groups = await RollupQueryAsync(data, new { query = "select count(*) group by time(5m), @Service, @Level", limit = 10000, rollups = false });
        Assert.Equal(groups.GetProperty("rows").GetArrayLength(), rollups["levels"].GetProperty("rows").GetInt64());
    }

    // Of the rollups that match, the one covering the most of the range, then the longest interval.
    [Fact]
    public async Task A_query_reads_the_rollup_covering_the_most()
    {
        var data = await RollupDatasetAsync();

        // All of 00:00-06:00 is covered by each that answers it: the longest interval (30m).
        var whole = await RollupQueryAsync(data, new { query = "select count(*)", from = "2026-11-02T00:00:00Z", to = "2026-11-02T06:00:00Z" });
        Assert.Equal("types", whole.GetProperty("rollup").GetProperty("name").GetString());

        // Up to now: the 5m one has built the furthest.
        var open = await RollupQueryAsync(data, new { query = "select count(*)", from = "2026-11-02T00:00:00Z" });
        Assert.Equal("levels", open.GetProperty("rollup").GetProperty("name").GetString());
        Assert.Equal(DateTimeOffset.Parse("2026-11-02T23:55:00Z", CultureInfo.InvariantCulture), open.GetProperty("rollup").GetProperty("to").GetDateTimeOffset());
    }

    // Built up to 03:00 only: the rest of each range from the events.
    [Theory]
    [InlineData("select count(*), sum(Bytes), avg(Bytes) group by @Service")]
    [InlineData("select count(*), avg(Bytes) group by time(1h)")]
    [InlineData("select min(Bytes), max(Bytes) where @Service = 'web'")]
    public async Task Rollups_built_part_way_read_the_rest_from_the_events(string query)
    {
        var data = await Backend.DatasetAsync("rollups-partial", RollupData);
        if (await RollupCountAsync(data) == 0)
        {
            await CreateRollupAsync(data, "partial", "select count(*), sum(Bytes), avg(Bytes), min(Bytes), max(Bytes) group by @Service", "5m");
            var pass = await RunRollupsAsync(data, DateTimeOffset.Parse("2026-11-02T03:07:00Z", CultureInfo.InvariantCulture));
            Assert.Null(pass.Error);
        }

        foreach (var (from, to) in RollupRanges)
        {
            var fast = await AssertRollupResultAsync(data, query, from, to, fromRollup: true);
            Assert.Equal(DateTimeOffset.Parse("2026-11-02T03:00:00Z", CultureInfo.InvariantCulture), fast.GetProperty("rollup").GetProperty("to").GetDateTimeOffset());
        }
    }

    // Events committed after their buckets were built (late, or backfilled before the first event) are counted once the
    // leader builds their hours again.
    [Fact]
    public async Task Late_events_are_rolled_up_again()
    {
        var data = Backend.New(new Dictionary<string, string> { ["Rollups:Enabled"] = "true", ["Rollups:Interval"] = "1.00:00:00" });
        await Backend.SeedAsync(data, RollupData);
        await CreateRollupAsync(data, "late", "select count(*), sum(Bytes) group by @Service, @Level", "10m");
        var late = data.Server.Services.GetRequiredService<RollupLateEvents>();
        await late.FlushAsync(Ct);
        Assert.Null((await RunRollupsAsync(data, RollupsBuiltAt)).Error);

        const string Query = "select count(*), sum(Bytes) group by @Service, @Level";
        await AssertRollupResultAsync(data, Query, null, null, fromRollup: true);

        await data.PostAsync(
            """
            [
              { "timestamp": "2026-11-02T01:03:00Z", "service": "api", "level": "Error", "message": "late", "Bytes": 7 },
              { "timestamp": "2026-11-02T04:59:59Z", "service": "new", "level": "Information", "message": "late", "Bytes": 9 },
              { "timestamp": "2026-11-01T10:00:00Z", "service": "web", "message": "backfill", "Bytes": 11 }
            ]
            """);

        // Until the hours are built again, the rollup doesn't have them.
        var stale = await RollupQueryAsync(data, new { query = Query });
        var raw = await RollupQueryAsync(data, new { query = Query, rollups = false });
        Assert.NotEqual(raw.GetProperty("rows").GetRawText(), stale.GetProperty("rows").GetRawText());

        await late.FlushAsync(Ct);
        var pass = await RunRollupsAsync(data, RollupsBuiltAt.AddMinutes(1));
        Assert.Null(pass.Error);
        Assert.True(pass.LateHours >= 3, $"{pass.LateHours} late hours");
        foreach (var (from, to) in RollupRanges)
        {
            await AssertRollupResultAsync(data, Query, from, to, fromRollup: true);
        }

        // A pass that writes the same hours again (a leader that failed over part-way) changes nothing.
        await data.PostAsync("""[{ "timestamp": "2026-11-02T01:04:00Z", "service": "api", "level": "Error", "message": "late", "Bytes": 1 }]""");
        await late.FlushAsync(Ct);
        await RunRollupsAsync(data, RollupsBuiltAt.AddMinutes(2));
        await late.FlushAsync(Ct);
        await RunRollupsAsync(data, RollupsBuiltAt.AddMinutes(3));
        await AssertRollupResultAsync(data, Query, null, null, fromRollup: true);
    }

    // Buckets a rollup's retention deleted are never read as covered, even once it keeps them longer again: the events
    // answer there. A read of a range the rollup no longer covers (expired, or deleted since it was chosen) is refused.
    [Fact]
    public async Task Expired_buckets_are_read_from_the_events()
    {
        var data = Backend.New();
        await Backend.SeedAsync(data, RollupData);
        var created = await data.Client.PostAsJsonAsync("/api/rollups", new { name = "expiring", query = "select count(*), sum(Bytes) group by @Service", interval = "10m", retainDays = 1 }, Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
        Assert.Null((await RunRollupsAsync(data, RollupsBuiltAt)).Error);

        // A day and 4 hours on (and the hour's margin): the buckets before 03:00 expire.
        Assert.Null((await RunRollupsAsync(data, RollupsBuiltAt.AddHours(4))).Error);
        var store = data.Server.Services.GetRequiredService<IRollupStore>();
        var (key, progress) = Assert.Single(await store.ListRollupsAsync(Ct));
        Assert.Equal(DateTimeOffset.Parse("2026-11-02T03:00:00Z", CultureInfo.InvariantCulture), progress.Floor);

        // Kept for years now (the same buckets): those before 03:00 come from the events.
        (await data.Client.PutAsJsonAsync($"/api/rollups/{id}", new { name = "expiring", query = "select count(*), sum(Bytes) group by @Service", interval = "10m", retainDays = 3650 }, Ct)).EnsureSuccessStatusCode();
        const string Query = "select count(*), sum(Bytes) group by @Service";
        var fast = await AssertRollupResultAsync(data, Query, "2026-11-02T00:00:00Z", "2026-11-02T06:00:00Z", fromRollup: true);
        Assert.Equal(DateTimeOffset.Parse("2026-11-02T03:00:00Z", CultureInfo.InvariantCulture), fast.GetProperty("rollup").GetProperty("from").GetDateTimeOffset());
        await AssertRollupResultAsync(data, Query, null, null, fromRollup: false);

        var shape = RollupShape.Parse(Query, TimeSpan.FromMinutes(10));
        var match = RollupMatcher.Match(TqlParser.ParseAggregate(Query), shape)!;
        var aggregation = new RollupAggregation
        {
            Key = key,
            Match = match,
            Events = new EventAggregation { Query = TqlParser.ParseAggregate(Query), From = DateTimeOffset.Parse("2026-11-02T00:00:00Z", CultureInfo.InvariantCulture) },
            RowsFrom = DateTimeOffset.Parse("2026-11-02T00:00:00Z", CultureInfo.InvariantCulture),
            RowsTo = DateTimeOffset.Parse("2026-11-02T06:00:00Z", CultureInfo.InvariantCulture),
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AggregateRollupAsync(aggregation, Ct));
        await store.AggregateRollupAsync(aggregation with { RowsFrom = progress.Floor }, Ct);

        // Nor read in another layout (a node with an older one's progress).
        var other = RollupMatcher.Match(TqlParser.ParseAggregate(Query), RollupShape.Parse(Query, TimeSpan.FromMinutes(5)))!;
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AggregateRollupAsync(aggregation with { Match = other, RowsFrom = progress.Floor }, Ct));
        await store.DeleteRollupAsync(key, Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AggregateRollupAsync(aggregation with { RowsFrom = progress.Floor }, Ct));
    }

    // Rollups built before the data set is finished (on the migrated backends: on the embedded store, before the cut-over
    // to ClickHouse) answer after it as they did before, from their buckets: one that late events noted then haven't been
    // built into yet, and one whose oldest buckets expired (its floor). Neither is started again after: the late events
    // are built in, and it then gives what the events give.
    [Fact]
    public async Task Rollups_built_before_the_cut_over_answer_as_before()
    {
        const string Late = "select count(*), sum(Bytes) group by @Service, @Level";
        const string Expiring = "select count(*), max(Bytes) group by @Level";
        var before = new Dictionary<string, JsonElement>();
        var data = Backend.New();
        await Backend.SeedAsync(data, async seeded =>
        {
            await CreateRollupAsync(seeded, "late", Late, "10m");
            var created = await seeded.Client.PostAsJsonAsync("/api/rollups", new { name = "expiring", query = Expiring, interval = "15m", retainDays = 1 }, Ct);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
            Assert.Null((await RunRollupsAsync(seeded, RollupsBuiltAt)).Error);

            // A day and 4 hours on (and the hour's margin): the expiring one's buckets before 03:00 expire. Then kept for
            // years (the same buckets), so queries now read it, from 03:00.
            Assert.Null((await RunRollupsAsync(seeded, RollupsBuiltAt.AddHours(4))).Error);
            (await seeded.Client.PutAsJsonAsync($"/api/rollups/{id}", new { name = "expiring", query = Expiring, interval = "15m", retainDays = 3650 }, Ct))
                .EnsureSuccessStatusCode();

            // Noted, not built in yet.
            await seeded.PostAsync(
                """
                [
                  { "timestamp": "2026-11-02T01:03:00Z", "service": "api", "level": "Error", "message": "late", "Bytes": 7 },
                  { "timestamp": "2026-11-02T04:59:59Z", "service": "new", "level": "Information", "message": "late", "Bytes": 9 }
                ]
                """);
            await seeded.Server.Services.GetRequiredService<RollupLateEvents>().FlushAsync(Ct);
            foreach (var (from, to) in RollupRanges)
            {
                before[$"late {from} {to}"] = await RollupQueryAsync(seeded, new { query = Late, from, to });
                before[$"expiring {from} {to}"] = await RollupQueryAsync(seeded, new { query = Expiring, from, to });
            }
        }, RollupData);

        foreach (var (from, to) in RollupRanges)
        {
            foreach (var (name, query) in new[] { ("late", Late), ("expiring", Expiring) })
            {
                var then = before[$"{name} {from} {to}"];
                var now = await RollupQueryAsync(data, new { query, from, to });
                var range = $"{query} from {from ?? "start"} to {to ?? "now"}";
                var used = then.TryGetProperty("rollup", out var rollup) ? rollup.GetRawText() : null;
                Assert.True(used is not null || name == "expiring", $"{range}: rollup not used before");
                Assert.Equal(used, now.TryGetProperty("rollup", out var still) ? still.GetRawText() : null);
                Assert.Equal(then.GetProperty("columns").GetRawText(), now.GetProperty("columns").GetRawText());
                Assert.True(
                    then.GetProperty("rows").GetRawText() == now.GetProperty("rows").GetRawText(),
                    $"{range}:\nbefore: {then.GetProperty("rows").GetRawText()}\nafter: {now.GetProperty("rows").GetRawText()}");
            }
        }

        // The expiring one from its floor.
        var expiring = await RollupQueryAsync(data, new { query = Expiring, from = "2026-11-02T00:00:00Z", to = "2026-11-02T06:00:00Z" });
        Assert.Equal(DateTimeOffset.Parse("2026-11-02T03:00:00Z", CultureInfo.InvariantCulture), expiring.GetProperty("rollup").GetProperty("from").GetDateTimeOffset());

        var after = await RunRollupsAsync(data, RollupsBuiltAt.AddHours(4).AddMinutes(1));
        Assert.Null(after.Error);
        Assert.Equal(0, after.Started);
        Assert.True(after.LateHours >= 2, $"{after.LateHours} late hours");
        foreach (var (from, to) in RollupRanges)
        {
            await AssertRollupResultAsync(data, Late, from, to, fromRollup: true);
        }

        var progress = await data.Server.Services.GetRequiredService<IRollupStore>().ListRollupsAsync(Ct);
        Assert.Contains(progress.Values, p => p.Floor == DateTimeOffset.Parse("2026-11-02T03:00:00Z", CultureInfo.InvariantCulture));
    }

    // The data set with every definition built a day after its events.
    private async Task<Dataset> RollupDatasetAsync()
    {
        var data = await Backend.DatasetAsync("rollups", RollupData);
        if (await RollupCountAsync(data) == 0)
        {
            foreach (var (name, query, interval) in RollupDefinitions)
            {
                await CreateRollupAsync(data, name, query, interval);
            }

            var pass = await RunRollupsAsync(data, RollupsBuiltAt);
            Assert.Null(pass.Error);
            Assert.Equal(RollupDefinitions.Length, pass.Started);
        }

        return data;
    }

    // A rollup pass at `now`, then whatever the backend does once rollups are built (the sealed embedded ones seal them).
    private async Task<RollupPass> RunRollupsAsync(Dataset data, DateTimeOffset now)
    {
        var pass = await data.Server.Services.GetRequiredService<RollupRunner>().RunAsync(now, Ct);
        await Backend.RollupsBuiltAsync(data.Server);
        return pass;
    }

    // The query from the events and as a rollup may answer it: the same columns and rows; whether a rollup did.
    private static async Task<JsonElement> AssertRollupResultAsync(Dataset data, string query, string? from, string? to, bool fromRollup)
    {
        var raw = await RollupQueryAsync(data, new { query, from, to, rollups = false });
        var fast = await RollupQueryAsync(data, new { query, from, to });
        var range = $"{query} from {from ?? "start"} to {to ?? "now"}";
        Assert.False(raw.TryGetProperty("rollup", out _), range);
        Assert.True(fast.TryGetProperty("rollup", out _) == fromRollup, $"{range}: rollup {(fromRollup ? "not used" : "used")}");
        Assert.Equal(raw.GetProperty("columns").GetRawText(), fast.GetProperty("columns").GetRawText());
        Assert.True(
            raw.GetProperty("rows").GetRawText() == fast.GetProperty("rows").GetRawText(),
            $"{range}:\nevents: {raw.GetProperty("rows").GetRawText()}\nrollup: {fast.GetProperty("rows").GetRawText()}");
        Assert.Equal(raw.GetProperty("truncated").GetBoolean(), fast.GetProperty("truncated").GetBoolean());
        return fast;
    }

    private static async Task<JsonElement> RollupQueryAsync(Dataset data, object body)
    {
        var response = await data.Client.PostAsJsonAsync("/api/query", body, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static async Task<int> RollupCountAsync(Dataset data) =>
        (await data.Client.GetFromJsonAsync<JsonElement>("/api/rollups", Ct)).GetArrayLength();

    private static async Task CreateRollupAsync(Dataset data, string name, string query, string interval)
    {
        var response = await data.Client.PostAsJsonAsync("/api/rollups", new { name, query, interval }, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
    }

    // Events index from..to-1, every 6 minutes (plus a few seconds) from 2026-11-02 00:00: services, levels, numbers
    // that are sometimes text or missing, attribute and resource keys.
    private static Batch RollupBatch(int from, int to)
    {
        var start = DateTimeOffset.Parse("2026-11-02T00:00:00Z", CultureInfo.InvariantCulture);
        var events = new List<Dictionary<string, object?>>();
        for (var i = from; i < to; i++)
        {
            var e = new Dictionary<string, object?>
            {
                ["timestamp"] = (start + TimeSpan.FromMinutes(6 * i) + TimeSpan.FromSeconds(i % 7 * 13)).ToString("O", CultureInfo.InvariantCulture),
                ["level"] = new[] { "Information", "Warning", "Error", "Debug" }[i % 4],
                ["message"] = $"a{i}",
                ["Bytes"] = i * 101 % 4096,
                ["Status"] = new object[] { 200, 404, "500", 500 }[(i / 2) % 4],
            };
            if (i % 3 != 2)
            {
                e["service"] = i % 3 == 0 ? "api" : "web";
            }

            if (i % 5 == 0)
            {
                e["Elapsed"] = "slow";
            }
            else if (i % 11 != 0)
            {
                e["Elapsed"] = i * 37 % 500;
            }

            if (i % 4 != 3)
            {
                e["Http"] = new Dictionary<string, object> { ["Route"] = i % 2 == 0 ? "/a" : "/b" };
            }

            if (i % 9 != 0)
            {
                e["resource"] = new Dictionary<string, object> { ["host"] = i % 2 == 0 ? "h1" : "h2" };
            }

            events.Add(e);
        }

        return JsonSerializer.Serialize(events);
    }
}
