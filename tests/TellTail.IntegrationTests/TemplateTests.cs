using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Core.Templates;
using TellTail.Data;
using TellTail.Data.Alerts;
using TellTail.Data.Audit;
using TellTail.Data.Dashboards;
using TellTail.Data.Rollups;
using TellTail.Data.Users;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// Config as code: export as templates (no secrets, references by name, stable), import by name (create, update,
/// unchanged, skip), dry runs, all-or-nothing validation, permissions, audit entries, startup apply, and the published
/// schema matching the template types.
/// </summary>
public sealed partial class TemplateTests : IAsyncDisposable
{
    private const string WebhookSecret = "webhook-signing-secret-value";
    private const string PagerToken = "pager-routing-key-value";
    private const string SlackUrl = "https://hooks.slack.example/services/T000/B000/slack-url-secret";
    private const string KeyedWebhookUrl = "http://127.0.0.1:9/keyed?token=webhook-url-secret";
    private const string Jwt = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.c2lnbmF0dXJlMTIzNDU2";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly List<TellTailFactory> _servers = [];
    private readonly List<string> _folders = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        foreach (var server in _servers)
        {
            await server.DisposeAsync();
        }

        SqliteConnection.ClearAllPools();
        foreach (var folder in _folders)
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task Export_holds_every_kind_by_name_in_a_stable_order_without_secrets()
    {
        var client = Server().CreateAuthenticatedClient();
        await SeedAsync(client);

        var text = await client.GetStringAsync("/api/templates/export", Ct);
        Assert.StartsWith("{\n  \"kind\": \"Bundle\",\n  \"version\": 1,\n  \"signals\": [", text, StringComparison.Ordinal);
        foreach (var secret in new[] { WebhookSecret, PagerToken, "slack-url-secret", "webhook-url-secret", "127.0.0.1:9/hook" })
        {
            Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        }

        Assert.Equal(text, await client.GetStringAsync("/api/templates/export", Ct));
        var bundle = JsonNode.Parse(text)!;
        Assert.DoesNotContain("\"id\"", text, StringComparison.Ordinal);
        Assert.Equal(["Errors", "Slow requests"], Names(bundle["signals"], "title"));
        Assert.Equal("Level", bundle["signals"]![0]!["group"]!.GetValue<string>());
        Assert.Equal(["Keyed hook", "Mail", "Ops hook", "Pager", "Slack"], Names(bundle["channels"], "name"));

        var channels = bundle["channels"]!.AsArray().ToDictionary(c => c!["name"]!.GetValue<string>(), c => c!.AsObject());
        // A webhook's URL is a secret, plain or not.
        Assert.False(channels["Ops hook"].ContainsKey("url"));
        Assert.Equal(["url", "secret"], Names(channels["Ops hook"]["secrets"]));
        Assert.False(channels["Keyed hook"].ContainsKey("url"));
        Assert.Equal(["url"], Names(channels["Keyed hook"]["secrets"]));
        Assert.False(channels["Slack"].ContainsKey("url"));
        Assert.Equal(["token"], Names(channels["Pager"]["secrets"]));
        Assert.Equal("warning", channels["Pager"]["severity"]!.GetValue<string>());
        Assert.False(channels["Mail"].ContainsKey("secrets"));

        var rule = bundle["alerts"]!.AsArray().Single()!;
        Assert.Equal("Error spike", rule["title"]!.GetValue<string>());
        Assert.Equal(">=", rule["operator"]!.GetValue<string>());
        Assert.Equal("5m", rule["window"]!.GetValue<string>());
        Assert.Equal(["Errors"], Names(rule["signals"]));
        Assert.Equal(["Ops hook", "Pager"], Names(rule["channels"]));

        var dashboard = bundle["dashboards"]!.AsArray().Single()!;
        Assert.Equal(["Errors", "Slowest"], Names(dashboard["panels"], "title"));
        // Variables before the panels, with only what is set.
        Assert.Equal(["title", "timeRange", "refreshInterval", "variables", "panels"], dashboard.AsObject().Select(p => p.Key));
        Assert.Equal(
            """[{"name":"service","kind":"list","options":["api","web"],"multi":true,"includeAll":true},{"name":"text","kind":"text","label":"Search","default":["timeout"]}]""",
            dashboard["variables"]!.ToJsonString());
        // Options only where set, and only what is set.
        Assert.False(dashboard["panels"]![0]!.AsObject().ContainsKey("options"));
        Assert.Equal(
            """{"max":5000,"unit":"ms","thresholds":[{"value":1000,"color":"yellow"},{"value":3000,"color":"#e04040"}]}""",
            dashboard["panels"]![1]!["options"]!.ToJsonString());

        // One kind at a time; anything else is refused.
        var signalsOnly = JsonNode.Parse(await client.GetStringAsync("/api/templates/export?kinds=signals", Ct))!.AsObject();
        Assert.Equal(["kind", "version", "signals"], signalsOnly.Select(p => p.Key));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/templates/export?kinds=users", Ct)).StatusCode);
    }

    [Fact]
    public async Task Exported_config_imports_into_a_fresh_server_as_the_same_config_and_again_as_unchanged()
    {
        var source = Server().CreateAuthenticatedClient();
        await SeedAsync(source);
        var exported = await source.GetStringAsync("/api/templates/export", Ct);

        var target = Server().CreateAuthenticatedClient();
        var result = await ImportAsync(target, exported);
        Assert.True(result.Applied);
        Assert.Equal(new TemplateSummary(Create: 9, Update: 0, Unchanged: 0, Skip: 0, Invalid: 0), result.Summary);
        Assert.All(result.Items, i => Assert.Equal("create", i.Action));
        var created = result.Items.Single(i => i.Kind == "signal" && i.Name == "Errors");
        Assert.Contains(created.Changes, c => c is { Field: "filter", Before: null, After: "@Level = 'Error'" });

        // The channels without their secrets say so, and the rest is the same config.
        Assert.Contains("Needs its token", Assert.Single(Item(result, "channel", "Pager").Warnings), StringComparison.Ordinal);
        Assert.Contains("Needs its URL", Assert.Single(Item(result, "channel", "Slack").Warnings), StringComparison.Ordinal);
        Assert.Contains("Needs its URL", Assert.Single(Item(result, "channel", "Keyed hook").Warnings), StringComparison.Ordinal);
        Assert.Collection(
            Item(result, "channel", "Ops hook").Warnings,
            w => Assert.Contains("Needs its URL", w, StringComparison.Ordinal),
            w => Assert.Contains("signing secret", w, StringComparison.Ordinal));
        Assert.Empty(Item(result, "channel", "Mail").Warnings);
        Assert.Equal(WithoutSecrets(exported), WithoutSecrets(await target.GetStringAsync("/api/templates/export", Ct)));

        var channels = await target.GetFromJsonAsync<List<AlertChannelEndpoints.ChannelDto>>("/api/alerts/channels", Ct);
        Assert.Equal("token", channels!.Single(c => c.Name == "Pager").NeedsSecret);
        Assert.Equal("url", channels!.Single(c => c.Name == "Slack").NeedsSecret);
        Assert.Equal("url", channels!.Single(c => c.Name == "Ops hook").NeedsSecret);
        Assert.Null(channels!.Single(c => c.Name == "Mail").NeedsSecret);

        // Idempotent: nothing to do the second time (and nothing recorded but the import).
        var again = await ImportAsync(target, exported);
        Assert.Equal(new TemplateSummary(0, 0, 9, 0, 0), again.Summary);
        Assert.All(again.Items, i => Assert.Empty(i.Changes));
    }

    [Fact]
    public async Task Import_updates_by_name_ignoring_case_and_keeps_the_secrets_of_existing_channels()
    {
        var server = Server();
        var client = server.CreateAuthenticatedClient();
        await SeedAsync(client);

        var bundle = JsonNode.Parse(await client.GetStringAsync("/api/templates/export", Ct))!;
        bundle["signals"]![0]!["title"] = "ERRORS";
        bundle["signals"]![0]!["filter"] = "@Level in ['Error', 'Fatal']";
        bundle["channels"]!.AsArray().Single(c => (string)c!["name"]! == "Pager")!["severity"] = "critical";
        bundle["dashboards"]![0]!["panels"]![1]!["width"] = 12;
        bundle["dashboards"]![0]!["panels"]![1]!["options"]!["thresholds"]![1]!["color"] = "red";
        var result = await ImportAsync(client, bundle.ToJsonString());

        Assert.Equal(new TemplateSummary(0, 3, 6, 0, 0), result.Summary);
        var signal = Item(result, "signal", "ERRORS");
        Assert.Equal("update", signal.Action);
        Assert.Equal(
            [new TemplateChange("title", "Errors", "ERRORS"), new TemplateChange("filter", "@Level = 'Error'", "@Level in ['Error', 'Fatal']")],
            signal.Changes.OrderByDescending(c => c.Field));
        Assert.Equal(
            [new TemplateChange("panels[1].width", "6", "12"), new TemplateChange("panels[1].options.thresholds[1].color", "#e04040", "red")],
            Item(result, "dashboard", "Ops").Changes);
        Assert.Equal([new TemplateChange("severity", "warning", "critical")], Item(result, "channel", "Pager").Changes);
        Assert.Equal("unchanged", Item(result, "channel", "Ops hook").Action);
        Assert.Equal("unchanged", Item(result, "alert", "Error spike").Action);

        // Secrets stay: the token, the signing secret, and the URLs that are secrets.
        await using var scope = server.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        var saved = await db.NotificationChannels.AsNoTracking().ToDictionaryAsync(c => c.Name, Ct);
        Assert.Equal(PagerToken, saved["Pager"].Token);
        Assert.Equal("critical", saved["Pager"].Severity);
        Assert.Equal(WebhookSecret, saved["Ops hook"].Secret);
        Assert.Equal(SlackUrl, saved["Slack"].Url);
        Assert.Equal(KeyedWebhookUrl, saved["Keyed hook"].Url);
        Assert.Equal("ERRORS", (await db.Signals.AsNoTracking().SingleAsync(s => s.Group == "Level", Ct)).Title);

        // A token isn't kept when the channel now sends somewhere else.
        bundle = JsonNode.Parse(await client.GetStringAsync("/api/templates/export", Ct))!;
        bundle["channels"]!.AsArray().Single(c => (string)c!["name"]! == "Pager")!["url"] = "https://pager.example/v2/enqueue";
        var moved = await ImportAsync(client, bundle.ToJsonString());
        Assert.Contains("Needs its token again", Assert.Single(Item(moved, "channel", "Pager").Warnings), StringComparison.Ordinal);
        Assert.Null((await db.NotificationChannels.AsNoTracking().SingleAsync(c => c.Name == "Pager", Ct)).Token);
    }

