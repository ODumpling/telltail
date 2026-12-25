using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Core.Access;
using TellTail.Core.Cluster;
using TellTail.Core.Events;
using TellTail.Core.Rollups;
using TellTail.Data.Audit;
using TellTail.Data.Users;
using TellTail.Query;
using TellTail.Query.Rollups;
using TellTail.Server;
using TellTail.Storage.Embedded;
using static TellTail.Server.RollupEndpoints;

namespace TellTail.IntegrationTests;

/// <summary>
/// Rollups: Editors manage them, Viewers read them; the leader's job builds them (and only the leader's), a pass that
/// stops part-way or runs twice leaves them right, a changed or rebuilt definition is built again and its old buckets
/// deleted, and buckets past a rollup's retention are deleted while its newer ones keep answering after the events are
/// gone. (Query results on each store: <c>StorageConformanceTests.Rollups</c>.)
/// </summary>
public sealed class RollupTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly List<TellTailFactory> _servers = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var server in _servers)
        {
            await server.DisposeAsync();
        }

        SqliteConnection.ClearAllPools();
    }

    private TellTailFactory Server(Dictionary<string, string>? settings = null, Action<IServiceCollection>? services = null)
    {
        var server = TellTailFactory.With(settings ?? [], services);
        _servers.Add(server);
        return server;
    }

    private static async Task<RollupDto> CreateAsync(HttpClient client, object rollup)
    {
        var response = await client.PostAsJsonAsync("/api/rollups", rollup, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<RollupDto>(Ct))!;
    }

    // Events every 5 minutes over the last hours (from now), services a and b.
    private static async Task IngestAsync(HttpClient client, DateTimeOffset from, DateTimeOffset to)
    {
        var events = new List<object>();
        var i = 0;
        for (var t = from; t < to; t += TimeSpan.FromMinutes(5), i++)
        {
            events.Add(new { timestamp = t.ToString("O", CultureInfo.InvariantCulture), service = i % 2 == 0 ? "a" : "b", message = "m", Bytes = i });
        }

        (await client.PostAsJsonAsync("/api/ingest/json", events, Ct)).EnsureSuccessStatusCode();
    }

    private static async Task<JsonElement> QueryAsync(HttpClient client, object body)
    {
        var response = await client.PostAsJsonAsync("/api/query", body, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    // The query from the rollup gives the events' rows (and says so).
    private static async Task AssertFromRollupAsync(HttpClient client, string query, DateTimeOffset from, DateTimeOffset? to = null)
    {
        var raw = await QueryAsync(client, new { query, from, to, rollups = false });
        var fast = await QueryAsync(client, new { query, from, to });
        Assert.True(fast.TryGetProperty("rollup", out _), "No rollup used.");
        Assert.Equal(raw.GetProperty("rows").GetRawText(), fast.GetProperty("rows").GetRawText());
    }

    // A rollup counts every event: it answers a caller under an access policy only where it keeps what the policy's filter
    // reads, and then only of their rows.
    [Fact]
    public async Task A_rollup_answers_a_restricted_caller_only_of_what_they_may_read()
    {
        var server = Server();
        var admin = server.CreateAuthenticatedClient();
        var viewer = server.CreateAuthenticatedClient(Role.Viewer);
        var editor = server.CreateAuthenticatedClient(Role.Editor);
        var now = DateTimeOffset.UtcNow;
        var (from, to) = (now.AddDays(-4), now);
        await IngestAsync(admin, now.AddDays(-3), now.AddHours(-1));
        await CreateAsync(admin, new { name = "all", query = "select count(*)", interval = "1h" });
        await CreateAsync(admin, new { name = "services", query = "select count(*), sum(bytes) group by @Service", interval = "1h" });
        Assert.Null((await server.Services.GetRequiredService<RollupRunner>().RunAsync(now, Ct)).Error);
        foreach (var policy in new object[]
        {
            new { name = "Service a", filter = "@Service = 'a'", hiddenAttributes = new[] { "bytes" }, roles = new[] { Role.Viewer } },
            new { name = "Small", filter = "bytes < 10", roles = new[] { Role.Editor } },
        })
        {
            Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/access-policies", policy, Ct)).StatusCode);
        }

        var everything = (await QueryAsync(admin, new { query = "select count(*)", from, to })).GetProperty("rows")[0][0].GetDouble();
        var theirs = await QueryAsync(viewer, new { query = "select count(*)", from, to });
        Assert.Equal("services", theirs.GetProperty("rollup").GetProperty("name").GetString());
        Assert.Equal(everything / 2, theirs.GetProperty("rows")[0][0].GetDouble(), 1d);
        await AssertFromRollupAsync(viewer, "select count(*) group by @Service", from, to);
        await AssertFromRollupAsync(viewer, "| stats count(*) as n by @Service | sort n desc", from, to);
        var refused = await viewer.PostAsJsonAsync("/api/query", new { query = "select sum(bytes) group by @Service", from, to }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        var pipedRefused = await viewer.PostAsJsonAsync("/api/query", new { query = "| stats sum(bytes) by @Service", from, to }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, pipedRefused.StatusCode);

        // Neither rollup knows which events the other policy lets through: the events answer.
        var small = await QueryAsync(editor, new { query = "select count(*) group by @Service", from, to });
        Assert.False(small.TryGetProperty("rollup", out _));
        Assert.Equal("""[["a",5],["b",5]]""", small.GetProperty("rows").GetRawText());
        var smallPiped = await QueryAsync(editor, new { query = "| stats count(*) by @Service", from, to });
        Assert.False(smallPiped.TryGetProperty("rollup", out _));
        Assert.Equal("""[["a",5],["b",5]]""", smallPiped.GetProperty("rows").GetRawText());
    }

    // A scheduled report's now() is the time it was due. Made late, it reads no bucket that expired since, as it may be
    // deleted under the query; made on time (a little after), it reads every one kept when it was due.
    [Fact]
    public async Task A_query_as_of_an_earlier_time_reads_the_buckets_a_rollup_kept_then_and_still_does()
    {
        var server = Server();
        var admin = server.CreateAuthenticatedClient();
        var hour = TimeSpan.FromHours(1);
        var now = DateTimeOffset.UtcNow;
        var due = RollupPlanner.AlignDown(now, hour);
        var late = due.AddHours(-11);
        await IngestAsync(admin, now.AddDays(-8), now.AddHours(-12));
        await CreateAsync(admin, new { name = "week", query = "select count(*)", interval = "1h", retainDays = 7 });
        var runner = server.Services.GetRequiredService<RollupRunner>();

        // The events, over each range, are all there still: both give the same.
        async Task<DateTimeOffset?> ReadFromAsync(DateTimeOffset at)
        {
            var aggregation = new EventAggregation { Query = TqlParser.ParseAggregate("select count(*)"), From = at.AddDays(-7), To = at, Now = at };
            var result = await server.Services.GetRequiredService<RollupPlanner>().TryAggregateAsync(aggregation, AccessScope.Unrestricted, Ct);
            var events = await server.Services.GetRequiredService<StoreReads>().Events.AggregateAsync(aggregation, Ct);
            Assert.Equal(JsonSerializer.Serialize(events.Rows), JsonSerializer.Serialize(result!.Rows));
            return result.Rollup!.From;
        }

        Assert.Null((await runner.RunAsync(late, Ct)).Error);
        var first = await ReadFromAsync(late);
        Assert.True(first >= RollupPlanner.AlignDown(now.AddDays(-7).AddMinutes(-30), hour), $"{first}");

        Assert.Null((await runner.RunAsync(now, Ct)).Error);
        Assert.Equal(due.AddDays(-7), await ReadFromAsync(due));
    }

    [Theory]
    [InlineData("1h", "2026-12-14T00:00Z", "2026-12-14T00:00Z", "2026-12-07T00:00Z")]
    [InlineData("1h", "2026-12-14T00:00Z", "2026-12-14T00:00:15Z", "2026-12-07T00:00Z")]
    [InlineData("1h", "2026-12-14T00:00Z", "2026-12-14T01:29Z", "2026-12-07T00:00Z")]
    [InlineData("1h", "2026-12-14T00:00Z", "2026-12-14T01:30Z", "2026-12-07T01:00Z")]
    [InlineData("1h", "2026-12-14T00:00Z", "2026-12-14T11:00Z", "2026-12-07T10:00Z")]
    [InlineData("1d", "2026-12-14T00:00Z", "2026-12-14T11:30Z", "2026-12-07T00:00Z")]
    [InlineData("1h", "2026-12-14T00:10Z", "2026-12-14T00:10Z", "2026-12-07T01:00Z")]
    [InlineData("1h", "2026-12-14T06:00Z", "2026-12-14T00:00Z", "2026-12-07T06:00Z")]
    public void The_first_bucket_read_is_kept_as_of_the_query_and_not_about_to_be_deleted(string interval, string now, string clock, string first)
    {
        static DateTimeOffset At(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture);
        var rollup = new TellTail.Data.Rollups.RollupDefinition { Name = "r", NormalizedName = "R", Query = "select count(*)", Interval = interval == "1d" ? TimeSpan.FromDays(1) : TimeSpan.FromHours(1), RetainDays = 7 };
        Assert.Equal(At(first), RollupPlanner.Cutoff(rollup, At(now), At(clock)));
    }

    [Fact]
    public async Task Editors_create_list_update_rebuild_and_delete_rollups_that_viewers_read()
    {
        var server = Server();
        var editor = server.CreateAuthenticatedClient(Role.Editor);
        var viewer = server.CreateAuthenticatedClient(Role.Viewer);

        var created = await CreateAsync(editor, new { name = " Levels ", query = " select count(*) group by @Level ", interval = "60m", description = " By level " });
        Assert.Equal(("Levels", "select count(*) group by @Level", "1h", (int?)null, "By level", "pending", (DateTimeOffset?)null), (created.Name, created.Query, created.Interval, created.RetainDays, created.Description, created.Status, created.BuiltTo));

        var other = await CreateAsync(editor, new { name = "errors", query = "select count(*) where @Level = 'Error' group by @Service", interval = "5m", retainDays = 90 });
        Assert.Equal(["errors", "Levels"], (await viewer.GetFromJsonAsync<List<RollupDto>>("/api/rollups", Ct))!.Select(r => r.Name));
        Assert.Equal(90, (await viewer.GetFromJsonAsync<RollupDto>($"/api/rollups/{other.Id}", Ct))!.RetainDays);

        var updated = await editor.PutAsJsonAsync($"/api/rollups/{created.Id}", new { name = "by level", query = "select count(*) group by @Level", interval = "1d", retainDays = 3650 }, Ct);
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.Equal(("by level", "1d", (int?)3650, (string?)null), ((await updated.Content.ReadFromJsonAsync<RollupDto>(Ct))!) is var u ? (u.Name, u.Interval, u.RetainDays, u.Description) : default);

        Assert.Equal(HttpStatusCode.OK, (await editor.PostAsync($"/api/rollups/{created.Id}/rebuild", null, Ct)).StatusCode);

        // Viewers read only; writes with the cookie need the CSRF header.
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/rollups", new { name = "x", query = "select count(*)", interval = "1h" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync($"/api/rollups/{created.Id}/rebuild", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.DeleteAsync($"/api/rollups/{created.Id}", Ct)).StatusCode);
        editor.DefaultRequestHeaders.Remove(UserAuthentication.CsrfHeader);
        Assert.Equal(HttpStatusCode.BadRequest, (await editor.DeleteAsync($"/api/rollups/{created.Id}", Ct)).StatusCode);
        editor.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");

        Assert.Equal(HttpStatusCode.NoContent, (await editor.DeleteAsync($"/api/rollups/{created.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await editor.DeleteAsync($"/api/rollups/{created.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync($"/api/rollups/{created.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await editor.PutAsJsonAsync($"/api/rollups/{created.Id}", new { name = "x", query = "select count(*)", interval = "1h" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await editor.PostAsync($"/api/rollups/{created.Id}/rebuild", null, Ct)).StatusCode);

        var audit = server.CreateAuthenticatedClient();
        var entries = (await audit.GetFromJsonAsync<JsonElement>("/api/audit?limit=100", Ct)).GetProperty("entries").EnumerateArray()
            .Select(e => e.GetProperty("action").GetString()).Where(a => a!.StartsWith("rollup.", StringComparison.Ordinal)).ToList();
        Assert.Equal([AuditActions.RollupDelete, AuditActions.RollupRebuild, AuditActions.RollupUpdate, AuditActions.RollupCreate, AuditActions.RollupCreate], entries);
    }

    [Theory]
    [InlineData("""{ "name": "", "query": "select count(*)", "interval": "1h" }""", "name", null)]
    [InlineData("""{ "name": "x", "query": "", "interval": "1h" }""", "query", null)]
    [InlineData("""{ "name": "x", "query": "select count(*)", "interval": "30s" }""", "interval", null)]
    [InlineData("""{ "name": "x", "query": "select count(*)", "interval": "2d" }""", "interval", null)]
    [InlineData("""{ "name": "x", "query": "select count(*)", "interval": "soon" }""", "interval", null)]
    [InlineData("""{ "name": "x", "query": "select count(*)", "interval": "1h", "retainDays": 0 }""", "retainDays", null)]
    [InlineData("""{ "name": "x", "query": "select count(*)", "interval": "1h", "retainDays": 3651 }""", "retainDays", null)]
    [InlineData("""{ "name": "x", "query": "select count(*), percentile(Elapsed, 95)", "interval": "1h" }""", "query", 17)]
    [InlineData("""{ "name": "x", "query": "select count(*) group by time(5m)", "interval": "1h" }""", "query", 25)]
    [InlineData("""{ "name": "x", "query": "@Level = 'Error'", "interval": "1h" }""", "query", 0)]
    [InlineData("""{ "name": "x", "query": "select count(*) where $user = 'a'", "interval": "1h" }""", "query", 22)]
    [InlineData("""{ "name": "TAKEN", "query": "select count(*)", "interval": "1h" }""", "name", null)]
    public async Task Invalid_rollups_are_refused_saying_where(string body, string field, int? position)
    {
        var client = Server().CreateAuthenticatedClient();
        await CreateAsync(client, new { name = "taken", query = "select count(*)", interval = "1h" });

        using var content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/api/rollups", content, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.True(problem.GetProperty("errors").TryGetProperty(field, out _), problem.GetRawText());
        if (position is { } p)
        {
            Assert.Equal(p, problem.GetProperty("position").GetInt32());
        }
    }

    [Fact]
    public async Task The_job_builds_rollups_only_on_the_leader()
    {
        var election = new GatedLeaderElection();
        var server = Server(
            new() { ["Rollups:Enabled"] = "true", ["Rollups:Interval"] = "00:00:01", ["Rollups:Lag"] = "00:01:00" },
            s => s.AddSingleton<ILeaderElection>(election));
        var client = server.CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        await IngestAsync(client, now.AddHours(-3), now.AddMinutes(-2));
        await CreateAsync(client, new { name = "services", query = "select count(*), sum(Bytes) group by @Service", interval = "5m" });
        var store = server.Services.GetRequiredService<IRollupStore>();

        await Task.Delay(TimeSpan.FromSeconds(3), Ct);
        Assert.Empty(await store.ListRollupsAsync(Ct));

        election.Lead();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while ((await client.GetFromJsonAsync<List<RollupDto>>("/api/rollups", Ct))![0].Status != "ready")
        {
            Assert.True(DateTime.UtcNow < deadline, "The leader didn't build the rollup.");
            await Task.Delay(200, Ct);
        }

        await AssertFromRollupAsync(client, "select count(*), sum(Bytes) group by @Service", now.AddHours(-4));
    }

    // Two leaders at once (one that lost the lock still finishing its pass), and a pass stopped part-way: whatever
    // order their writes land in, each range is held once.
    [Fact]
    public async Task Passes_that_overlap_or_stop_part_way_leave_each_bucket_once()
    {
        var server = Server();
        var client = server.CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        await IngestAsync(client, now.AddDays(-3), now.AddMinutes(-10));
        await server.Services.GetRequiredService<DuckDbEventStore>().SealAsync(Ct);
        await IngestAsync(client, now.AddHours(-5).AddSeconds(30), now.AddMinutes(-10));
        var rollup = await CreateAsync(client, new { name = "services", query = "select count(*), sum(Bytes) group by @Service", interval = "10m" });

        // A pass stopped part-way: started, and its first day written.
        var store = server.Services.GetRequiredService<IRollupStore>();
        var shape = RollupShape.Parse(rollup.Query, TimeSpan.FromMinutes(10));
        var runner = server.Services.GetRequiredService<RollupRunner>();
        var other = ActivatorUtilities.CreateInstance<RollupRunner>(server.Services);

        // The other leader's pass and this one's at once, then this one's again.
        var passes = await Task.WhenAll(runner.RunAsync(now, Ct), other.RunAsync(now, Ct));
        Assert.All(passes, p => Assert.True(p.Error is null || p.Error.Contains("services", StringComparison.Ordinal), p.Error));
        await runner.RunAsync(now, Ct);
        await AssertFromRollupAsync(client, "select count(*), sum(Bytes) group by @Service, time(1h)", now.AddDays(-4));

        // A range written again (as the next leader does after one that wrote it but stopped before moving on).
        var key = (await store.ListRollupsAsync(Ct)).Keys.Single();
        var watermark = (await store.ListRollupsAsync(Ct))[key].Watermark;
        await store.WriteRollupAsync(new RollupWrite(key, shape, watermark - TimeSpan.FromDays(1), watermark, Advance: false), Ct);
        await store.WriteRollupAsync(new RollupWrite(key, shape, watermark - TimeSpan.FromHours(2), watermark, Advance: false), Ct);
        await AssertFromRollupAsync(client, "select count(*), sum(Bytes) group by @Service", now.AddDays(-4));

        // A write that would move a watermark it doesn't start at, or rewrite past it, is refused.
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.WriteRollupAsync(new RollupWrite(key, shape, watermark - TimeSpan.FromHours(1), watermark + TimeSpan.FromHours(1), Advance: true), Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.WriteRollupAsync(new RollupWrite(key, shape, watermark, watermark + TimeSpan.FromHours(1), Advance: false), Ct));
        await AssertFromRollupAsync(client, "select count(*), sum(Bytes) group by @Service", now.AddDays(-4));
    }

    // A changed query or interval, or a rebuild, builds the rollup again under a new key; renaming or a new retention
    // keeps what was built. Old keys' buckets go once every node has stopped reading them.
    [Fact]
    public async Task Changing_what_a_rollup_keeps_builds_it_again()
    {
        var server = Server();
        var client = server.CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        await IngestAsync(client, now.AddHours(-6), now.AddMinutes(-10));
        var store = server.Services.GetRequiredService<IRollupStore>();
        var runner = server.Services.GetRequiredService<RollupRunner>();
        var rollup = await CreateAsync(client, new { name = "services", query = "select count(*) group by @Service", interval = "5m" });
        var first = await runner.RunAsync(now, Ct);
        Assert.Equal((1, (string?)null), (first.Started, first.Error));
        var keys = (await store.ListRollupsAsync(Ct)).Keys.ToList();
        Assert.Equal("ready", (await client.GetFromJsonAsync<RollupDto>($"/api/rollups/{rollup.Id}", Ct))!.Status);

        // Renamed, written differently, kept 30 days: the same buckets.
        (await client.PutAsJsonAsync($"/api/rollups/{rollup.Id}", new { name = "by service", query = "SELECT COUNT(*) GROUP BY @Service", interval = "5m", retainDays = 30 }, Ct)).EnsureSuccessStatusCode();
        Assert.Equal(0, (await runner.RunAsync(now, Ct)).Started);
        Assert.Equal(keys, (await store.ListRollupsAsync(Ct)).Keys);

        // A new interval: built again; the old buckets kept for a grace, then deleted.
        (await client.PutAsJsonAsync($"/api/rollups/{rollup.Id}", new { name = "by service", query = "select count(*) group by @Service", interval = "10m" }, Ct)).EnsureSuccessStatusCode();
        var changed = await runner.RunAsync(now, Ct);
        Assert.Equal((1, 0), (changed.Started, changed.Deleted));
        Assert.Equal(2, (await store.ListRollupsAsync(Ct)).Count);
        await AssertFromRollupAsync(client, "select count(*) group by time(1h)", now.AddHours(-7));
        Assert.Equal(0, (await runner.RunAsync(now + runner.OrphanGrace / 2, Ct)).Deleted);
        Assert.Equal(1, (await runner.RunAsync(now + runner.OrphanGrace, Ct)).Deleted);
        var current = Assert.Single(await store.ListRollupsAsync(Ct)).Key;
        Assert.DoesNotContain(current, keys);

        // Rebuilt: a new key again.
        (await client.PostAsync($"/api/rollups/{rollup.Id}/rebuild", null, Ct)).EnsureSuccessStatusCode();
        Assert.Equal(1, (await runner.RunAsync(now + runner.OrphanGrace, Ct)).Started);
        Assert.Equal(2, (await store.ListRollupsAsync(Ct)).Count);

        // Deleted: queries read the events at once; its buckets go after the grace.
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/rollups/{rollup.Id}", Ct)).StatusCode);
        Assert.False((await QueryAsync(client, new { query = "select count(*)", from = now.AddHours(-7) })).TryGetProperty("rollup", out _));
        await runner.RunAsync(now + runner.OrphanGrace * 2, Ct);
        await runner.RunAsync(now + runner.OrphanGrace * 4, Ct);
        Assert.Empty(await store.ListRollupsAsync(Ct));
    }

    // A rollup keeps its buckets after retention deletes the events (results over that time are what was stored); its
    // own retention deletes buckets, and queries read the events before its cutoff.
    [Fact]
    public async Task Rollups_outlive_the_events_and_keep_their_own_retention()
    {
        var server = Server();
        var client = server.CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        var duck = server.Services.GetRequiredService<DuckDbEventStore>();
        await IngestAsync(client, now.AddDays(-6), now.AddDays(-4));
        await duck.SealAsync(Ct);
        await IngestAsync(client, now.AddDays(-1), now.AddMinutes(-10));
        await duck.SealAsync(Ct);
        await CreateAsync(client, new { name = "kept", query = "select count(*) group by @Service", interval = "1h" });
        await CreateAsync(client, new { name = "short", query = "select count(*), sum(Bytes)", interval = "1h", retainDays = 2 });
        var runner = server.Services.GetRequiredService<RollupRunner>();
        Assert.Null((await runner.RunAsync(now, Ct)).Error);

        var before = await QueryAsync(client, new { query = "select count(*) group by @Service", from = now.AddDays(-7), rollups = false });
        (await client.PutAsJsonAsync("/api/retention", new { eventsDays = 3 }, Ct)).EnsureSuccessStatusCode();
        await server.Services.GetRequiredService<RetentionRunner>().RunAsync(Ct);
        var events = await QueryAsync(client, new { query = "select count(*) group by @Service", from = now.AddDays(-7), rollups = false });
        Assert.NotEqual(before.GetProperty("rows").GetRawText(), events.GetProperty("rows").GetRawText());

        // The buckets before the events' retention still answer, as they were.
        var kept = await QueryAsync(client, new { query = "select count(*) group by @Service", from = now.AddDays(-7) });
        Assert.Equal("kept", kept.GetProperty("rollup").GetProperty("name").GetString());
        Assert.Equal(before.GetProperty("rows").GetRawText(), kept.GetProperty("rows").GetRawText());

        // Two days kept: from then on the buckets, before then the events (here, none any more).
        var recent = await QueryAsync(client, new { query = "select count(*), sum(Bytes)", from = now.AddDays(-7) });
        Assert.Equal("short", recent.GetProperty("rollup").GetProperty("name").GetString());
        // (As of the query: the hour may have turned since now.)
        Assert.InRange(
            recent.GetProperty("rollup").GetProperty("from").GetDateTimeOffset(),
            RollupPlanner.AlignUp(now.AddDays(-2), TimeSpan.FromHours(1)), RollupPlanner.AlignUp(DateTimeOffset.UtcNow.AddDays(-2), TimeSpan.FromHours(1)));
        var raw = await QueryAsync(client, new { query = "select count(*), sum(Bytes)", from = now.AddDays(-7), rollups = false });
        Assert.Equal(raw.GetProperty("rows").GetRawText(), recent.GetProperty("rows").GetRawText());

        // Its older buckets are gone from the store, which reads no range before them as covered.
        var store = server.Services.GetRequiredService<IRollupStore>();
        var shape = RollupShape.Parse("select count(*), sum(Bytes)", TimeSpan.FromHours(1));
        var definitions = await server.Services.GetRequiredService<RollupCatalog>().DefinitionsAsync(Ct);
        var key = definitions.Single(d => d.Definition.Name == "short").Definition.DataKey;
        var floor = RollupPlanner.AlignDown(now.AddDays(-2).AddHours(-1), TimeSpan.FromHours(1));
        Assert.Equal(floor, (await store.ListRollupsAsync(Ct))[key].Floor);
        var query = TqlParser.ParseAggregate("select count(*)");
        var old = new RollupAggregation
        {
            Key = key,
            Match = RollupMatcher.Match(query, shape)!,
            Events = new EventAggregation { Query = query, From = now.AddDays(-7), To = now.AddDays(-7) },
            RowsFrom = null,
            RowsTo = floor,
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AggregateRollupAsync(old, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AggregateRollupAsync(old with { RowsFrom = floor - TimeSpan.FromHours(1) }, Ct));
        await store.AggregateRollupAsync(old with { RowsFrom = floor }, Ct);
    }

    // A late event's hour noted while a save of that hour runs (after its rebuild read the events) is saved again: a
    // note committed after the first, replacing it (one note an hour, from its earliest late event).
    [Fact]
    public async Task An_hour_noted_during_a_save_is_saved_again()
    {
        RollupLateEvents? late = null;
        var hour = RollupPlanner.AlignDown(DateTimeOffset.UtcNow.AddHours(-3), TimeSpan.FromHours(1));
        var interceptor = new SaveHook(() => late!.OnCommitted([Event(hour.AddMinutes(40))]));
        var server = Server(services: services => services.ConfigureDbContext<TellTail.Data.SqliteMetadataDbContext>(o => o.AddInterceptors(interceptor)));

        // On its own, so nothing else notes meanwhile.
        late = new RollupLateEvents(
            server.Services.GetRequiredService<IServiceScopeFactory>(), Microsoft.Extensions.Options.Options.Create(new RollupOptions()), TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<RollupLateEvents>.Instance);
        using var scope = server.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TellTail.Data.MetadataDbContext>();

        late.OnCommitted([Event(hour.AddMinutes(20)), Event(hour.AddMinutes(30))]);
        interceptor.Armed = true;
        await late.FlushAsync(Ct);
        interceptor.Armed = false;
        var first = Assert.Single(await db.RollupLateHours.AsNoTracking().ToListAsync(Ct));
        Assert.Equal((RollupLateEvents.HourOf(hour), TimeSpan.FromMinutes(20).Ticks), (first.Hour, first.FromTicks));
        await late.FlushAsync(Ct);
        var again = Assert.Single(await db.RollupLateHours.AsNoTracking().ToListAsync(Ct));
        Assert.True(again.Id > first.Id, "The hour wasn't saved again.");
        Assert.Equal((first.Hour, first.FromTicks), (again.Hour, again.FromTicks));
    }

    // Late events are noted with rollups off (on this node, or everywhere for a while), so their hours are built again
    // once the leader builds; an hour noted again and again stays one note, from its earliest late event.
    [Fact]
    public async Task Late_events_are_noted_with_rollups_off_one_note_an_hour()
    {
        var server = Server();
        var client = server.CreateAuthenticatedClient();
        var late = server.Services.GetRequiredService<RollupLateEvents>();
        var hour = RollupPlanner.AlignDown(DateTimeOffset.UtcNow.AddHours(-5), TimeSpan.FromHours(1));
        using var scope = server.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TellTail.Data.MetadataDbContext>();
        async Task<List<(long, long)>> NotesAsync() => [.. (await db.RollupLateHours.AsNoTracking().ToListAsync(Ct)).Select(n => (n.Hour, n.FromTicks)).Order()];

        await IngestAsync(client, hour.AddMinutes(30), hour.AddMinutes(40));
        await late.FlushAsync(Ct);
        Assert.Equal([(RollupLateEvents.HourOf(hour), TimeSpan.FromMinutes(30).Ticks)], await NotesAsync());

        await IngestAsync(client, hour.AddMinutes(50), hour.AddMinutes(55));
        await late.FlushAsync(Ct);
        await IngestAsync(client, hour.AddMinutes(10), hour.AddMinutes(15));
        await IngestAsync(client, hour.AddHours(1), hour.AddHours(1).AddMinutes(5));
        await late.FlushAsync(Ct);
        Assert.Equal([(RollupLateEvents.HourOf(hour), TimeSpan.FromMinutes(10).Ticks), (RollupLateEvents.HourOf(hour) + 1, 0)], await NotesAsync());
    }

    // An event committed late but after a rollup's watermark (not late for it) builds nothing again; one before builds
    // its bucket on, not the hour's earlier buckets.
    [Fact]
    public async Task Late_events_build_again_only_the_buckets_from_theirs()
    {
        var server = Server(services: s => s.AddSingleton<IRollupStore>(sp => new FlakyRollupStore(sp.GetRequiredService<DuckDbEventStore>())));
        var client = server.CreateAuthenticatedClient();
        var store = (FlakyRollupStore)server.Services.GetRequiredService<IRollupStore>();
        var runner = server.Services.GetRequiredService<RollupRunner>();
        var late = server.Services.GetRequiredService<RollupLateEvents>();
        var now = DateTimeOffset.UtcNow;
        await IngestAsync(client, now.AddHours(-2), now.AddMinutes(-10));
        var rollup = await CreateAsync(client, new { name = "minutes", query = "select count(*)", interval = "1m" });
        await late.FlushAsync(Ct);
        Assert.Null((await runner.RunAsync(now, Ct)).Error);
        var watermark = Assert.Single(await store.ListRollupsAsync(Ct)).Value.Watermark;

        // Three minutes late, at a rollup built to five minutes ago.
        (await client.PostAsJsonAsync("/api/ingest/json", new[] { new { timestamp = now.AddMinutes(-3), service = "a", message = "late" } }, Ct)).EnsureSuccessStatusCode();
        await late.FlushAsync(Ct);
        var pass = await runner.RunAsync(now, Ct);
        Assert.Equal((0, 1), (pass.Written, pass.LateHours));

        // Twenty minutes late: from its bucket to the watermark.
        var written = store.Written.Count;
        var at = watermark.AddMinutes(-15).AddSeconds(10);
        (await client.PostAsJsonAsync("/api/ingest/json", new[] { new { timestamp = at, service = "a", message = "late" } }, Ct)).EnsureSuccessStatusCode();
        await late.FlushAsync(Ct);
        pass = await runner.RunAsync(now, Ct);
        Assert.Equal((1, 1), (pass.Written, pass.LateHours));
        var write = Assert.Single(store.Written.Skip(written));
        var hourEnd = RollupLateEvents.HourStart(RollupLateEvents.HourOf(at)) + TimeSpan.FromHours(1);
        Assert.Equal((RollupPlanner.AlignDown(at, TimeSpan.FromMinutes(1)), hourEnd < watermark ? hourEnd : watermark), (write.From, write.To));
        await AssertFromRollupAsync(client, rollup.Query + " group by time(1m)", now.AddHours(-3));
    }

    // Late hours: each rollup's within the retention that may hold its events (a rule whose filter can't match them
    // doesn't count), the first noted taken a pass at a time, all of them dropped when nothing is built.
    [Fact]
    public async Task Late_hours_are_built_within_retention_that_may_hold_the_events_a_bounded_number_a_pass()
    {
        var now = DateTimeOffset.Parse("2026-11-10T00:00:00Z", CultureInfo.InvariantCulture);
        var retention = new TellTail.Data.Retention.RetentionSettings
        {
            EventsDays = 30,
            EventRules = [new("@Service = 'debug'", 1), new("@Level in ['Debug', 'Verbose']", 3), new("not a filter (", 20)],
        };
        var debugOnly = new TellTail.Data.Retention.RetentionSettings { EventsDays = 30, EventRules = [new("@Service = 'debug'", 1)] };
        Assert.Equal(now - TimeSpan.FromDays(20) + TimeSpan.FromHours(1), RollupRunner.Horizon(retention, TqlParser.Parse("@Service = 'payments' and @Level = 'Error'"), now));
        Assert.Equal(now - TimeSpan.FromDays(1) + TimeSpan.FromHours(1), RollupRunner.Horizon(retention, TqlParser.Parse("@Service = 'debug'"), now));
        Assert.Equal(now - TimeSpan.FromDays(1) + TimeSpan.FromHours(1), RollupRunner.Horizon(retention, null, now));
        Assert.Equal(now - TimeSpan.FromDays(30) + TimeSpan.FromHours(1), RollupRunner.Horizon(debugOnly, TqlParser.Parse("@Service in ['a', 'b']"), now));

        // What earlier policies may have deleted: all events, or those of a filter the rollup's may share.
        var earlier = new TellTail.Data.Retention.RetentionSettings
        {
            EventsDays = 30,
            DeletedBefore = [new(null, now - TimeSpan.FromDays(10)), new("@Service = 'debug'", now - TimeSpan.FromDays(2))],
        };
        Assert.Equal(now - TimeSpan.FromDays(10) + TimeSpan.FromHours(1), RollupRunner.Horizon(earlier, TqlParser.Parse("@Service = 'payments'"), now));
        Assert.Equal(now - TimeSpan.FromDays(2) + TimeSpan.FromHours(1), RollupRunner.Horizon(earlier, null, now));
        Assert.Equal(now - TimeSpan.FromDays(10) + TimeSpan.FromHours(1), RollupRunner.Horizon(new() { DeletedBefore = [new(null, now - TimeSpan.FromDays(10))] }, null, now));
        var replaced = TellTail.Data.Retention.RetentionSettings.DeletedBeforeAfter(
            new() { EventsDays = 5, EventRules = [new("@Service = 'debug'", 1)], DeletedBefore = [new(null, now - TimeSpan.FromDays(9)), new("@Level = 'Debug'", now - TimeSpan.FromDays(3))] },
            now);
        Assert.Equal(
            [new(null, now - TimeSpan.FromDays(5), null, 5), new("@Level = 'Debug'", now - TimeSpan.FromDays(3)), new("@Service = 'debug'", now - TimeSpan.FromDays(1), null, 1)],
            replaced.OrderBy(b => b.Filter, StringComparer.Ordinal));

        // Until a pass applies the policy that replaced it, one may still delete by its age (ClickHouse's TTL does): as of
        // now; settled, as of then.
        var pending = new TellTail.Data.Retention.RetentionBoundary(null, now - TimeSpan.FromDays(10), null, 1);
        Assert.Equal(now - TimeSpan.FromDays(1) + TimeSpan.FromHours(1), RollupRunner.Horizon(new() { DeletedBefore = [pending] }, null, now));
        var applied = pending.Settle(now - TimeSpan.FromDays(2));
        Assert.Equal(new TellTail.Data.Retention.RetentionBoundary(null, now - TimeSpan.FromDays(3), now - TimeSpan.FromDays(2)), applied);
        Assert.Equal(now - TimeSpan.FromDays(3) + TimeSpan.FromHours(1), RollupRunner.Horizon(new() { DeletedBefore = [applied] }, null, now));
        Assert.Equal(applied, applied.Settle(now));

        // Past the most kept, the oldest filters' boundaries are folded into the one for every event.
        var many = TellTail.Data.Retention.RetentionSettings.Merge(
            Enumerable.Range(0, 60).Select(i => new TellTail.Data.Retention.RetentionBoundary($"Shard = {i}", now - TimeSpan.FromDays(100 - i)))
                .Append(new(null, now - TimeSpan.FromDays(200))));
        Assert.Equal(TellTail.Data.Retention.RetentionSettings.MaxDeletedBefore, many.Count);
        Assert.Equal(now - TimeSpan.FromDays(100 - 10), Assert.Single(many, b => b.Filter is null).Before);
        Assert.Equal(Enumerable.Range(11, 49).Select(i => $"Shard = {i}").Order(StringComparer.Ordinal), many.Where(b => b.Filter is not null).Select(b => b.Filter!).Order(StringComparer.Ordinal));

        // A boundary settled an hour or more before the rollup's data key was given doesn't hold it back; one settled
        // later, or not yet, does (and every one, without a start).
        var settledAt = now - TimeSpan.FromDays(3);
        var settledEarlier = new TellTail.Data.Retention.RetentionSettings
        {
            DeletedBefore = [new(null, now - TimeSpan.FromDays(10), settledAt), new(null, now - TimeSpan.FromDays(20))],
        };
        Assert.Equal(now - TimeSpan.FromDays(20) + TimeSpan.FromHours(1), RollupRunner.Horizon(settledEarlier, null, now, settledAt + TimeSpan.FromHours(1)));
        Assert.Equal(now - TimeSpan.FromDays(10) + TimeSpan.FromHours(1), RollupRunner.Horizon(settledEarlier, null, now, settledAt + TimeSpan.FromMinutes(59)));
        Assert.Equal(now - TimeSpan.FromDays(10) + TimeSpan.FromHours(1), RollupRunner.Horizon(settledEarlier, null, now));
        Assert.Null(RollupRunner.Horizon(new() { DeletedBefore = [new(null, now - TimeSpan.FromDays(10), settledAt)] }, null, now, now));

        // Of one filter's, those another is as late as and settled no later than go; past the most kept, each filter's are
        // made one (the latest, settled once all are).
        Assert.Equal(
            [new(null, now - TimeSpan.FromDays(10), settledAt), new(null, now - TimeSpan.FromDays(20))],
            TellTail.Data.Retention.RetentionSettings.Merge(
            [
                new(null, now - TimeSpan.FromDays(20)), new(null, now - TimeSpan.FromDays(25)), new(null, now - TimeSpan.FromDays(10), settledAt),
                new(null, now - TimeSpan.FromDays(30), settledAt - TimeSpan.FromDays(1)),
            ]));
        var steps = TellTail.Data.Retention.RetentionSettings.Merge(
            Enumerable.Range(1, 60).Select(i => new TellTail.Data.Retention.RetentionBoundary("@Level = 'Debug'", now - TimeSpan.FromDays(i), settledAt + TimeSpan.FromHours(i))));
        Assert.Equal(new TellTail.Data.Retention.RetentionBoundary("@Level = 'Debug'", now - TimeSpan.FromDays(1), settledAt + TimeSpan.FromHours(60)), Assert.Single(steps));
        Assert.Equal(
            new TellTail.Data.Retention.RetentionBoundary("@Level = 'Debug'", now - TimeSpan.FromDays(1)),
            Assert.Single(TellTail.Data.Retention.RetentionSettings.Merge(Enumerable.Range(1, 60).Select(i => new TellTail.Data.Retention.RetentionBoundary(
                "@Level = 'Debug'", now - TimeSpan.FromDays(i), i == 60 ? null : settledAt + TimeSpan.FromHours(i))))));

        var server = Server();
        var client = server.CreateAuthenticatedClient();
        var runner = server.Services.GetRequiredService<RollupRunner>();
        using var scope = server.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TellTail.Data.MetadataDbContext>();
        var first = (long)(DateTimeOffset.UtcNow.AddDays(-5) - DateTimeOffset.UnixEpoch).TotalHours;
        async Task NoteAsync(int hours)
        {
            for (var i = 0; i < hours; i++)
            {
                db.RollupLateHours.Add(new TellTail.Data.Rollups.RollupLateHour { Hour = first + i });
                db.RollupLateHours.Add(new TellTail.Data.Rollups.RollupLateHour { Hour = first + i });
            }

            await db.SaveChangesAsync(Ct);
        }

        await NoteAsync(100);
        Assert.Equal(0, (await runner.RunAsync(cancellationToken: Ct)).LateHours);
        Assert.Equal(0, await db.RollupLateHours.CountAsync(Ct));

        await IngestAsync(client, DateTimeOffset.UtcNow.AddDays(-6), DateTimeOffset.UtcNow.AddDays(-1));
        await CreateAsync(client, new { name = "hours", query = "select count(*)", interval = "1h" });
        Assert.Null((await runner.RunAsync(cancellationToken: Ct)).Error);
        await NoteAsync(100);
        var pass = await runner.RunAsync(cancellationToken: Ct);
        Assert.Equal((RollupRunner.MaxLateHoursPerPass, (string?)null), (pass.LateHours, pass.Error));
        Assert.Equal((100 - RollupRunner.MaxLateHoursPerPass) * 2, await db.RollupLateHours.CountAsync(Ct));
        Assert.Equal(first + RollupRunner.MaxLateHoursPerPass, await db.RollupLateHours.MinAsync(h => h.Hour, Ct));

        // An hour noted again (its notes replaced by one) keeps its turn: the next pass takes it with the 47 after it.
        var waiting = first + RollupRunner.MaxLateHoursPerPass;
        var late = new RollupLateEvents(
            server.Services.GetRequiredService<IServiceScopeFactory>(), Microsoft.Extensions.Options.Options.Create(new RollupOptions()), TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<RollupLateEvents>.Instance);
        late.OnCommitted([Event(RollupLateEvents.HourStart(waiting).AddMinutes(30))]);
        await late.FlushAsync(Ct);
        Assert.Single(await db.RollupLateHours.Where(h => h.Hour == waiting).ToListAsync(Ct));
        pass = await runner.RunAsync(cancellationToken: Ct);
        Assert.Equal((RollupRunner.MaxLateHoursPerPass, (string?)null), (pass.LateHours, pass.Error));
        Assert.Equal(waiting + RollupRunner.MaxLateHoursPerPass, await db.RollupLateHours.MinAsync(h => h.Hour, Ct));
    }

    // Hours noted again while a pass builds them go to the back: those noted on every pass don't keep the front for good,
    // holding off the hours after them.
    [Fact]
    public async Task Hours_noted_again_while_built_wait_behind_the_rest()
    {
        var server = Server(services: s => s.AddSingleton<IRollupStore>(sp => new FlakyRollupStore(sp.GetRequiredService<DuckDbEventStore>())));
        var client = server.CreateAuthenticatedClient();
        var store = (FlakyRollupStore)server.Services.GetRequiredService<IRollupStore>();
        var runner = server.Services.GetRequiredService<RollupRunner>();
        await IngestAsync(client, DateTimeOffset.UtcNow.AddDays(-6), DateTimeOffset.UtcNow.AddDays(-1));
        await CreateAsync(client, new { name = "hours", query = "select count(*)", interval = "1h" });
        Assert.Null((await runner.RunAsync(cancellationToken: Ct)).Error);

        using var scope = server.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TellTail.Data.MetadataDbContext>();
        var first = (long)(DateTimeOffset.UtcNow.AddDays(-5) - DateTimeOffset.UnixEpoch).TotalHours;
        var last = first + RollupRunner.MaxLateHoursPerPass;
        for (var hour = first; hour <= last; hour++)
        {
            db.RollupLateHours.Add(new TellTail.Data.Rollups.RollupLateHour { Hour = hour });
        }

        await db.SaveChangesAsync(Ct);

        // In the first pass, late events arrive in every hour it took, as it builds them; the next takes the one left first.
        var late = new RollupLateEvents(
            server.Services.GetRequiredService<IServiceScopeFactory>(), Microsoft.Extensions.Options.Options.Create(new RollupOptions()), TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<RollupLateEvents>.Instance);
        var taken = new List<long>();
        var noting = true;
        store.BeforeWrite = async write =>
        {
            if (!write.Advance && taken.Count == 0)
            {
                using var reading = server.Services.CreateScope();
                var notes = reading.ServiceProvider.GetRequiredService<TellTail.Data.MetadataDbContext>().RollupLateHours;
                var hours = await notes.GroupBy(h => h.Hour).Select(g => new { g.Key, First = g.Min(h => h.Queued ?? h.Id) })
                    .OrderBy(h => h.First).Take(RollupRunner.MaxLateHoursPerPass).Select(h => h.Key).ToListAsync(Ct);
                taken.AddRange(hours);
                if (noting)
                {
                    late.OnCommitted([.. hours.Select(h => Event(RollupLateEvents.HourStart(h).AddMinutes(30)))]);
                    await late.FlushAsync(Ct);
                }
            }
        };

        Assert.Null((await runner.RunAsync(cancellationToken: Ct)).Error);
        Assert.DoesNotContain(last, taken);
        (taken, noting) = ([], false);
        Assert.Null((await runner.RunAsync(cancellationToken: Ct)).Error);
        Assert.Contains(last, taken);
        Assert.Empty(await db.RollupLateHours.Where(h => h.Hour == last).ToListAsync(Ct));
    }

    // A rollup whose writes fail says so (status failing, why) while the others build; one failing to build late events
    // in is built forward again from there (read from the events meanwhile), the hours' notes deleted all the same.
    [Fact]
    public async Task A_failing_rollup_says_why_and_holds_up_neither_the_others_nor_late_events()
    {
        var server = Server(services: s => s.AddSingleton<IRollupStore>(sp => new FlakyRollupStore(sp.GetRequiredService<DuckDbEventStore>())));
        var client = server.CreateAuthenticatedClient();
        var store = (FlakyRollupStore)server.Services.GetRequiredService<IRollupStore>();
        var runner = server.Services.GetRequiredService<RollupRunner>();
        var now = DateTimeOffset.UtcNow;
        await IngestAsync(client, now.AddDays(-3), now.AddMinutes(-10));
        await CreateAsync(client, new { name = "good", query = "select count(*) group by @Service", interval = "1h" });
        var bad = await CreateAsync(client, new { name = "bad", query = "select count(*), sum(Bytes)", interval = "1h" });
        Assert.Null((await runner.RunAsync(now, Ct)).Error);
        var built = await store.ListRollupsAsync(Ct);
        var badKey = built.Single(p => p.Value.Signature == RollupShape.Parse(bad.Query, TimeSpan.FromHours(1)).Signature).Key;
        var goodKey = built.Keys.Single(k => k != badKey);

        // Late events in two hours, two days back; building them into "bad" fails.
        var hour = RollupLateEvents.HourOf(now.AddDays(-2));
        long[] hours = [hour, hour + 5];
        async Task<List<(long Hour, Guid? Key)>> NotesAsync()
        {
            using var scope = server.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TellTail.Data.MetadataDbContext>();
            return [.. (await db.RollupLateHours.ToListAsync(Ct)).Select(n => (n.Hour, n.DataKey)).Order()];
        }

        using (var scope = server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TellTail.Data.MetadataDbContext>();
            db.RollupLateHours.AddRange(hours.Select(h => new TellTail.Data.Rollups.RollupLateHour { Hour = h }));
            await db.SaveChangesAsync(Ct);
        }

        store.Failing = w => w.Key == badKey;
        var pass = await runner.RunAsync(now, Ct);
        Assert.Equal("bad: Disk on fire.", pass.Error);
        Assert.Equal(2, pass.LateHours);

        // Its hours are noted again for it alone; its watermark and the other's stay, and the other's hours are built.
        Assert.Equal(hours.Select(h => (h, (Guid?)badKey)), await NotesAsync());
        var progress = await store.ListRollupsAsync(Ct);
        Assert.Equal((built[badKey].Watermark, built[goodKey].Watermark), (progress[badKey].Watermark, progress[goodKey].Watermark));
        Assert.Equal(2, store.Written.Count(w => w.Key == goodKey && !w.Advance));
        var listed = (await client.GetFromJsonAsync<RollupDto[]>("/api/rollups", Ct))!;
        Assert.Equal(("failing", "Disk on fire."), listed.Where(r => r.Name == "bad").Select(r => (r.Status, r.Error)).Single());
        Assert.Equal(("ready", (string?)null), listed.Where(r => r.Name == "good").Select(r => (r.Status, r.Error)).Single());

        // Still failing: still said, its hours noted again; a new hour noted meanwhile is built into the other.
        using (var scope = server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TellTail.Data.MetadataDbContext>();
            db.RollupLateHours.Add(new TellTail.Data.Rollups.RollupLateHour { Hour = hour + 10 });
            await db.SaveChangesAsync(Ct);
        }

        Assert.Equal("bad: Disk on fire.", (await runner.RunAsync(now, Ct)).Error);
        Assert.Equal(hours.Append(hour + 10).Select(h => (h, (Guid?)badKey)), await NotesAsync());
        Assert.Equal(3, store.Written.Count(w => w.Key == goodKey && !w.Advance));
        Assert.Equal("failing", (await client.GetFromJsonAsync<RollupDto[]>("/api/rollups", Ct))!.Single(r => r.Name == "bad").Status);

        // Writing again: its hours are built (into it alone), and it's no longer failing.
        store.Failing = null;
        Assert.Null((await runner.RunAsync(now, Ct)).Error);
        Assert.Empty(await NotesAsync());
        Assert.Equal(3, store.Written.Count(w => w.Key == goodKey && !w.Advance));
        Assert.Equal(("ready", (string?)null), (await client.GetFromJsonAsync<RollupDto[]>("/api/rollups", Ct))!.Where(r => r.Name == "bad").Select(r => (r.Status, r.Error)).Single());
        await AssertFromRollupAsync(client, bad.Query, now.AddDays(-4));
    }

    // Retention made longer after a shorter one deleted events: a late event in a bucket the shorter one emptied isn't
    // built in (which would replace the bucket's count with the late event's alone).
    [Fact]
    public async Task Late_events_never_replace_buckets_an_earlier_retention_emptied()
    {
        var server = Server();
        var client = server.CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        await IngestAsync(client, now.AddDays(-6), now.AddDays(-4));
        await server.Services.GetRequiredService<DuckDbEventStore>().SealAsync(Ct);
        await CreateAsync(client, new { name = "count", query = "select count(*)", interval = "1h" });
        var runner = server.Services.GetRequiredService<RollupRunner>();
        Assert.Null((await runner.RunAsync(now, Ct)).Error);
        var range = new { query = "select count(*) group by time(1h)", from = now.AddDays(-7), to = now.AddDays(-3) };
        var built = await QueryAsync(client, range);
        Assert.True(built.TryGetProperty("rollup", out _));

        (await client.PutAsJsonAsync("/api/retention", new { eventsDays = 2 }, Ct)).EnsureSuccessStatusCode();
        await server.Services.GetRequiredService<RetentionRunner>().RunAsync(Ct);
        (await client.PutAsJsonAsync("/api/retention", new { eventsDays = 7 }, Ct)).EnsureSuccessStatusCode();
        // Applied since (settled): the rollup had built its buckets before, so it still counts what was deleted.
        await server.Services.GetRequiredService<RetentionRunner>().RunAsync(Ct);
        using var scope = server.Services.CreateScope();
        var retention = await scope.ServiceProvider.GetRequiredService<TellTail.Data.Retention.RetentionSettingsService>().GetAsync(Ct);
        var deleted = Assert.Single(retention.DeletedBefore);
        Assert.Null(deleted.Filter);
        Assert.InRange(deleted.Before, now.AddDays(-2), DateTimeOffset.UtcNow.AddDays(-2));
        Assert.NotNull(deleted.Settled);

        // A late event five days back, in an hour retention emptied: noted, and left out.
        var late = now.AddDays(-5);
        (await client.PostAsJsonAsync("/api/ingest/json", new[] { new { timestamp = late, service = "a", message = "late" } }, Ct)).EnsureSuccessStatusCode();
        var db = scope.ServiceProvider.GetRequiredService<TellTail.Data.MetadataDbContext>();
        db.RollupLateHours.Add(new TellTail.Data.Rollups.RollupLateHour { Hour = RollupLateEvents.HourOf(late) });
        await db.SaveChangesAsync(Ct);
        var pass = await runner.RunAsync(now, Ct);
        Assert.Equal((1, 0, (string?)null), (pass.LateHours, pass.Written, pass.Error));
        Assert.Equal(built.GetProperty("rows").GetRawText(), (await QueryAsync(client, range)).GetProperty("rows").GetRawText());
    }

    // A rollup started (its data key given) an hour or more after retention applied a longer policy never counted what
    // the shorter one deleted: late events before that boundary are built into it, so it answers as the events do. The
    // boundary settles only once a pass has applied the policy that is still saved.
    [Fact]
    public async Task Late_events_are_built_into_a_rollup_started_after_retention_was_made_longer()
    {
        var server = Server();
        var client = server.CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        await IngestAsync(client, now.AddDays(-6), now.AddDays(-1));
        await server.Services.GetRequiredService<DuckDbEventStore>().SealAsync(Ct);
        var retentionRunner = server.Services.GetRequiredService<RetentionRunner>();
        (await client.PutAsJsonAsync("/api/retention", new { eventsDays = 2 }, Ct)).EnsureSuccessStatusCode();
        Assert.Null((await retentionRunner.RunAsync(Ct)).Error);
        (await client.PutAsJsonAsync("/api/retention", new { }, Ct)).EnsureSuccessStatusCode();
        using var scope = server.Services.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<TellTail.Data.Retention.RetentionSettingsService>();
        var db = scope.ServiceProvider.GetRequiredService<TellTail.Data.MetadataDbContext>();
        Assert.Null(Assert.Single((await settings.GetAsync(Ct)).DeletedBefore).Settled);

        // Not by a pass of the policy replaced (read before the save), only by one of the policy saved.
        Assert.False(await settings.SettleAsync(new() { EventsDays = 2 }, DateTimeOffset.UtcNow, Ct));
        Assert.Null(Assert.Single((await settings.GetAsync(Ct)).DeletedBefore).Settled);
        var applying = DateTimeOffset.UtcNow;
        Assert.Null((await retentionRunner.RunAsync(Ct)).Error);
        var settled = Assert.Single((await settings.GetAsync(Ct)).DeletedBefore).Settled;
        Assert.NotNull(settled);
        Assert.InRange(settled.Value, applying, DateTimeOffset.UtcNow);
        Assert.False(await settings.SettleAsync(await settings.GetAsync(Ct), DateTimeOffset.UtcNow, Ct));

        // A rollup made two hours after that pass (its data key given then).
        await CreateAsync(client, new { name = "count", query = "select count(*)", interval = "1h" });
        await db.Rollups.ExecuteUpdateAsync(s => s.SetProperty(r => r.DataKeyAt, settled.Value.AddHours(2)), Ct);
        var runner = server.Services.GetRequiredService<RollupRunner>();
        Assert.Null((await runner.RunAsync(now, Ct)).Error);

        // A late event five days back, before the boundary: built in.
        var late = now.AddDays(-5);
        (await client.PostAsJsonAsync("/api/ingest/json", new[] { new { timestamp = late, service = "a", message = "late" } }, Ct)).EnsureSuccessStatusCode();
        db.RollupLateHours.Add(new TellTail.Data.Rollups.RollupLateHour { Hour = RollupLateEvents.HourOf(late) });
        await db.SaveChangesAsync(Ct);
        var pass = await runner.RunAsync(now, Ct);
        Assert.Equal((1, 1, (string?)null), (pass.LateHours, pass.Written, pass.Error));
        await AssertFromRollupAsync(client, "select count(*)", now.AddDays(-7), now.AddDays(-2));
        await AssertFromRollupAsync(client, "select count(*) group by time(1h)", now.AddDays(-7), now.AddDays(-2));
    }

    // Of two rollups matching a query that starts before both, the one whose buckets go back further answers: one that
    // started earlier but has expired its buckets since holds less than one started later and keeping them all.
    [Fact]
    public async Task A_query_reads_the_rollup_whose_buckets_go_back_furthest()
    {
        var server = Server();
        var client = server.CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        var hour = TimeSpan.FromHours(1);
        await IngestAsync(client, now.AddDays(-5), now.AddHours(-1));
        await CreateAsync(client, new { name = "kept", query = "select count(*)", interval = "1h", retainDays = 2 });
        await CreateAsync(client, new { name = "all", query = "select count(*)", interval = "1h" });
        Dictionary<string, Guid> keys;
        using (var scope = server.Services.CreateScope())
        {
            keys = await scope.ServiceProvider.GetRequiredService<TellTail.Data.MetadataDbContext>().Rollups.ToDictionaryAsync(r => r.Name, r => r.DataKey, Ct);
        }

        // "kept" started ten days back (where the oldest event was then) and has expired all but its last two days; "all"
        // started at the oldest event now, five days back.
        var store = server.Services.GetRequiredService<IRollupStore>();
        var shape = RollupShape.Parse("select count(*)", hour);
        var built = RollupPlanner.AlignDown(now.AddHours(-1), hour);
        async Task BuildAsync(Guid key, DateTimeOffset from)
        {
            await store.StartRollupAsync(key, shape.Signature, from, cancellationToken: Ct);
            for (var at = from; at < built; at += TimeSpan.FromDays(1))
            {
                await store.WriteRollupAsync(new RollupWrite(key, shape, at, at.AddDays(1) < built ? at.AddDays(1) : built, Advance: true), Ct);
            }
        }

        await BuildAsync(keys["kept"], RollupPlanner.AlignDown(now.AddDays(-10), hour));
        await store.ExpireRollupAsync(keys["kept"], RollupPlanner.AlignDown(now.AddDays(-2).AddHours(-1), hour), Ct);
        await BuildAsync(keys["all"], RollupPlanner.AlignDown(now.AddDays(-5), hour));
        server.Services.GetRequiredService<RollupCatalog>().ProgressChanged();

        var result = await QueryAsync(client, new { query = "select count(*)", from = now.AddDays(-7), to = now.AddHours(-1) });
        Assert.Equal("all", result.GetProperty("rollup").GetProperty("name").GetString());
        await AssertFromRollupAsync(client, "select count(*)", now.AddDays(-7), now.AddHours(-1));
    }

    // Of two rollups of one interval started a bucket apart, the earlier answers a range from before both: its first bucket
    // counts events retention has deleted since, though the other, built further, covers as much of the range.
    [Fact]
    public async Task A_query_reads_the_rollup_started_a_bucket_earlier()
    {
        var server = Server();
        var client = server.CreateAuthenticatedClient();
        var hour = TimeSpan.FromHours(1);
        var start = RollupPlanner.AlignDown(DateTimeOffset.UtcNow.AddDays(-6), hour);
        (await client.PostAsJsonAsync(
            "/api/ingest/json",
            new[] { new { timestamp = start.AddMinutes(10), service = "a", message = "m" }, new { timestamp = start.AddMinutes(70), service = "a", message = "m" } },
            Ct)).EnsureSuccessStatusCode();
        await server.Services.GetRequiredService<DuckDbEventStore>().SealAsync(Ct);
        await CreateAsync(client, new { name = "earlier", query = "select count(*)", interval = "1h" });
        await CreateAsync(client, new { name = "later", query = "select count(*)", interval = "1h" });
        Dictionary<string, Guid> keys;
        using (var scope = server.Services.CreateScope())
        {
            keys = await scope.ServiceProvider.GetRequiredService<TellTail.Data.MetadataDbContext>().Rollups.ToDictionaryAsync(r => r.Name, r => r.DataKey, Ct);
        }

        var store = server.Services.GetRequiredService<IRollupStore>();
        var shape = RollupShape.Parse("select count(*)", hour);
        async Task BuildAsync(Guid key, DateTimeOffset from, DateTimeOffset to)
        {
            await store.StartRollupAsync(key, shape.Signature, from, cancellationToken: Ct);
            await store.WriteRollupAsync(new RollupWrite(key, shape, from, to, Advance: true), Ct);
        }

        // "earlier" counts both events, which retention then deletes; "later" starts a bucket on, and is built further.
        await BuildAsync(keys["earlier"], start, start.AddHours(3));
        (await client.PutAsJsonAsync("/api/retention", new { eventsDays = 2 }, Ct)).EnsureSuccessStatusCode();
        Assert.Null((await server.Services.GetRequiredService<RetentionRunner>().RunAsync(Ct)).Error);
        await BuildAsync(keys["later"], start.AddHours(1), start.AddHours(5));
        server.Services.GetRequiredService<RollupCatalog>().ProgressChanged();

        var result = await QueryAsync(client, new { query = "select count(*)", from = start, to = start.AddHours(5) });
        Assert.Equal("earlier", result.GetProperty("rollup").GetProperty("name").GetString());
        Assert.Equal("[[2]]", result.GetProperty("rows").GetRawText());
        Assert.Equal("[[0]]", (await QueryAsync(client, new { query = "select count(*)", from = start, to = start.AddHours(5), rollups = false })).GetProperty("rows").GetRawText());
    }

    // One started inside the other's first bucket (by a shorter interval) and built further: the query still reads the one
    // whose first bucket holds an event retention has since deleted.
    [Fact]
    public async Task A_query_reads_the_rollup_holding_history_the_other_started_inside_of()
    {
        var server = Server();
        var client = server.CreateAuthenticatedClient();
        var start = RollupPlanner.AlignDown(DateTimeOffset.UtcNow.AddDays(-6), TimeSpan.FromHours(1));
        (await client.PostAsJsonAsync("/api/ingest/json", new[] { new { timestamp = start.AddMinutes(15), service = "a", message = "m" } }, Ct))
            .EnsureSuccessStatusCode();
        await server.Services.GetRequiredService<DuckDbEventStore>().SealAsync(Ct);
        await CreateAsync(client, new { name = "hourly", query = "select count(*)", interval = "1h" });
        await CreateAsync(client, new { name = "halves", query = "select count(*)", interval = "30m" });
        Dictionary<string, Guid> keys;
        using (var scope = server.Services.CreateScope())
        {
            keys = await scope.ServiceProvider.GetRequiredService<TellTail.Data.MetadataDbContext>().Rollups.ToDictionaryAsync(r => r.Name, r => r.DataKey, Ct);
        }

        var store = server.Services.GetRequiredService<IRollupStore>();
        async Task BuildAsync(Guid key, TimeSpan interval, DateTimeOffset from, DateTimeOffset to)
        {
            var shape = RollupShape.Parse("select count(*)", interval);
            await store.StartRollupAsync(key, shape.Signature, from, cancellationToken: Ct);
            await store.WriteRollupAsync(new RollupWrite(key, shape, from, to, Advance: true), Ct);
        }

        // "hourly" counts the event, which retention then deletes; "halves" starts half an hour on (its first bucket after
        // the event's), and is built further.
        await BuildAsync(keys["hourly"], TimeSpan.FromHours(1), start, start.AddHours(3));
        (await client.PutAsJsonAsync("/api/retention", new { eventsDays = 2 }, Ct)).EnsureSuccessStatusCode();
        Assert.Null((await server.Services.GetRequiredService<RetentionRunner>().RunAsync(Ct)).Error);
        await BuildAsync(keys["halves"], TimeSpan.FromMinutes(30), start.AddMinutes(30), start.AddHours(4));
        server.Services.GetRequiredService<RollupCatalog>().ProgressChanged();

        var result = await QueryAsync(client, new { query = "select count(*)", from = start, to = start.AddHours(4) });
        Assert.Equal("hourly", result.GetProperty("rollup").GetProperty("name").GetString());
        Assert.Equal("[[1]]", result.GetProperty("rows").GetRawText());

        // From inside the hourly one's first bucket, which it can't read whole: the one whose buckets the range holds.
        var inside = await QueryAsync(client, new { query = "select count(*)", from = start.AddMinutes(20), to = start.AddHours(4) });
        Assert.Equal("halves", inside.GetProperty("rollup").GetProperty("name").GetString());
    }

    // A rollup counts events backfilled before its first bucket; retention then deletes the oldest. One made after, from
    // the events left, starts before the first one's, but holds nothing the first doesn't: the first still answers.
    [Fact]
    public async Task A_query_reads_the_rollup_that_counted_late_events_before_its_start()
    {
        var server = Server();
        var client = server.CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        async Task IngestAtAsync(DateTimeOffset time)
        {
            (await client.PostAsJsonAsync("/api/ingest/json", new[] { new { timestamp = time, service = "a", message = "m" } }, Ct)).EnsureSuccessStatusCode();
            await server.Services.GetRequiredService<DuckDbEventStore>().SealAsync(Ct);
            await server.Services.GetRequiredService<RollupLateEvents>().FlushAsync(Ct);
        }

        var runner = server.Services.GetRequiredService<RollupRunner>();
        await IngestAtAsync(now.AddDays(-1));
        await CreateAsync(client, new { name = "first", query = "select count(*)", interval = "1h" });
        Assert.Null((await runner.RunAsync(cancellationToken: Ct)).Error);
        await IngestAtAsync(now.AddDays(-5));
        await IngestAtAsync(now.AddDays(-2));
        Assert.Equal((2, (string?)null), await runner.RunAsync(cancellationToken: Ct) is var pass ? (pass.LateHours, pass.Error) : default);

        (await client.PutAsJsonAsync("/api/retention", new { eventsDays = 3 }, Ct)).EnsureSuccessStatusCode();
        Assert.Null((await server.Services.GetRequiredService<RetentionRunner>().RunAsync(Ct)).Error);
        var query = new { query = "select count(*)", from = now.AddDays(-6), to = now };
        Assert.Equal("[[3]]", (await QueryAsync(client, query)).GetProperty("rows").GetRawText());

        await CreateAsync(client, new { name = "second", query = "select count(*)", interval = "1h" });
        Assert.Null((await runner.RunAsync(cancellationToken: Ct)).Error);
        var result = await QueryAsync(client, query);
        Assert.Equal("first", result.GetProperty("rollup").GetProperty("name").GetString());
        Assert.Equal("[[3]]", result.GetProperty("rows").GetRawText());
    }

    // A rule deletes one of two events of a day an hourly rollup counted. A daily one made after has only the other, in a
    // first bucket that starts before it (the day's): the hourly one still answers, also with history long before.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_query_reads_the_rollup_made_before_retention_emptied_part_of_the_others_first_bucket(bool older)
    {
        var server = Server();
        var client = server.CreateAuthenticatedClient();
        var day = RollupPlanner.AlignDown(DateTimeOffset.UtcNow.AddDays(-6), TimeSpan.FromDays(1));
        var events = new List<object>
        {
            new { timestamp = day.AddHours(15), service = "a", message = "m" },
            new { timestamp = day.AddHours(20), service = "b", message = "m" },
        };
        if (older)
        {
            events.Add(new { timestamp = day.AddDays(-3), service = "b", message = "m" });
        }

        (await client.PostAsJsonAsync("/api/ingest/json", events, Ct)).EnsureSuccessStatusCode();
        await server.Services.GetRequiredService<DuckDbEventStore>().SealAsync(Ct);
        var runner = server.Services.GetRequiredService<RollupRunner>();
        await CreateAsync(client, new { name = "hourly", query = "select count(*)", interval = "1h" });
        Assert.Null((await runner.RunAsync(cancellationToken: Ct)).Error);
        (await client.PutAsJsonAsync("/api/retention", new { eventRules = new[] { new { filter = "@Service = 'a'", days = 2 } } }, Ct)).EnsureSuccessStatusCode();
        Assert.Null((await server.Services.GetRequiredService<RetentionRunner>().RunAsync(Ct)).Error);
        await CreateAsync(client, new { name = "daily", query = "select count(*)", interval = "1d" });
        Assert.Null((await runner.RunAsync(cancellationToken: Ct)).Error);

        var result = await QueryAsync(client, new { query = "select count(*)", from = day, to = day.AddDays(3) });
        Assert.Equal("hourly", result.GetProperty("rollup").GetProperty("name").GetString());
        Assert.Equal("[[2]]", result.GetProperty("rows").GetRawText());
        Assert.Equal("[[1]]", (await QueryAsync(client, new { query = "select count(*)", from = day, to = day.AddDays(3), rollups = false })).GetProperty("rows").GetRawText());
    }

    // The one started first, but stuck days behind the other (it failed to build), doesn't answer for the days it hasn't
    // built, whose events retention has deleted since.
    [Fact]
    public async Task A_query_reads_the_rollup_built_past_one_started_first_but_left_behind()
    {
        var server = Server();
        var client = server.CreateAuthenticatedClient();
        var hour = TimeSpan.FromHours(1);
        var start = RollupPlanner.AlignDown(DateTimeOffset.UtcNow.AddDays(-8), hour);
        (await client.PostAsJsonAsync(
            "/api/ingest/json",
            new[] { new { timestamp = start.AddMinutes(10), service = "a", message = "m" }, new { timestamp = start.AddDays(3), service = "a", message = "m" } },
            Ct)).EnsureSuccessStatusCode();
        await server.Services.GetRequiredService<DuckDbEventStore>().SealAsync(Ct);
        await CreateAsync(client, new { name = "behind", query = "select count(*)", interval = "1h" });
        await CreateAsync(client, new { name = "built", query = "select count(*)", interval = "1h" });
        Dictionary<string, Guid> keys;
        using (var scope = server.Services.CreateScope())
        {
            keys = await scope.ServiceProvider.GetRequiredService<TellTail.Data.MetadataDbContext>().Rollups.ToDictionaryAsync(r => r.Name, r => r.DataKey, Ct);
        }

        var store = server.Services.GetRequiredService<IRollupStore>();
        var shape = RollupShape.Parse("select count(*)", hour);
        async Task BuildAsync(Guid key, DateTimeOffset to)
        {
            await store.StartRollupAsync(key, shape.Signature, start, cancellationToken: Ct);
            await store.WriteRollupAsync(new RollupWrite(key, shape, start, to, Advance: true), Ct);
        }

        await BuildAsync(keys["behind"], start.AddHours(5));
        await BuildAsync(keys["built"], start.AddDays(4));
        (await client.PutAsJsonAsync("/api/retention", new { eventsDays = 2 }, Ct)).EnsureSuccessStatusCode();
        Assert.Null((await server.Services.GetRequiredService<RetentionRunner>().RunAsync(Ct)).Error);
        server.Services.GetRequiredService<RollupCatalog>().ProgressChanged();

        var result = await QueryAsync(client, new { query = "select count(*)", from = start, to = start.AddDays(5) });
        Assert.Equal("built", result.GetProperty("rollup").GetProperty("name").GetString());
        Assert.Equal("[[2]]", result.GetProperty("rows").GetRawText());
    }

    // A daily rollup made first stops at midnight in a past range that ends mid-day, whose last hours' events retention has
    // deleted; the hourly one made after holds those hours, so it answers.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_query_reads_the_rollup_holding_the_end_of_a_past_range(bool older)
    {
        var server = Server();
        var client = server.CreateAuthenticatedClient();
        var day = RollupPlanner.AlignDown(DateTimeOffset.UtcNow.AddDays(-6), TimeSpan.FromDays(1));
        (await client.PostAsJsonAsync(
            "/api/ingest/json",
            new[] { day.AddDays(older ? -2 : 1.25), day.AddHours(1) }.Append(day.AddHours(30)).Distinct().Select(t => new { timestamp = t, service = "a", message = "m" }),
            Ct)).EnsureSuccessStatusCode();
        await server.Services.GetRequiredService<DuckDbEventStore>().SealAsync(Ct);
        var runner = server.Services.GetRequiredService<RollupRunner>();
        foreach (var (name, interval) in new[] { ("daily", "1d"), ("hourly", "1h") })
        {
            await CreateAsync(client, new { name, query = "select count(*)", interval });
            Assert.Null((await runner.RunAsync(cancellationToken: Ct)).Error);
        }

        (await client.PutAsJsonAsync("/api/retention", new { eventsDays = 2 }, Ct)).EnsureSuccessStatusCode();
        Assert.Null((await server.Services.GetRequiredService<RetentionRunner>().RunAsync(Ct)).Error);

        var result = await QueryAsync(client, new { query = "select count(*)", from = day, to = day.AddHours(36) });
        Assert.Equal("hourly", result.GetProperty("rollup").GetProperty("name").GetString());
        Assert.Equal("[[2]]", result.GetProperty("rows").GetRawText());
    }

    // A late event is left out of a rollup where retention may have deleted others; one made after counts it, so it answers,
    // whatever their intervals and wherever each starts.
    [Theory]
    [InlineData("1h", false)]
    [InlineData("1h", true)]
    [InlineData("1d", false)]
    [InlineData("1d", true)]
    public async Task A_query_reads_the_rollup_counting_late_events_left_out_of_one_made_before(string interval, bool older)
    {
        var server = Server();
        var client = server.CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        async Task IngestAtAsync(DateTimeOffset time, string service)
        {
            (await client.PostAsJsonAsync("/api/ingest/json", new[] { new { timestamp = time, service, message = "m" } }, Ct)).EnsureSuccessStatusCode();
            await server.Services.GetRequiredService<DuckDbEventStore>().SealAsync(Ct);
            await server.Services.GetRequiredService<RollupLateEvents>().FlushAsync(Ct);
        }

        var runner = server.Services.GetRequiredService<RollupRunner>();
        var retention = server.Services.GetRequiredService<RetentionRunner>();
        var late = RollupPlanner.AlignDown(now.AddDays(-5), TimeSpan.FromDays(1)).AddHours(15);
        if (older)
        {
            await IngestAtAsync(late.AddHours(-5), "b");
        }

        await IngestAtAsync(now.AddDays(-2), "b");
        await CreateAsync(client, new { name = "first", query = "select count(*)", interval });
        Assert.Null((await runner.RunAsync(cancellationToken: Ct)).Error);

        // A policy that would have deleted older events of service a, applied, then lifted.
        (await client.PutAsJsonAsync("/api/retention", new { eventRules = new[] { new { filter = "@Service = 'a'", days = 2 } } }, Ct)).EnsureSuccessStatusCode();
        Assert.Null((await retention.RunAsync(Ct)).Error);
        (await client.PutAsJsonAsync("/api/retention", new { }, Ct)).EnsureSuccessStatusCode();
        Assert.Null((await retention.RunAsync(Ct)).Error);
        await IngestAtAsync(late, "a");
        var pass = await runner.RunAsync(cancellationToken: Ct);
        Assert.Equal((1, 0, (string?)null), (pass.LateHours, pass.Written, pass.Error));

        await CreateAsync(client, new { name = "second", query = "select count(*)", interval = "1h" });
        Assert.Null((await runner.RunAsync(cancellationToken: Ct)).Error);
        foreach (var from in new DateTimeOffset?[] { null, now.AddDays(-30), late.AddHours(-15), late.AddHours(-15.5) })
        {
            var result = await QueryAsync(client, new { query = "select count(*)", from, to = now });
            Assert.Equal("second", result.GetProperty("rollup").GetProperty("name").GetString());
            Assert.Equal(older ? "[[3]]" : "[[2]]", result.GetProperty("rows").GetRawText());
        }
    }

    // A late event left out of both rollups doesn't cost the events only the one made before retention deleted them holds.
    [Fact]
    public async Task A_query_reads_the_rollup_holding_deleted_events_though_both_left_out_a_late_one()
    {
        var server = Server();
        var client = server.CreateAuthenticatedClient();
        var day = RollupPlanner.AlignDown(DateTimeOffset.UtcNow.AddDays(-7), TimeSpan.FromDays(1));
        async Task IngestAtAsync(string service, params DateTimeOffset[] times)
        {
            (await client.PostAsJsonAsync("/api/ingest/json", times.Select(t => new { timestamp = t, service, message = "m" }), Ct)).EnsureSuccessStatusCode();
            await server.Services.GetRequiredService<DuckDbEventStore>().SealAsync(Ct);
            await server.Services.GetRequiredService<RollupLateEvents>().FlushAsync(Ct);
        }

        await IngestAtAsync("web", day.AddHours(1), day.AddHours(50));
        await IngestAtAsync("debug", [.. Enumerable.Range(2, 10).Select(h => day.AddHours(h))]);
        var runner = server.Services.GetRequiredService<RollupRunner>();
        await CreateAsync(client, new { name = "hourly", query = "select count(*)", interval = "1h" });
        Assert.Null((await runner.RunAsync(cancellationToken: Ct)).Error);
        (await client.PutAsJsonAsync("/api/retention", new { eventRules = new[] { new { filter = "@Service = 'debug'", days = 2 } } }, Ct)).EnsureSuccessStatusCode();
        Assert.Null((await server.Services.GetRequiredService<RetentionRunner>().RunAsync(Ct)).Error);
        await CreateAsync(client, new { name = "daily", query = "select count(*)", interval = "1d" });
        Assert.Null((await runner.RunAsync(cancellationToken: Ct)).Error);
        await IngestAtAsync("web", day.AddHours(74));
        var pass = await runner.RunAsync(cancellationToken: Ct);
        Assert.Equal((1, 0, (string?)null), (pass.LateHours, pass.Written, pass.Error));

        var query = new { query = "select count(*)", from = day, to = day.AddDays(5) };
        var result = await QueryAsync(client, query);
        Assert.Equal("hourly", result.GetProperty("rollup").GetProperty("name").GetString());
        Assert.Equal("[[12]]", result.GetProperty("rows").GetRawText());
        Assert.Equal("[[3]]", (await QueryAsync(client, new { query.query, query.from, query.to, rollups = false })).GetProperty("rows").GetRawText());
    }

    // A rollup that covers much less of the range than another (kept for less, or stuck days behind) still answers while it
    // holds events retention has deleted that the other, made after, never counted; not once it holds no more.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_query_reads_the_rollup_covering_less_that_holds_deleted_events(bool keptForLess)
    {
        var server = Server(services: s => s.AddSingleton<IRollupStore>(sp => new FlakyRollupStore(sp.GetRequiredService<DuckDbEventStore>())));
        var client = server.CreateAuthenticatedClient();
        var store = (FlakyRollupStore)server.Services.GetRequiredService<IRollupStore>();
        var now = DateTimeOffset.UtcNow;
        foreach (var age in new[] { 25, 20, 15, 0.5 })
        {
            (await client.PostAsJsonAsync("/api/ingest/json", new[] { new { timestamp = now.AddDays(-age), service = "a", message = "m" } }, Ct)).EnsureSuccessStatusCode();
            await server.Services.GetRequiredService<DuckDbEventStore>().SealAsync(Ct);
        }

        var runner = server.Services.GetRequiredService<RollupRunner>();
        await CreateAsync(client, new { name = "first", query = "select count(*)", interval = "1h", retainDays = keptForLess ? 30 : (int?)null });
        Assert.Null((await runner.RunAsync(keptForLess ? now : now.AddDays(-3), Ct)).Error);
        var first = Assert.Single(await store.ListRollupsAsync(Ct)).Key;
        (await client.PutAsJsonAsync("/api/retention", new { eventsDays = 7 }, Ct)).EnsureSuccessStatusCode();
        Assert.Null((await server.Services.GetRequiredService<RetentionRunner>().RunAsync(Ct)).Error);

        // Stuck: it can't be built on.
        store.Failing = write => !keptForLess && write.Key == first;
        await CreateAsync(client, new { name = "second", query = "select count(*)", interval = "1h" });
        await runner.RunAsync(now, Ct);
        Assert.Equal(2, (await store.ListRollupsAsync(Ct)).Count);

        var query = new { query = "select count(*)", from = now.AddDays(keptForLess ? -60 : -30), to = now };
        var result = await QueryAsync(client, query);
        Assert.Equal("first", result.GetProperty("rollup").GetProperty("name").GetString());
        Assert.Equal("[[4]]", result.GetProperty("rows").GetRawText());

        // A range with nothing deleted: the one covering it, the other counted over its buckets alone.
        store.Read.Clear();
        result = await QueryAsync(client, new { query = "select count(*)", from = now.AddDays(-6), to = now });
        Assert.Equal("[[1]]", result.GetProperty("rows").GetRawText());
        if (!keptForLess)
        {
            Assert.Equal("second", result.GetProperty("rollup").GetProperty("name").GetString());
            Assert.Equal((null, null), Assert.Single(store.Read, r => r.Key == first).EventRanges);
        }
        else
        {
            // Both cover it: as many events in each, so the oldest.
            Assert.Equal("first", result.GetProperty("rollup").GetProperty("name").GetString());
        }

        // Within the last day: none is counted.
        store.Read.Clear();
        await QueryAsync(client, new { query = "select count(*)", from = now.AddHours(-20), to = now });
        Assert.Single(store.Read);
    }

    // One covering less that has more over what it covers is compared with the widest by what that counted already, over it
    // all: counting it again might take the time left, and then one with far fewer events would answer.
    // Also when the one covering less ends earlier: daily buckets, to midnight.
    [Theory]
    [InlineData("1h")]
    [InlineData("1d")]
    public async Task A_count_over_the_whole_range_stands_when_one_covering_less_is_compared(string interval)
    {
        var server = Server(
            new() { ["Query:Timeout"] = "00:00:20" },
            s => s.AddSingleton<IRollupStore>(sp => new FlakyRollupStore(sp.GetRequiredService<DuckDbEventStore>())));
        var client = server.CreateAuthenticatedClient();
        var store = (FlakyRollupStore)server.Services.GetRequiredService<IRollupStore>();
        var now = DateTimeOffset.UtcNow;
        await IngestAsync(client, now.AddDays(-30), now.AddHours(-1));
        await CreateAsync(client, new { name = "widest", query = "select count(*) group by @Service", interval = "1h" });
        await CreateAsync(client, new { name = "other", query = "select count(*) group by @Service", interval = "5m" });
        await CreateAsync(client, new { name = "less", query = "select count(*) group by @Service", interval, retainDays = 10 });
        var behind = interval == "1d" ? now.AddDays(-2) : now.AddHours(-2);
        do
        {
            Assert.Null((await server.Services.GetRequiredService<RollupRunner>().RunAsync(now, Ct)).Error);
        }
        while ((await store.ListRollupsAsync(Ct)).Values.Any(p => p.Watermark < behind));

        using var scope = server.Services.CreateScope();
        var keys = await scope.ServiceProvider.GetRequiredService<TellTail.Data.MetadataDbContext>().Rollups.ToDictionaryAsync(r => r.DataKey, r => r.Name, Ct);

        var counted = 0;
        store.Counting = async (read, ct) =>
        {
            var all = read.Events.From < now.AddDays(-20);
            switch (keys[read.Key])
            {
                case "widest" when all:
                    if (++counted > 1)
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    }

                    return 10_000;
                case "other" when all:
                    return 9_000;
                case "less":
                    return 200;
                default:
                    return 100;
            }
        };
        var result = await QueryAsync(client, new { query = "select count(*) group by @Service", from = now.AddDays(-25), to = now });

        // "less" was counted over it all, after it had more than the widest over its own buckets.
        Assert.Contains(store.Read, r => keys[r.Key] == "less" && r.Events.From < now.AddDays(-20) && r.Events.Query.GroupBy.Count == 0);
        Assert.Equal("widest", result.GetProperty("rollup").GetProperty("name").GetString());
        Assert.Equal(1, counted);
    }

    // What a rollup counted up to the middle of one of its buckets isn't in what it counts further on: it read that bucket's
    // events then, and reads the bucket now, which may have missed late ones. If there is no time to count it again, the
    // larger count stands; if that read fails, the one read over it all answers.
    [Theory]
    [InlineData("fewer", "less")]
    [InlineData("stalls", "widest")]
    [InlineData("fails", "less")]
    public async Task A_count_that_ends_inside_a_bucket_is_made_again_over_a_longer_range(string again, string answers)
    {
        var server = Server(new() { ["Query:Timeout"] = again == "stalls" ? "00:00:12" : "00:01:00" }, s => s.AddSingleton<IRollupStore>(sp => new FlakyRollupStore(sp.GetRequiredService<DuckDbEventStore>())));
        var client = server.CreateAuthenticatedClient();
        var store = (FlakyRollupStore)server.Services.GetRequiredService<IRollupStore>();
        const string Query = "select count(*) group by @Service";
        await CreateAsync(client, new { name = "widest", query = Query, interval = "2h" });
        await CreateAsync(client, new { name = "behind", query = Query, interval = "1h" });
        await CreateAsync(client, new { name = "less", query = Query, interval = "1h", retainDays = 7 });
        Assert.Null((await server.Services.GetRequiredService<RollupRunner>().RunAsync(cancellationToken: Ct)).Error);
        using var scope = server.Services.CreateScope();
        var keys = await scope.ServiceProvider.GetRequiredService<TellTail.Data.MetadataDbContext>().Rollups.ToDictionaryAsync(r => r.DataKey, r => r.Name, Ct);

        // At noon, the one behind ends in the middle of a bucket of the widest, within the last day: the two are counted up
        // to there.
        var now = RollupPlanner.AlignDown(DateTimeOffset.UtcNow.AddDays(1), TimeSpan.FromDays(1)).AddHours(12);
        var (middle, built) = (now.AddHours(-21), now.AddHours(-2));
        store.Watermarks = key => keys[key] == "behind" ? middle : built;
        server.Services.GetRequiredService<RollupCatalog>().Invalidate();
        store.Counting = async (read, ct) =>
        {
            switch (keys[read.Key], read.Events.To == middle)
            {
                case ("widest", true):
                    return 200;
                case ("widest", false) when read.Events.From < now.AddDays(-20) && again != "fewer":
                    if (again == "stalls")
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    }

                    throw new IOException("Disk on fire.");
                case ("widest", false):
                    return 100;
                case ("behind", _):
                    return 50;
                default:
                    return 105;
            }
        };
        await server.Services.GetRequiredService<RollupPlanner>().TryAggregateAsync(
            new EventAggregation { Query = TqlParser.ParseAggregate(Query), From = now.AddDays(-30), To = now, Now = now }, AccessScope.Unrestricted, Ct);

        Assert.Contains(store.Read, r => keys[r.Key] == "widest" && r.Events.To == middle);
        Assert.Contains(store.Read, r => keys[r.Key] == "widest" && r.Events.To != middle && r.Events.From < now.AddDays(-20));
        Assert.Equal(answers, keys[Assert.Single(store.Read, r => r.Events.Query.GroupBy.Count > 0).Key]);
    }

    // One that counted more than the best over the same range has won: counting the best over it again would only take the
    // time of the next.
    [Fact]
    public async Task No_rollup_is_counted_twice_over_the_same_range()
    {
        var server = Server(services: s => s.AddSingleton<IRollupStore>(sp => new FlakyRollupStore(sp.GetRequiredService<DuckDbEventStore>())));
        var client = server.CreateAuthenticatedClient();
        var store = (FlakyRollupStore)server.Services.GetRequiredService<IRollupStore>();
        const string Query = "select count(*) group by @Service";
        var now = DateTimeOffset.UtcNow;
        await CreateAsync(client, new { name = "widest", query = Query, interval = "1h" });
        await CreateAsync(client, new { name = "second", query = Query, interval = "5m" });
        await CreateAsync(client, new { name = "more", query = Query, interval = "1h", retainDays = 15 });
        await CreateAsync(client, new { name = "most", query = Query, interval = "1h", retainDays = 10 });
        Assert.Null((await server.Services.GetRequiredService<RollupRunner>().RunAsync(now, Ct)).Error);
        using var scope = server.Services.CreateScope();
        var keys = await scope.ServiceProvider.GetRequiredService<TellTail.Data.MetadataDbContext>().Rollups.ToDictionaryAsync(r => r.DataKey, r => r.Name, Ct);
        store.Counting = (read, _) => Task.FromResult<long?>(keys[read.Key] switch { "widest" => 1_000, "second" => 900, "more" => 2_000, _ => 3_000 });

        await server.Services.GetRequiredService<RollupPlanner>().TryAggregateAsync(
            new EventAggregation { Query = TqlParser.ParseAggregate(Query), From = now.AddDays(-30), To = now, Now = now }, AccessScope.Unrestricted, Ct);
        Assert.Equal("most", keys[Assert.Single(store.Read, r => r.Events.Query.GroupBy.Count > 0).Key]);
        Assert.All(
            store.Read.Where(r => r.Events.Query.GroupBy.Count == 0).GroupBy(r => (keys[r.Key], r.Events.From, r.Events.To)),
            reads => Assert.True(reads.Count() == 1, $"{reads.Key} was counted {reads.Count()} times"));
    }

    // Reading which rollups there are counts as choosing one.
    [Fact]
    public async Task The_events_answer_when_the_rollups_cant_be_listed_in_time()
    {
        var server = Server(
            new() { ["Query:Timeout"] = "00:00:08" },
            s => s.AddSingleton<IRollupStore>(sp => new FlakyRollupStore(sp.GetRequiredService<DuckDbEventStore>())));
        var client = server.CreateAuthenticatedClient();
        var store = (FlakyRollupStore)server.Services.GetRequiredService<IRollupStore>();
        var now = DateTimeOffset.UtcNow;
        await IngestAsync(client, now.AddDays(-3), now.AddHours(-1));
        await CreateAsync(client, new { name = "hourly", query = "select count(*)", interval = "1h" });
        Assert.Null((await server.Services.GetRequiredService<RollupRunner>().RunAsync(now, Ct)).Error);

        store.ListingStalls = true;
        server.Services.GetRequiredService<RollupCatalog>().Invalidate();
        var answer = await QueryAsync(client, new { query = "select count(*)", from = now.AddDays(-4), to = now });
        Assert.False(answer.TryGetProperty("rollup", out _));
        Assert.True(answer.GetProperty("rows")[0][0].GetDouble() > 0);
    }

    // The widest rollup is quick to count over part of the range and too slow over it all: the one covering less that
    // counted more, and was counted over it all, answers in time.
    [Fact]
    public async Task A_rollup_covering_less_answers_when_the_widest_is_too_slow_to_count_over_it_all()
    {
        var server = Server(
            new() { ["Query:Timeout"] = "00:00:20" },
            s => s.AddSingleton<IRollupStore>(sp => new FlakyRollupStore(sp.GetRequiredService<DuckDbEventStore>())));
        var client = server.CreateAuthenticatedClient();
        var store = (FlakyRollupStore)server.Services.GetRequiredService<IRollupStore>();
        var now = DateTimeOffset.UtcNow;
        foreach (var age in new[] { 25, 20, 15, 0.5 })
        {
            (await client.PostAsJsonAsync("/api/ingest/json", new[] { new { timestamp = now.AddDays(-age), service = "a", message = "m" } }, Ct)).EnsureSuccessStatusCode();
            await server.Services.GetRequiredService<DuckDbEventStore>().SealAsync(Ct);
        }

        var runner = server.Services.GetRequiredService<RollupRunner>();
        await CreateAsync(client, new { name = "first", query = "select count(*)", interval = "1h", retainDays = 30 });
        Assert.Null((await runner.RunAsync(now, Ct)).Error);
        var first = Assert.Single(await store.ListRollupsAsync(Ct)).Key;
        (await client.PutAsJsonAsync("/api/retention", new { eventsDays = 7 }, Ct)).EnsureSuccessStatusCode();
        Assert.Null((await server.Services.GetRequiredService<RetentionRunner>().RunAsync(Ct)).Error);
        await CreateAsync(client, new { name = "second", query = "select count(*)", interval = "1h" });
        Assert.Null((await runner.RunAsync(now, Ct)).Error);

        store.ReadsStallFor = Assert.Single(await store.ListRollupsAsync(Ct), r => r.Key != first).Key;
        store.ReadsStallOver = TimeSpan.FromDays(40);
        var result = await QueryAsync(client, new { query = "select count(*)", from = now.AddDays(-60), to = now });
        Assert.Contains(store.Read, r => r.Key == store.ReadsStallFor && r.RowsTo - r.RowsFrom > store.ReadsStallOver);
        Assert.Equal("first", result.GetProperty("rollup").GetProperty("name").GetString());
        Assert.Equal("[[4]]", result.GetProperty("rows").GetRawText());
    }

    // A rollup whose events can't be counted (its read fails, or goes past a limit) is left out of the choice: the others
    // still answer, also one covering less (kept for a day).
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task A_rollup_that_cant_be_counted_leaves_the_others_to_answer(bool limit, bool keptForLess)
    {
        var server = Server(services: s => s.AddSingleton<IRollupStore>(sp => new FlakyRollupStore(sp.GetRequiredService<DuckDbEventStore>())));
        var client = server.CreateAuthenticatedClient();
        var store = (FlakyRollupStore)server.Services.GetRequiredService<IRollupStore>();
        var now = DateTimeOffset.UtcNow;
        await IngestAsync(client, now.AddDays(-5), now.AddHours(-1));
        await CreateAsync(client, new { name = "hourly", query = "select count(*)", interval = "1h" });
        await CreateAsync(client, new { name = "minutes", query = "select count(*)", interval = "5m", retainDays = keptForLess ? 1 : (int?)null });
        Assert.Null((await server.Services.GetRequiredService<RollupRunner>().RunAsync(now, Ct)).Error);
        var query = new { query = "select count(*)", from = now.AddDays(-4), to = now };
        var chosen = (await QueryAsync(client, query)).GetProperty("rollup").GetProperty("name").GetString()!;

        using var scope = server.Services.CreateScope();
        store.ReadsThrowFor = (await scope.ServiceProvider.GetRequiredService<TellTail.Data.MetadataDbContext>().Rollups.SingleAsync(r => r.Name == chosen, Ct)).DataKey;
        store.ReadsThrow = limit ? new QueryTooLargeException("Too much archived data.") : new InvalidOperationException("Rollup moved.");
        var result = await QueryAsync(client, query);
        Assert.Equal(chosen == "hourly" ? "minutes" : "hourly", result.GetProperty("rollup").GetProperty("name").GetString());
        Assert.Equal((await QueryAsync(client, new { query.query, query.from, query.to, rollups = false })).GetProperty("rows").GetRawText(), result.GetProperty("rows").GetRawText());
    }

    // A rollup too slow to count doesn't take the query's whole time: another answers, also where the slow one would
    // be read of those that count the same, and where it is counted first.
    [Theory]
    [InlineData("hourly", "select count(*)", "1h", "minutes", "select count(*)", "5m")]
    [InlineData("minutes", "select count(*)", "5m", "services", "select count(*) group by @Service", "1h")]
    [InlineData("services", "select count(*) group by @Service", "5m", "hourly", "select count(*)", "1h")]
    public async Task A_rollup_too_slow_to_count_leaves_the_query_time_to_read_another(
        string quick, string quickQuery, string quickInterval, string slow, string slowQuery, string slowInterval)
    {
        var server = Server(
            new() { ["Query:Timeout"] = "00:00:20" },
            services: s => s.AddSingleton<IRollupStore>(sp => new FlakyRollupStore(sp.GetRequiredService<DuckDbEventStore>())));
        var client = server.CreateAuthenticatedClient();
        var store = (FlakyRollupStore)server.Services.GetRequiredService<IRollupStore>();
        var now = DateTimeOffset.UtcNow;
        await IngestAsync(client, now.AddDays(-5), now.AddHours(-1));
        await CreateAsync(client, new { name = quick, query = quickQuery, interval = quickInterval });
        await CreateAsync(client, new { name = slow, query = slowQuery, interval = slowInterval });
        Assert.Null((await server.Services.GetRequiredService<RollupRunner>().RunAsync(now, Ct)).Error);
        var query = new { query = "select count(*)", from = RollupPlanner.AlignDown(now.AddDays(-4), TimeSpan.FromHours(1)), to = RollupPlanner.AlignDown(now.AddHours(-3), TimeSpan.FromHours(1)) };
        var expected = await QueryAsync(client, query);
        Assert.Equal(slowInterval == "1h" ? slow : quick, expected.GetProperty("rollup").GetProperty("name").GetString());

        using var scope = server.Services.CreateScope();
        store.ReadsStallFor = (await scope.ServiceProvider.GetRequiredService<TellTail.Data.MetadataDbContext>().Rollups.SingleAsync(r => r.Name == slow, Ct)).DataKey;
        store.Read.Clear();
        var result = await QueryAsync(client, query);
        Assert.Contains(store.Read, r => r.Key == store.ReadsStallFor);
        Assert.Equal(quick, result.GetProperty("rollup").GetProperty("name").GetString());
        Assert.Equal(expected.GetProperty("rows").GetRawText(), result.GetProperty("rows").GetRawText());
    }

    // A daily rollup, and an hourly one behind it made once retention had deleted some of the day's events: the daily one's
    // last bucket is counted, though the hourly one ends inside it, within the last day.
    [Fact]
    public async Task A_query_counts_whole_buckets_reaching_past_where_another_rollup_ends()
    {
        var server = Server();
        var client = server.CreateAuthenticatedClient();
        var day = RollupPlanner.AlignDown(DateTimeOffset.UtcNow.AddDays(-10), TimeSpan.FromDays(1));
        var events = Enumerable.Range(0, 9).Select(i => new { timestamp = day.AddHours(i < 3 ? 3 : 7).AddMinutes(i), service = i < 3 ? "a" : "b", message = "m" });
        (await client.PostAsJsonAsync("/api/ingest/json", events, Ct)).EnsureSuccessStatusCode();
        await server.Services.GetRequiredService<DuckDbEventStore>().SealAsync(Ct);
        foreach (var (name, interval) in new[] { ("daily", "1d"), ("hourly", "1h") })
        {
            await CreateAsync(client, new { name, query = "select count(*)", interval });
        }

        Dictionary<string, Guid> keys;
        using (var scope = server.Services.CreateScope())
        {
            keys = await scope.ServiceProvider.GetRequiredService<TellTail.Data.MetadataDbContext>().Rollups.ToDictionaryAsync(r => r.Name, r => r.DataKey, Ct);
        }

        var store = server.Services.GetRequiredService<IRollupStore>();
        async Task BuildAsync(string name, TimeSpan interval, DateTimeOffset to)
        {
            var shape = RollupShape.Parse("select count(*)", interval);
            await store.StartRollupAsync(keys[name], shape.Signature, day, cancellationToken: Ct);
            await store.WriteRollupAsync(new RollupWrite(keys[name], shape, day, to, Advance: true), Ct);
        }

        async Task DeleteAsync(object retention)
        {
            (await client.PutAsJsonAsync("/api/retention", retention, Ct)).EnsureSuccessStatusCode();
            Assert.Null((await server.Services.GetRequiredService<RetentionRunner>().RunAsync(Ct)).Error);
        }

        await BuildAsync("daily", TimeSpan.FromDays(1), day.AddDays(1));
        await DeleteAsync(new { eventRules = new[] { new { filter = "@Service = 'a'", days = 2 } } });
        await BuildAsync("hourly", TimeSpan.FromHours(1), day.AddHours(8));
        await DeleteAsync(new { eventsDays = 2 });
        server.Services.GetRequiredService<RollupCatalog>().ProgressChanged();

        // The next morning, before the hour the hourly one ends in comes round.
        var now = day.AddDays(1).AddHours(7.8);
        var result = await server.Services.GetRequiredService<RollupPlanner>().TryAggregateAsync(
            new EventAggregation { Query = TqlParser.ParseAggregate("select count(*)"), From = day, To = now, Now = now }, AccessScope.Unrestricted, Ct);
        Assert.Equal("daily", result?.Rollup?.Name);
        Assert.Equal(9d, Convert.ToDouble(Assert.Single(result!.Rows)[0], CultureInfo.InvariantCulture));
    }

    // One event more in a rollup kept for a few days (a late one the other hasn't built in) doesn't make a long range read
    // the events for all the rest.
    [Fact]
    public async Task A_query_doesnt_read_a_rollup_covering_much_less_for_a_late_event()
    {
        var server = Server(services: s => s.AddSingleton<IRollupStore>(sp => new FlakyRollupStore(sp.GetRequiredService<DuckDbEventStore>())));
        var client = server.CreateAuthenticatedClient();
        var store = (FlakyRollupStore)server.Services.GetRequiredService<IRollupStore>();
        var runner = server.Services.GetRequiredService<RollupRunner>();
        var now = DateTimeOffset.UtcNow;
        await IngestAsync(client, now.AddDays(-30), now.AddHours(-1));
        await CreateAsync(client, new { name = "daily", query = "select count(*)", interval = "1d" });
        Assert.Null((await runner.RunAsync(now, Ct)).Error);
        Assert.Null((await runner.RunAsync(now, Ct)).Error);
        (await client.PostAsJsonAsync("/api/ingest/json", new[] { new { timestamp = now.AddDays(-3), service = "a", message = "late" } }, Ct)).EnsureSuccessStatusCode();
        await CreateAsync(client, new { name = "hourly", query = "select count(*)", interval = "1h", retainDays = 7 });
        Assert.Null((await runner.RunAsync(now, Ct)).Error);

        store.Read.Clear();
        var result = await QueryAsync(client, new { query = "select count(*)", from = now.AddDays(-31), to = now });
        Assert.Equal("daily", result.GetProperty("rollup").GetProperty("name").GetString());
        Assert.All(store.Read, r => Assert.True(r.EventRanges.Before is not { } before || before.To - before.From <= TimeSpan.FromDays(1)));
    }

    // One failed read while choosing doesn't hand a long range to a rollup kept for less, which holds far fewer events.
    [Fact]
    public async Task A_rollup_that_fails_one_count_still_answers_when_it_holds_the_most()
    {
        var server = Server(services: s => s.AddSingleton<IRollupStore>(sp => new FlakyRollupStore(sp.GetRequiredService<DuckDbEventStore>())));
        var client = server.CreateAuthenticatedClient();
        var store = (FlakyRollupStore)server.Services.GetRequiredService<IRollupStore>();
        var runner = server.Services.GetRequiredService<RollupRunner>();
        var now = DateTimeOffset.UtcNow;
        await IngestAsync(client, now.AddDays(-30), now.AddHours(-1));
        await server.Services.GetRequiredService<DuckDbEventStore>().SealAsync(Ct);
        await CreateAsync(client, new { name = "daily", query = "select count(*)", interval = "1d" });
        await CreateAsync(client, new { name = "hourly", query = "select count(*)", interval = "1h", retainDays = 7 });
        Assert.Null((await runner.RunAsync(now, Ct)).Error);
        Assert.Null((await runner.RunAsync(now, Ct)).Error);
        (await client.PutAsJsonAsync("/api/retention", new { eventsDays = 10 }, Ct)).EnsureSuccessStatusCode();
        Assert.Null((await server.Services.GetRequiredService<RetentionRunner>().RunAsync(Ct)).Error);
        var query = new { query = "select count(*)", from = now.AddDays(-31), to = now };
        var expected = await QueryAsync(client, query);
        Assert.Equal("daily", expected.GetProperty("rollup").GetProperty("name").GetString());

        using var scope = server.Services.CreateScope();
        store.ReadsThrowFor = (await scope.ServiceProvider.GetRequiredService<TellTail.Data.MetadataDbContext>().Rollups.SingleAsync(r => r.Name == "daily", Ct)).DataKey;
        store.ReadsToThrow = 1;
        store.ReadsThrow = new IOException("Disk on fire.");
        var result = await QueryAsync(client, query);
        Assert.Equal(0, store.ReadsToThrow);
        Assert.Equal("daily", result.GetProperty("rollup").GetProperty("name").GetString());
        Assert.Equal(expected.GetProperty("rows").GetRawText(), result.GetProperty("rows").GetRawText());
    }

    // A rollup kept for less than it builds behind starts where it builds to, with nothing to build; one whose leader was
    // away past its retention skips the buckets that expired meanwhile instead of building them only to delete them.
    [Fact]
    public async Task A_rollup_builds_only_the_buckets_its_retention_keeps()
    {
        var server = Server(
            new() { ["Rollups:Lag"] = "1.00:00:00" },
            s => s.AddSingleton<IRollupStore>(sp => new FlakyRollupStore(sp.GetRequiredService<DuckDbEventStore>())));
        var client = server.CreateAuthenticatedClient();
        var store = (FlakyRollupStore)server.Services.GetRequiredService<IRollupStore>();
        var runner = server.Services.GetRequiredService<RollupRunner>();
        var now = RollupPlanner.AlignDown(DateTimeOffset.UtcNow.AddHours(-12), TimeSpan.FromDays(1)).AddHours(12);
        await IngestAsync(client, now.AddDays(-6), now);

        await CreateAsync(client, new { name = "daily", query = "select count(*)", interval = "1d", retainDays = 1 });
        var pass = await runner.RunAsync(now, Ct);
        Assert.Equal((0, 1, (string?)null), (pass.Written, pass.Started, pass.Error));
        var until = RollupPlanner.AlignDown(now.AddDays(-1), TimeSpan.FromDays(1));
        var daily = Assert.Single(await store.ListRollupsAsync(Ct)).Value;
        Assert.Equal((until, (DateTimeOffset?)until), (daily.Watermark, daily.Floor));

        await CreateAsync(client, new { name = "hourly", query = "select count(*)", interval = "1h", retainDays = 2 });
        Assert.Null((await runner.RunAsync(now.AddDays(-3), Ct)).Error);
        var key = (await store.ListRollupsAsync(Ct)).Single(p => p.Value.Signature != daily.Signature).Key;
        var written = store.Written.Count;
        Assert.Null((await runner.RunAsync(now, Ct)).Error);
        var expiry = RollupPlanner.AlignDown(now.AddDays(-2).AddHours(-1), TimeSpan.FromHours(1));
        var writes = store.Written.Skip(written).Where(w => w.Key == key).ToList();
        Assert.NotEmpty(writes);
        Assert.All(writes, w => Assert.True(w.From >= expiry, $"Wrote from {w.From:O}, before {expiry:O}."));
        var hourly = (await store.ListRollupsAsync(Ct))[key];
        Assert.Equal((now.AddDays(-1), (DateTimeOffset?)expiry), (hourly.Watermark, hourly.Floor));
    }

    // Retention shortened (and run) while a pass builds late events again: the writes after it go only as far back as the
    // shorter one may have left events, not as far as the retention read when the pass started.
    [Fact]
    public async Task Late_events_are_built_again_within_retention_as_of_each_write()
    {
        var server = Server(services: s => s.AddSingleton<IRollupStore>(sp => new FlakyRollupStore(sp.GetRequiredService<DuckDbEventStore>())));
        var client = server.CreateAuthenticatedClient();
        var store = (FlakyRollupStore)server.Services.GetRequiredService<IRollupStore>();
        var runner = server.Services.GetRequiredService<RollupRunner>();
        var now = DateTimeOffset.UtcNow;
        (await client.PutAsJsonAsync("/api/retention", new { eventsDays = 30 }, Ct)).EnsureSuccessStatusCode();
        await IngestAsync(client, now.AddDays(-6), now.AddDays(-4));
        await CreateAsync(client, new { name = "first", query = "select count(*)", interval = "1h" });
        await CreateAsync(client, new { name = "second", query = "select count(*) group by @Service", interval = "1h" });
        Assert.Null((await runner.RunAsync(now, Ct)).Error);
        using var scope = server.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TellTail.Data.MetadataDbContext>();
        var first = (await db.Rollups.SingleAsync(r => r.Name == "first", Ct)).DataKey;

        // An hour five days back noted; as the first rollup's write of it starts, retention becomes three days.
        db.RollupLateHours.Add(new TellTail.Data.Rollups.RollupLateHour { Hour = RollupLateEvents.HourOf(now.AddDays(-5)) });
        await db.SaveChangesAsync(Ct);
        store.BeforeWrite = async write =>
        {
            if (!write.Advance && write.Key == first)
            {
                (await client.PutAsJsonAsync("/api/retention", new { eventsDays = 3 }, Ct)).EnsureSuccessStatusCode();
            }
        };
        var pass = await runner.RunAsync(now, Ct);
        Assert.Equal((1, 1, (string?)null), (pass.LateHours, pass.Written, pass.Error));
        Assert.Equal([first], store.Written.Where(w => !w.Advance).Select(w => w.Key));
    }

    // An event's hour, from its ticks: one tick before an hour ends is in that hour (as hours of a double, it would be the next).
    [Theory]
    [InlineData("2026-11-02T20:59:59.9999999Z", "2026-11-02T20:00:00Z")]
    [InlineData("2026-11-02T21:00:00Z", "2026-11-02T21:00:00Z")]
    [InlineData("2026-11-02T21:00:00.0000001Z", "2026-11-02T21:00:00Z")]
    [InlineData("1969-12-31T23:59:59.9999999Z", "1969-12-31T23:00:00Z")]
    [InlineData("1969-12-31T23:00:00Z", "1969-12-31T23:00:00Z")]
    public void Late_events_are_noted_in_the_hour_holding_them(string time, string hourStart)
    {
        var hour = RollupLateEvents.HourOf(DateTimeOffset.Parse(time, CultureInfo.InvariantCulture));
        Assert.Equal(DateTimeOffset.Parse(hourStart, CultureInfo.InvariantCulture), RollupLateEvents.HourStart(hour));
    }

    // A rollup read that goes past a query limit fails the query, rather than reading every event (past it again).
    [Fact]
    public async Task A_rollup_read_past_a_query_limit_is_not_read_again_from_the_events()
    {
        var server = Server(services: s => s.AddSingleton<IRollupStore>(sp => new FlakyRollupStore(sp.GetRequiredService<DuckDbEventStore>())));
        var client = server.CreateAuthenticatedClient();
        var store = (FlakyRollupStore)server.Services.GetRequiredService<IRollupStore>();
        var now = DateTimeOffset.UtcNow;
        await IngestAsync(client, now.AddHours(-5), now.AddMinutes(-10));
        await CreateAsync(client, new { name = "count", query = "select count(*)", interval = "10m" });
        Assert.Null((await server.Services.GetRequiredService<RollupRunner>().RunAsync(now, Ct)).Error);

        store.ReadsThrow = new QueryTooLargeException("Too much archived data.");
        var tooLarge = await client.PostAsJsonAsync("/api/query", new { query = "select count(*)", from = now.AddHours(-6) }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, tooLarge.StatusCode);
        Assert.Contains("Too much archived data.", await tooLarge.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        // Any other failure: the events answer.
        store.ReadsThrow = new InvalidOperationException("Rollup moved.");
        var raw = await QueryAsync(client, new { query = "select count(*)", from = now.AddHours(-6), rollups = false });
        var fallback = await QueryAsync(client, new { query = "select count(*)", from = now.AddHours(-6) });
        Assert.False(fallback.TryGetProperty("rollup", out _));
        Assert.Equal(raw.GetProperty("rows").GetRawText(), fallback.GetProperty("rows").GetRawText());
    }

    // One kept for some days starts where its retention leaves it (not at the oldest event), with its floor there: kept
    // longer later, the events still answer before it.
    [Fact]
    public async Task A_rollup_kept_for_days_starts_where_its_retention_leaves_it()
    {
        var server = Server();
        var client = server.CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        await IngestAsync(client, now.AddDays(-10), now.AddMinutes(-10));
        var rollup = await CreateAsync(client, new { name = "recent", query = "select count(*) group by @Service", interval = "1h", retainDays = 2 });
        var runner = server.Services.GetRequiredService<RollupRunner>();
        Assert.Null((await runner.RunAsync(now, Ct)).Error);

        var kept = RollupPlanner.AlignDown(now - TimeSpan.FromDays(2) - TimeSpan.FromHours(1), TimeSpan.FromHours(1));
        var progress = (await server.Services.GetRequiredService<IRollupStore>().ListRollupsAsync(Ct)).Values.Single();
        Assert.Equal(kept, progress.Floor);
        await AssertFromRollupAsync(client, rollup.Query, now.AddDays(-1));

        // Kept for good now: the days before it started are read from the events.
        (await client.PutAsJsonAsync($"/api/rollups/{rollup.Id}", new { name = "recent", query = rollup.Query, interval = "1h", retainDays = (int?)null }, Ct)).EnsureSuccessStatusCode();
        await AssertFromRollupAsync(client, rollup.Query, now.AddDays(-9));
        var used = (await QueryAsync(client, new { query = rollup.Query, from = now.AddDays(-9) })).GetProperty("rollup");
        Assert.Equal(kept, used.GetProperty("from").GetDateTimeOffset());
    }

    // A query no bucket boundary fits before (year 1) reads the events; orphaned buckets outlast a long query timeout.
    [Fact]
    public async Task Queries_the_rollups_cant_plan_read_the_events()
    {
        var server = Server(new Dictionary<string, string> { ["Query:Timeout"] = "00:10:00" });
        var client = server.CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow;
        await IngestAsync(client, now.AddHours(-3), now.AddMinutes(-10));
        await CreateAsync(client, new { name = "sevens", query = "select count(*)", interval = "7m" });
        var runner = server.Services.GetRequiredService<RollupRunner>();
        Assert.Null((await runner.RunAsync(now, Ct)).Error);
        await AssertFromRollupAsync(client, "select count(*)", now.AddHours(-4));

        var all = await QueryAsync(client, new { query = "select count(*)", from = "0001-01-01T00:00:00Z" });
        Assert.False(all.TryGetProperty("rollup", out _));
        var last = await QueryAsync(client, new { query = "select count(*)", from = "9999-12-31T23:59:00Z", to = "9999-12-31T23:59:59Z" });
        Assert.False(last.TryGetProperty("rollup", out _));
        Assert.Equal(TimeSpan.FromMinutes(10) + RollupCatalog.DefinitionsMaxAge + RollupCatalog.ProgressMaxAge + TimeSpan.FromSeconds(30), runner.OrphanGrace);
    }

    private static LogEvent Event(DateTimeOffset timestamp) => new()
    {
        Id = Guid.CreateVersion7(timestamp),
        Timestamp = timestamp,
        IngestedAt = timestamp,
        Level = "Information",
        MessageTemplate = "m",
        Message = "m",
        TemplateHash = 1,
    };

    /// <summary>The store's rollups, with writes failing while <see cref="Failing"/> says so.</summary>
    private sealed class FlakyRollupStore(IRollupStore inner) : IRollupStore
    {
        public Func<RollupWrite, bool>? Failing { get; set; }

        public Func<RollupWrite, Task>? BeforeWrite { get; set; }

        public System.Collections.Concurrent.ConcurrentQueue<RollupWrite> Written { get; } = [];

        public Exception? ReadsThrow { get; set; }

        /// <summary>The rollups <see cref="ReadsThrow"/> is for; null for all.</summary>
        public Guid? ReadsThrowFor { get; set; }

        /// <summary>The rollup whose reads never end (until cancelled).</summary>
        public Guid? ReadsStallFor { get; set; }

        /// <summary>Only those of more than this of its buckets; null for all.</summary>
        public TimeSpan? ReadsStallOver { get; set; }

        /// <summary>How many of those reads throw, from now on.</summary>
        public int ReadsToThrow { get; set; } = int.MaxValue;

        /// <summary>The counts (aggregates without keys) it answers itself; null for the store's.</summary>
        public Func<RollupAggregation, CancellationToken, Task<long?>>? Counting { get; set; }

        public System.Collections.Concurrent.ConcurrentQueue<RollupAggregation> Read { get; } = [];

        /// <summary>How far each rollup says it is built; null for how far it is.</summary>
        public Func<Guid, DateTimeOffset>? Watermarks { get; set; }

        /// <summary>Whether listing the rollups never ends (until cancelled).</summary>
        public bool ListingStalls { get; set; }

        public async Task<IReadOnlyDictionary<Guid, RollupProgress>> ListRollupsAsync(CancellationToken cancellationToken = default)
        {
            if (ListingStalls)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            var rollups = await inner.ListRollupsAsync(cancellationToken);
            return Watermarks is { } at ? rollups.ToDictionary(r => r.Key, r => r.Value with { Watermark = at(r.Key) }) : rollups;
        }

        public Task<DateTimeOffset?> FirstEventAsync(DateTimeOffset? after, CancellationToken cancellationToken = default) => inner.FirstEventAsync(after, cancellationToken);

        public Task<IReadOnlyDictionary<Guid, RollupSize>> RollupSizesAsync(CancellationToken cancellationToken = default) => inner.RollupSizesAsync(cancellationToken);

        public Task StartRollupAsync(
            Guid key, string signature, DateTimeOffset watermark, DateTimeOffset? floor = null, CancellationToken cancellationToken = default) =>
            inner.StartRollupAsync(key, signature, watermark, floor, cancellationToken);

        public async Task WriteRollupAsync(RollupWrite write, CancellationToken cancellationToken = default)
        {
            if (Failing?.Invoke(write) == true)
            {
                throw new IOException("Disk on fire.");
            }

            if (BeforeWrite is { } before)
            {
                await before(write);
            }

            await inner.WriteRollupAsync(write, cancellationToken);
            Written.Enqueue(write);
        }

        public Task AdvanceRollupAsync(Guid key, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default) =>
            inner.AdvanceRollupAsync(key, from, to, cancellationToken);

        public Task DeleteRollupAsync(Guid key, CancellationToken cancellationToken = default) => inner.DeleteRollupAsync(key, cancellationToken);

        public Task AdoptRollupAsync(Guid key, CancellationToken cancellationToken = default) => inner.AdoptRollupAsync(key, cancellationToken);

        public Task<IReadOnlyList<RetentionReach>> ListRestoredRetentionAsync(CancellationToken cancellationToken = default) =>
            inner.ListRestoredRetentionAsync(cancellationToken);

        public Task ClearRestoredRetentionAsync(CancellationToken cancellationToken = default) => inner.ClearRestoredRetentionAsync(cancellationToken);

        public Task ExpireRollupAsync(Guid key, DateTimeOffset before, CancellationToken cancellationToken = default) => inner.ExpireRollupAsync(key, before, cancellationToken);

        public async Task<AggregateResult> AggregateRollupAsync(RollupAggregation aggregation, CancellationToken cancellationToken = default)
        {
            Read.Enqueue(aggregation);
            if (Counting is { } counting && aggregation.Events.Query.GroupBy.Count == 0 && await counting(aggregation, cancellationToken) is { } count)
            {
                return new AggregateResult([new ResultColumn("count(*)", ColumnType.Number, ColumnKind.Aggregate)], [[(double)count]], false);
            }

            if (ReadsStallFor == aggregation.Key && (ReadsStallOver is null || aggregation.RowsTo - aggregation.RowsFrom > ReadsStallOver))
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return ReadsThrow is { } error && (ReadsThrowFor is null || ReadsThrowFor == aggregation.Key) && ReadsToThrow > 0 && ReadsToThrow-- > 0
                ? throw error
                : await inner.AggregateRollupAsync(aggregation, cancellationToken);
        }
    }

    /// <summary>Runs an action while a save is under way (once armed).</summary>
    private sealed class SaveHook(Action during) : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public bool Armed { get; set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Armed)
            {
                during();
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    [Theory]
    // Aligned inside: all of it.
    [InlineData("2026-11-02T00:00:00Z", "2026-11-02T06:00:00Z", "2026-11-03T00:00:00Z", null, "2026-11-02T00:00:00Z", "2026-11-02T06:00:00Z")]
    // Unaligned: the whole buckets inside.
    [InlineData("2026-11-02T00:07:00Z", "2026-11-02T05:52:00Z", "2026-11-03T00:00:00Z", null, "2026-11-02T01:00:00Z", "2026-11-02T05:00:00Z")]
    // Past the watermark, or open: up to it.
    [InlineData("2026-11-02T00:00:00Z", "2026-11-04T00:00:00Z", "2026-11-03T00:00:00Z", null, "2026-11-02T00:00:00Z", "2026-11-03T00:00:00Z")]
    [InlineData("2026-11-02T00:00:00Z", null, "2026-11-03T00:00:00Z", null, "2026-11-02T00:00:00Z", "2026-11-03T00:00:00Z")]
    // All time: from the start, unless buckets expired.
    [InlineData(null, null, "2026-11-03T00:00:00Z", null, null, "2026-11-03T00:00:00Z")]
    [InlineData(null, null, "2026-11-03T00:00:00Z", "2026-11-01T00:00:00Z", "none", null)]
    // Retention: from its cutoff.
    [InlineData("2026-10-01T00:00:00Z", null, "2026-11-03T00:00:00Z", "2026-11-01T00:00:00Z", "2026-11-01T00:00:00Z", "2026-11-03T00:00:00Z")]
    // Nothing whole inside, or all before the cutoff or after the watermark.
    [InlineData("2026-11-02T00:10:00Z", "2026-11-02T00:50:00Z", "2026-11-03T00:00:00Z", null, "none", null)]
    [InlineData("2026-10-01T00:00:00Z", "2026-10-02T00:00:00Z", "2026-11-03T00:00:00Z", "2026-11-01T00:00:00Z", "none", null)]
    [InlineData("2026-11-03T00:00:00Z", null, "2026-11-03T00:00:00Z", null, "none", null)]
    // No bucket boundary before year 1's first hours; nothing built from a time at or past the watermark (year 9999's last hour too).
    [InlineData("0001-01-01T00:00:00Z", null, "2026-11-03T00:00:00Z", null, "none", null)]
    [InlineData("9999-12-31T23:59:00Z", "9999-12-31T23:59:59Z", "2026-11-03T00:00:00Z", null, "none", null)]
    public void A_query_reads_whole_buckets_before_the_watermark_and_after_the_cutoff(
        string? from, string? to, string watermark, string? cutoff, string? rowsFrom, string? rowsTo)
    {
        static DateTimeOffset? Time(string? text) => text is null ? null : DateTimeOffset.Parse(text, CultureInfo.InvariantCulture);
        var covered = RollupPlanner.Coverage(Time(from), Time(to), Time(watermark)!.Value, TimeSpan.FromHours(1), Time(cutoff));
        if (rowsFrom == "none")
        {
            Assert.Null(covered);
            return;
        }

        Assert.Equal((Time(rowsFrom), Time(rowsTo)!.Value), covered);
    }

    // A range ending in year 1's first buckets (of an interval that doesn't divide the time from there to the epoch) has
    // no bucket boundary to read to: none is read, rather than a bucket start before year 1.
    [Theory]
    [InlineData(null)]
    [InlineData("2026-11-02T00:00:00Z")]
    public void A_query_ending_in_year_1_reads_no_buckets(string? from)
    {
        var watermark = DateTimeOffset.Parse("2026-11-03T00:00:00Z", CultureInfo.InvariantCulture);
        var to = DateTimeOffset.MinValue.AddMinutes(1);
        Assert.Null(RollupPlanner.Coverage(from is null ? null : DateTimeOffset.Parse(from, CultureInfo.InvariantCulture), to, watermark, TimeSpan.FromMinutes(7), null));
    }

    /// <summary>Leads only once <see cref="Lead"/> is called.</summary>
    private sealed class GatedLeaderElection : ILeaderElection
    {
        private readonly TaskCompletionSource _leading = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Lead() => _leading.TrySetResult();

        public async ValueTask<CancellationToken> WaitForLeadershipAsync(CancellationToken cancellationToken)
        {
            await _leading.Task.WaitAsync(cancellationToken);
            return CancellationToken.None;
        }
    }
}
