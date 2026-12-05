using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.Users;
using static TellTail.Server.WorkspaceEndpoints;

namespace TellTail.IntegrationTests;

/// <summary>Workspaces: shared ones (Editors manage) and personal ones (only their owner sees), and each user's default.</summary>
public sealed class WorkspaceTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TellTailFactory _server = new();

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
    }

    private static async Task<WorkspaceDto> CreateAsync(HttpClient client, object workspace)
    {
        var response = await client.PostAsJsonAsync("/api/workspaces", workspace, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<WorkspaceDto>(Ct))!;
    }

    private static async Task<WorkspaceDto[]> ListAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<WorkspaceDto[]>("/api/workspaces", Ct))!;

    private static async Task<int> DashboardAsync(HttpClient client, string title)
    {
        var response = await client.PostAsJsonAsync("/api/dashboards", new { title, panels = Array.Empty<object>() }, Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
    }

    private static async Task<JsonElement> ErrorsAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors");
    }

    [Fact]
    public async Task Editors_manage_shared_workspaces_that_everyone_sees()
    {
        var editor = _server.CreateAuthenticatedClient(Role.Editor);
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        var errors = await SignalTests.CreateAsync(editor, "Errors", "@Level = 'Error'");
        var api = await SignalTests.CreateAsync(editor, "api", "@Service = 'api'");
        var ops = await DashboardAsync(editor, "Ops");

        var created = await CreateAsync(editor, new
        {
            title = " Payments ",
            shared = true,
            signalIds = new[] { api.Id, errors.Id, api.Id },
            dashboardIds = new[] { ops },
            queries = new[]
            {
                new { title = "Slow", kind = "events", query = "Elapsed > 500" },
                new { title = "By service", kind = "aggregates", query = "select count(*) group by @Service" },
                new { title = "Slow spans", kind = "traces", query = "@Duration > 1000" },
            },
        });

        Assert.Equal(("Payments", true, true, false), (created.Title, created.Shared, created.CanEdit, created.IsDefault));
        Assert.Equal([errors.Id, api.Id], created.SignalIds);
        Assert.Equal([ops], created.DashboardIds);
        Assert.Equal(["events: Slow", "aggregates: By service", "traces: Slow spans"], created.Queries.Select(q => $"{q.Kind}: {q.Title}"));

        var seen = Assert.Single(await ListAsync(viewer));
        Assert.Equal((created.Id, true, false), (seen.Id, seen.Shared, seen.CanEdit));

        // A Viewer can't change, delete or create a shared one.
        var body = new { title = "Mine now", signalIds = Array.Empty<int>() };
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync($"/api/workspaces/{created.Id}", body, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.DeleteAsync($"/api/workspaces/{created.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/workspaces", new { title = "x", shared = true }, Ct)).StatusCode);

        var updated = await editor.PutAsJsonAsync($"/api/workspaces/{created.Id}", new { title = "Payments v2", signalIds = new[] { errors.Id } }, Ct);
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        var after = (await updated.Content.ReadFromJsonAsync<WorkspaceDto>(Ct))!;
        Assert.Equal(("Payments v2", 0, 0), (after.Title, after.DashboardIds.Length, after.Queries.Length));
        Assert.Equal([errors.Id], after.SignalIds);

        Assert.Equal(HttpStatusCode.NoContent, (await editor.DeleteAsync($"/api/workspaces/{created.Id}", Ct)).StatusCode);
        Assert.Empty(await ListAsync(viewer));
        Assert.Equal(HttpStatusCode.NotFound, (await editor.GetAsync($"/api/workspaces/{created.Id}", Ct)).StatusCode);
    }

    [Fact]
    public async Task Personal_workspaces_are_their_owners_alone()
    {
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        var admin = _server.CreateAuthenticatedClient();
        var errors = await SignalTests.CreateAsync(admin, "Errors", "@Level = 'Error'");

        // Personal by default, and a Viewer may keep their own.
        var mine = await CreateAsync(viewer, new { title = "My errors", signalIds = new[] { errors.Id } });
        Assert.Equal((false, true), (mine.Shared, mine.CanEdit));

        // Not even an Admin sees it.
        Assert.Empty(await ListAsync(admin));
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/workspaces/{mine.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PutAsJsonAsync($"/api/workspaces/{mine.Id}", new { title = "x" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync($"/api/workspaces/{mine.Id}", Ct)).StatusCode);

        var renamed = await viewer.PutAsJsonAsync($"/api/workspaces/{mine.Id}", new { title = "Mine", signalIds = new[] { errors.Id } }, Ct);
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);

        // Shared or personal is fixed.
        var errorsOf = await ErrorsAsync(await viewer.PutAsJsonAsync($"/api/workspaces/{mine.Id}", new { title = "Mine", shared = true }, Ct));
        Assert.Contains("stays shared or personal", errorsOf.GetProperty("shared")[0].GetString(), StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.NoContent, (await viewer.DeleteAsync($"/api/workspaces/{mine.Id}", Ct)).StatusCode);
        Assert.Empty(await ListAsync(viewer));
    }

    [Fact]
    public async Task Each_user_has_their_own_default_workspace()
    {
        var editor = _server.CreateAuthenticatedClient(Role.Editor);
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        var shared = await CreateAsync(editor, new { title = "Team", shared = true });
        var mine = await CreateAsync(editor, new { title = "Mine" });

        Assert.Equal(HttpStatusCode.NoContent, (await editor.PutAsJsonAsync("/api/workspaces/default", new { workspaceId = mine.Id }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await viewer.PutAsJsonAsync("/api/workspaces/default", new { workspaceId = shared.Id }, Ct)).StatusCode);

        Assert.Equal(["Mine"], (await ListAsync(editor)).Where(w => w.IsDefault).Select(w => w.Title));
        Assert.Equal(["Team"], (await ListAsync(viewer)).Where(w => w.IsDefault).Select(w => w.Title));

        // Someone else's personal workspace can't be a default.
        var other = await ErrorsAsync(await viewer.PutAsJsonAsync("/api/workspaces/default", new { workspaceId = mine.Id }, Ct));
        Assert.Contains($"No workspace you can see has the id {mine.Id}", other.GetProperty("workspaceId")[0].GetString(), StringComparison.Ordinal);

        // Deleting the workspace clears the default that pointed at it; null clears one too.
        Assert.Equal(HttpStatusCode.NoContent, (await editor.DeleteAsync($"/api/workspaces/{shared.Id}", Ct)).StatusCode);
        Assert.DoesNotContain(await ListAsync(viewer), w => w.IsDefault);
        Assert.Equal(HttpStatusCode.NoContent, (await editor.PutAsJsonAsync("/api/workspaces/default", new { workspaceId = (int?)null }, Ct)).StatusCode);
        Assert.DoesNotContain(await ListAsync(editor), w => w.IsDefault);
    }

    [Fact]
    public async Task Validates_titles_items_and_queries()
    {
        var editor = _server.CreateAuthenticatedClient(Role.Editor);
        var errors = await ErrorsAsync(await editor.PostAsJsonAsync("/api/workspaces", new
        {
            title = " ",
            queries = new object[]
            {
                new { title = "", kind = "events", query = "Elapsed >" },
                new { title = "agg", kind = "events", query = "select count(*)" },
                new { title = "bad kind", kind = "metrics", query = "x = 1" },
                new { title = "ok", kind = "aggregates", query = "select count(*)" },
                new { title = "spans", kind = "traces", query = "@Duration > 5", signalIds = new[] { 1 } },
            },
        }, Ct));

        Assert.Equal(
            ["queries[0].query", "queries[0].title", "queries[1].query", "queries[2].kind", "queries[4].signalIds", "title"],
            errors.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));

        // Ids with no signal or dashboard (deleted after the caller read them) are left out; a query keeps its signals.
        var errorsSignal = await SignalTests.CreateAsync(editor, "Errors", "@Level = 'Error'");
        var created = await CreateAsync(editor, new
        {
            title = "t",
            signalIds = new[] { 999, errorsSignal.Id },
            dashboardIds = new[] { 998 },
            queries = new[] { new { title = "slow", kind = "events", query = "Elapsed > 5", signalIds = new[] { errorsSignal.Id, 999 } } },
        });
        Assert.Equal([errorsSignal.Id], created.SignalIds);
        Assert.Empty(created.DashboardIds);
        Assert.Equal([errorsSignal.Id, 999], Assert.Single(created.Queries).SignalIds);

        var tooMany = await ErrorsAsync(await editor.PostAsJsonAsync("/api/workspaces", new { title = "t", signalIds = Enumerable.Range(1, 501) }, Ct));
        Assert.Equal("Choose at most 500 signals.", tooMany.GetProperty("signalIds")[0].GetString());
    }

    [Fact]
    public async Task An_edit_over_a_newer_version_is_a_conflict_and_additions_keep_other_changes()
    {
        var editor = _server.CreateAuthenticatedClient(Role.Editor);
        var other = _server.CreateAuthenticatedClient(Role.Admin, "other");
        var errors = await SignalTests.CreateAsync(editor, "Errors", "@Level = 'Error'");
        var api = await SignalTests.CreateAsync(editor, "api", "@Service = 'api'");
        var team = await CreateAsync(editor, new { title = "Team", shared = true, signalIds = new[] { errors.Id } });
        Assert.Equal(1, team.Version);

        // Someone adds a query (an addition: their copy's lists don't matter).
        var added = await other.PostAsJsonAsync(
            $"/api/workspaces/{team.Id}/items",
            new { signalIds = new[] { api.Id }, queries = new[] { new { title = "Slow", kind = "events", query = "Elapsed > 500", signalIds = new[] { errors.Id } } } },
            Ct);
        Assert.Equal(HttpStatusCode.OK, added.StatusCode);
        var after = (await added.Content.ReadFromJsonAsync<WorkspaceDto>(Ct))!;
        Assert.Equal((2, "Slow"), (after.Version, Assert.Single(after.Queries).Title));
        Assert.Equal([errors.Id, api.Id], after.SignalIds);

        // An edit started from version 1 would drop it: refused.
        var stale = await editor.PutAsJsonAsync($"/api/workspaces/{team.Id}", new { title = "Team v2", signalIds = new[] { errors.Id }, version = 1 }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var fresh = await editor.PutAsJsonAsync($"/api/workspaces/{team.Id}", new { title = "Team v2", signalIds = after.SignalIds, queries = after.Queries, version = 2 }, Ct);
        Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
        Assert.Equal(3, (await fresh.Content.ReadFromJsonAsync<WorkspaceDto>(Ct))!.Version);

        // Adding what it holds already changes nothing, so an open edit isn't made stale.
        var audited = await UpdatesAuditedAsync();
        var same = await other.PostAsJsonAsync($"/api/workspaces/{team.Id}/items", new { signalIds = new[] { api.Id, 999_999 } }, Ct);
        Assert.Equal(3, (await same.Content.ReadFromJsonAsync<WorkspaceDto>(Ct))!.Version);
        Assert.Equal(audited, await UpdatesAuditedAsync());

        // Additions are checked like edits, and need the right to edit.
        var bad = await ErrorsAsync(await other.PostAsJsonAsync($"/api/workspaces/{team.Id}/items", new { queries = new[] { new { title = "x", kind = "events", query = "a >" } } }, Ct));
        Assert.True(bad.TryGetProperty("queries[0].query", out _));
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync($"/api/workspaces/{team.Id}/items", new { signalIds = new[] { api.Id } }, Ct)).StatusCode);
    }

    private async Task<int> UpdatesAuditedAsync()
    {
        await using var scope = _server.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().AuditEntries.CountAsync(e => e.Action == AuditActions.WorkspaceUpdate, Ct);
    }

    [Fact]
    public async Task A_user_keeps_at_most_50_personal_workspaces_and_api_keys_have_no_workspaces()
    {
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        for (var i = 0; i < 50; i++)
        {
            await CreateAsync(viewer, new { title = $"w{i}" });
        }

        var refused = await viewer.PostAsJsonAsync("/api/workspaces", new { title = "one more" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("50 personal workspaces", (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("title").GetString(), StringComparison.Ordinal);

        // A read key reads events, not workspaces.
        var admin = _server.CreateAuthenticatedClient();
        var key = await admin.PostAsJsonAsync("/api/apikeys", new { title = "reader", permissions = new[] { "read" } }, Ct);
        var token = (await key.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("token").GetString();
        var client = _server.CreateClient();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/workspaces", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/workspaces", new { title = "x", shared = true }, Ct)).StatusCode);
    }

    [Fact]
    public async Task Deleting_a_signal_or_dashboard_takes_it_out_and_deleting_a_user_deletes_their_workspaces()
    {
        var admin = _server.CreateAuthenticatedClient();
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer, "gone");
        var errors = await SignalTests.CreateAsync(admin, "Errors", "@Level = 'Error'");
        var api = await SignalTests.CreateAsync(admin, "api", "@Service = 'api'");
        var ops = await DashboardAsync(admin, "Ops");
        var shared = await CreateAsync(admin, new { title = "Team", shared = true, signalIds = new[] { errors.Id, api.Id }, dashboardIds = new[] { ops } });
        var mine = await CreateAsync(viewer, new { title = "Mine", signalIds = new[] { api.Id } });
        (await viewer.PutAsJsonAsync("/api/workspaces/default", new { workspaceId = mine.Id }, Ct)).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/signals/{api.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/dashboards/{ops}", Ct)).StatusCode);

        var team = (await admin.GetFromJsonAsync<WorkspaceDto>($"/api/workspaces/{shared.Id}", Ct))!;
        Assert.Equal([errors.Id], team.SignalIds);
        Assert.Empty(team.DashboardIds);
        Assert.Empty(Assert.Single(await ListAsync(viewer), w => w.Id == mine.Id).SignalIds);

        var users = (await admin.GetFromJsonAsync<JsonElement>("/api/users", Ct)).EnumerateArray();
        var id = users.Single(u => u.GetProperty("userName").GetString() == "gone").GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/users/{id}", Ct)).StatusCode);

        await using var scope = _server.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        Assert.Equal(["Team"], await db.Workspaces.Select(w => w.Title).ToListAsync(Ct));
        Assert.Empty(await db.WorkspaceDefaults.ToListAsync(Ct));
    }

    [Fact]
    public async Task With_sign_in_off_workspaces_are_shared_and_defaults_stay_in_the_browser()
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["Auth:Enabled"] = "false" });
        var client = server.CreateClient();
        client.DefaultRequestHeaders.Add(TellTail.Server.UserAuthentication.CsrfHeader, "1");

        var created = await CreateAsync(client, new { title = "Everyone's" });
        Assert.Equal((true, true), (created.Shared, created.CanEdit));

        var personal = await ErrorsAsync(await client.PostAsJsonAsync("/api/workspaces", new { title = "Mine", shared = false }, Ct));
        Assert.Contains("need sign-in", personal.GetProperty("shared")[0].GetString(), StringComparison.Ordinal);
        var preference = await ErrorsAsync(await client.PutAsJsonAsync("/api/workspaces/default", new { workspaceId = created.Id }, Ct));
        Assert.Contains("needs sign-in", preference.GetProperty("workspaceId")[0].GetString(), StringComparison.Ordinal);
    }
}
