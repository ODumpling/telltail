using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TellTail.Data.Users;
using TellTail.Server;
using static TellTail.Server.SignalEndpoints;

namespace TellTail.IntegrationTests;

/// <summary>Signals: shared saved filters; Editors manage them, selected ones AND with the filter on every read path.</summary>
public sealed class SignalTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TellTailFactory _server = new();

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
    }

    internal static async Task<SignalDto> CreateAsync(HttpClient client, string title, string filter)
    {
        var response = await client.PostAsJsonAsync("/api/signals", new { title, filter }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<SignalDto>(Ct))!;
    }

    [Fact]
    public async Task Editors_create_list_update_and_delete_signals_that_every_user_sees()
    {
        var editor = _server.CreateAuthenticatedClient(Role.Editor);
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);

        var errors = await CreateAsync(editor, " Errors ", " @Level = 'Error' ");
        Assert.Equal(("Errors", "@Level = 'Error'"), (errors.Title, errors.Filter));
        await CreateAsync(editor, "api", "@Service = 'api'");
        Assert.Equal(["api", "Errors"], (await viewer.GetFromJsonAsync<List<SignalDto>>("/api/signals", Ct))!.Select(s => s.Title));

        var updated = await editor.PutAsJsonAsync($"/api/signals/{errors.Id}", new { title = "Problems", filter = "@Level >= 'Warning'" }, Ct);
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        var read = await viewer.GetFromJsonAsync<SignalDto>($"/api/signals/{errors.Id}", Ct);
        Assert.Equal(("Problems", "@Level >= 'Warning'"), (read!.Title, read.Filter));

        Assert.Equal(HttpStatusCode.NoContent, (await editor.DeleteAsync($"/api/signals/{errors.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync($"/api/signals/{errors.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await editor.DeleteAsync($"/api/signals/{errors.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await editor.PutAsJsonAsync($"/api/signals/{errors.Id}", new { title = "x", filter = "a = 1" }, Ct)).StatusCode);
    }

    [Fact]
    public async Task Invalid_signals_are_rejected_field_by_field()
    {
        var editor = _server.CreateAuthenticatedClient(Role.Editor);

        foreach (var (title, filter, field, message) in new[]
        {
            (" ", "a = 1", "title", "title"),
            ("Empty", " ", "filter", "Enter a filter"),
            ("Broken", "@Level = ", "filter", "Expected"),
            ("Aggregate", "select count(*)", "filter", "select"),
        })
        {
            var response = await editor.PostAsJsonAsync("/api/signals", new { title, filter }, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var errors = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors");
            Assert.Contains(message, errors.GetProperty(field)[0].GetString(), StringComparison.OrdinalIgnoreCase);
        }

        Assert.Empty(await editor.GetFromJsonAsync<List<SignalDto>>("/api/signals", Ct) ?? []);
    }

    [Fact]
    public async Task Viewers_read_but_cannot_change_signals()
    {
        var editor = _server.CreateAuthenticatedClient(Role.Editor);
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        var signal = await CreateAsync(editor, "Errors", "@Level = 'Error'");

        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/signals", new { title = "x", filter = "a = 1" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync($"/api/signals/{signal.Id}", new { title = "x", filter = "a = 1" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.DeleteAsync($"/api/signals/{signal.Id}", Ct)).StatusCode);
        Assert.Equal("Errors", (await viewer.GetFromJsonAsync<SignalDto>($"/api/signals/{signal.Id}", Ct))!.Title);
    }

    [Fact]
    public async Task Selected_signals_and_the_filter_all_apply_to_search_and_aggregates()
    {
        var editor = _server.CreateAuthenticatedClient(Role.Editor);
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        var errors = await CreateAsync(editor, "Errors", "@Level = 'Error'");
        var api = await CreateAsync(editor, "Api", "@Service = 'api' or @Service = 'gateway'");
        var body = new StringContent(
            """
            [{"message":"keep 1","level":"Error","service":"api"},{"message":"keep 2","level":"Error","service":"web"},
             {"message":"keep 3","level":"Information","service":"gateway"},{"message":"drop","level":"Error","service":"gateway"},
             {"message":"keep 4","level":"Error","service":"gateway"}]
            """, Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.OK, (await _server.CreateClient().PostAsync("/api/ingest/json", body, Ct)).StatusCode);

        async Task<string[]> Search(string query) =>
            (await viewer.GetFromJsonAsync<EventPageDto>("/api/events?" + query, Ct))!.Events.Select(e => e.Message).Order(StringComparer.Ordinal).ToArray();

        // AND across signals (the 'or' inside one stays grouped), then the filter; unknown ids are ignored.
        Assert.Equal(["drop", "keep 1", "keep 4"], await Search($"signals={errors.Id},{api.Id}"));
        Assert.Equal(["keep 1", "keep 4"], await Search($"signals={api.Id},{errors.Id},999999&filter='keep'"));
        Assert.Equal(["drop", "keep 1", "keep 2", "keep 3", "keep 4"], await Search("signals=999999"));

        var count = await viewer.PostAsJsonAsync("/api/query", new { query = "select count(*) where 'keep'", signals = new[] { errors.Id, api.Id } }, Ct);
        Assert.Equal("[[2]]", (await count.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("rows").GetRawText());

        // A signal changed by one user changes everyone's results.
        await editor.PutAsJsonAsync($"/api/signals/{api.Id}", new { title = "Web", filter = "@Service = 'web'" }, Ct);
        Assert.Equal(["keep 2"], await Search($"signals={errors.Id},{api.Id}"));
    }

    [Theory]
    [InlineData("1,x")]
    [InlineData("0")]
    [InlineData("-1")]
    public async Task Malformed_signal_ids_are_400(string signals)
    {
        var response = await _server.CreateAuthenticatedClient().GetAsync("/api/events?signals=" + Uri.EscapeDataString(signals), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").TryGetProperty("signals", out _));
    }
}
