using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.Signals;
using TellTail.Data.Users;
using TellTail.Query;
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

    internal static async Task<SignalDto> CreateAsync(HttpClient client, string title, string filter, string? group = null)
    {
        var response = await client.PostAsJsonAsync("/api/signals", new { title, filter, group }, Ct);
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

    [Fact]
    public async Task Signals_have_an_optional_group_that_is_trimmed_validated_and_spelled_like_an_existing_one()
    {
        var editor = _server.CreateAuthenticatedClient(Role.Editor);

        var errors = await CreateAsync(editor, "Errors", "@Level = 'Error'", " Level ");
        Assert.Equal("Level", errors.Group);
        Assert.Null((await CreateAsync(editor, "All", "a = 1", "  ")).Group);
        Assert.Null((await CreateAsync(editor, "None", "a = 1")).Group);

        // Same group but for case: takes the existing spelling, so the sidebar shows one heading.
        var warnings = await CreateAsync(editor, "Warnings", "@Level = 'Warning'", "LEVEL");
        Assert.Equal("Level", warnings.Group);

        foreach (var group in new[] { new string('g', 101), "a\0b" })
        {
            var response = await editor.PostAsJsonAsync("/api/signals", new { title = "Bad", filter = "a = 1", group }, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("100", (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty("group")[0].GetString());
        }

        Assert.Equal("g", (await CreateAsync(editor, "Long", "a = 1", new string('g', 100))).Group![..1]);

        // Moved to another group, then out of any.
        var moved = await editor.PutAsJsonAsync($"/api/signals/{errors.Id}", new { title = "Errors", filter = "@Level = 'Error'", group = "Severity" }, Ct);
        Assert.Equal("Severity", (await moved.Content.ReadFromJsonAsync<SignalDto>(Ct))!.Group);
        var cleared = await editor.PutAsJsonAsync($"/api/signals/{errors.Id}", new { title = "Errors", filter = "@Level = 'Error'" }, Ct);
        Assert.Null((await cleared.Content.ReadFromJsonAsync<SignalDto>(Ct))!.Group);
        Assert.Null((await editor.GetFromJsonAsync<SignalDto>($"/api/signals/{errors.Id}", Ct))!.Group);
    }

    [Fact]
    public async Task Grouped_signals_are_ored_within_a_group_and_anded_across_groups_in_search_export_and_aggregates()
    {
        var editor = _server.CreateAuthenticatedClient(Role.Editor);
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        var errors = await CreateAsync(editor, "Errors", "@Level = 'Error'", "Level");
        var warnings = await CreateAsync(editor, "Warnings", "@Level = 'Warning'", "level");
        var api = await CreateAsync(editor, "Api", "@Service = 'api'", "Service");
        var web = await CreateAsync(editor, "Web", "@Service = 'web'", "Service");
        var keep = await CreateAsync(editor, "Keep", "'keep'");
        var body = new StringContent(
            """
            [{"message":"keep 1","level":"Error","service":"api"},{"message":"keep 2","level":"Warning","service":"web"},
             {"message":"keep 3","level":"Information","service":"api"},{"message":"keep 4","level":"Error","service":"db"},
             {"message":"drop","level":"Error","service":"web"}]
            """, Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.OK, (await _server.CreateClient().PostAsync("/api/ingest/json", body, Ct)).StatusCode);

        async Task<string[]> Search(string query) =>
            (await viewer.GetFromJsonAsync<EventPageDto>("/api/events?" + query, Ct))!.Events.Select(e => e.Message).Order(StringComparer.Ordinal).ToArray();

        Assert.Equal(["drop", "keep 1", "keep 2", "keep 4"], await Search($"signals={errors.Id},{warnings.Id}"));
        Assert.Equal(["drop", "keep 1", "keep 2"], await Search($"signals={errors.Id},{warnings.Id},{api.Id},{web.Id}"));
        Assert.Equal(["keep 1", "keep 2"], await Search($"signals={keep.Id},{errors.Id},{warnings.Id},{api.Id},{web.Id}"));
        Assert.Equal(["keep 2"], await Search($"signals={errors.Id},{warnings.Id},{api.Id},{web.Id}&filter=@Service = 'web' and 'keep'"));

        var export = await viewer.GetStringAsync($"/api/events/export?format=json&signals={errors.Id},{warnings.Id},{api.Id},{web.Id}&filter='keep'", Ct);
        Assert.Contains("keep 1", export);
        Assert.Contains("keep 2", export);
        Assert.DoesNotContain("keep 4", export);

        var count = await viewer.PostAsJsonAsync(
            "/api/query", new { query = "select count(*) where 'keep'", signals = new[] { errors.Id, warnings.Id, api.Id, web.Id } }, Ct);
        Assert.Equal("[[2]]", (await count.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("rows").GetRawText());

        // Taking a signal out of its group ANDs it on its own.
        await editor.PutAsJsonAsync($"/api/signals/{warnings.Id}", new { title = "Warnings", filter = "@Level = 'Warning'" }, Ct);
        Assert.Empty(await Search($"signals={errors.Id},{warnings.Id}"));
    }

    [Fact]
    public async Task A_signal_an_alert_rule_uses_cannot_be_deleted()
    {
        var editor = _server.CreateAuthenticatedClient(Role.Editor);
        var signal = await CreateAsync(editor, "Errors", "@Level = 'Error'");
        var rule = new { title = "Too many", query = "", @operator = ">", threshold = 3, window = "1m", interval = "1m", suppressFor = "0s", signalIds = new[] { signal.Id } };
        var created = await editor.PostAsJsonAsync("/api/alerts", rule, Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var ruleId = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.Created, (await editor.PostAsJsonAsync("/api/alerts", rule with { title = "Also" }, Ct)).StatusCode);

        var refused = await editor.DeleteAsync($"/api/signals/{signal.Id}", Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal(
            "Alert rules still use this signal: Also, Too many. Remove it from them first.",
            (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("title").GetString());
        Assert.Equal("Errors", (await editor.GetFromJsonAsync<SignalDto>($"/api/signals/{signal.Id}", Ct))!.Title);

        // Editing it is allowed: the rules change with it.
        Assert.Equal(HttpStatusCode.OK, (await editor.PutAsJsonAsync($"/api/signals/{signal.Id}", new { title = "Errors", filter = "@Level = 'Fatal'" }, Ct)).StatusCode);

        // Once no rule uses it, it can go.
        await editor.DeleteAsync($"/api/alerts/{ruleId}", Ct);
        var also = (await editor.GetFromJsonAsync<JsonElement>("/api/alerts", Ct)).EnumerateArray().Single().GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.OK, (await editor.PutAsJsonAsync($"/api/alerts/{also}", rule with { title = "Also", signalIds = Array.Empty<int>() }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await editor.DeleteAsync($"/api/signals/{signal.Id}", Ct)).StatusCode);
    }

    [Fact]
    public async Task Deleting_a_signal_another_request_deleted_meanwhile_is_404()
    {
        var race = new BeforeSignalDelete();
        await using var server = RacingServer(race);
        var editor = server.CreateAuthenticatedClient(Role.Editor);
        var signal = await CreateAsync(editor, "Errors", "@Level = 'Error'");

        // Gone between the delete's checks and its save: the delete matches no row.
        race.Run = db => db.Database.ExecuteSqlAsync($"DELETE FROM Signals WHERE Id = {signal.Id}", Ct);
        var response = await editor.DeleteAsync($"/api/signals/{signal.Id}", Ct);

        Assert.Null(race.Run);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await editor.DeleteAsync("/api/signals/999", Ct)).StatusCode);
    }

    [Fact]
    public async Task A_rule_that_takes_up_a_signal_while_it_is_deleted_keeps_it_409()
    {
        var race = new BeforeSignalDelete();
        await using var server = RacingServer(race);
        var editor = server.CreateAuthenticatedClient(Role.Editor);
        var signal = await CreateAsync(editor, "Errors", "@Level = 'Error'");
        var created = await editor.PostAsJsonAsync(
            "/api/alerts", new { title = "Late", query = "", @operator = ">", threshold = 3, window = "1m", interval = "1m", suppressFor = "0s" }, Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var ruleId = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();

        // The rule takes it up after the delete checked that no rule uses it: the foreign key refuses the delete.
        race.Run = db => db.Database.ExecuteSqlAsync($"INSERT INTO AlertRuleSignals (RuleId, SignalId) VALUES ({ruleId}, {signal.Id})", Ct);
        var refused = await editor.DeleteAsync($"/api/signals/{signal.Id}", Ct);

        Assert.Null(race.Run);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal(
            "Alert rules still use this signal: Late. Remove it from them first.",
            (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.OK, (await editor.GetAsync($"/api/signals/{signal.Id}", Ct)).StatusCode);

        await using var scope = server.Services.CreateAsyncScope();
        var metadata = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        await metadata.Database.OpenConnectionAsync(Ct);
        await using var pragma = metadata.Database.GetDbConnection().CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys";
        Assert.Equal(1L, await pragma.ExecuteScalarAsync(Ct));
    }

    [Fact]
    public async Task Changing_only_the_case_of_a_signals_group_renames_the_group()
    {
        var editor = _server.CreateAuthenticatedClient(Role.Editor);
        var api = await CreateAsync(editor, "Api", "@Service = 'api'", "service");
        var web = await CreateAsync(editor, "Web", "@Service = 'web'", "SERVICE");
        var db = await CreateAsync(editor, "Db", "@Service = 'db'", "service");
        var errors = await CreateAsync(editor, "Errors", "@Level = 'Error'", "Level");
        Assert.Equal("service", web.Group);

        var renamed = await editor.PutAsJsonAsync($"/api/signals/{web.Id}", new { title = "Web", filter = "@Service = 'web'", group = "Service" }, Ct);
        Assert.Equal("Service", (await renamed.Content.ReadFromJsonAsync<SignalDto>(Ct))!.Group);

        async Task<Dictionary<int, string?>> Groups() =>
            (await editor.GetFromJsonAsync<SignalDto[]>("/api/signals", Ct))!.ToDictionary(s => s.Id, s => s.Group);
        var groups = await Groups();
        Assert.Equal(["Service", "Service", "Service", "Level"], new[] { api.Id, web.Id, db.Id, errors.Id }.Select(id => groups[id]));

        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var entries = await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().AuditEntries.AsNoTracking().ToListAsync(Ct);
            Assert.Contains(entries, e => e is
            {
                Action: AuditActions.SignalUpdate,
                TargetName: "Web",
                Details: "Changed group. Renamed group service → Service (3 signals)",
            });
        }

        // Joining the group, or moving into it, in another case takes its spelling: that's no rename.
        Assert.Equal("Service", (await CreateAsync(editor, "Cache", "@Service = 'cache'", "SERVICE")).Group);
        var moved = await editor.PutAsJsonAsync($"/api/signals/{errors.Id}", new { title = "Errors", filter = "@Level = 'Error'", group = "service" }, Ct);
        Assert.Equal("Service", (await moved.Content.ReadFromJsonAsync<SignalDto>(Ct))!.Group);
        Assert.All((await Groups()).Values, g => Assert.Equal("Service", g));
    }

    /// <summary>A server whose metadata saves run <paramref name="race"/> first.</summary>
    private static TellTailFactory RacingServer(BeforeSignalDelete race) =>
        TellTailFactory.With(
            new Dictionary<string, string>(),
            services => services.ConfigureDbContext<SqliteMetadataDbContext>(options => options.AddInterceptors(race)));

    /// <summary>
    /// Runs <see cref="Run"/> once, on the deleting request's own connection and transaction, just before a save that
    /// deletes a signal: another request's change landing between the delete's checks and its save.
    /// </summary>
    private sealed class BeforeSignalDelete : SaveChangesInterceptor
    {
        public Func<DbContext, Task>? Run { get; set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Run is { } run && eventData.Context is { } context
                && context.ChangeTracker.Entries<Signal>().Any(e => e.State == EntityState.Deleted))
            {
                Run = null;
                await run(context);
            }

            return result;
        }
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

    /// <summary>
    /// <c>/api/query</c> measures the signals with the whole query, its select included (#206): signals that fit with a
    /// plain count are refused with a select that adds hundreds of terms, saying how many they come to together.
    /// </summary>
    [Fact]
    public async Task A_query_counts_its_select_with_the_signals()
    {
        var editor = _server.CreateAuthenticatedClient();
        var dense = SignalFilterTests.UpToTheLimit(_ => "a[*][?].b[*][?]=1", Signal.MaxFilterLength);
        var ids = new[] { (await CreateAsync(editor, "Dense 1", dense)).Id, (await CreateAsync(editor, "Dense 2", dense)).Id };

        var plain = await editor.PostAsJsonAsync("/api/query", new { query = "select count(*)", signals = ids }, Ct);
        Assert.Equal(HttpStatusCode.OK, plain.StatusCode);

        var heavy = "select count(*), " + string.Join(", ", Enumerable.Range(1, 15).Select(i => $"sum({string.Join(" + ", Enumerable.Repeat($"b{i}", 30))})"));
        var refused = await editor.PostAsJsonAsync("/api/query", new { query = heavy, signals = ids }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        var size = (2 * TqlParser.Parse(dense).Size()) + 1 + TqlParser.ParseAggregate(heavy).Size();
        Assert.Equal(
            $"The selected signals and the query are too large to run together: {size.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} terms, at most 10,000. "
            + "Select fewer signals, or shorten their filters or the query.",
            (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("detail").GetString());
    }

    /// <summary>
    /// A query whose variables and ad-hoc filters bind long values (32 uses of 1,000 backslashes in a LIKE pattern and 20
    /// filters of 1,000 more: about 620,000 characters as sent, past the signals' own 512 KB) runs with a small signal as
    /// it runs alone: the query's own values don't count toward the signals' cap, only toward the whole's (#206).
    /// </summary>
    [Fact]
    public async Task A_query_with_long_variables_runs_with_a_small_signal()
    {
        var editor = _server.CreateAuthenticatedClient();
        var errors = await CreateAsync(editor, "Errors", "@Level = 'Error'");
        var query = "select count(*) where " + string.Join(" or ", Enumerable.Range(0, 32).Select(i => $"k{i} like {{{{v}}}}"));
        var variables = new Dictionary<string, string[]> { ["v"] = [new string('\\', 1000)] };
        var filters = Enumerable.Range(0, Server.QueryEndpoints.MaxFilters)
            .Select(i => new { property = $"f{i}", @operator = "like", value = new string('\\', 1000) }).ToArray();

        foreach (var signals in new[] { Array.Empty<int>(), [errors.Id] })
        {
            var response = await editor.PostAsJsonAsync("/api/query", new { query, variables, filters, signals }, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("[[0]]", (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("rows").GetRawText());
        }
    }
}