    [Fact]
    public async Task A_dry_run_shows_the_plan_and_saves_nothing()
    {
        var server = Server();
        var client = server.CreateAuthenticatedClient();
        await SeedAsync(client);
        var before = await client.GetStringAsync("/api/templates/export", Ct);
        var audited = await CountAuditAsync(server);

        var bundle = JsonNode.Parse(before)!;
        bundle["signals"]![1]!["filter"] = "Duration > 2000";
        bundle["signals"]!.AsArray().Add(new JsonObject { ["title"] = "Warnings", ["filter"] = "@Level = 'Warning'" });
        var response = await client.PostAsync("/api/templates/import?dryRun=true", Content(bundle.ToJsonString()), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var plan = (await response.Content.ReadFromJsonAsync<TemplateImportResult>(Json, Ct))!;

        Assert.True(plan.DryRun);
        Assert.True(plan.Valid);
        Assert.False(plan.Applied);
        Assert.Equal(new TemplateSummary(1, 1, 8, 0, 0), plan.Summary);
        Assert.Equal([new TemplateChange("filter", "Duration > 1000", "Duration > 2000")], Item(plan, "signal", "Slow requests").Changes);
        Assert.Equal("create", Item(plan, "signal", "Warnings").Action);
        Assert.Equal(before, await client.GetStringAsync("/api/templates/export", Ct));
        Assert.Equal(audited, await CountAuditAsync(server));
    }

    [Fact]
    public async Task An_import_with_any_invalid_object_saves_nothing_and_says_what_is_wrong_with_each()
    {
        var client = Server().CreateAuthenticatedClient();
        var bundle = """
            {
              "kind": "Bundle",
              "version": 1,
              "signals": [ { "title": "Fine", "filter": "@Level = 'Error'" }, { "title": "Broken", "filter": "@Level =" } ],
              "dashboards": [ { "title": "Board", "panels": [ { "title": "Count", "query": "not a select", "visualization": "chart", "width": 6, "height": 2 } ] } ],
              "alerts": [
                { "title": "Rule", "query": "@Level = 'Error'", "operator": ">", "threshold": 1, "window": "5m", "interval": "1m", "signals": ["Fine", "Broken"], "channels": ["Nowhere"] },
                { "title": "Twice", "query": "count", "operator": ">", "threshold": 1, "window": "5m", "interval": "1m" },
                { "title": "twice", "query": "count", "operator": "??", "threshold": 1, "window": "5m", "interval": "1m" }
              ]
            }
            """;
        var response = await client.PostAsync("/api/templates/import", Content(bundle), Ct);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<TemplateImportResult>(Json, Ct))!;

        Assert.False(result.Applied);
        Assert.False(result.Valid);
        Assert.Equal(5, result.Summary.Invalid);
        Assert.Empty(Item(result, "signal", "Fine").Errors);
        Assert.True(Item(result, "signal", "Broken").Errors.ContainsKey("filter"));
        Assert.True(Item(result, "dashboard", "Board").Errors.ContainsKey("panels[0].query"));
        var rule = Item(result, "alert", "Rule").Errors;
        Assert.Contains("can't be imported", Assert.Single(rule["signals"]), StringComparison.Ordinal);
        Assert.Contains("No channel named “Nowhere”", Assert.Single(rule["channels"]), StringComparison.Ordinal);
        Assert.Contains("Another alert rule", Item(result, "alert", "Twice").Errors["title"][0], StringComparison.Ordinal);

        // All or nothing: the valid signal wasn't saved either.
        Assert.Empty((await client.GetFromJsonAsync<List<SignalEndpoints.SignalDto>>("/api/signals", Ct))!);
    }

    /// <summary>A threshold with no value or colour is reported against it, never imported as 0 or no colour.</summary>
    [Fact]
    public async Task A_threshold_without_a_value_or_colour_is_reported()
    {
        var client = Server().CreateAuthenticatedClient();
        var response = await client.PostAsync(
            "/api/templates/import",
            Content("""
                {"kind": "Dashboard", "version": 1, "spec": {"title": "Board", "panels": [
                  {"title": "Gauge", "query": "select count(*)", "visualization": "gauge", "width": 3, "height": 1,
                   "options": {"thresholds": [{"value": null, "color": "red"}, {"value": 5, "color": null}]}}]}}
                """),
            Ct);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var errors = Item((await response.Content.ReadFromJsonAsync<TemplateImportResult>(Json, Ct))!, "dashboard", "Board").Errors;
        Assert.Equal(["panels[0].options.thresholds[0].value", "panels[0].options.thresholds[1].color"], errors.Keys.Order(StringComparer.Ordinal));
        Assert.Empty((await client.GetFromJsonAsync<List<JsonElement>>("/api/dashboards", Ct))!);
    }

