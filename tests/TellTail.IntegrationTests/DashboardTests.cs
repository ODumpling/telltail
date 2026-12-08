using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Data;
using static TellTail.Server.DashboardEndpoints;

namespace TellTail.IntegrationTests;

/// <summary>Dashboards: create, read, update, delete; panel queries must be aggregates; layout and settings persist.</summary>
public sealed class DashboardTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TellTailFactory _server = new();

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
    }

    private static object Panel(string title, string query, string visualization = "chart", int width = 6, int height = 2) =>
        new { title, query, visualization, width, height };

    private static object Board(string title = "Service health", string? timeRange = "1h", string? refreshInterval = "30s", params object[] panels) =>
        new { title, timeRange, refreshInterval, panels };

    [Fact]
    public async Task Editors_create_list_update_and_delete_dashboards()
    {
        var editor = _server.CreateAuthenticatedClient("Editor");

        var created = await editor.PostAsJsonAsync(
            "/api/dashboards",
            Board(
                " Service health ",
                panels:
                [
                    Panel("Errors over time", "select count(*) where @Level = 'Error' group by time(5m)", width: 8),
                    Panel(" By service ", " select count(*) group by @Service ", "table", 4, 1),
                    Panel("Total", "select count(*)", "VALUE", 3, 1),
                ]),
            Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var dashboard = (await created.Content.ReadFromJsonAsync<DashboardDto>(Ct))!;
        Assert.Equal($"/api/dashboards/{dashboard.Id}", created.Headers.Location!.OriginalString);
        Assert.Equal("Service health", dashboard.Title);
        Assert.Equal(("1h", "30s"), (dashboard.TimeRange, dashboard.RefreshInterval));
        Assert.Equal(
            [
                new PanelDto("Errors over time", "select count(*) where @Level = 'Error' group by time(5m)", "chart", 8, 2),
                new PanelDto("By service", "select count(*) group by @Service", "table", 4, 1),
                new PanelDto("Total", "select count(*)", "value", 3, 1),
            ],
            dashboard.Panels);

        var other = await editor.PostAsJsonAsync("/api/dashboards", Board("api latency", null, null), Ct);
        Assert.Equal(HttpStatusCode.Created, other.StatusCode);
        var list = await editor.GetFromJsonAsync<List<DashboardDto>>("/api/dashboards", Ct);
        Assert.Equal(["api latency", "Service health"], list!.Select(d => d.Title));

        // Reordered, resized and one removed: the saved list is exactly what was sent.
        var updated = await editor.PutAsJsonAsync(
            $"/api/dashboards/{dashboard.Id}",
            Board("Health", "24h", null, Panel("Total", "select count(*)", "value", 12, 1), Panel("Errors over time", "select count(*) group by time(1h)", "chart", 12, 4)),
            Ct);
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        var read = await editor.GetFromJsonAsync<DashboardDto>($"/api/dashboards/{dashboard.Id}", Ct);
        Assert.Equal("Health", read!.Title);
        Assert.Equal(("24h", (string?)null), (read.TimeRange, read.RefreshInterval));
        Assert.Equal(["Total", "Errors over time"], read.Panels.Select(p => p.Title));
        Assert.Equal([(12, 1), (12, 4)], read.Panels.Select(p => (p.Width, p.Height)));
        Assert.True(read.UpdatedAt >= read.CreatedAt);

        Assert.Equal(HttpStatusCode.NoContent, (await editor.DeleteAsync($"/api/dashboards/{dashboard.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await editor.GetAsync($"/api/dashboards/{dashboard.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await editor.DeleteAsync($"/api/dashboards/{dashboard.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await editor.PutAsJsonAsync($"/api/dashboards/{dashboard.Id}", Board(), Ct)).StatusCode);
    }

    [Fact]
    public async Task A_save_based_on_an_older_version_is_refused_instead_of_overwriting()
    {
        var alice = _server.CreateAuthenticatedClient("Editor", "alice");
        var bob = _server.CreateAuthenticatedClient("Editor", "bob");
        var created = await alice.PostAsJsonAsync("/api/dashboards", Board("Ops", panels: Panel("Total", "select count(*)", "value")), Ct);
        var dashboard = (await created.Content.ReadFromJsonAsync<DashboardDto>(Ct))!;

        // Both opened the same version; Alice saves first.
        object Edit(string title, int? version) => new { title, panels = new[] { Panel("Total", "select count(*)", "value") }, version };
        var first = await alice.PutAsJsonAsync($"/api/dashboards/{dashboard.Id}", Edit("Alice's", dashboard.Version), Ct);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var saved = (await first.Content.ReadFromJsonAsync<DashboardDto>(Ct))!;
        Assert.Equal(dashboard.Version + 1, saved.Version);

        var second = await bob.PutAsJsonAsync($"/api/dashboards/{dashboard.Id}", Edit("Bob's", dashboard.Version), Ct);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Contains("saved this dashboard since this edit started", (await second.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("title").GetString());
        Assert.Equal("Alice's", (await bob.GetFromJsonAsync<DashboardDto>($"/api/dashboards/{dashboard.Id}", Ct))!.Title);

        // From the current version it goes through; without one there is no check (API clients that don't send it).
        Assert.Equal(HttpStatusCode.OK, (await bob.PutAsJsonAsync($"/api/dashboards/{dashboard.Id}", Edit("Bob's", saved.Version), Ct)).StatusCode);
        var noVersion = await alice.PutAsJsonAsync($"/api/dashboards/{dashboard.Id}", Edit("Script's", null), Ct);
        Assert.Equal(HttpStatusCode.OK, noVersion.StatusCode);
        Assert.Equal(saved.Version + 2, (await noVersion.Content.ReadFromJsonAsync<DashboardDto>(Ct))!.Version);
    }

    [Fact]
    public async Task Concurrent_saves_of_the_same_version_let_exactly_one_through()
    {
        var editor = _server.CreateAuthenticatedClient("Editor");
        var created = await editor.PostAsJsonAsync("/api/dashboards", Board("Ops", panels: Panel("Total", "select count(*)", "value")), Ct);
        var dashboard = (await created.Content.ReadFromJsonAsync<DashboardDto>(Ct))!;

        var saves = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => editor.PutAsJsonAsync(
            $"/api/dashboards/{dashboard.Id}",
            new { title = $"Edit {i}", panels = new[] { Panel("Total", "select count(*)", "value") }, version = dashboard.Version },
            Ct)));

        Assert.Single(saves, r => r.StatusCode == HttpStatusCode.OK);
        Assert.All(saves.Where(r => r.StatusCode != HttpStatusCode.OK), r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));
        Assert.Equal(dashboard.Version + 1, (await editor.GetFromJsonAsync<DashboardDto>($"/api/dashboards/{dashboard.Id}", Ct))!.Version);
    }

    [Fact]
    public async Task Invalid_dashboards_are_rejected_field_by_field()
    {
        var editor = _server.CreateAuthenticatedClient("Editor");

        var response = await editor.PostAsJsonAsync(
            "/api/dashboards",
            Board(
                " ",
                "2h",
                "7s",
                Panel("Fine", "select count(*)"),
                Panel("Filter, not aggregate", "@Level = 'Error'"),
                Panel("Broken", "select count(* group by"),
                Panel("", "select count(*)", "sparkline", 0, 5)),
            Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var errors = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors");
        Assert.Equal(
            ["panels[1].query", "panels[2].query", "panels[3].height", "panels[3].title", "panels[3].visualization", "panels[3].width", "refreshInterval", "timeRange", "title"],
            errors.EnumerateObject().Select(e => e.Name).Order(StringComparer.Ordinal));
        Assert.Contains("select", errors.GetProperty("panels[1].query")[0].GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await editor.GetFromJsonAsync<List<DashboardDto>>("/api/dashboards", Ct) ?? []);

        var tooMany = Enumerable.Range(0, 51).Select(i => Panel($"p{i}", "select count(*)")).ToArray();
        var full = await editor.PostAsJsonAsync("/api/dashboards", Board(panels: tooMany), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, full.StatusCode);
        Assert.True((await full.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").TryGetProperty("panels", out _));
    }

    [Fact]
    public async Task Every_panel_type_saves_with_its_options_normalized()
    {
        var editor = _server.CreateAuthenticatedClient("Editor");
        var created = await editor.PostAsJsonAsync(
            "/api/dashboards",
            Board(
                "Types",
                panels:
                [
                    new { title = "Pie", query = "select count(*) group by @Service", visualization = "pie", width = 4, height = 2, options = new { donut = true, limit = 5, colors = new[] { "Blue", " #00AA88 " } } },
                    new { title = "Bar", query = "select count(*) group by @Service", visualization = "BAR", width = 4, height = 2, options = new { orientation = "Vertical", limit = 10 } },
                    new { title = "Heat", query = "select count(*) group by time(5m), Elapsed - Elapsed % 100", visualization = "heatmap", width = 4, height = 2, options = new { colors = new[] { "purple" } } },
                    new
                    {
                        title = "Gauge", query = "select avg(Elapsed)", visualization = "gauge", width = 3, height = 1,
                        options = new { min = 0.0, max = 2000.0, unit = " ms ", thresholds = new[] { new { value = 500.0, color = "yellow" }, new { value = 1000.0, color = "red" } } },
                    },
                    new { title = "Map", query = "select count(*) group by client_geo.country_code", visualization = "map", width = 6, height = 2, options = new { } },
                    new { title = "Value", query = "select count(*)", visualization = "value", width = 3, height = 1, options = new { thresholds = new[] { new { value = 10.0, color = "green" } } } },
                ]),
            Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var dashboard = (await created.Content.ReadFromJsonAsync<DashboardDto>(Ct))!;

        var read = (await editor.GetFromJsonAsync<DashboardDto>($"/api/dashboards/{dashboard.Id}", Ct))!;
        Assert.Equal(["pie", "bar", "heatmap", "gauge", "map", "value"], read.Panels.Select(p => p.Visualization));
        var pie = read.Panels[0].Options!;
        Assert.Equal((true, 5), (pie.Donut, pie.Limit));
        Assert.Equal(["blue", "#00aa88"], pie.Colors!);
        Assert.Null(pie.Thresholds);
        Assert.Equal(("vertical", 10), (read.Panels[1].Options!.Orientation, read.Panels[1].Options!.Limit));
        Assert.Equal(["purple"], read.Panels[2].Options!.Colors!);
        var gauge = read.Panels[3].Options!;
        Assert.Equal((0.0, 2000.0, "ms"), (gauge.Min, gauge.Max, gauge.Unit));
        Assert.Equal([new ThresholdDto(500, "yellow"), new ThresholdDto(1000, "red")], gauge.Thresholds!);
        // Options with nothing set are saved as none.
        Assert.Null(read.Panels[4].Options);
        Assert.Equal([new ThresholdDto(10, "green")], read.Panels[5].Options!.Thresholds!);

        // An unchanged save is audited as no change; a changed threshold colour as a panel change.
        var panels = read.Panels.Select(p => new { p.Title, p.Query, p.Visualization, p.Width, p.Height, p.Options }).ToList();
        Assert.Equal(HttpStatusCode.OK, (await editor.PutAsJsonAsync($"/api/dashboards/{dashboard.Id}", new { title = "Types", timeRange = "1h", refreshInterval = "30s", panels }, Ct)).StatusCode);
        panels[3] = panels[3] with { Options = gauge with { Thresholds = [new ThresholdDto(500, "yellow"), new ThresholdDto(1000, "#ff0000")] } };
        Assert.Equal(HttpStatusCode.OK, (await editor.PutAsJsonAsync($"/api/dashboards/{dashboard.Id}", new { title = "Types", timeRange = "1h", refreshInterval = "30s", panels }, Ct)).StatusCode);
        var audit = await _server.CreateAuthenticatedClient().GetFromJsonAsync<JsonElement>("/api/audit?action=dashboard.update", Ct);
        Assert.Equal(
            ["Changed panels; 6 panels", "No change; 6 panels"],
            audit.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("details").GetString()));
    }

    [Fact]
    public async Task Invalid_panel_options_are_rejected_field_by_field()
    {
        var editor = _server.CreateAuthenticatedClient("Editor");
        var response = await editor.PostAsJsonAsync(
            "/api/dashboards",
            Board(
                panels:
                [
                    new
                    {
                        title = "Gauge", query = "select count(*)", visualization = "gauge", width = 3, height = 1,
                        options = new
                        {
                            orientation = "diagonal",
                            limit = 0,
                            min = 10.0,
                            max = 10.0,
                            unit = new string('u', 17),
                            colors = new[] { "blue", "#12345", "chartreuse" },
                            thresholds = new object[] { new { value = 5.0, color = "red" }, new { value = 5.0, color = "green" }, new { color = "nope" } },
                        },
                    },
                    new
                    {
                        title = "Many", query = "select count(*)", visualization = "pie", width = 3, height = 1,
                        options = new { colors = Enumerable.Repeat("blue", 9).ToArray(), thresholds = Enumerable.Range(0, 11).Select(i => new { value = (double)i, color = "red" }).ToArray() },
                    },
                ]),
            Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var errors = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors");
        Assert.Equal(
            [
                "panels[0].options.colors[1]", "panels[0].options.colors[2]", "panels[0].options.limit", "panels[0].options.max",
                "panels[0].options.orientation", "panels[0].options.thresholds[1].value", "panels[0].options.thresholds[2].color",
                "panels[0].options.thresholds[2].value", "panels[0].options.unit", "panels[1].options.colors", "panels[1].options.thresholds",
            ],
            errors.EnumerateObject().Select(e => e.Name).Order(StringComparer.Ordinal));
        Assert.Empty(await editor.GetFromJsonAsync<List<DashboardDto>>("/api/dashboards", Ct) ?? []);
    }

    /// <summary>
    /// A gauge's maximum alone is checked against the minimum it draws from (0), and a unit may hold neither control
    /// characters nor the bidirectional ones (an override, a direction mark), each with its own message. Other invisible
    /// formatting characters are fine: the joiners in an emoji sequence or a word.
    /// </summary>
    [Fact]
    public async Task A_maximum_without_a_minimum_and_invisible_unit_characters_are_refused()
    {
        var editor = _server.CreateAuthenticatedClient("Editor");
        object Gauge(object options) => new { title = "Gauge", query = "select count(*)", visualization = "gauge", width = 3, height = 1, options };
        var response = await editor.PostAsJsonAsync(
            "/api/dashboards",
            Board(panels: [Gauge(new { max = -5.0 }), Gauge(new { max = 0.0 }), Gauge(new { unit = "m\u0007s" }), Gauge(new { unit = "\u202Ems" }), Gauge(new { unit = new string('u', 17) }), Gauge(new { unit = "m\u200Fs" }), Gauge(new { unit = "\u2067ms" })]),
            Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var errors = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors");
        string Error(string key) => errors.GetProperty(key)[0].GetString()!;
        Assert.Equal("Make the maximum larger than the minimum (0 when not set).", Error("panels[0].options.max"));
        Assert.Equal("Make the maximum larger than the minimum (0 when not set).", Error("panels[1].options.max"));
        Assert.Equal("Use visible characters only: no control or text direction characters.", Error("panels[2].options.unit"));
        Assert.Equal("Use visible characters only: no control or text direction characters.", Error("panels[3].options.unit"));
        Assert.Equal("Use at most 16 characters.", Error("panels[4].options.unit"));
        Assert.Equal("Use visible characters only: no control or text direction characters.", Error("panels[5].options.unit"));
        Assert.Equal("Use visible characters only: no control or text direction characters.", Error("panels[6].options.unit"));
        Assert.Equal(7, errors.EnumerateObject().Count());

        // A negative scale is fine with its minimum set, and a maximum alone above 0.
        // Zero-width joiners (an emoji sequence) and non-joiners (Persian text) are kept as typed.
        var ok = await editor.PostAsJsonAsync(
            "/api/dashboards",
            Board(panels: [Gauge(new { min = -10.0, max = -5.0 }), Gauge(new { max = 0.5, unit = "°C" }), Gauge(new { unit = "\U0001F469\u200D\U0001F4BB" }), Gauge(new { unit = "\u0645\u06CC\u200C\u0644\u06CC" })]),
            Ct);
        Assert.Equal(HttpStatusCode.Created, ok.StatusCode);
        var saved = (await ok.Content.ReadFromJsonAsync<DashboardDto>(Ct))!;
        Assert.Equal(["\U0001F469\u200D\U0001F4BB", "\u0645\u06CC\u200C\u0644\u06CC"], saved.Panels.Skip(2).Select(p => p.Options!.Unit));
    }

    /// <summary>
    /// A category count that isn't a whole number from 1 to 50 is a field error, not an unreadable body; a threshold out of
    /// order is reported even after one with a wrong colour (both errors at once); and a full pie (donut false) is saved as unset.
    /// </summary>
    [Fact]
    public async Task Fractional_limits_and_thresholds_after_a_wrong_colour_are_reported_and_donut_false_is_unset()
    {
        var editor = _server.CreateAuthenticatedClient("Editor");
        object Pie(object options) => new { title = "Pie", query = "select count(*) group by @Service", visualization = "pie", width = 3, height = 2, options };
        object Gauge(object options) => new { title = "Gauge", query = "select count(*)", visualization = "gauge", width = 3, height = 1, options };
        var response = await editor.PostAsJsonAsync(
            "/api/dashboards",
            Board(panels:
            [
                Pie(new { limit = 2.5 }),
                Pie(new { limit = 1e20 }),
                Gauge(new { thresholds = new[] { new { value = 10.0, color = "nope" }, new { value = 5.0, color = "red" } } }),
                Gauge(new { thresholds = new[] { new { value = 10.0, color = "red" }, new { value = 5.0, color = "nope" } } }),
            ]),
            Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var errors = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors");
        string Error(string key) => errors.GetProperty(key)[0].GetString()!;
        Assert.Equal("Enter a whole number from 1 to 50.", Error("panels[0].options.limit"));
        Assert.Equal("Enter a whole number from 1 to 50.", Error("panels[1].options.limit"));
        const string Order = "Enter thresholds from lowest to highest, each larger than the one before.";
        Assert.StartsWith("Choose one of", Error("panels[2].options.thresholds[0].color"), StringComparison.Ordinal);
        Assert.Equal(Order, Error("panels[2].options.thresholds[1].value"));
        Assert.Equal(Order, Error("panels[3].options.thresholds[1].value"));
        Assert.StartsWith("Choose one of", Error("panels[3].options.thresholds[1].color"), StringComparison.Ordinal);
        Assert.Equal(6, errors.EnumerateObject().Count());

        var ok = await editor.PostAsJsonAsync("/api/dashboards", Board(panels: [Pie(new { donut = false }), Pie(new { donut = false, limit = 3.0 })]), Ct);
        Assert.Equal(HttpStatusCode.Created, ok.StatusCode);
        var saved = (await ok.Content.ReadFromJsonAsync<DashboardDto>(Ct))!;
        Assert.Null(saved.Panels[0].Options);
        Assert.Null(saved.Panels[1].Options!.Donut);
        Assert.Equal(3, saved.Panels[1].Options!.Limit);
    }

    /// <summary>Panels saved before panel options (and new types) existed read back unchanged, without options.</summary>
    [Fact]
    public async Task Panels_saved_before_options_existed_still_load()
    {
        var editor = _server.CreateAuthenticatedClient("Editor");
        var created = await (await editor.PostAsJsonAsync("/api/dashboards", Board(panels: [Panel("Total", "select count(*)")]), Ct))
            .Content.ReadFromJsonAsync<DashboardDto>(Ct);
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            const string Old = """[{"Height":2,"Query":"select count(*) group by time(5m)","Title":"Old","Visualization":"Chart","Width":6}]""";
            await db.Database.ExecuteSqlAsync($"UPDATE \"Dashboards\" SET \"Panels\" = {Old} WHERE \"Id\" = {created!.Id}", Ct);
        }

        var read = await editor.GetFromJsonAsync<DashboardDto>($"/api/dashboards/{created.Id}", Ct);
        Assert.Equal([new PanelDto("Old", "select count(*) group by time(5m)", "chart", 6, 2)], read!.Panels);
    }

    [Fact]
    public async Task Viewers_read_but_cannot_change_dashboards()
    {
        var editor = _server.CreateAuthenticatedClient("Editor");
        var viewer = _server.CreateAuthenticatedClient("Viewer");
        var created = await (await editor.PostAsJsonAsync("/api/dashboards", Board(panels: [Panel("Total", "select count(*)")]), Ct))
            .Content.ReadFromJsonAsync<DashboardDto>(Ct);

        Assert.Equal("Total", (await viewer.GetFromJsonAsync<DashboardDto>($"/api/dashboards/{created!.Id}", Ct))!.Panels.Single().Title);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/dashboards", Board(), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync($"/api/dashboards/{created.Id}", Board("Mine"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.DeleteAsync($"/api/dashboards/{created.Id}", Ct)).StatusCode);
        Assert.Equal("Service health", (await viewer.GetFromJsonAsync<DashboardDto>($"/api/dashboards/{created.Id}", Ct))!.Title);
    }

    [Fact]
    public async Task Dashboards_survive_a_restart()
    {
        var dataPath = Directory.CreateTempSubdirectory("telltail-dashboards-").FullName;
        try
        {
            int id;
            await using (var first = TellTailFactory.WithDataPath(dataPath))
            {
                var response = await first.CreateAuthenticatedClient().PostAsJsonAsync(
                    "/api/dashboards", Board(panels: [Panel("A", "select count(*)", "table", 3, 3), Panel("B", "select max(Elapsed)", "value", 9, 1)]), Ct);
                id = (await response.Content.ReadFromJsonAsync<DashboardDto>(Ct))!.Id;
            }

            SqliteConnection.ClearAllPools();
            await using var second = TellTailFactory.WithDataPath(dataPath);
            var read = await second.CreateAuthenticatedClient().GetFromJsonAsync<DashboardDto>($"/api/dashboards/{id}", Ct);
            Assert.Equal([new PanelDto("A", "select count(*)", "table", 3, 3), new PanelDto("B", "select max(Elapsed)", "value", 9, 1)], read!.Panels);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dataPath, recursive: true);
        }
    }
}
