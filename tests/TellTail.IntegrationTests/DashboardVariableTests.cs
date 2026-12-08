using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Data;
using TellTail.Data.Dashboards;
using static TellTail.Server.DashboardEndpoints;

namespace TellTail.IntegrationTests;

/// <summary>
/// Dashboard variables and ad-hoc filters: saving and checking them, and running panel queries with their values bound
/// (<c>POST /api/query</c> with <c>variables</c> and <c>filters</c>).
/// </summary>
public sealed class DashboardVariableTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TellTailFactory _server = new();

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
    }

    private static object Panel(string title, string query) => new { title, query, visualization = "chart", width = 6, height = 2 };

    [Fact]
    public async Task Variables_save_normalized_and_read_back_in_order()
    {
        var editor = _server.CreateAuthenticatedClient("Editor");
        var response = await editor.PostAsJsonAsync(
            "/api/dashboards",
            new
            {
                title = "Per service",
                variables = new object[]
                {
                    new { name = " env ", kind = "LIST", label = " Environment ", options = new[] { "prod", "staging" }, @default = new[] { "prod" } },
                    new { name = "service", kind = "query", query = " select count(*) where Env = {{env}} group by @Service ", multi = true, includeAll = true },
                    // Text: options, query, multi and All don't apply, and are dropped.
                    new { name = "search", kind = "text", options = new[] { "x" }, query = "select count(*)", multi = true, includeAll = true, @default = new[] { "" } },
                },
                panels = new[] { Panel("Errors", "select count(*) where @Service in {{service}} and Env = {{ENV}} and @Message ci_contains {{search}} group by time(5m)") },
            },
            Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var dashboard = (await response.Content.ReadFromJsonAsync<DashboardDto>(Ct))!;
        Assert.Equal(
            [
                ("env", "Environment", "list", "prod|staging", null, false, false, "prod"),
                ("service", null, "query", "", "select count(*) where Env = {{env}} group by @Service", true, true, ""),
                ("search", null, "text", "", null, false, false, ""),
            ],
            dashboard.Variables.Select(v => (v.Name, v.Label, v.Kind, string.Join('|', v.Options), v.Query, v.Multi, v.IncludeAll, string.Join('|', v.Default))));

        // Left out on update: kept. An empty list: removed (and the panel naming them no longer saves).
        var kept = await editor.PutAsJsonAsync($"/api/dashboards/{dashboard.Id}", new { title = "Renamed", panels = new[] { Panel("Errors", "select count(*) where Env = {{env}}") } }, Ct);
        Assert.Equal(HttpStatusCode.OK, kept.StatusCode);
        Assert.Equal(["env", "service", "search"], (await kept.Content.ReadFromJsonAsync<DashboardDto>(Ct))!.Variables.Select(v => v.Name));

        var refused = await editor.PutAsJsonAsync(
            $"/api/dashboards/{dashboard.Id}", new { title = "Renamed", variables = Array.Empty<object>(), panels = new[] { Panel("Errors", "select count(*) where Env = {{env}}") } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(
            "Unknown variable {{env}}: add it to the dashboard's variables.",
            (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty("panels[0].query")[0].GetString());

        var removed = await editor.PutAsJsonAsync($"/api/dashboards/{dashboard.Id}", new { title = "Renamed", variables = Array.Empty<object>(), panels = Array.Empty<object>() }, Ct);
        Assert.Empty((await removed.Content.ReadFromJsonAsync<DashboardDto>(Ct))!.Variables);

        // The audit entry names what changed.
        var audit = await _server.CreateAuthenticatedClient().GetFromJsonAsync<JsonElement>("/api/audit?action=dashboard.update", Ct);
        Assert.Contains(
            audit.GetProperty("entries").EnumerateArray(),
            e => e.GetProperty("details").GetString() == "Changed variables, panels; 0 panels");
    }

    [Fact]
    public async Task Invalid_variables_are_rejected_field_by_field()
    {
        var editor = _server.CreateAuthenticatedClient("Editor");
        var response = await editor.PostAsJsonAsync(
            "/api/dashboards",
            new
            {
                title = "Bad",
                variables = new object?[]
                {
                    new { name = "1st", kind = "text" },
                    new { name = "env", kind = "dropdown" },
                    new { name = "list", kind = "list", options = new[] { "a", "a", "", "b\nc" }, @default = new[] { "z" } },
                    new { name = "one", kind = "list", options = new[] { "a", "b" }, @default = new[] { "a", "b" } },
                    new { name = "q", kind = "query", query = "select count(* group" },
                    new { name = "early", kind = "query", query = "select count(*) where x = {{late}} group by x" },
                    new { name = "late", kind = "text", label = new string('l', 101) },
                    new { name = "LATE", kind = "text" },
                    new { name = "empty", kind = "query" },
                    null,
                },
                panels = new[] { Panel("p", "select count(*) where a = {{nope}} and b = {{q}}") },
            },
            Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var errors = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors");
        Assert.Equal(
            [
                "panels[0].query", "variables[0].name", "variables[1].kind", "variables[2].default[0]", "variables[2].options[1]",
                "variables[2].options[2]", "variables[2].options[3]", "variables[3].default", "variables[4].query", "variables[5].query",
                "variables[6].label", "variables[7].name", "variables[8].query", "variables[9].kind", "variables[9].name",
            ],
            errors.EnumerateObject().Select(e => e.Name).Order(StringComparer.Ordinal));
        Assert.Equal("Unknown variable {{late}}; use one of {{env}}, {{list}}, {{one}}, {{q}}, or add it to the dashboard's variables.", errors.GetProperty("variables[5].query")[0].GetString());

        // The panel names a variable that isn't there; one that is (if invalid) is not a second error.
        Assert.StartsWith("Unknown variable {{nope}}", errors.GetProperty("panels[0].query")[0].GetString(), StringComparison.Ordinal);
        Assert.Empty(await editor.GetFromJsonAsync<List<DashboardDto>>("/api/dashboards", Ct) ?? []);

        var tooMany = Enumerable.Range(0, 21).Select(i => new { name = $"v{i}", kind = "text" }).ToArray();
        var full = await editor.PostAsJsonAsync("/api/dashboards", new { title = "Full", variables = tooMany }, Ct);
        Assert.True((await full.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").TryGetProperty("variables", out _));
    }

    /// <summary>Dashboards saved before variables existed (no variables in the column at all) read and save as having none.</summary>
    [Fact]
    public async Task Dashboards_saved_before_variables_existed_still_load()
    {
        var editor = _server.CreateAuthenticatedClient("Editor");
        var created = await (await editor.PostAsJsonAsync("/api/dashboards", new { title = "Old", panels = new[] { Panel("Total", "select count(*)") } }, Ct))
            .Content.ReadFromJsonAsync<DashboardDto>(Ct);
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            await db.Database.ExecuteSqlAsync($"UPDATE \"Dashboards\" SET \"Variables\" = NULL WHERE \"Id\" = {created!.Id}", Ct);
        }

        var read = await editor.GetFromJsonAsync<DashboardDto>($"/api/dashboards/{created.Id}", Ct);
        Assert.Empty(read!.Variables);
        Assert.Equal(HttpStatusCode.OK, (await editor.PutAsJsonAsync($"/api/dashboards/{created.Id}", new { title = "Old", panels = new[] { Panel("Total", "select count(*)") } }, Ct)).StatusCode);
    }

    private async Task<HttpClient> SeedAsync()
    {
        var client = _server.CreateAuthenticatedClient();
        var events = new[]
        {
            new { timestamp = "2026-12-01T10:00:00Z", message = "a", app = "api", status = (object)500 },
            new { timestamp = "2026-12-01T10:00:01Z", message = "b", app = "api", status = (object)200 },
            new { timestamp = "2026-12-01T10:00:02Z", message = "c", app = "web", status = (object)"500" },
            new { timestamp = "2026-12-01T10:00:03Z", message = "d", app = "x' or 1=1 --", status = (object)404 },
        };
        (await client.PostAsJsonAsync("/api/ingest/json", events, Ct)).EnsureSuccessStatusCode();
        return client;
    }

    private static async Task<JsonElement> RunAsync(HttpClient client, object request, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await client.PostAsJsonAsync("/api/query", request, Ct);
        Assert.Equal(expected, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static long Count(JsonElement result) => result.GetProperty("rows")[0][0].GetInt64();

    [Fact]
    public async Task Panel_queries_run_with_their_variables_bound()
    {
        var client = await SeedAsync();
        const string Query = "select count(*) where app in {{app}} and status = {{status}}";

        var one = await RunAsync(client, new { query = Query, variables = new Dictionary<string, string[]?> { ["app"] = ["api"], ["status"] = ["500"] } });
        Assert.Equal(1, Count(one));
        Assert.Equal("select count(*) where ((app in ['api']) and (status in [500, '500']))", one.GetProperty("query").GetString());

        // Several values; a value that reads as a number matches the number or the text.
        Assert.Equal(2, Count(await RunAsync(client, new { query = Query, variables = new Dictionary<string, string[]?> { ["app"] = ["api", "web"], ["status"] = ["500"] } })));

        // All (null, or no values): the comparison is left out.
        var all = await RunAsync(client, new { query = Query, variables = new Dictionary<string, string[]?> { ["app"] = null, ["status"] = [] } });
        Assert.Equal(4, Count(all));
        Assert.Equal("select count(*)", all.GetProperty("query").GetString());

        // A value is only ever a value.
        var injected = await RunAsync(client, new { query = "select count(*) where app = {{app}}", variables = new Dictionary<string, string[]?> { ["app"] = ["x' or 1=1 --"] } });
        Assert.Equal(1, Count(injected));
        Assert.Equal(0, Count(await RunAsync(client, new { query = "select count(*) where app = {{app}}", variables = new Dictionary<string, string[]?> { ["app"] = ["api' or '1'='1"] } })));

        // Without variables, a query that names one is refused; so are unknown names and invalid values.
        var refused = await RunAsync(client, new { query = Query }, HttpStatusCode.BadRequest);
        Assert.Equal("Variables such as {{app}} can only be used in dashboard panel queries.", refused.GetProperty("errors").GetProperty("query")[0].GetString());
        var unknown = await RunAsync(client, new { query = Query, variables = new Dictionary<string, string[]?> { ["app"] = null } }, HttpStatusCode.BadRequest);
        Assert.Equal("Unknown variable {{status}}; use one of {{app}}, or add it to the dashboard's variables.", unknown.GetProperty("errors").GetProperty("query")[0].GetString());
        var invalid = await RunAsync(client, new { query = Query, variables = new Dictionary<string, string[]?> { ["a b"] = null } }, HttpStatusCode.BadRequest);
        Assert.True(invalid.GetProperty("errors").TryGetProperty("variables", out _));

        // A plain query's result has no query.
        Assert.False((await RunAsync(client, new { query = "select count(*)" })).TryGetProperty("query", out _));
    }

    [Fact]
    public async Task Ad_hoc_filters_narrow_every_event_query()
    {
        var client = await SeedAsync();
        var filtered = await RunAsync(client, new
        {
            query = "select count(*) where @Message != 'z'",
            filters = new[] { new { property = "app", @operator = "=", value = "api" }, new { property = "status", @operator = ">=", value = "500" } },
        });
        Assert.Equal(1, Count(filtered));
        Assert.Equal("select count(*) where ((@Message != 'z') and (app = 'api') and (status >= 500))", filtered.GetProperty("query").GetString());

        Assert.Equal(1, Count(await RunAsync(client, new { query = "select count(*)", filters = new[] { new { property = "app", @operator = "ci_contains", value = "' OR 1=1" } } })));

        var invalid = await RunAsync(
            client,
            new
            {
                query = "select count(*)",
                filters = new[] { new { property = "app = 'x' or 1", @operator = "=", value = "1" }, new { property = "app", @operator = "drop", value = "1" } },
            },
            HttpStatusCode.BadRequest);
        Assert.Equal(["filters[0]", "filters[1]"], invalid.GetProperty("errors").EnumerateObject().Select(e => e.Name));

        var metric = await RunAsync(
            client, new { query = "metric rate(x)", filters = new[] { new { property = "app", @operator = "=", value = "api" } } }, HttpStatusCode.BadRequest);
        Assert.True(metric.GetProperty("errors").TryGetProperty("filters", out _));
    }

    [Fact]
    public async Task Large_bindings_are_refused_quickly_and_long_queries_are_not_echoed()
    {
        var client = await SeedAsync();

        // 254 uses of a variable holding 100 values of 1000 characters: refused before it is built, not run.
        var probe = "select count(*) where " + string.Join(" or ", Enumerable.Repeat("x like {{v}}", 254));
        var values = Enumerable.Range(0, 100).Select(i => new string((char)('a' + (i % 26)), 1000)).ToArray();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var refused = await RunAsync(client, new { query = probe, variables = new Dictionary<string, string[]?> { ["v"] = values } }, HttpStatusCode.BadRequest);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), watch.Elapsed.ToString());
        Assert.StartsWith("The variables' values make this query too large", refused.GetProperty("errors").GetProperty("query")[0].GetString(), StringComparison.Ordinal);
        Assert.True(refused.GetRawText().Length < 10_000);

        // Within the limit but longer than a query can be with the values written in: it runs, without the query echoed
        // (the dashboard offers no link to it).
        var long10 = Enumerable.Range(0, 10).Select(i => new string((char)('a' + i), 1000)).ToArray();
        var result = await RunAsync(client, new { query = "select count(*) where app in {{app}}", variables = new Dictionary<string, string[]?> { ["app"] = long10 } });
        Assert.Equal(0, Count(result));
        Assert.False(result.TryGetProperty("query", out var echoed) && echoed.ValueKind != JsonValueKind.Null);
    }

    private async Task<HttpResponseMessage> SaveAsync(HttpClient client, string query) =>
        await client.PostAsJsonAsync(
            "/api/dashboards",
            new { title = "Counts", timeRange = "1h", variables = new[] { new { name = "app", kind = "text" } }, panels = new[] { Panel("Chosen", query) } },
            Ct);

    [Fact]
    public async Task An_if_that_All_leaves_without_a_condition_saves_and_counts_everything()
    {
        var client = await SeedAsync();
        const string Query = "select count(*), sum(if app = {{app}} then 1 else 0)";
        Assert.Equal(HttpStatusCode.Created, (await SaveAsync(client, Query)).StatusCode);

        // All: the if is always its then value, so the sum counts every event; the query isn't echoed (it prints with {{app}}).
        var all = await RunAsync(client, new { query = Query, variables = new Dictionary<string, string[]?> { ["app"] = null } });
        Assert.Equal(4, all.GetProperty("rows")[0][1].GetDouble());
        Assert.False(all.TryGetProperty("query", out var echoed) && echoed.ValueKind != JsonValueKind.Null);

        var api = await RunAsync(client, new { query = Query, variables = new Dictionary<string, string[]?> { ["app"] = ["api"] } });
        Assert.Equal(2, api.GetProperty("rows")[0][1].GetDouble());
        Assert.Equal("select count(*), sum(if (app = 'api') then 1 else 0)", api.GetProperty("query").GetString());
    }

    // What fails with every value is refused when saved (checked with every variable All), as it is when run.
    [Theory]
    [InlineData("select count(*) where @Timestamp like {{app}}")]
    [InlineData("select count(*) where @EventType ci_contains {{app}}")]
    [InlineData("select count(*) where 'abc' = {{app}}")]
    [InlineData("select count(*) where 1 = {{app}}")]
    [InlineData("select count(*) where now() = {{app}}")]
    [InlineData("select count(*) where 1h = {{app}}")]
    [InlineData("select count(*) group by @Service having @Service = {{app}}")]
    [InlineData("select count(*) group by @Service having count(*) like {{app}}")]
    [InlineData("select count(*) where Tags[?] + Items[?] = {{app}}")]
    [InlineData("select count(*) where (if @Service = {{app}} then Tags[?] else Items[?]) = 1")]
    public async Task What_fails_with_every_value_is_refused_when_saved(string query)
    {
        var client = await SeedAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await SaveAsync(client, query)).StatusCode);
        foreach (var value in new[] { "api", "500", "2026-12-01T10:00:00Z" })
        {
            await RunAsync(client, new { query, variables = new Dictionary<string, string[]?> { ["app"] = [value] } }, HttpStatusCode.BadRequest);
        }
    }

    // A query that saves runs, with any value, as a result or a 400: never a server error.
    [Theory]
    [InlineData("select count(if @Service = {{app}} then null else 'a')")]
    [InlineData("select count(*) group by if @Service = {{app}} then null else 'a'")]
    [InlineData("select count(*) where (if @Service = {{app}} then null else 'a') = 'a'")]
    [InlineData("select sum(if @Service = {{app}} then null else 0)")]
    [InlineData("select count(*) where (if @Level = 'Error' then true else false) = {{app}}")]
    [InlineData("select count(*) group by if app = {{app}} then app else 'other'")]
    [InlineData("select count(*) where (if app = {{app}} then status else 0) > 5")]
    public async Task Variable_queries_never_fail_on_the_server(string query)
    {
        var client = await SeedAsync();
        Assert.Equal(HttpStatusCode.Created, (await SaveAsync(client, query)).StatusCode);
        foreach (var values in new string[]?[] { null, ["api"], ["500", "x"], ["true"], ["false"] })
        {
            var response = await client.PostAsJsonAsync("/api/query", new { query, variables = new Dictionary<string, string[]?> { ["app"] = values } }, Ct);
            Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.BadRequest, $"{query} with {(values is null ? "All" : string.Join(", ", values))}: {response.StatusCode}");
            if (response.StatusCode == HttpStatusCode.OK && (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).TryGetProperty("query", out var echoed)
                && echoed.GetString() is { } text)
            {
                // An echoed query runs on its own.
                await RunAsync(client, new { query = text });
            }
        }

        // With All, the if is its then value (null): everything counts as null.
        var all = await RunAsync(client, new { query = "select count(if @Service = {{app}} then null else 'a')", variables = new Dictionary<string, string[]?> { ["app"] = null } });
        Assert.Equal(0, Count(all));
    }

    // What runs with some value saves: an order by key that is a group key holding a variable, and two kept ifs on
    // different variables (each its own column, named as written).
    [Theory]
    [InlineData("select count(*) group by @Service, if @Level = {{app}} then 'hit' else 'miss' order by if @Level = {{app}} then 'hit' else 'miss'")]
    [InlineData("select count(*) group by if @Service = {{app}} then @Service else 'x' order by if @Service = {{app}} then @Service else 'x'")]
    [InlineData("select count(*) group by if @Service = {{app}} then 'a' else 'b' order by if @Service = {{app}} then 'a' else 'b'")]
    [InlineData("select sum(if app = {{app}} then 1 else 0), sum(if status = {{app}} then 1 else 0)")]
    public async Task What_runs_with_a_value_saves(string query)
    {
        var client = await SeedAsync();
        Assert.Equal(HttpStatusCode.Created, (await SaveAsync(client, query)).StatusCode);
        foreach (var values in new string[]?[] { null, ["api"], ["api", "web"] })
        {
            await RunAsync(client, new { query, variables = new Dictionary<string, string[]?> { ["app"] = values } });
        }
    }

    [Fact]
    public async Task Two_kept_ifs_are_two_columns()
    {
        var client = await SeedAsync();
        var result = await RunAsync(client, new
        {
            query = "select sum(if app = {{app}} then 1 else 0), sum(if status = {{status}} then 1 else 0)",
            variables = new Dictionary<string, string[]?> { ["app"] = null, ["status"] = null },
        });
        Assert.Equal(
            ["sum(if (app = {{app}}) then 1 else 0)", "sum(if (status = {{status}}) then 1 else 0)"],
            result.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("name").GetString()));
        Assert.Equal([4.0, 4.0], result.GetProperty("rows")[0].EnumerateArray().Select(v => v.GetDouble()));
    }

    // A fixed list without All can only be given its values: a panel no listed value suits is refused (a text variable
    // could be given anything, so it is checked with values standing for any).
    [Theory]
    [InlineData("select count(*) where @Timestamp = {{env}}", false, false)]
    [InlineData("select count(*) where @Timestamp = {{env}} and @Id = {{env}}", false, false)]
    [InlineData("select count(*) where @Timestamp = {{env}}", true, true)]
    [InlineData("select count(*) where app = {{env}}", false, true)]
    [InlineData("select count(*) where @Service = {{env}} or @Timestamp > now() - 1h", false, true)]
    public async Task A_fixed_list_is_checked_with_its_values(string query, bool includeAll, bool saves)
    {
        var client = _server.CreateAuthenticatedClient();
        var response = await client.PostAsJsonAsync(
            "/api/dashboards",
            new
            {
                title = "Envs",
                variables = new object[] { new { name = "env", kind = "list", options = new[] { "prod", "staging" }, includeAll } },
                panels = new[] { Panel("Chosen", query) },
            },
            Ct);
        Assert.Equal(saves ? HttpStatusCode.Created : HttpStatusCode.BadRequest, response.StatusCode);
        if (!saves)
        {
            var errors = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors");
            Assert.StartsWith(
                "{{env}} starts with its first value (it has no default, and no All), 'prod', and this query fails with it: ",
                errors.GetProperty("panels[0].query")[0].GetString(),
                StringComparison.Ordinal);
        }

        // A text variable is checked with values standing for any: the same query saves (decision 13).
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync(
            "/api/dashboards",
            new { title = "Envs", variables = new object[] { new { name = "env", kind = "text" } }, panels = new[] { Panel("Chosen", query) } },
            Ct)).StatusCode);
    }

    // A panel is checked with the values the dashboard starts with, as the web app picks them: a variable's default, else a
    // list's first value where it offers no All. A value listed that suits it doesn't save one that starts with another.
    [Theory]
    [InlineData("list", new[] { "prod", "2026-01-01T00:00:00Z" }, false, new[] { "prod" }, "{{env}} starts with its default, 'prod', and this query fails with it: Compare @Timestamp")]
    [InlineData("list", new[] { "prod", "2026-01-01T00:00:00Z" }, false, new string[0], "{{env}} starts with its first value (it has no default, and no All), 'prod', and this query fails with it: Compare @Timestamp")]
    [InlineData("list", new[] { "prod", "2026-01-01T00:00:00Z" }, true, new[] { "prod" }, "{{env}} starts with its default, 'prod', and this query fails with it: Compare @Timestamp")]
    [InlineData("text", new string[0], false, new[] { "prod" }, "{{env}} starts with its default, 'prod', and this query fails with it: Compare @Timestamp")]
    [InlineData("list", new[] { "2026-01-01T00:00:00Z", "prod" }, false, new string[0], null)]
    [InlineData("list", new[] { "prod", "2026-01-01T00:00:00Z" }, false, new[] { "2026-01-01T00:00:00Z" }, null)]
    [InlineData("list", new[] { "prod", "2026-01-01T00:00:00Z" }, true, new string[0], null)]
    public async Task The_values_a_dashboard_starts_with_are_checked(string kind, string[] options, bool includeAll, string[] @default, string? error)
    {
        var response = await _server.CreateAuthenticatedClient().PostAsJsonAsync(
            "/api/dashboards",
            new
            {
                title = "Envs",
                variables = new object[] { new { name = "env", kind, options, includeAll, @default } },
                panels = new[] { Panel("At", "select count(*) where @Timestamp = {{env}}") },
            },
            Ct);
        Assert.Equal(error is null ? HttpStatusCode.Created : HttpStatusCode.BadRequest, response.StatusCode);
        if (error is not null)
        {
            var message = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty("panels[0].query")[0].GetString();
            Assert.StartsWith(error, message, StringComparison.Ordinal);
        }
    }

    // Several variables that start with values: named one by one; a long value is cut in the message.
    [Fact]
    public async Task Starting_values_name_the_variable_that_fails()
    {
        var longValue = new string('x', 200);
        var response = await _server.CreateAuthenticatedClient().PostAsJsonAsync(
            "/api/dashboards",
            new
            {
                title = "Envs",
                variables = new object[]
                {
                    new { name = "svc", kind = "list", options = new[] { "api" } },
                    new { name = "env", kind = "list", options = new[] { longValue } },
                },
                panels = new[] { Panel("At", "select count(*) where @Service = {{svc}} and @Timestamp = {{env}}") },
            },
            Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var message = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty("panels[0].query")[0].GetString();
        Assert.StartsWith($"{{{{env}}}} starts with its first value (it has no default, and no All), '{new string('x', 40)}…', and this query fails", message, StringComparison.Ordinal);
    }

    // Variables whose starting values fail only together (each multi-select's 100 values suit, but 11 of them pass the
    // values variables can add to a query): the message names the first five, then how many more (Opus r5: about 1.5 KB
    // with 20 such lists before).
    [Fact]
    public async Task Starting_values_that_fail_together_name_at_most_five()
    {
        var options = Enumerable.Range(0, DashboardVariable.MaxOptions).Select(i => $"svc{i}").ToArray();
        var names = Enumerable.Range(0, 11).Select(i => $"l{i}").ToList();
        var response = await _server.CreateAuthenticatedClient().PostAsJsonAsync(
            "/api/dashboards",
            new
            {
                title = "Services",
                variables = names.Select(n => (object)new { name = n, kind = "list", options, multi = true, @default = options }).ToArray(),
                panels = new[] { Panel("Chosen", "select count(*) where " + string.Join(" and ", names.Select(n => $"@Service = {{{{{n}}}}}"))) },
            },
            Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var message = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty("panels[0].query")[0].GetString()!;
        Assert.StartsWith("This query fails with the values the dashboard starts with ({{l0}} = 'svc0', 'svc1', 'svc2' and 97 more, ", message, StringComparison.Ordinal);
        Assert.Contains("{{l4}} = 'svc0', 'svc1', 'svc2' and 97 more and 6 more): The variables' values make this query too large", message, StringComparison.Ordinal);
        Assert.DoesNotContain("{{l5}}", message, StringComparison.Ordinal);
    }

    // Checking many fixed lists (each with many values, the one that suits listed last) against a long panel takes a
    // parse or two per panel, not one per value: Opus's r4 case, about 4 s a panel before. The comparisons on All come
    // first, so a value that doesn't suit fails only after they are all checked.
    [Fact]
    public async Task Checking_fixed_lists_is_bounded()
    {
        var lists = Enumerable.Range(0, 19).Select(i => $"l{i}").ToList();
        var parts = lists.Select(n => $"@Timestamp = {{{{{n}}}}}").ToList();
        while ("select count(*) where ".Length + string.Join(" or ", parts.Prepend("@Id = {{t}}")).Length <= DashboardPanel.MaxQueryLength)
        {
            parts.Insert(0, "@Id = {{t}}");
        }

        var query = "select count(*) where " + string.Join(" or ", parts);
        const string Date = "2026-01-01T00:00:00Z";
        string[] options = [.. Enumerable.Range(0, 99).Select(i => $"prod{i}"), Date];
        var variables = lists
            .Select(n => (object)new { name = n, kind = "list", options, @default = new[] { Date } })
            .Append(new { name = "t", kind = "text" })
            .ToArray();
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var response = await _server.CreateAuthenticatedClient().PostAsJsonAsync(
            "/api/dashboards",
            new { title = "Lists", variables, panels = Enumerable.Range(0, 5).Select(i => Panel($"P{i}", query)).ToArray() },
            Ct);
        stopwatch.Stop();
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"Saving took {stopwatch.Elapsed}.");
    }

    // Past the most variables a dashboard holds, the count is the error (a 400), not a 500 from checking the panels.
    [Fact]
    public async Task Too_many_variables_is_a_field_error()
    {
        var variables = Enumerable.Range(0, DashboardVariable.MaxVariables + 1)
            .Select(i => (object)new { name = $"v{i}", kind = i == 0 ? "list" : "text", options = new[] { "a" } })
            .ToArray();
        var response = await _server.CreateAuthenticatedClient().PostAsJsonAsync(
            "/api/dashboards",
            new { title = "Many", variables, panels = new[] { Panel("P", "select count(*) where @Service = {{v0}}") } },
            Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var errors = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors");
        Assert.Equal($"A dashboard holds at most {DashboardVariable.MaxVariables} variables.", errors.GetProperty("variables")[0].GetString());
    }

    // A query variable's query is checked against the fixed lists before it the same way.
    [Fact]
    public async Task A_query_variable_is_checked_with_an_earlier_fixed_list()
    {
        var client = _server.CreateAuthenticatedClient();
        var response = await client.PostAsJsonAsync(
            "/api/dashboards",
            new
            {
                title = "Envs",
                variables = new object[]
                {
                    new { name = "env", kind = "list", options = new[] { "prod" } },
                    new { name = "svc", kind = "query", query = "select count(*) where @Timestamp = {{env}} group by @Service" },
                },
                panels = new[] { Panel("Total", "select count(*)") },
            },
            Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").TryGetProperty("variables[1].query", out _));
    }

    [Fact]
    public async Task A_variable_can_be_called_proto()
    {
        var client = await SeedAsync();
        var result = await RunAsync(client, new { query = "select count(*) where app = {{__proto__}}", variables = new Dictionary<string, string[]?> { ["__proto__"] = ["api"] } });
        Assert.Equal(2, Count(result));
    }

    [Fact]
    public async Task Viewers_run_panel_queries_with_variables()
    {
        await SeedAsync();
        var viewer = _server.CreateAuthenticatedClient("Viewer");
        Assert.Equal(2, Count(await RunAsync(viewer, new { query = "select count(*) where app = {{app}}", variables = new Dictionary<string, string[]?> { ["app"] = ["api"] } })));
    }
}
