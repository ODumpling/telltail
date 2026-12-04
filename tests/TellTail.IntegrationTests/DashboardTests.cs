using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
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
                Panel("", "select count(*)", "pie", 0, 5)),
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
