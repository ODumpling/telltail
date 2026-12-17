using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Data.LookupTables;
using TellTail.Data.Users;
using TellTail.Server;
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

    [Fact]
    public async Task Events_api_rejects_a_piped_query_as_filter()
    {
        var response = await server.CreateAuthenticatedClient().GetAsync("/api/events?filter=" + Uri.EscapeDataString("@Level = 'Error' | stats count(*)"), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Piped queries return a table, not events", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    /// <summary>
    /// A piped query's lookup reads the table's rows for any query user (the lookup table API is the admins'); a table
    /// with more rows (or bytes) than a query can look up is refused before it is read.
    /// </summary>
    [Fact]
    public async Task A_viewer_can_look_up_a_table_in_a_piped_query()
    {
        var admin = server.CreateAuthenticatedClient();
        (await admin.PutAsync("/api/lookup-tables/query-owners", new StringContent("service,team\napi,core\n", System.Text.Encoding.UTF8, "text/csv"), Ct)).EnsureSuccessStatusCode();
        var rows = string.Concat(Enumerable.Range(0, 10_001).Select(i => $"k{i},v\n"));
        (await admin.PutAsync("/api/lookup-tables/query-huge", new StringContent("key,value\n" + rows, System.Text.Encoding.UTF8, "text/csv"), Ct)).EnsureSuccessStatusCode();
        var heavyRows = string.Concat(Enumerable.Range(0, 2000).Select(i => $"k{i},{new string('x', 600)}\n"));
        (await admin.PutAsync("/api/lookup-tables/query-heavy", new StringContent("key,value\n" + heavyRows, System.Text.Encoding.UTF8, "text/csv"), Ct)).EnsureSuccessStatusCode();
        var viewer = server.CreateAuthenticatedClient(Role.Viewer);

        var ok = await viewer.PostAsJsonAsync("/api/query", new { query = "| lookup `query-owners` on service = @Service | stats count(*) by team" }, Ct);
        var huge = await viewer.PostAsJsonAsync("/api/query", new { query = "| lookup `query-huge` on key = @Service" }, Ct);
        var heavy = await viewer.PostAsJsonAsync("/api/query", new { query = "| lookup `query-heavy` on key = @Service" }, Ct);
        var tables = await viewer.GetAsync("/api/lookup-tables", Ct);

        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(
            """[{"name":"team","type":"string","kind":"group"},{"name":"count(*)","type":"number","kind":"aggregate"}]""",
            (await ok.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("columns").GetRawText());
        Assert.Equal(HttpStatusCode.BadRequest, huge.StatusCode);
        Assert.Contains("has 10,001 rows; a query can look up a table of at most 10,000", await huge.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, heavy.StatusCode);
        Assert.Contains("Lookup table query-heavy is too large for a query to look up", await heavy.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, tables.StatusCode);

        // A table looked up before one too large isn't read either (Opus r4).
        (await admin.PutAsync("/api/lookup-tables/query-before", new StringContent("service,team\napi,core\n", System.Text.Encoding.UTF8, "text/csv"), Ct)).EnsureSuccessStatusCode();
        var cache = server.Services.GetRequiredService<LookupTableCache>();
        var held = cache.RecentCount;
        var both = await viewer.PostAsJsonAsync("/api/query", new { query = "| lookup `query-before` on service = @Service | lookup `query-heavy` on key = @Service" }, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, both.StatusCode);
        Assert.Contains("Lookup table query-heavy is too large", await both.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(held, cache.RecentCount);

        // Nor is one replaced by one too large after its description was read: it is measured as read (Sol r4).
        (await admin.PutAsync("/api/lookup-tables/query-swapped", new StringContent("key,value\nk0,v\n", System.Text.Encoding.UTF8, "text/csv"), Ct)).EnsureSuccessStatusCode();
        LookupTableInfo stale;
        await using (var scope = server.Services.CreateAsyncScope())
        {
            stale = (await scope.ServiceProvider.GetRequiredService<LookupTableService>().FindInfoAsync("query-swapped", Ct))!;
        }

        (await admin.PutAsync("/api/lookup-tables/query-swapped", new StringContent("key,value\n" + heavyRows, System.Text.Encoding.UTF8, "text/csv"), Ct)).EnsureSuccessStatusCode();
        var swapped = await QueryEndpoints.LookupsAsync([stale], cache, Ct);

        Assert.Contains(
            "Lookup table query-swapped is too large for a query to look up",
            Assert.Throws<TellTail.Query.TqlException>(() => TellTail.Query.TqlParser.ParseAggregate("| lookup `query-swapped` on key = @Service", lookups: swapped)).Message,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// A piped query is saved (dashboard panel, query history, workspace) as it runs: checked with the columns of the
    /// lookup tables it names, so their fields have the types they run with; a table not uploaded yet is no error.
    /// </summary>
    [Fact]
    public async Task Saved_piped_queries_are_checked_with_their_lookup_tables_columns()
    {
        var admin = server.CreateAuthenticatedClient();
        (await admin.PutAsync("/api/lookup-tables/saved-owners", new StringContent("service,team,tier\napi,core,1\n", System.Text.Encoding.UTF8, "text/csv"), Ct))
            .EnsureSuccessStatusCode();
        const string Query = "| lookup `saved-owners` on service = @Service | eval label = if @Service = 'api' then team else tier | stats count(*) by label";
        object Board(string query) => new { title = "Owners", panels = new[] { new { title = "By owner", query, visualization = "table", width = 6, height = 2 } } };

        var run = await admin.PostAsJsonAsync("/api/query", new { query = Query }, Ct);
        var dashboard = await admin.PostAsJsonAsync("/api/dashboards", Board(Query), Ct);
        var history = await admin.PostAsJsonAsync("/api/query-history", new { kind = "aggregates", query = Query }, Ct);
        var workspace = await admin.PostAsJsonAsync("/api/workspaces", new { title = "Owners", queries = new[] { new { title = "By owner", kind = "aggregates", query = Query } } }, Ct);
        var later = await admin.PostAsJsonAsync("/api/dashboards", Board("| lookup `not-yet` on k = @Service | stats count(*) by v"), Ct);
        var column = await admin.PostAsJsonAsync("/api/dashboards", Board("| lookup `saved-owners` on nope = @Service"), Ct);

        Assert.Equal(HttpStatusCode.OK, run.StatusCode);
        Assert.Equal(HttpStatusCode.Created, dashboard.StatusCode);
        Assert.Equal(HttpStatusCode.OK, history.StatusCode);
        Assert.Equal(HttpStatusCode.Created, workspace.StatusCode);
        Assert.Equal(HttpStatusCode.Created, later.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, column.StatusCode);
        Assert.Contains("Lookup table saved-owners has no column nope", await column.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    /// <summary>
    /// A query looks up a table as stored now, even one this node holds for a parsing pipeline that another node has
    /// replaced since; and a query that doesn't parse reads no table's rows.
    /// </summary>
    [Fact]
    public async Task A_lookup_reads_the_table_as_stored_now_and_only_for_a_query_that_parses()
    {
        var admin = server.CreateAuthenticatedClient();
        var cache = server.Services.GetRequiredService<LookupTableCache>();
        (await admin.PutAsync("/api/lookup-tables/held-owners", new StringContent("service,team\napi,core\n", Encoding.UTF8, "text/csv"), Ct)).EnsureSuccessStatusCode();
        (await admin.PutAsJsonAsync(
            "/api/pipelines", new { processors = new[] { new { type = "lookup", field = "svc", table = "held-owners", keyColumn = "service" } } }, Ct))
            .EnsureSuccessStatusCode();
        Assert.NotNull(cache.Get("held-owners"));

        // Another node replaces it (straight in the metadata store, so this node isn't told).
        await using (var scope = server.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<LookupTableService>().SaveAsync(
                "held-owners", ["service", "owner"], 1, "service,owner\napi,ann\n", 22, DateTimeOffset.UtcNow, Ct);
        }

        var replaced = await admin.PostAsJsonAsync("/api/query", new { query = "| lookup `held-owners` on service = @Service | stats count(*) by owner" }, Ct);

        Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        Assert.Equal(
            """[{"name":"owner","type":"string","kind":"group"},{"name":"count(*)","type":"number","kind":"aggregate"}]""",
            (await replaced.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("columns").GetRawText());

        // A table no pipeline uses is read for a query (and kept a while), but not for one that doesn't parse.
        (await admin.PutAsync("/api/lookup-tables/unread-owners", new StringContent("service,team\napi,core\n", Encoding.UTF8, "text/csv"), Ct)).EnsureSuccessStatusCode();
        var held = cache.RecentCount;
        var invalid = await admin.PostAsJsonAsync("/api/query", new { query = "| lookup `unread-owners` on service = @Service | where team = " }, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(held, cache.RecentCount);
        Assert.True(held < LookupTableCache.MaxRecent);

        // Nor for one that also looks up a table that isn't there (Sol r2).
        var missing = await admin.PostAsJsonAsync("/api/query", new { query = "| lookup `unread-owners` on service = @Service | lookup `no-owners` on k = @Service" }, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Contains("There's no lookup table named no-owners", await missing.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(held, cache.RecentCount);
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