    [Fact]
    public async Task Malformed_documents_are_refused_with_where_and_why()
    {
        var client = Server().CreateAuthenticatedClient();

        async Task<Dictionary<string, string[]>> RefusedAsync(string body)
        {
            var response = await client.PostAsync("/api/templates/import", Content(body), Ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
            return problem.GetProperty("errors").Deserialize<Dictionary<string, string[]>>()!;
        }

        Assert.Contains("Not valid JSON", (await RefusedAsync("{ \"kind\": ")).Values.Single()[0], StringComparison.Ordinal);
        Assert.Contains("this server reads version 1", (await RefusedAsync("""{"kind":"Bundle","version":2}""")).Values.Single()[0], StringComparison.Ordinal);
        Assert.Contains("Unknown kind", (await RefusedAsync("""{"kind":"User","version":1,"spec":{}}""")).Values.Single()[0], StringComparison.Ordinal);
        Assert.True((await RefusedAsync("""{"kind":"Signal","version":1,"spec":{"title":"A","filter":"B","token":"x"}}""")).ContainsKey("$.spec.token"));
        Assert.True((await RefusedAsync("""{"kind":"Bundle","version":1,"signals":[{"title":"A"}]}""")).ContainsKey("$.signals[0]"));
        Assert.True((await RefusedAsync("""[{"kind":"Bundle","version":1},{"kind":"Signal","version":1,"spec":{"title":"A","filter":1}}]""")).ContainsKey("[1] $.spec.filter"));

        // A list of documents is one import; comments and trailing commas are fine.
        var ok = await ImportAsync(client, """
            [
              // From two files
              {"kind": "Signal", "version": 1, "spec": {"title": "A", "filter": "@Level = 'Error'",}},
              {"kind": "Bundle", "version": 1, "$schema": "templates-v1.json", "signals": [{"title": "B", "filter": "x = 1"}]},
            ]
            """);
        Assert.Equal(2, ok.Summary.Create);
    }

    [Fact]
    public async Task Names_several_objects_share_are_refused_on_export_and_import()
    {
        var client = Server().CreateAuthenticatedClient();
        foreach (var filter in new[] { "a = 1", "a = 2" })
        {
            (await client.PostAsJsonAsync("/api/signals", new { title = "Same", filter }, Ct)).EnsureSuccessStatusCode();
        }

        var export = await client.GetAsync("/api/templates/export", Ct);
        Assert.Equal(HttpStatusCode.Conflict, export.StatusCode);
        Assert.Equal("signal “Same” (2)", (await export.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("detail").GetString());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/templates/export?kinds=dashboards", Ct)).StatusCode);

        var response = await client.PostAsync(
            "/api/templates/import", Content("""{"kind":"Signal","version":1,"spec":{"title":"same","filter":"a = 3"}}"""), Ct);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<TemplateImportResult>(Json, Ct))!;
        Assert.Contains("Several signals on this server", Item(result, "signal", "same").Errors["title"][0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Create_only_skips_what_exists()
    {
        var client = Server().CreateAuthenticatedClient();
        (await client.PostAsJsonAsync("/api/signals", new { title = "Kept", filter = "a = 1" }, Ct)).EnsureSuccessStatusCode();

        var result = await ImportAsync(
            client,
            """{"kind":"Bundle","version":1,"signals":[{"title":"Kept","filter":"a = 2"},{"title":"New","filter":"b = 1"}]}""",
            "?createOnly=true");
        Assert.True(result.CreateOnly);
        Assert.Equal(new TemplateSummary(1, 0, 0, 1, 0), result.Summary);
        Assert.Equal("skip", Item(result, "signal", "Kept").Action);
        var signals = await client.GetFromJsonAsync<List<SignalEndpoints.SignalDto>>("/api/signals", Ct);
        Assert.Equal("a = 1", signals!.Single(s => s.Title == "Kept").Filter);
    }

    [Fact]
    public async Task Only_editors_export_and_import()
    {
        var server = Server();
        var viewer = server.CreateAuthenticatedClient(Role.Viewer);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/templates/export", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync("/api/templates/import", Content("""{"kind":"Bundle","version":1}"""), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await server.CreateClient().GetAsync("/api/templates/export", Ct)).StatusCode);

        var editor = server.CreateAuthenticatedClient(Role.Editor);
        Assert.Equal(HttpStatusCode.OK, (await editor.GetAsync("/api/templates/export", Ct)).StatusCode);
        Assert.True((await ImportAsync(editor, """{"kind":"Signal","version":1,"spec":{"title":"By editor","filter":"a = 1"}}""")).Applied);
    }

    [Fact]
    public async Task Imports_are_audited_per_object_and_once_in_all_without_secrets()
    {
        var server = Server();
        var client = server.CreateAuthenticatedClient();
        await ImportAsync(client, """
            {"kind":"Bundle","version":1,
             "signals":[{"title":"Audited","filter":"a = 1"}],
             "channels":[{"name":"Hook","kind":"webhook","secrets":["url","secret"]}]}
            """);
        await ImportAsync(client, """{"kind":"Signal","version":1,"spec":{"title":"Audited","filter":"a = 2"}}""");

        await using var scope = server.Services.CreateAsyncScope();
        var entries = await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().AuditEntries.AsNoTracking().OrderBy(e => e.Id).ToListAsync(Ct);
        Assert.Contains(entries, e => e is { Action: AuditActions.SignalCreate, TargetName: "Audited", Details: "Imported from a template", ActorType: AuditActorType.User });
        Assert.Contains(entries, e => e is { Action: AuditActions.ChannelCreate, TargetName: "Hook", Details: "Imported from a template" });
        Assert.Contains(entries, e => e is { Action: AuditActions.SignalUpdate, TargetName: "Audited", Details: "Imported from a template; changed filter" });
        var imports = entries.Where(e => e.Action == AuditActions.TemplateImport).ToList();
        Assert.Equal(
            ["Created 2, updated 0, unchanged 0, skipped 0", "Created 0, updated 1, unchanged 0, skipped 0"],
            imports.Select(e => e.Details));
        Assert.All(imports, e => Assert.Equal((AuditTargets.Templates, "API"), (e.TargetType, e.TargetName)));
    }

    [Fact]
    public async Task A_channel_imported_without_its_secret_doesnt_deliver_until_one_is_entered()
    {
        var client = Server().CreateAuthenticatedClient();
        await ImportAsync(client, """{"kind":"Channel","version":1,"spec":{"name":"Team chat","kind":"slack","secrets":["url"]}}""");
        var channel = (await client.GetFromJsonAsync<List<AlertChannelEndpoints.ChannelDto>>("/api/alerts/channels", Ct))!.Single();
        Assert.Equal("url", channel.NeedsSecret);

        var test = await (await client.PostAsync($"/api/alerts/channels/{channel.Id}/test", null, Ct))
            .Content.ReadFromJsonAsync<AlertChannelEndpoints.ChannelTestDto>(Ct);
        Assert.False(test!.Delivered);
        Assert.Contains("has no URL yet", test.Error, StringComparison.Ordinal);

        // Saving it in the UI asks for it, as for any channel.
        var edit = await client.PutAsJsonAsync($"/api/alerts/channels/{channel.Id}", new { name = "Team chat", kind = "slack" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, edit.StatusCode);
    }

    [Fact]
    public async Task Webhook_urls_are_secrets_other_urls_when_they_hold_a_key_and_token_kinds_refuse_a_sign_in_in_theirs()
    {
        var client = Server().CreateAuthenticatedClient();
        await ChannelAsync(client, new { name = "Pager", kind = "pagerduty", url = "https://pager.example/v2/enqueue?key=pager-query-secret", token = PagerToken });
        await ChannelAsync(client, new { name = "Genie", kind = "opsgenie", url = "https://genie.example/#genie-fragment-secret", token = PagerToken });
        await ChannelAsync(client, new { name = "Pathed pager", kind = "pagerduty", url = $"https://pager.example/v2/{Jwt}", token = PagerToken });
        await ChannelAsync(client, new { name = "Plain pager", kind = "pagerduty", url = "https://pager.example/v2/enqueue", token = PagerToken });

        // A webhook's URL may hold a key no rule recognises (a short topic, a key in the host name): it is always a secret.
        await ChannelAsync(client, new { name = "Topic hook", kind = "webhook", url = "https://notify.example.test/a1b2c3" });
        await ChannelAsync(client, new { name = "Hosted hook", kind = "webhook", url = "https://eo1a2b3c4d5e6f.hooks.example.test/" });

        var text = await client.GetStringAsync("/api/templates/export?kinds=channels", Ct);
        foreach (var secret in new[] { "pager-query-secret", "genie-fragment-secret", Jwt, "a1b2c3", "eo1a2b3c4d5e6f" })
        {
            Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        }

        var channels = JsonNode.Parse(text)!["channels"]!.AsArray().ToDictionary(c => c!["name"]!.GetValue<string>(), c => c!.AsObject());
        Assert.Equal(["url", "token"], Names(channels["Pager"]["secrets"]));
        Assert.Equal(["url", "token"], Names(channels["Genie"]["secrets"]));
        Assert.Equal(["url", "token"], Names(channels["Pathed pager"]["secrets"]));
        Assert.Equal(["url"], Names(channels["Topic hook"]["secrets"]));
        Assert.Equal(["url"], Names(channels["Hosted hook"]["secrets"]));
        Assert.Equal("https://pager.example/v2/enqueue", channels["Plain pager"]["url"]!.GetValue<string>());
        Assert.Equal(["token"], Names(channels["Plain pager"]["secrets"]));

        // The paging and issue kinds sign in with their token, never with credentials in the URL.
        foreach (var channel in new object[]
        {
            new { name = "Jira", kind = "jira", url = "https://jira-user:jira-password@jira.example.test", project = "OPS", token = PagerToken },
            new { name = "Pager 2", kind = "pagerduty", url = "https://pager-user@pager.example/v2/enqueue", token = PagerToken },
        })
        {
            var refused = await client.PostAsJsonAsync("/api/alerts/channels", channel, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            var errors = (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors");
            Assert.Contains("user name and password", errors.GetProperty("url")[0].GetString(), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("Ab9_cDeF-0123456789xyzQ", true)]
    [InlineData("3f2504e0-4f89-11d3-9a0c-0305e82c3301", true)]
    [InlineData("0123456789abcdef0123456789abcdef", true)]
    [InlineData("dGhpcyBpcyBhIGtleSAxMjM0NQ", true)]
    [InlineData("dGhpcyBpcyBhIGtleSAxMjM0NQ==", false)]
    [InlineData("team-webhook-receiver", false)]
    [InlineData("12345678901234567890123", false)]
    [InlineData("v2", false)]
    [InlineData("Ab9cDeF0123", false)]
    [InlineData("some.host-name-2026.example", false)]
    public void Url_path_segments_that_look_like_keys_are_secrets(string segment, bool key) =>
        Assert.Equal(key, TemplateService.LooksLikeKey(segment));

    [Theory]
    [InlineData(ChannelKind.Webhook, "http://127.0.0.1:9/hook", true)]
    [InlineData(ChannelKind.Webhook, "https://notify.example.test/alerts", true)]
    [InlineData(ChannelKind.Slack, "https://hooks.slack.example/services/T1/B1/x", true)]
    [InlineData(ChannelKind.Teams, "https://teams.example/webhook", true)]
    [InlineData(ChannelKind.PagerDuty, "", false)]
    [InlineData(ChannelKind.PagerDuty, "https://pager.example/v2/enqueue", false)]
    [InlineData(ChannelKind.Jira, "https://jira.example.test/rest-api/v2/1234567890123456789012", false)]
    [InlineData(ChannelKind.Jira, "https://jira.example.test/team-webhook-receiver", false)]
    [InlineData(ChannelKind.Jira, "https://jira.example.test/team-2026-alerts-project-x", true)]
    [InlineData(ChannelKind.PagerDuty, "https://pager.example/v2/enqueue?key=x", true)]
    [InlineData(ChannelKind.Opsgenie, "https://genie.example/#x", true)]
    [InlineData(ChannelKind.PagerDuty, "https://pager.example/v2/" + Jwt, true)]
    [InlineData(ChannelKind.PagerDuty, "https://pager.example/bot123456789:AAHdqTcvCH1vGWJxfSeofSAs0K5PALDsaw/send", true)]
    [InlineData(ChannelKind.PagerDuty, "https://pager.example/v2/~Ab9cDeF0123456789xyzQ", true)]
    [InlineData(ChannelKind.PagerDuty, "https://pager.example/v2/a+Ab9cDeF0123456789xyzQ", true)]
    [InlineData(ChannelKind.PagerDuty, "https://pager.example/v2;key=Ab9cDeF0123456789xyzQ", true)]
    [InlineData(ChannelKind.PagerDuty, "https://pager.example/v2/%41b9cDeF0123456789xyzQ", true)]
    [InlineData(ChannelKind.PagerDuty, "https://pager.example/v2/Ab9cDeF0123456789xyzQ/../enqueue", true)]
    [InlineData(ChannelKind.GitHub, "https://github.example.test/api/v3/3f2504e0-4f89-11d3-9a0c-0305e82c3301", true)]
    [InlineData(ChannelKind.PagerDuty, "https://pager.example/v2/Ab12Cd34Ef%2556Gh78Ij90", true)]
    [InlineData(ChannelKind.PagerDuty, "https://pager.example/v2/Ab12Cd34+Ef56Gh78Ij90Kl==", true)]
    [InlineData(ChannelKind.PagerDuty, "https://pager.example/v2/Ab12Cd34%2BEf56Gh78%2FIj90Kl%3D%3D", true)]
    [InlineData(ChannelKind.PagerDuty, "https://pager.example/v2/a+b=c%2Fd", false)]
    [InlineData(ChannelKind.PagerDuty, "https://pager.example/v2/%", false)]
    [InlineData(ChannelKind.PagerDuty, "https://pager.example/v2/%zz%E9%C3%28%%%25", false)]
    [InlineData(ChannelKind.PagerDuty, "https://pager.example/v2/%E9%C3%28Ab12Cd34Ef56Gh78Ij90%", true)]
    [InlineData(ChannelKind.PagerDuty, "https://pager.example/secure%20area%20for%20ops", false)]
    [InlineData(ChannelKind.Jira, "https://jira.example.test/caf%C3%A9-notifications", false)]
    [InlineData(ChannelKind.PagerDuty, "https://pager.example/v2/Ab1%2FCd2%2BEf3%2FGh4%2BIj5%2FKl%3D%3D", true)]
    [InlineData(ChannelKind.PagerDuty, "https://pager.example/release%20notes%20for%202024%20q1", false)]
    [InlineData(ChannelKind.PagerDuty, "https://pager.example/v2/key%3AAb1+Cd2+Ef3+Gh4+Ij5+Kl6", true)]
    [InlineData(ChannelKind.PagerDuty, "https://pager.example/v2/key:Ab1+Cd2+Ef3+Gh4+Ij5+Kl6", true)]
    [InlineData(ChannelKind.PagerDuty, "https://pager.example/v2/;key=Ab1+Cd2+Ef3+Gh4+Ij5+Kl6", true)]
    public void Which_channel_urls_are_secrets(ChannelKind kind, string url, bool secret) =>
        Assert.Equal(secret, TemplateService.UrlIsSecret(kind, url));

    [Fact]
    public async Task A_jira_channel_whose_site_is_a_secret_imports_into_a_fresh_server_needing_its_url_and_token()
    {
        var source = Server().CreateAuthenticatedClient();
        const string site = "https://jira.example.test/team-2026-alerts-project-x";
        await ChannelAsync(source, new { name = "Tickets", kind = "jira", url = site, project = "OPS", token = PagerToken });
        var exported = await source.GetStringAsync("/api/templates/export?kinds=channels", Ct);
        Assert.DoesNotContain("team-2026-alerts-project-x", exported, StringComparison.Ordinal);
        var template = JsonNode.Parse(exported)!["channels"]!.AsArray().Single()!;
        Assert.Equal(["url", "token"], Names(template["secrets"]));

        var target = Server().CreateAuthenticatedClient();
        var result = await ImportAsync(target, exported);
        Assert.True(result.Applied);
        Assert.Equal("create", Item(result, "channel", "Tickets").Action);
        Assert.Contains("Needs its URL", Assert.Single(Item(result, "channel", "Tickets").Warnings), StringComparison.Ordinal);

        var channel = (await target.GetFromJsonAsync<List<AlertChannelEndpoints.ChannelDto>>("/api/alerts/channels", Ct))!.Single();
        Assert.Null(channel.Url);
        Assert.Equal("url", channel.NeedsSecret);
        Assert.False(channel.HasToken);
        Assert.Equal("OPS", channel.Project);

        var test = await (await target.PostAsync($"/api/alerts/channels/{channel.Id}/test", null, Ct))
            .Content.ReadFromJsonAsync<AlertChannelEndpoints.ChannelTestDto>(Ct);
        Assert.False(test!.Delivered);
        Assert.Contains("has no URL yet", test.Error, StringComparison.Ordinal);

        // Applied again, still nothing to change; saving it in the UI asks for the site, as for any Jira channel.
        Assert.Equal(new TemplateSummary(0, 0, 1, 0, 0), (await ImportAsync(target, exported)).Summary);
        var edit = await target.PutAsJsonAsync($"/api/alerts/channels/{channel.Id}", new { name = "Tickets", kind = "jira", project = "OPS", token = PagerToken }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, edit.StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task A_jira_template_without_its_site_nor_listing_it_is_refused_and_leaves_the_channel_as_it_is(string? url)
    {
        var server = Server();
        var client = server.CreateAuthenticatedClient();
        const string site = "https://jira.example.test";
        await ChannelAsync(client, new { name = "Tickets", kind = "jira", url = site, project = "OPS", token = PagerToken });

        // An empty or blank URL is no URL.
        var response = await client.PostAsync(
            "/api/templates/import",
            Content(JsonSerializer.Serialize(new
            {
                kind = "Bundle",
                version = 1,
                channels = new[]
                {
                    new { name = "Tickets", kind = "jira", url, project = "OPS" },
                    new { name = "New tickets", kind = "jira", url, project = "OPS" },
                },
            })),
            Ct);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<TemplateImportResult>(Json, Ct))!;
        Assert.Equal(2, result.Summary.Invalid);
        foreach (var (name, action) in new[] { ("Tickets", "update"), ("New tickets", "create") })
        {
            var item = Item(result, "channel", name);
            Assert.Equal(action, item.Action);
            var error = Assert.Single(item.Errors);
            Assert.Equal("url", error.Key);
            Assert.Contains("Enter your Jira site's address", Assert.Single(error.Value), StringComparison.Ordinal);
            Assert.Contains("list \"url\" in secrets", error.Value[0], StringComparison.Ordinal);
        }

        // The working channel keeps its site and token, and nothing was created.
        var channel = (await client.GetFromJsonAsync<List<AlertChannelEndpoints.ChannelDto>>("/api/alerts/channels", Ct))!.Single();
        Assert.Equal(site, channel.Url);
        Assert.True(channel.HasToken);
        Assert.Null(channel.NeedsSecret);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task A_jira_template_listing_its_site_as_a_secret_keeps_the_site_and_token_even_with_an_empty_url(string? url)
    {
        var client = Server().CreateAuthenticatedClient();
        const string site = "https://jira.example.test";
        await ChannelAsync(client, new { name = "Tickets", kind = "jira", url = site, project = "OPS", token = PagerToken });

        var result = await ImportAsync(client, JsonSerializer.Serialize(new
        {
            kind = "Bundle",
            version = 1,
            channels = new[] { new { name = "Tickets", kind = "jira", url, project = "OPS", secrets = new[] { "url", "token" } } },
        }));
        Assert.True(result.Applied);
        Assert.Equal("unchanged", Item(result, "channel", "Tickets").Action);
        Assert.Empty(Item(result, "channel", "Tickets").Warnings);

        var channel = (await client.GetFromJsonAsync<List<AlertChannelEndpoints.ChannelDto>>("/api/alerts/channels", Ct))!.Single();
        Assert.Equal(site, channel.Url);
        Assert.True(channel.HasToken);
        Assert.Null(channel.NeedsSecret);
    }

    [Fact]
    public async Task A_channel_url_with_surrounding_spaces_imports_trimmed_as_the_channel_stores_it()
    {
        var client = Server().CreateAuthenticatedClient();
        const string site = "https://jira.example.test";
        await ChannelAsync(client, new { name = "Tickets", kind = "jira", url = site, project = "OPS", token = PagerToken });

        var result = await ImportAsync(client, JsonSerializer.Serialize(new
        {
            kind = "Bundle",
            version = 1,
            channels = new[] { new { name = "Tickets", kind = "jira", url = $"  {site}  ", project = "OPS", secrets = new[] { "token" } } },
        }));
        Assert.True(result.Applied);
        Assert.Equal("unchanged", Item(result, "channel", "Tickets").Action);

        var channel = (await client.GetFromJsonAsync<List<AlertChannelEndpoints.ChannelDto>>("/api/alerts/channels", Ct))!.Single();
        Assert.Equal(site, channel.Url);
        Assert.True(channel.HasToken);
    }

    [Fact]
    public async Task A_jira_channel_still_needing_its_site_exports_and_imports_still_needing_it()
    {
        var source = Server().CreateAuthenticatedClient();
        await ChannelAsync(source, new { name = "Tickets", kind = "jira", url = "https://jira.example.test/team-2026-alerts-project-x", project = "OPS", token = PagerToken });
        var middle = Server().CreateAuthenticatedClient();
        Assert.True((await ImportAsync(middle, await source.GetStringAsync("/api/templates/export?kinds=channels", Ct))).Applied);

        // Imported without its site and token, it lists the site as a secret it still needs.
        var exported = await middle.GetStringAsync("/api/templates/export?kinds=channels", Ct);
        var template = JsonNode.Parse(exported)!["channels"]!.AsArray().Single()!;
        Assert.Null(template["url"]);
        Assert.Equal(["url"], Names(template["secrets"]));

        var target = Server().CreateAuthenticatedClient();
        var result = await ImportAsync(target, exported);
        Assert.True(result.Applied);
        Assert.Equal("create", Item(result, "channel", "Tickets").Action);
        Assert.Contains("Needs its URL and token", Assert.Single(Item(result, "channel", "Tickets").Warnings), StringComparison.Ordinal);
        var channel = (await target.GetFromJsonAsync<List<AlertChannelEndpoints.ChannelDto>>("/api/alerts/channels", Ct))!.Single();
        Assert.Null(channel.Url);
        Assert.Equal("url", channel.NeedsSecret);
        Assert.False(channel.HasToken);
        Assert.Equal(new TemplateSummary(0, 0, 1, 0, 0), (await ImportAsync(target, exported)).Summary);
    }

    [Fact]
    public async Task A_token_kind_created_without_its_secret_url_warns_it_would_send_to_the_default_address()
    {
        var client = Server().CreateAuthenticatedClient();
        var result = await ImportAsync(client, """
            {"kind":"Bundle","version":1,"channels":[
              {"name":"Issues","kind":"github","project":"acme/app","secrets":["url","token"]},
              {"name":"Pager","kind":"pagerduty","secrets":["url","token"]},
              {"name":"Plain pager","kind":"pagerduty","secrets":["token"]}
            ]}
            """);
        Assert.True(result.Applied);
        Assert.Collection(
            Item(result, "channel", "Issues").Warnings,
            w => Assert.Contains("Needs its token", w, StringComparison.Ordinal),
            w => Assert.Contains("the template's address was a secret", w, StringComparison.Ordinal));
        Assert.Contains("GitHub's default address", Item(result, "channel", "Issues").Warnings[1], StringComparison.Ordinal);
        Assert.Contains("PagerDuty's default address", Item(result, "channel", "Pager").Warnings[1], StringComparison.Ordinal);
        Assert.Contains("Needs its token", Assert.Single(Item(result, "channel", "Plain pager").Warnings), StringComparison.Ordinal);

        var channels = (await client.GetFromJsonAsync<List<AlertChannelEndpoints.ChannelDto>>("/api/alerts/channels", Ct))!;
        Assert.All(channels, c => Assert.Equal("token", c.NeedsSecret));

        // Applied again, nothing changes and the default address isn't warned about again (the token still is).
        var again = await ImportAsync(client, """
            {"kind":"Bundle","version":1,"channels":[
              {"name":"Issues","kind":"github","project":"acme/app","secrets":["url","token"]},
              {"name":"Pager","kind":"pagerduty","secrets":["url","token"]}
            ]}
            """);
        Assert.Equal(new TemplateSummary(0, 0, 2, 0, 0), again.Summary);
        Assert.All(again.Items, i => Assert.Contains("Needs its token", Assert.Single(i.Warnings), StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_template_cant_set_a_secret_url_on_create_or_update()
    {
        var server = Server();
        var client = server.CreateAuthenticatedClient();
        await ChannelAsync(client, new { name = "Slack", kind = "slack", url = SlackUrl });

        var response = await client.PostAsync(
            "/api/templates/import",
            Content("""
                {"kind":"Bundle","version":1,"channels":[
                  {"name":"Slack","kind":"slack","url":"https://hooks.slack.example/services/T1/B1/new-slack-secret"},
                  {"name":"New chat","kind":"teams","url":"https://teams.example/webhook/teams-secret"},
                  {"name":"Plain hook","kind":"webhook","url":"http://127.0.0.1:9/plain"},
                  {"name":"Pager","kind":"pagerduty","url":"https://pager.example/v2/enqueue?key=pager-secret","secrets":["token"]},
                  {"name":"Both","kind":"pagerduty","url":"https://pager.example/v2/enqueue","secrets":["url","token"]}
                ]}
                """),
            Ct);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<TemplateImportResult>(Json, Ct))!;
        Assert.Equal(5, result.Summary.Invalid);
        Assert.Equal("update", Item(result, "channel", "Slack").Action);
        foreach (var name in new[] { "Slack", "New chat", "Plain hook", "Pager" })
        {
            Assert.Contains("list \"url\" in secrets", Assert.Single(Item(result, "channel", name).Errors["url"]), StringComparison.Ordinal);
        }

        // A URL that isn't a secret, listed as one: which was meant?
        var both = Assert.Single(Item(result, "channel", "Both").Errors);
        Assert.Equal("secrets", both.Key);
        Assert.Contains("sets url and lists it as a secret", Assert.Single(both.Value), StringComparison.Ordinal);

        // The update wasn't taken as unchanged and ignored: the URL is the one entered on the server.
        await using var scope = server.Services.CreateAsyncScope();
        var saved = await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().NotificationChannels.AsNoTracking().ToListAsync(Ct);
        Assert.Equal(SlackUrl, Assert.Single(saved).Url);
    }

    [Fact]
    public async Task A_template_listing_its_url_as_a_secret_keeps_the_url_of_the_existing_channel()
    {
        var server = Server();
        var client = server.CreateAuthenticatedClient();
        await ChannelAsync(client, new { name = "Plain hook", kind = "webhook", url = "http://127.0.0.1:9/plain" });
        await ChannelAsync(client, new { name = "Other hook", kind = "webhook", url = "http://127.0.0.1:9/other" });
        await ChannelAsync(client, new { name = "Empty hook", kind = "webhook", url = "http://127.0.0.1:9/empty" });

        // Written by hand, or exported where the URL was a secret: the URL on this server stays, whatever it is. An
        // empty URL is no URL.
        var result = await ImportAsync(client, """
            {"kind":"Bundle","version":1,"channels":[
              {"name":"Plain hook","kind":"webhook","secrets":["url"]},
              {"name":"Other hook","kind":"slack","secrets":["url"]},
              {"name":"Empty hook","kind":"webhook","url":"","secrets":["url"]}
            ]}
            """);
        foreach (var name in new[] { "Plain hook", "Empty hook" })
        {
            Assert.Equal("unchanged", Item(result, "channel", name).Action);
            Assert.Empty(Item(result, "channel", name).Warnings);
        }

        // Another kind doesn't take the old kind's URL.
        Assert.Contains("Needs its URL", Assert.Single(Item(result, "channel", "Other hook").Warnings), StringComparison.Ordinal);

        await using var scope = server.Services.CreateAsyncScope();
        var saved = await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().NotificationChannels.AsNoTracking().ToDictionaryAsync(c => c.Name, Ct);
        Assert.Equal("http://127.0.0.1:9/plain", saved["Plain hook"].Url);
        Assert.Equal("http://127.0.0.1:9/empty", saved["Empty hook"].Url);
        Assert.Null(saved["Other hook"].Url);
    }

    [Fact]
    public async Task Names_that_differ_only_in_surrounding_whitespace_are_the_same_name()
    {
        var client = Server().CreateAuthenticatedClient();
        var response = await client.PostAsync(
            "/api/templates/import",
            Content("""
                {"kind":"Bundle","version":1,
                 "signals":[{"title":"Errors","filter":"a = 1"},{"title":" errors ","filter":"a = 2"}],
                 "channels":[{"name":"Hook","kind":"webhook","secrets":["url"]},{"name":"Hook ","kind":"webhook","secrets":["url"]}],
                 "dashboards":[{"title":"Ops"},{"title":"\tOps"}],
                 "alerts":[
                   {"title":"Spike","query":"select count(*)","operator":">","threshold":1,"window":"5m","interval":"1m"},
                   {"title":"Spike  ","query":"select count(*)","operator":">","threshold":1,"window":"5m","interval":"1m"}
                 ]}
                """),
            Ct);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<TemplateImportResult>(Json, Ct))!;
        Assert.Equal(8, result.Summary.Invalid);
        Assert.All(result.Items, i => Assert.Contains("in the template has this", i.Errors.Values.Single()[0], StringComparison.Ordinal));

        // Matched against the server's objects trimmed too: an update, not a second one.
        (await client.PostAsJsonAsync("/api/signals", new { title = "Errors", filter = "a = 1" }, Ct)).EnsureSuccessStatusCode();
        var updated = await ImportAsync(client, """{"kind":"Signal","version":1,"spec":{"title":"  Errors ","filter":"a = 2"}}""");
        Assert.Equal(new TemplateSummary(0, 1, 0, 0, 0), updated.Summary);
        Assert.Single((await client.GetFromJsonAsync<List<SignalEndpoints.SignalDto>>("/api/signals", Ct))!);
    }

    [Fact]
    public async Task Muted_is_set_only_on_rules_an_import_creates()
    {
        var client = Server().CreateAuthenticatedClient();
        const string Rule = """{"kind":"AlertRule","version":1,"spec":{"title":"Spike","query":"select count(*)","operator":">","threshold":1,"window":"5m","interval":"1m","muted":true}}""";
        Assert.Equal("create", Assert.Single((await ImportAsync(client, Rule)).Items).Action);
        var rule = Assert.Single((await client.GetFromJsonAsync<List<JsonElement>>("/api/alerts", Ct))!);
        Assert.True(rule.GetProperty("muted").GetBoolean());

        // On-call unmutes it; the templates (applied again at every startup) don't mute it again, and the plan agrees.
        var id = rule.GetProperty("id").GetInt32();
        (await client.PutAsJsonAsync($"/api/alerts/{id}/muted", new { muted = false }, Ct)).EnsureSuccessStatusCode();
        var plan = await ImportAsync(client, Rule, "?dryRun=true");
        Assert.Equal("unchanged", Assert.Single(plan.Items).Action);
        var again = await ImportAsync(client, Rule.Replace("\"threshold\":1", "\"threshold\":2", StringComparison.Ordinal));
        Assert.Equal([new TemplateChange("threshold", "1", "2")], Assert.Single(again.Items).Changes);
        Assert.False(Assert.Single((await client.GetFromJsonAsync<List<JsonElement>>("/api/alerts", Ct))!).GetProperty("muted").GetBoolean());
    }

    [Fact]
    public async Task A_group_spelled_two_ways_is_refused_and_re_spelling_one_renames_the_group_as_the_ui_does()
    {
        var server = Server();
        var client = server.CreateAuthenticatedClient();
        var response = await client.PostAsync(
            "/api/templates/import",
            Content("""{"kind":"Bundle","version":1,"signals":[{"title":"A","filter":"a = 1","group":"Level"},{"title":"B","filter":"b = 1","group":"level"}]}"""),
            Ct);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var refused = (await response.Content.ReadFromJsonAsync<TemplateImportResult>(Json, Ct))!;
        Assert.All(refused.Items, i => Assert.Contains("“Level” and “level”", Assert.Single(i.Errors["group"]), StringComparison.Ordinal));

        foreach (var title in new[] { "A", "B" })
        {
            (await client.PostAsJsonAsync("/api/signals", new { title, filter = "a = 1", group = "Level" }, Ct)).EnsureSuccessStatusCode();
        }

        const string Respelled = """{"kind":"Signal","version":1,"spec":{"title":"A","filter":"a = 1","group":"level"}}""";
        var plan = await ImportAsync(client, Respelled, "?dryRun=true");
        Assert.Contains("Renamed group Level → level (2 signals)", Assert.Single(Assert.Single(plan.Items).Warnings), StringComparison.Ordinal);

        await ImportAsync(client, Respelled);
        Assert.All((await client.GetFromJsonAsync<List<SignalEndpoints.SignalDto>>("/api/signals", Ct))!, s => Assert.Equal("level", s.Group));
        await using var scope = server.Services.CreateAsyncScope();
        var entry = await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().AuditEntries.AsNoTracking()
            .SingleAsync(e => e.Action == AuditActions.SignalUpdate, Ct);
        Assert.Equal("Imported from a template; changed group. Renamed group Level → level (2 signals)", entry.Details);
    }

    [Fact]
    public async Task A_signal_created_in_a_group_spelled_another_way_renames_the_group_and_applying_again_changes_nothing()
    {
        var server = Server();
        var client = server.CreateAuthenticatedClient();
        foreach (var title in new[] { "A", "B" })
        {
            (await client.PostAsJsonAsync("/api/signals", new { title, filter = "a = 1", group = "Level" }, Ct)).EnsureSuccessStatusCode();
        }

        const string Created = """{"kind":"Signal","version":1,"spec":{"title":"C","filter":"c = 1","group":"level"}}""";
        var plan = Assert.Single((await ImportAsync(client, Created, "?dryRun=true")).Items);
        Assert.Equal("create", plan.Action);
        Assert.Contains(new TemplateChange("group", null, "level"), plan.Changes);
        Assert.Contains("Renamed group Level → level (3 signals)", Assert.Single(plan.Warnings), StringComparison.Ordinal);
        Assert.All(await SignalsAsync(), s => Assert.Equal("Level", s.Group));

        // The template's spelling wins, as on update: the group is renamed once, and the next apply finds nothing to do.
        Assert.Equal(new TemplateSummary(1, 0, 0, 0, 0), (await ImportAsync(client, Created)).Summary);
        Assert.All(await SignalsAsync(), s => Assert.Equal("level", s.Group));
        var again = await ImportAsync(client, Created);
        Assert.Equal(new TemplateSummary(0, 0, 1, 0, 0), again.Summary);
        Assert.Empty(Assert.Single(again.Items).Warnings);
        Assert.All(await SignalsAsync(), s => Assert.Equal("level", s.Group));

        await using var scope = server.Services.CreateAsyncScope();
        var entry = await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().AuditEntries.AsNoTracking()
            .SingleAsync(e => e.Action == AuditActions.SignalCreate && e.TargetName == "C", Ct);
        Assert.Equal("Imported from a template. Renamed group Level → level (3 signals)", entry.Details);
        Assert.Equal(0, await CountAuditAsync(server, AuditActions.SignalUpdate));

        // Create only leaves the signals that exist as they are: a new one takes the group's spelling on the server.
        var createOnly = await ImportAsync(client, """{"kind":"Signal","version":1,"spec":{"title":"D","filter":"d = 1","group":"LEVEL"}}""", "?createOnly=true");
        var seeded = Assert.Single(createOnly.Items);
        Assert.Contains(new TemplateChange("group", null, "level"), seeded.Changes);
        Assert.Empty(seeded.Warnings);
        Assert.All(await SignalsAsync(), s => Assert.Equal("level", s.Group));

        async Task<List<SignalEndpoints.SignalDto>> SignalsAsync() =>
            (await client.GetFromJsonAsync<List<SignalEndpoints.SignalDto>>("/api/signals", Ct))!;
    }

    [Fact]
    public async Task Startup_applies_the_template_directory_as_the_system_and_again_changes_nothing()
    {
        var folder = Folder();
        Directory.CreateDirectory(Path.Combine(folder, "signals"));
        await File.WriteAllTextAsync(
            Path.Combine(folder, "signals", "errors.json"), """{"kind":"Signal","version":1,"spec":{"title":"Errors","filter":"@Level = 'Error'"}}""", Ct);
        await File.WriteAllTextAsync(
            Path.Combine(folder, "bundle.json"),
            """{"kind":"Bundle","version":1,"dashboards":[{"title":"Ops","panels":[{"title":"Count","query":"select count(*)","visualization":"value","width":3,"height":1}]}]}""",
            Ct);
        var settings = new Dictionary<string, string> { ["Templates:Directory"] = folder, ["Templates:ApplyOnStartup"] = "true" };

        var data = Folder();
        var first = TellTailFactory.WithDataPath(data, settings);
        _servers.Add(first);
        var client = first.CreateAuthenticatedClient();
        Assert.Equal("Errors", Assert.Single((await client.GetFromJsonAsync<List<SignalEndpoints.SignalDto>>("/api/signals", Ct))!).Title);
        Assert.Equal("Ops", Assert.Single((await client.GetFromJsonAsync<List<DashboardEndpoints.DashboardDto>>("/api/dashboards", Ct))!).Title);
        Assert.Equal(1, await CountAuditAsync(first, AuditActions.TemplateImport, AuditActorType.System));
        Assert.Equal(1, await CountAuditAsync(first, AuditActions.SignalCreate, AuditActorType.System));
        await first.DisposeAsync();
        SqliteConnection.ClearAllPools();
        _servers.Remove(first);

        // A restart (or another node) finds nothing to do, and records nothing.
        var second = TellTailFactory.WithDataPath(data, settings);
        _servers.Add(second);
        var again = second.CreateAuthenticatedClient();
        Assert.Single((await again.GetFromJsonAsync<List<SignalEndpoints.SignalDto>>("/api/signals", Ct))!);
        Assert.Equal(1, await CountAuditAsync(second, AuditActions.TemplateImport, AuditActorType.System));
    }

    [Fact]
    public async Task A_failing_startup_apply_is_logged_and_skipped_unless_strict()
    {
        var folder = Folder();
        await File.WriteAllTextAsync(Path.Combine(folder, "bad.json"), """{"kind":"Signal","version":1,"spec":{"title":"Bad","filter":"@Level ="}}""", Ct);
        var settings = new Dictionary<string, string> { ["Templates:Directory"] = folder, ["Templates:ApplyOnStartup"] = "true" };

        var lenient = Server(settings);
        var client = lenient.CreateAuthenticatedClient();
        Assert.Empty((await client.GetFromJsonAsync<List<SignalEndpoints.SignalDto>>("/api/signals", Ct))!);
        await using (var scope = lenient.Services.CreateAsyncScope())
        {
            var entry = await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().AuditEntries.AsNoTracking()
                .SingleAsync(e => e.Action == AuditActions.TemplateImport, Ct);
            Assert.Equal(AuditOutcome.Failure, entry.Outcome);
            Assert.StartsWith("Not applied at startup", entry.Details, StringComparison.Ordinal);
        }

        var strict = TellTailFactory.With(new Dictionary<string, string>(settings) { ["Templates:Strict"] = "true" });
        var error = Assert.Throws<InvalidOperationException>(() => strict.CreateClient());
        Assert.Contains("Templates:Strict", error.InnerException?.Message ?? error.Message, StringComparison.Ordinal);
        await strict.DisposeAsync();
    }

    [Fact]
    public void Directory_layout_writes_one_file_per_object_and_reads_back_the_same_bundle()
    {
        var bundle = new TemplateBundle(
            [new SignalTemplate("Errors", "@Level = 'Error'"), new SignalTemplate("errors?", "x = 1", "G")],
            [new DashboardTemplate("Ops board", "1h", null, null, [new PanelTemplate("Count", "select count(*)", "value", 3, 1)])],
            [new ChannelTemplate("Ops: hook", "webhook", "http://example.test/hook")],
            [new AlertRuleTemplate("Spike", "count", ">", 1.5, "5m", "1m", "0s", Signals: ["errors?", "Errors"])],
            [new RollupTemplate("Levels by hour", "select count(*) group by @Level", "1h", 30)],
            [new ReportTemplate("Weekly: errors", "query", Signals: ["errors?", "Errors"], Format: "csv", IntervalMinutes: 60, TimeRange: "7d", Owner: "alice")]);

        var files = TemplateDocuments.ToFiles(bundle);
        Assert.Equal(
            ["signals/errors.json", "signals/errors-2.json", "dashboards/ops-board.json", "channels/ops-hook.json", "alerts/spike.json", "rollups/levels-by-hour.json", "reports/weekly-errors.json"],
            files.Select(f => f.Path));
        Assert.StartsWith("{\n  \"kind\": \"Signal\",\n  \"version\": 1,\n  \"spec\": {\n    \"title\": \"Errors\",", files[0].Json, StringComparison.Ordinal);
        Assert.Contains("\"filter\": \"@Level = 'Error'\"", files[0].Json, StringComparison.Ordinal);

        var folder = Folder();
        foreach (var (path, json) in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, path))!);
            File.WriteAllText(Path.Combine(folder, path), json);
        }

        // A mounted ConfigMap also holds its files in "..data" and a timestamped folder; .git and editors' files are hidden too.
        foreach (var hidden in new[] { "..data", "..2026_12_06_10_00_00.1", ".git" })
        {
            Directory.CreateDirectory(Path.Combine(folder, hidden));
            File.WriteAllText(Path.Combine(folder, hidden, "errors.json"), files[0].Json);
        }

        File.WriteAllText(Path.Combine(folder, "signals", ".errors.json"), files[0].Json);

        var errors = new List<TemplateError>();
        var read = TemplateDocuments.ReadDirectory(folder, errors);
        Assert.Empty(errors);
        Assert.Equal(TemplateDocuments.Serialize(bundle), TemplateDocuments.Serialize(read!));

        File.WriteAllText(Path.Combine(folder, "signals", "broken.json"), """{"kind":"Signal","version":1,"spec":{"title":"X"}}""");
        Assert.Null(TemplateDocuments.ReadDirectory(folder, errors));
        Assert.Equal("signals/broken.json", Assert.Single(errors).Source);
    }

    [Fact]
    public async Task Rollups_import_by_name_keeping_their_buckets_unless_what_they_hold_changes()
    {
        var server = Server();
        var client = server.CreateAuthenticatedClient();
        (await client.PostAsJsonAsync("/api/rollups", new { name = "Levels", query = "select count(*) group by @Level", interval = "5m" }, Ct)).EnsureSuccessStatusCode();
        var key = await DataKeyAsync(server, "Levels");

        var export = JsonNode.Parse(await client.GetStringAsync("/api/templates/export?kinds=rollups", Ct))!;
        Assert.Equal("""[{"name":"Levels","query":"select count(*) group by @Level","interval":"5m"}]""", export["rollups"]!.ToJsonString());
        Assert.Null(export["signals"]);

        // A new description and retention keep the buckets; the name matches ignoring case.
        var kept = await ImportAsync(
            client, """{"kind":"Rollup","version":1,"spec":{"name":"levels","query":"select count(*) group by @Level","interval":"5m","retainDays":30,"description":"By level"}}""");
        var item = Item(kept, "rollup", "levels");
        Assert.Equal("update", item.Action);
        Assert.Equal(["description", "name", "retainDays"], item.Changes.Select(c => c.Field).Order());
        Assert.Empty(item.Warnings);
        Assert.Equal(key, await DataKeyAsync(server, "levels"));
        Assert.Equal(1, await CountAuditAsync(server, AuditActions.RollupUpdate));

        // Another interval holds something else: built again, and the plan says so.
        var plan = await ImportAsync(
            client, """{"kind":"Rollup","version":1,"spec":{"name":"levels","query":"select count(*) group by @Level","interval":"1h","retainDays":30,"description":"By level"}}""", "?dryRun=true");
        Assert.Contains("built again", Assert.Single(Item(plan, "rollup", "levels").Warnings), StringComparison.Ordinal);
        Assert.Equal(key, await DataKeyAsync(server, "levels"));

        // Queries on this node read the rollup as the import left it at once, not the definitions cached before it.
        var catalog = server.Services.GetRequiredService<RollupCatalog>();
        Assert.Equal(key, Assert.Single(await catalog.DefinitionsAsync(Ct)).Definition.DataKey);
        var rebuilt = await ImportAsync(
            client, """{"kind":"Rollup","version":1,"spec":{"name":"levels","query":"select count(*) group by @Level","interval":"60m","retainDays":30,"description":"By level"}}""");
        Assert.Equal([new TemplateChange("interval", "5m", "1h")], Item(rebuilt, "rollup", "levels").Changes);
        Assert.NotEqual(key, await DataKeyAsync(server, "levels"));
        Assert.Equal(await DataKeyAsync(server, "levels"), Assert.Single(await catalog.DefinitionsAsync(Ct)).Definition.DataKey);

        // The interval spelled another way is the same: unchanged. An import through the API never marks one as managed.
        var again = await ImportAsync(
            client, """{"kind":"Bundle","version":1,"rollups":[{"name":"levels","query":"select count(*) group by @Level","interval":"60m","retainDays":30,"description":"By level"}]}""");
        Assert.Equal(1, again.Summary.Unchanged);
        Assert.False(Assert.Single((await client.GetFromJsonAsync<List<RollupEndpoints.RollupDto>>("/api/rollups", Ct))!).Managed);

        // Errors by field: an invalid query, and past the most there are (all or nothing).
        var invalid = await ImportAsync(
            client, """{"kind":"Rollup","version":1,"spec":{"name":"P95","query":"select percentile(Elapsed, 95)","interval":"5m"}}""", HttpStatusCode.UnprocessableEntity);
        Assert.True(Item(invalid, "rollup", "P95").Errors.ContainsKey("query"));
        var many = string.Join(',', Enumerable.Range(0, RollupDefinition.MaxCount).Select(i => $$"""{"name":"R{{i}}","query":"select count(*)","interval":"5m"}"""));
        var tooMany = await ImportAsync(client, $$"""{"kind":"Bundle","version":1,"rollups":[{{many}}]}""", HttpStatusCode.UnprocessableEntity);
        Assert.Equal(RollupDefinition.MaxCount - 1, tooMany.Summary.Create - tooMany.Summary.Invalid);
        Assert.Contains("already", Item(tooMany, "rollup", $"R{RollupDefinition.MaxCount - 1}").Errors["name"][0], StringComparison.Ordinal);
        Assert.Single((await client.GetFromJsonAsync<List<RollupEndpoints.RollupDto>>("/api/rollups", Ct))!);
    }

    [Fact]
    public async Task Startup_manages_the_rollups_it_declares_and_deletes_the_ones_it_no_longer_declares()
    {
        var data = Folder();
        var folder = Folder();
        var settings = new Dictionary<string, string> { ["Templates:Directory"] = folder, ["Templates:ApplyOnStartup"] = "true" };

        // A rollup made in the UI before the directory declared it.
        var server = Start();
        var client = server.CreateAuthenticatedClient();
        (await client.PostAsJsonAsync("/api/rollups", new { name = "Levels", query = "select count(*) group by @Level", interval = "5m" }, Ct)).EnsureSuccessStatusCode();
        var key = await DataKeyAsync(server, "Levels");

        Directory.CreateDirectory(Path.Combine(folder, "rollups"));
        await File.WriteAllTextAsync(Path.Combine(folder, "rollups", "levels.json"), Rollup("Levels", "5m"), Ct);
        await File.WriteAllTextAsync(Path.Combine(folder, "rollups", "errors.json"), Rollup("Errors", "1h", "where @Level = 'Error'"), Ct);
        server = await RestartAsync();
        client = server.CreateAuthenticatedClient();
        var rollups = await RollupsAsync();
        Assert.Equal([("Errors", true), ("Levels", true)], rollups.Select(r => (r.Name, r.Managed)));
        Assert.Equal(key, await DataKeyAsync(server, "Levels"));
        Assert.Equal(1, await CountAuditAsync(server, AuditActions.RollupCreate, AuditActorType.System));
        Assert.Equal(1, await CountAuditAsync(server, AuditActions.RollupUpdate, AuditActorType.System));

        // Edits through the API work, a rollup made there isn't managed, and the next start sets the managed ones back.
        var levels = rollups.Single(r => r.Name == "Levels");
        (await client.PutAsJsonAsync($"/api/rollups/{levels.Id}", new { name = "Levels", query = levels.Query, interval = "1h" }, Ct)).EnsureSuccessStatusCode();
        Assert.True((await RollupsAsync()).Single(r => r.Name == "Levels").Managed);
        (await client.PostAsJsonAsync("/api/rollups", new { name = "Mine", query = "select count(*)", interval = "5m" }, Ct)).EnsureSuccessStatusCode();

        // Errors no longer declared: deleted, as the system.
        File.Delete(Path.Combine(folder, "rollups", "errors.json"));
        server = await RestartAsync();
        client = server.CreateAuthenticatedClient();
        Assert.Equal([("Levels", true, "5m"), ("Mine", false, "5m")], (await RollupsAsync()).Select(r => (r.Name, r.Managed, r.Interval)));
        Assert.Equal(1, await CountAuditAsync(server, AuditActions.RollupDelete, AuditActorType.System));

        // Nothing is deleted when the directory holds no templates at all, when the apply only creates, or when it's invalid.
        File.Delete(Path.Combine(folder, "rollups", "levels.json"));
        server = await RestartAsync();
        Assert.Equal(["Levels", "Mine"], (await RollupsAsync(server)).Select(r => r.Name));

        await File.WriteAllTextAsync(Path.Combine(folder, "signal.json"), """{"kind":"Signal","version":1,"spec":{"title":"Errors","filter":"@Level = 'Error'"}}""", Ct);
        server = await RestartAsync(new Dictionary<string, string>(settings) { ["Templates:CreateOnly"] = "true" });
        Assert.Equal(["Levels", "Mine"], (await RollupsAsync(server)).Select(r => r.Name));

        await File.WriteAllTextAsync(Path.Combine(folder, "bad.json"), """{"kind":"Signal","version":1,"spec":{"title":"Bad","filter":"@Level ="}}""", Ct);
        server = await RestartAsync();
        Assert.Equal(["Levels", "Mine"], (await RollupsAsync(server)).Select(r => r.Name));

        // Fixed: Levels is no longer declared.
        File.Delete(Path.Combine(folder, "bad.json"));
        server = await RestartAsync();
        Assert.Equal(["Mine"], (await RollupsAsync(server)).Select(r => r.Name));
        Assert.Equal(2, await CountAuditAsync(server, AuditActions.RollupDelete, AuditActorType.System));

        TellTailFactory Start(IReadOnlyDictionary<string, string>? with = null)
        {
            var started = TellTailFactory.WithDataPath(data, with);
            _servers.Add(started);
            return started;
        }

        async Task<TellTailFactory> RestartAsync(IReadOnlyDictionary<string, string>? with = null)
        {
            await server.DisposeAsync();
            _servers.Remove(server);
            SqliteConnection.ClearAllPools();
            return Start(with ?? settings);
        }

        async Task<List<RollupEndpoints.RollupDto>> RollupsAsync(TellTailFactory? on = null) =>
            (await (on?.CreateAuthenticatedClient() ?? client).GetFromJsonAsync<List<RollupEndpoints.RollupDto>>("/api/rollups", Ct))!;

        static string Rollup(string name, string interval, string filter = "") =>
            $$$"""{"kind":"Rollup","version":1,"spec":{"name":"{{{name}}}","query":"select count(*) {{{filter}}} group by @Level","interval":"{{{interval}}}"}}""";
    }

    /// <summary>The published schema describes the template types: the same properties, the same required ones.</summary>
    [Fact]
    public async Task An_import_sets_a_dashboards_variables_to_the_templates()
    {
        var client = Server().CreateAuthenticatedClient();
        await SeedAsync(client);

        // Without variables: the existing dashboard's are removed, so its panels can't name them.
        var refused = await ImportAsync(
            client,
            """{"kind":"Dashboard","version":1,"spec":{"title":"ops","panels":[{"title":"E","query":"select count(*) where @Service in {{service}}","visualization":"value","width":3,"height":1}]}}""",
            HttpStatusCode.UnprocessableEntity);
        Assert.StartsWith("Unknown variable {{service}}", Item(refused, "dashboard", "ops").Errors["panels[0].query"][0], StringComparison.Ordinal);

        var result = await ImportAsync(
            client,
            """
            {"kind":"Dashboard","version":1,"spec":{"title":"ops","variables":[{"name":"env","kind":"query","query":"select count(*) group by env","default":["prod"]}],
             "panels":[{"title":"E","query":"select count(*) where env = {{env}}","visualization":"value","width":3,"height":1}]}}
            """);
        Assert.Equal("update", Item(result, "dashboard", "ops").Action);
        Assert.Contains(Item(result, "dashboard", "ops").Changes, c => c is { Field: "variables[0].name", Before: "service", After: "env" });
        var dashboards = await client.GetFromJsonAsync<List<DashboardEndpoints.DashboardDto>>("/api/dashboards", Ct);
        var variable = Assert.Single(dashboards!.Single().Variables);
        Assert.Equal(("env", "query", "select count(*) group by env", "prod"), (variable.Name, variable.Kind, variable.Query, variable.Default.Single()));

        // An invalid variable is reported like any field.
        var invalid = await ImportAsync(
            client,
            """{"kind":"Dashboard","version":1,"spec":{"title":"ops","variables":[{"name":"a b","kind":"text"}]}}""",
            HttpStatusCode.UnprocessableEntity);
        Assert.True(Item(invalid, "dashboard", "ops").Errors.ContainsKey("variables[0].name"));

        // Past the most a dashboard holds (the first a fixed list a panel uses): the count is the error, not a 500.
        var many = string.Join(',', Enumerable.Range(0, DashboardVariable.MaxVariables + 1).Select(i => i == 0 ? """{"name":"v0","kind":"list","options":["a"]}""" : $$"""{"name":"v{{i}}","kind":"text"}"""));
        var tooMany = await ImportAsync(
            client,
            $$$"""{"kind":"Dashboard","version":1,"spec":{"title":"ops","variables":[{{{many}}}],"panels":[{"title":"E","query":"select count(*) where env = {{v0}}","visualization":"value","width":3,"height":1}]}}""",
            HttpStatusCode.UnprocessableEntity);
        Assert.True(Item(tooMany, "dashboard", "ops").Errors.ContainsKey("variables"));
    }

    [Fact]
    public void Published_schema_matches_the_template_types()
    {
        var schema = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "docs-site", "public", "schemas", "templates-v1.json")))!;
        var definitions = schema["$defs"]!;
        foreach (var (name, type) in new (string, Type)[]
        {
            ("signal", typeof(SignalTemplate)), ("dashboard", typeof(DashboardTemplate)), ("variable", typeof(VariableTemplate)), ("panel", typeof(PanelTemplate)),
            ("panelOptions", typeof(PanelOptionsTemplate)), ("threshold", typeof(ThresholdTemplate)),
            ("channel", typeof(ChannelTemplate)), ("alertRule", typeof(AlertRuleTemplate)), ("rollup", typeof(RollupTemplate)),
        })
        {
            var parameters = type.GetConstructors().Single().GetParameters();
            var definition = definitions[name]!;
            Assert.Equal(
                parameters.Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name!)).Order(),
                definition["properties"]!.AsObject().Select(p => p.Key).Order());
            Assert.Equal(
                parameters.Where(p => !p.HasDefaultValue).Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name!)).Order(),
                definition["required"]!.AsArray().Select(r => r!.GetValue<string>()).Order());
            Assert.False(definition["additionalProperties"]!.GetValue<bool>());
        }

        var bundle = typeof(TemplateBundle).GetConstructors().Single().GetParameters().Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name!));
        Assert.Equal(
            bundle.Concat(["$schema", "kind", "version"]).Order(),
            definitions["bundleDocument"]!["properties"]!.AsObject().Select(p => p.Key).Order());
    }

    /// <summary>
    /// Two signals (one grouped), a dashboard, five channels (a signed webhook, a webhook whose URL holds a key, Slack,
    /// PagerDuty with a token, email) and an alert rule using a signal and two channels.
    /// </summary>
    private static async Task SeedAsync(HttpClient client)
    {
        (await client.PostAsJsonAsync("/api/signals", new { title = "Errors", filter = "@Level = 'Error'", group = "Level" }, Ct)).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync("/api/signals", new { title = "Slow requests", filter = "Duration > 1000" }, Ct)).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync(
            "/api/dashboards",
            new
            {
                title = "Ops",
                timeRange = "1h",
                refreshInterval = "1m",
                variables = new object[]
                {
                    new { name = "service", kind = "list", options = new[] { "api", "web" }, multi = true, includeAll = true },
                    new { name = "text", kind = "text", label = "Search", @default = new[] { "timeout" } },
                },
                panels = new object[]
                {
                    new { title = "Errors", query = "select count(*) where @Service in {{service}} and @Message ci_contains {{text}} group by time(5m)", visualization = "chart", width = 6, height = 2 },
                    new
                    {
                        title = "Slowest", query = "select max(Duration)", visualization = "gauge", width = 6, height = 1,
                        options = new { max = 5000.0, unit = "ms", thresholds = new[] { new { value = 1000.0, color = "yellow" }, new { value = 3000.0, color = "#e04040" } } },
                    },
                },
            },
            Ct)).EnsureSuccessStatusCode();
        await ChannelAsync(client, new { name = "Ops hook", kind = "webhook", url = "http://127.0.0.1:9/hook", secret = WebhookSecret });
        await ChannelAsync(client, new { name = "Keyed hook", kind = "webhook", url = KeyedWebhookUrl });
        await ChannelAsync(client, new { name = "Slack", kind = "slack", url = SlackUrl });
        await ChannelAsync(client, new { name = "Pager", kind = "pagerduty", token = PagerToken, severity = "warning" });
        await ChannelAsync(client, new { name = "Mail", kind = "email", recipients = "ops@example.test" });

        var signals = await client.GetFromJsonAsync<List<SignalEndpoints.SignalDto>>("/api/signals", Ct);
        var channels = await client.GetFromJsonAsync<List<AlertChannelEndpoints.ChannelDto>>("/api/alerts/channels", Ct);
        (await client.PostAsJsonAsync(
            "/api/alerts",
            new
            {
                title = "Error spike",
                query = "select count(*)",
                @operator = ">=",
                threshold = 10,
                window = "5m",
                interval = "1m",
                suppressFor = "30m",
                channelIds = channels!.Where(c => c.Name is "Ops hook" or "Pager").Select(c => c.Id).ToArray(),
                signalIds = signals!.Where(s => s.Title == "Errors").Select(s => s.Id).ToArray(),
            },
            Ct)).EnsureSuccessStatusCode();
    }

    private static async Task ChannelAsync(HttpClient client, object channel)
    {
        var response = await client.PostAsJsonAsync("/api/alerts/channels", channel, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
    }

    private static async Task<TemplateImportResult> ImportAsync(HttpClient client, string body, string query = "")
    {
        var response = await client.PostAsync($"/api/templates/import{query}", Content(body), Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<TemplateImportResult>(Json, Ct))!;
    }

    private static async Task<TemplateImportResult> ImportAsync(HttpClient client, string body, HttpStatusCode expected)
    {
        var response = await client.PostAsync("/api/templates/import", Content(body), Ct);
        Assert.True(response.StatusCode == expected, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<TemplateImportResult>(Json, Ct))!;
    }

    private static StringContent Content(string json) => new(json, Encoding.UTF8, "application/json");

    private static TemplateItem Item(TemplateImportResult result, string kind, string name) =>
        result.Items.Single(i => i.Kind == kind && i.Name == name);

    private static List<string> Names(JsonNode? list, string? property = null) =>
        [.. list!.AsArray().Select(n => property is null ? n!.GetValue<string>() : n![property]!.GetValue<string>())];

    /// <summary>The export with each channel's <c>secrets</c> left out (a server that never had them doesn't list them).</summary>
    private static string WithoutSecrets(string export)
    {
        var bundle = JsonNode.Parse(export)!;
        foreach (var channel in bundle["channels"]!.AsArray())
        {
            channel!.AsObject().Remove("secrets");
        }

        return bundle.ToJsonString();
    }

    private TellTailFactory Server(IReadOnlyDictionary<string, string>? extra = null)
    {
        var settings = new Dictionary<string, string>(AlertTests.Settings())
        {
            ["Alerts:Email:Host"] = "localhost",
            ["Alerts:Email:From"] = "telltail@example.test",
        };
        foreach (var (key, value) in extra ?? new Dictionary<string, string>())
        {
            settings[key] = value;
        }

        var server = TellTailFactory.With(settings);
        _servers.Add(server);
        return server;
    }

    private string Folder()
    {
        var folder = Directory.CreateTempSubdirectory("telltail-templates-").FullName;
        _folders.Add(folder);
        return folder;
    }

    private static async Task<Guid> DataKeyAsync(TellTailFactory server, string name)
    {
        await using var scope = server.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().Rollups.AsNoTracking()
            .Where(r => r.NormalizedName == RollupDefinition.Normalize(name)).Select(r => r.DataKey).SingleAsync(Ct);
    }

    private static async Task<int> CountAuditAsync(TellTailFactory server, string? action = null, AuditActorType? actor = null)
    {
        await using var scope = server.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().AuditEntries
            .CountAsync(e => (action == null || e.Action == action) && (actor == null || e.ActorType == actor), Ct);
    }
}
