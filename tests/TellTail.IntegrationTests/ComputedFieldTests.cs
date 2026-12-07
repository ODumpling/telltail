using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Alerts;
using TellTail.Core.Events;
using TellTail.Data;
using TellTail.Data.Computed;
using TellTail.Data.Dashboards;
using TellTail.Data.Signals;
using TellTail.Data.Users;
using TellTail.Query;
using TellTail.Server;
using static TellTail.Server.ComputedFieldEndpoints;

namespace TellTail.IntegrationTests;

/// <summary>
/// Computed fields: Editors manage them, every query path (search, aggregates, signals, live tail, alerts) reads them,
/// event details show their values, and one in use can't be deleted, renamed or redefined so that what uses it breaks.
/// (Query results on each store: <c>StorageConformanceTests.ComputedFields</c>.)
/// </summary>
public sealed class ComputedFieldTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TellTailFactory _server = TellTailFactory.With(new Dictionary<string, string> { ["Alerts:Enabled"] = "false" });

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
    }

    internal static async Task<ComputedFieldDto> CreateAsync(HttpClient client, object field)
    {
        var response = await client.PostAsJsonAsync("/api/computed-fields", field, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<ComputedFieldDto>(Ct))!;
    }

    private static object User => new { name = "user", kind = "regex", source = "@Message", pattern = @"user=(\w+)", description = "Who did it" };

    [Fact]
    public async Task Editors_create_list_update_and_delete_fields_that_every_user_sees()
    {
        var editor = _server.CreateAuthenticatedClient(Role.Editor);
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);

        var user = await CreateAsync(editor, User);
        Assert.Equal(("user", "regex", "@Message", @"user=(\w+)", "Who did it"), (user.Name, user.Kind, user.Source, user.Pattern, user.Description));
        Assert.Equal(@"extract(@Message, 'user=(\w+)')", user.Definition);
        Assert.Equal(("text", (string?)null), (user.Type, user.Error));

        var kb = await CreateAsync(editor, new { name = " $kb ", kind = "Expression", expression = " Bytes / 1024 " });
        Assert.Equal(("kb", "Bytes / 1024", "number", (string?)null, (string?)null), (kb.Name, kb.Definition, kb.Type, kb.Source, kb.Description));
        var route = await CreateAsync(editor, new { name = "Route", kind = "expression", expression = "Http.Route" });
        Assert.Equal("property", route.Type);

        Assert.Equal(["kb", "Route", "user"], (await viewer.GetFromJsonAsync<List<ComputedFieldDto>>("/api/computed-fields", Ct))!.Select(f => f.Name));
        Assert.Equal("user", (await viewer.GetFromJsonAsync<ComputedFieldDto>($"/api/computed-fields/{user.Id}", Ct))!.Name);

        var updated = await editor.PutAsJsonAsync($"/api/computed-fields/{kb.Id}", new { name = "kib", kind = "expression", expression = "Bytes / 1000" }, Ct);
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.Equal(("kib", "Bytes / 1000"), ((await updated.Content.ReadFromJsonAsync<ComputedFieldDto>(Ct))!.Name, (await viewer.GetFromJsonAsync<ComputedFieldDto>($"/api/computed-fields/{kb.Id}", Ct))!.Definition));

        // Viewers read only; writes with the cookie need the CSRF header.
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/computed-fields", User, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.DeleteAsync($"/api/computed-fields/{user.Id}", Ct)).StatusCode);
        editor.DefaultRequestHeaders.Remove(UserAuthentication.CsrfHeader);
        Assert.Equal(HttpStatusCode.BadRequest, (await editor.DeleteAsync($"/api/computed-fields/{user.Id}", Ct)).StatusCode);
        editor.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
        Assert.Equal(HttpStatusCode.Unauthorized, (await _server.CreateClient().GetAsync("/api/computed-fields", Ct)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await editor.DeleteAsync($"/api/computed-fields/{kb.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync($"/api/computed-fields/{kb.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await editor.DeleteAsync($"/api/computed-fields/{kb.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await editor.PutAsJsonAsync($"/api/computed-fields/{kb.Id}", User, Ct)).StatusCode);
    }

    [Fact]
    public async Task Invalid_fields_are_rejected_input_by_input()
    {
        var editor = _server.CreateAuthenticatedClient(Role.Editor);
        await CreateAsync(editor, User);

        foreach (var (field, input, message, span) in new (object Field, string Input, string Message, (int, int)? Span)[]
        {
            (new { name = "1st", kind = "expression", expression = "a" }, "name", "letters, digits and _", null),
            (new { name = "a-b", kind = "expression", expression = "a" }, "name", "letters, digits and _", null),
            (new { name = new string('a', 65), kind = "expression", expression = "a" }, "name", "1–64", null),
            (new { name = "USER", kind = "expression", expression = "a" }, "name", "already a computed field called $USER", null),
            (new { name = "x", kind = "lookup" }, "kind", "regex or expression", null),
            (new { name = "x", kind = "regex", source = "@Message", pattern = "" }, "pattern", "Enter a pattern", null),
            (new { name = "x", kind = "regex", source = "@Message", pattern = "a(b" }, "pattern", "", (1, 1)),
            (new { name = "x", kind = "regex", source = "@Message", pattern = "([a-z]*)+=" }, "pattern", "can't be repeated with *, + or {n,m} in extract()", (0, 8)),
            (new { name = "x", kind = "expression", expression = "extract(@Message, 'k(x?)*')" }, "expression", "can't be repeated with *, + or {n,m} in extract()", (20, 4)),
            (new { name = "x", kind = "regex", source = "", pattern = "a" }, "source", "Enter the text property", null),
            (new { name = "x", kind = "regex", source = "Bytes + 1", pattern = "a" }, "source", "", null),
            (new { name = "x", kind = "expression", expression = "" }, "expression", "Enter an expression", null),
            (new { name = "x", kind = "expression", expression = "@Level = 'Error'" }, "expression", "not a condition", null),
            (new { name = "x", kind = "expression", expression = "'fixed'" }, "expression", "computed from each event", null),
            (new { name = "x", kind = "expression", expression = "$user" }, "expression", "can't use another one", (0, 5)),
            (new { name = "x", kind = "expression", expression = "Bytes +" }, "expression", "", (7, 0)),
            (new { name = "x", kind = "expression", expression = "a", description = new string('d', 501) }, "description", "500", null),
        })
        {
            var response = await editor.PostAsJsonAsync("/api/computed-fields", field, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.Contains(message, body.GetProperty("errors").GetProperty(input)[0].GetString(), StringComparison.Ordinal);
            if (span is var (position, _))
            {
                Assert.Equal(position, body.GetProperty("spans").GetProperty(input).GetProperty("position").GetInt32());
            }
        }

        Assert.Single((await editor.GetFromJsonAsync<List<ComputedFieldDto>>("/api/computed-fields", Ct))!);
    }

    [Fact]
    public async Task There_are_at_most_a_hundred()
    {
        var editor = _server.CreateAuthenticatedClient(Role.Editor);
        for (var i = 0; i < Query.ComputedFields.MaxCount; i++)
        {
            await CreateAsync(editor, new { name = $"f{i}", kind = "expression", expression = $"Bytes + {i}" });
        }

        var refused = await editor.PostAsJsonAsync("/api/computed-fields", new { name = "one_more", kind = "expression", expression = "a" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("already 100 computed fields", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    // Changes to fields, and saves that use them, hold one lock from their checks to their commit. Here the test holds
    // it and makes a change meanwhile: what waits for it (run in its own scope, as a request would) checks what the test
    // committed, not what was there before.
    [Fact]
    public async Task A_create_waiting_for_another_sees_the_hundred_it_made()
    {
        var editor = _server.CreateAuthenticatedClient(Role.Editor);
        for (var i = 0; i < Query.ComputedFields.MaxCount - 1; i++)
        {
            await CreateAsync(editor, new { name = $"f{i}", kind = "expression", expression = $"Bytes + {i}" });
        }

        var create = await WhileLockedAsync(
            services => services.GetRequiredService<ComputedFieldService>().CreateAsync(new ComputedFieldInput("late", "expression", Expression: "a"), Ct),
            db => db.ComputedFields.Add(Field("last")));

        Assert.StartsWith("There are already 100 computed fields", create.Conflict, StringComparison.Ordinal);
        Assert.Equal(Query.ComputedFields.MaxCount, (await editor.GetFromJsonAsync<List<ComputedFieldDto>>("/api/computed-fields", Ct))!.Count);
    }

    [Fact]
    public async Task A_delete_rename_or_redefinition_waiting_for_a_save_sees_what_it_saved()
    {
        var editor = _server.CreateAuthenticatedClient(Role.Editor);
        var user = await CreateAsync(editor, User);
        var kb = await CreateAsync(editor, new { name = "kb", kind = "expression", expression = "Bytes / 1024" });
        static Signal Saved(string filter) => new() { Title = filter, Filter = filter, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };

        var delete = await WhileLockedAsync(
            services => services.GetRequiredService<ComputedFieldService>().DeleteAsync(user.Id, Ct),
            db => db.Signals.Add(Saved("$user = 'alice'")));
        Assert.StartsWith("$user is in use, so it can't be deleted", delete.Conflict, StringComparison.Ordinal);

        var rename = await WhileLockedAsync(
            services => services.GetRequiredService<ComputedFieldService>().UpdateAsync(kb.Id, new ComputedFieldInput("kib", "expression", Expression: "Bytes / 1024"), Ct),
            db => db.Signals.Add(Saved("$kb > 1")));
        Assert.StartsWith("$kb is in use, so it can't be renamed", rename.Conflict, StringComparison.Ordinal);

        var redefine = await WhileLockedAsync(
            services => services.GetRequiredService<ComputedFieldService>().UpdateAsync(kb.Id, new ComputedFieldInput("kb", "expression", Expression: "lower(@Message)"), Ct),
            db => db.Signals.Add(Saved("$kb * 2 > 1")));
        Assert.StartsWith("With this definition, what uses $kb would no longer work", redefine.Conflict, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Saves_that_use_a_field_wait_for_its_delete()
    {
        var editor = _server.CreateAuthenticatedClient(Role.Editor);
        var user = await CreateAsync(editor, User);
        Action<MetadataDbContext> deleteUser = db => db.ComputedFields.Remove(db.ComputedFields.Single(f => f.Name == "user"));

        var signal = await WhileLockedAsync(services => services.GetRequiredService<SignalService>().CreateAsync(new SignalInput("Alice", "$user = 'alice'"), Ct), deleteUser);
        Assert.Contains("Unknown computed field $user", Assert.Single(signal.Errors!["filter"]), StringComparison.Ordinal);

        await CreateAsync(editor, User);
        var rule = await WhileLockedAsync(
            services => services.GetRequiredService<AlertRuleService>().CreateAsync(new AlertRuleInput("Per user", "select count(*) group by $user", ">", 5, "5m", "1m", "5m", false, []), Ct),
            deleteUser);
        Assert.Contains("Unknown computed field $user", Assert.Single(rule.Errors!.Errors["query"]), StringComparison.Ordinal);

        await CreateAsync(editor, User);
        var dashboard = await WhileLockedAsync(
            services => services.GetRequiredService<DashboardService>().CreateAsync(
                new DashboardInput("Users", "1h", null, [new PanelInput("By user", "select count(*) group by $user", "table", 12, 2)]), Ct),
            deleteUser);
        Assert.Contains("Unknown computed field $user", Assert.Single(dashboard.Errors!.Values.SelectMany(e => e)), StringComparison.Ordinal);
    }

    // Runs action in a scope of its own while the test holds the computed field lock: it must wait until change (made
    // under the lock) commits.
    private async Task<T> WhileLockedAsync<T>(Func<IServiceProvider, Task<T>> action, Action<MetadataDbContext> change)
    {
        await using var scope = _server.Services.CreateAsyncScope();
        await using var other = _server.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        Task<T> waiting;
        await using (var locked = await db.LockComputedFieldsAsync(Ct))
        {
            waiting = Task.Run(() => action(other.ServiceProvider), Ct);
            await Task.WhenAny(waiting, Task.Delay(TimeSpan.FromMilliseconds(500), Ct));
            Assert.False(waiting.IsCompleted, "It didn't wait for the lock.");
            change(db);
            await db.SaveChangesAsync(Ct);
            await locked.CommitAsync(Ct);
        }

        return await waiting;
    }

    [Fact]
    public async Task Taking_the_lock_again_in_the_transaction_holding_it_does_nothing()
    {
        await using var scope = _server.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        Assert.False(db.HoldsComputedFieldLock());

        await using (var locked = await db.LockComputedFieldsAsync(Ct))
        {
            var transaction = db.Database.CurrentTransaction;
            Assert.True(db.HoldsComputedFieldLock());
            await using (var again = await db.LockComputedFieldsAsync(Ct))
            {
                Assert.Same(transaction, db.Database.CurrentTransaction);
                await again.CommitAsync(Ct);
            }

            // Neither committing nor releasing the inner one ended the transaction.
            Assert.Same(transaction, db.Database.CurrentTransaction);
            Assert.True(db.HoldsComputedFieldLock());
            await locked.CommitAsync(Ct);
        }

        Assert.Null(db.Database.CurrentTransaction);
        Assert.False(db.HoldsComputedFieldLock());
    }

    [Fact]
    public async Task A_template_import_holds_the_lock_from_before_its_first_write()
    {
        // Every save in an import (signals without $name too) holds the lock: taken only at the first save using
        // $name, with rows saved before locked, it could deadlock with a save holding it (on Postgres).
        var saves = new LockedOnSave();
        await using var server = TellTailFactory.With(
            new Dictionary<string, string> { ["Alerts:Enabled"] = "false" },
            services => services.ConfigureDbContext<SqliteMetadataDbContext>(o => o.AddInterceptors(saves)));
        var editor = server.CreateAuthenticatedClient(Role.Editor);
        await CreateAsync(editor, User);
        await SignalTests.CreateAsync(editor, "Plain", "a = 1");
        saves.Held.Clear();

        var response = await editor.PostAsync(
            "/api/templates/import",
            new StringContent(
                """
                {"kind":"Bundle","version":1,
                 "signals":[{"title":"Plain","filter":"a = 2"},{"title":"Alice","filter":"$user = 'alice'"}],
                 "dashboards":[{"title":"Users","panels":[{"title":"By user","query":"select count(*) group by $user","visualization":"table","width":12,"height":2}]}]}
                """,
                Encoding.UTF8,
                "application/json"),
            Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotEmpty(saves.Held);
        Assert.All(saves.Held, Assert.True);
    }

    // Whether each save (in the metadata store) happened while its transaction held the computed field lock.
    private sealed class LockedOnSave : SaveChangesInterceptor
    {
        public ConcurrentQueue<bool> Held { get; } = new();

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context is MetadataDbContext db && db.ChangeTracker.Entries().Any(e => e.Entity is Signal or Dashboard))
            {
                Held.Enqueue(db.HoldsComputedFieldLock());
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    [Fact]
    public void Live_tail_refuses_an_extract_pattern_in_a_filter_built_without_the_parser()
    {
        var parsed = (ValueComparison)TqlParser.Parse("extract(@Message, 'user=(\\w+)') = 'bob'");
        var call = (FunctionCall)parsed.Left;
        var tampered = parsed with { Left = call with { Arguments = [call.Arguments[0], new StringLiteral("(a?)+", call.Arguments[1].Span)] } };

        Assert.NotNull(EventPredicate.Compile(parsed));
        var error = Assert.Throws<TqlException>(() => EventPredicate.Compile(tampered));
        Assert.Contains("A capturing group that can match empty text can't be repeated", error.Message, StringComparison.Ordinal);
    }

    private static ComputedField Field(string name) => new()
    {
        Name = name,
        NormalizedName = ComputedField.Normalize(name),
        Kind = ComputedFieldKind.Expression,
        Expression = "Bytes",
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    [Fact]
    public async Task A_field_in_use_cannot_be_deleted_renamed_or_redefined_to_break_what_uses_it()
    {
        var editor = _server.CreateAuthenticatedClient(Role.Editor);
        var user = await CreateAsync(editor, User);
        var signal = await SignalTests.CreateAsync(editor, "Alice", "$USER = 'alice'");
        var rule = await editor.PostAsJsonAsync(
            "/api/alerts", new { title = "Per user", query = "select count(*) group by $user", @operator = ">", threshold = 5, window = "5m", interval = "1m", suppressFor = "5m", channelIds = Array.Empty<int>() }, Ct);
        Assert.Equal(HttpStatusCode.Created, rule.StatusCode);
        var dashboard = await editor.PostAsJsonAsync(
            "/api/dashboards", new { title = "Users", panels = new[] { new { title = "By user", query = "select count(*) group by $user", visualization = "table", width = 12, height = 2 } } }, Ct);
        Assert.Equal(HttpStatusCode.Created, dashboard.StatusCode);

        async Task<string> Refused(Task<HttpResponseMessage> request)
        {
            var response = await request;
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("title").GetString()!;
        }

        var delete = await Refused(editor.DeleteAsync($"/api/computed-fields/{user.Id}", Ct));
        Assert.Equal("$user is in use, so it can't be deleted: signal “Alice”; alert rule “Per user”; dashboard “Users” panel “By user”. Change them first.", delete);
        Assert.StartsWith("$user is in use, so it can't be renamed: signal “Alice”", await Refused(editor.PutAsJsonAsync($"/api/computed-fields/{user.Id}", new { name = "who", kind = "regex", source = "@Message", pattern = "u=(.*)" }, Ct)), StringComparison.Ordinal);

        // A number where the signal compares with text.
        var redefined = await Refused(editor.PutAsJsonAsync($"/api/computed-fields/{user.Id}", new { name = "user", kind = "expression", expression = "Bytes / 1" }, Ct));
        Assert.StartsWith("With this definition, what uses $user would no longer work: signal “Alice” (", redefined, StringComparison.Ordinal);
        Assert.DoesNotContain("alert rule", redefined, StringComparison.Ordinal);

        // Another pattern, or only the name's case: fine.
        var changed = await editor.PutAsJsonAsync($"/api/computed-fields/{user.Id}", new { name = "User", kind = "regex", source = "@Message", pattern = "user: (\\S+)" }, Ct);
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await editor.DeleteAsync($"/api/signals/{signal.Id}", Ct)).StatusCode);
        var ruleId = (await rule.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.NoContent, (await editor.DeleteAsync($"/api/alerts/{ruleId}", Ct)).StatusCode);
        var dashboardId = (await dashboard.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.NoContent, (await editor.DeleteAsync($"/api/dashboards/{dashboardId}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await editor.DeleteAsync($"/api/computed-fields/{user.Id}", Ct)).StatusCode);
    }

    [Fact]
    public async Task Queries_naming_a_field_that_does_not_exist_or_where_fields_do_not_apply_say_so()
    {
        var admin = _server.CreateAuthenticatedClient();

        async Task<string> Error(HttpResponseMessage response, string key)
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty(key)[0].GetString()!;
        }

        Assert.Equal(
            "Unknown computed field $user; there are none yet (Settings › Computed fields).",
            await Error(await admin.GetAsync("/api/events?filter=" + Uri.EscapeDataString("$user = 'a'"), Ct), "filter"));
        await CreateAsync(admin, User);
        Assert.Equal(
            "Unknown computed field $usr; use one of $user.",
            await Error(await admin.PostAsJsonAsync("/api/query", new { query = "select count(*) group by $usr" }, Ct), "query"));
        Assert.Contains(
            "span filters can't use them",
            await Error(await admin.GetAsync("/api/traces?filter=" + Uri.EscapeDataString("$user = 'a'"), Ct), "filter"),
            StringComparison.Ordinal);
        var retention = await admin.PutAsJsonAsync("/api/retention", new { eventRules = new[] { new { filter = "$user = 'a'", days = 1 } } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, retention.StatusCode);
        Assert.Contains("can't be used here", await retention.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Event_details_show_each_fields_value_for_the_event()
    {
        var admin = _server.CreateAuthenticatedClient();
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        Assert.Equal(HttpStatusCode.OK, (await Ingest("""[{"message":"login user=alice","Bytes":2048,"Http":{"Route":"/login"}},{"message":"nobody"}]""")).StatusCode);
        var events = (await admin.GetFromJsonAsync<EventPageDto>("/api/events", Ct))!.Events;
        var alice = events.Single(e => e.Message == "login user=alice").Id;
        var nobody = events.Single(e => e.Message == "nobody").Id;

        Assert.Equal("[]", await viewer.GetStringAsync($"/api/events/{alice}/computed", Ct));

        await CreateAsync(admin, User);
        await CreateAsync(admin, new { name = "kb", kind = "expression", expression = "Bytes / 1024" });
        await CreateAsync(admin, new { name = "route", kind = "expression", expression = "Http.Route" });
        await CreateAsync(admin, new { name = "shout", kind = "expression", expression = "upper(extract(@Message, 'user=(\\w+)'))" });

        Assert.Equal(
            """[{"name":"kb","value":2,"error":null},{"name":"route","value":"/login","error":null},{"name":"shout","value":"ALICE","error":null},{"name":"user","value":"alice","error":null}]""",
            await viewer.GetStringAsync($"/api/events/{alice}/computed", Ct));
        Assert.Equal(
            """[{"name":"kb","value":null,"error":null},{"name":"route","value":null,"error":null},{"name":"shout","value":null,"error":null},{"name":"user","value":null,"error":null}]""",
            await viewer.GetStringAsync($"/api/events/{nobody}/computed", Ct));
        Assert.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync($"/api/events/{Guid.NewGuid()}/computed", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync("/api/events/nope/computed", Ct)).StatusCode);
    }

    [Fact]
    public async Task Alert_rules_evaluate_and_group_by_computed_fields()
    {
        var admin = _server.CreateAuthenticatedClient();
        await CreateAsync(admin, User);
        Assert.Equal(HttpStatusCode.OK, (await Ingest("""[{"message":"user=alice a"},{"message":"user=alice b"},{"message":"user=bob c"},{"message":"none"}]""")).StatusCode);

        async Task<AlertEndpoints.AlertRuleDto> Evaluate(string query)
        {
            var created = await admin.PostAsJsonAsync(
                "/api/alerts", new { title = query, query, @operator = ">", threshold = 1, window = "1h", interval = "1m", suppressFor = "5m", channelIds = Array.Empty<int>() }, Ct);
            Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
            var id = (await created.Content.ReadFromJsonAsync<AlertEndpoints.AlertRuleDto>(Ct))!.Id;
            Assert.True(await _server.Services.GetRequiredService<AlertRunner>().EvaluateAsync(id, DateTimeOffset.UtcNow.AddSeconds(5), Ct));
            return (await admin.GetFromJsonAsync<AlertEndpoints.AlertRuleDto>($"/api/alerts/{id}", Ct))!;
        }

        var alice = await Evaluate("$user = 'alice'");
        Assert.Equal(("firing", 2.0, (string?)null), (alice.State.Status, alice.State.LastValue, alice.State.LastError));

        var grouped = await Evaluate("select count(*) group by $user");
        Assert.Null(grouped.State.LastError);
        Assert.Equal((3, 1), (grouped.State.Groups!.Count, grouped.State.Groups.Firing));
    }

    [Fact]
    public async Task Live_tail_filters_on_computed_fields()
    {
        var admin = _server.CreateAuthenticatedClient();
        await CreateAsync(admin, User);
        await using var hub = LiveTailTests.Hub(_server, await _server.SignInCookieAsync(Role.Viewer));
        await hub.StartAsync(Ct);
        var batches = await LiveTailTests.TailAsync(hub, Ct, "$user in ['alice', 'carol']");

        Assert.Equal(HttpStatusCode.OK, (await Ingest("""[{"message":"user=alice in"},{"message":"user=bob out"},{"message":"nobody"},{"message":"user=carol in"}]""")).StatusCode);
        var batch = await batches.ReadAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(["user=alice in", "user=carol in"], batch.Events.Select(e => e.Message));

        // An unknown one fails the subscription with the parser's message.
        await using var other = LiveTailTests.Hub(_server, await _server.SignInCookieAsync(Role.Viewer, "viewer2"));
        await other.StartAsync(Ct);
        var failing = await other.StreamAsChannelAsync<LiveTailBatch>("Tail", "$nope = 1", null, Ct);
        var closed = await Assert.ThrowsAsync<ChannelClosedException>(() => failing.ReadAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.Contains("Unknown computed field $nope", Assert.IsType<HubException>(closed.InnerException).Message, StringComparison.Ordinal);
    }

    private Task<HttpResponseMessage> Ingest(string json) =>
        _server.CreateClient().PostAsync("/api/ingest/json", new StringContent(json, Encoding.UTF8, "application/json"), Ct);
}
