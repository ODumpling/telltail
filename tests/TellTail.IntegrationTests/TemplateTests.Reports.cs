using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Core.Templates;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.Users;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// Scheduled reports as templates: exported with their dashboard, signals and channels by name and without run state,
/// imported by name through the report service's checks, and who they read as: the importer through the API, the
/// template's owner (or nobody, with a warning) at startup, kept on update.
/// </summary>
public sealed partial class TemplateTests
{
    [Fact]
    public async Task Reports_export_by_name_without_run_state_and_import_into_a_fresh_server_as_the_same_reports()
    {
        var source = Server().CreateAuthenticatedClient();
        await SeedAsync(source);
        await SeedReportsAsync(source);

        var text = await source.GetStringAsync("/api/templates/export?kinds=reports", Ct);
        Assert.Equal(text, await source.GetStringAsync("/api/templates/export?kinds=reports", Ct));
        var reports = JsonNode.Parse(text)!["reports"]!.AsArray();
        Assert.Equal(["Errors weekly", "Ops daily"], Names(reports, "title"));
        var daily = reports[1]!.AsObject();
        Assert.Equal(
            ["title", "kind", "dashboard", "variables", "format", "cron", "timeZone", "timeRange", "channels", "owner"],
            daily.Select(p => p.Key));
        Assert.Equal("Ops", daily["dashboard"]!.GetValue<string>());
        Assert.Equal("""{"service":["api"]}""", daily["variables"]!.ToJsonString());
        Assert.Equal(["Mail"], Names(daily["channels"]));
        Assert.Equal(TellTailFactory.AdminUserName, daily["owner"]!.GetValue<string>());
        var weekly = reports[0]!.AsObject();
        Assert.Equal(
            ["title", "kind", "query", "signals", "format", "intervalMinutes", "timeZone", "timeRange", "recipients", "enabled", "owner"],
            weekly.Select(p => p.Key));
        Assert.Equal(["Errors"], Names(weekly["signals"]));
        Assert.False(weekly["enabled"]!.GetValue<bool>());
        // The keys above are the whole of each: no id, version or run state.

        // Into a fresh server: references resolve to the objects the same import creates, and the reports read as the importer.
        var exported = await source.GetStringAsync("/api/templates/export", Ct);
        var server = Server();
        var target = server.CreateAuthenticatedClient(Role.Editor, "eve");
        var result = await ImportAsync(target, exported);
        Assert.Equal(new TemplateSummary(Create: 11, Update: 0, Unchanged: 0, Skip: 0, Invalid: 0), result.Summary);
        Assert.Equal(["report", "report"], result.Items.TakeLast(2).Select(i => i.Kind));
        Assert.Contains(
            "is ignored: an import makes you its owner",
            Assert.Single(Item(result, ReportItem, "Ops daily").Warnings),
            StringComparison.Ordinal);
        Assert.Contains(new TemplateChange("owner", null, "eve"), Item(result, ReportItem, "Ops daily").Changes);
        Assert.Contains(new TemplateChange("enabled", null, "false"), Item(result, ReportItem, "Errors weekly").Changes);

        var imported = (await target.GetFromJsonAsync<List<ReportDto>>("/api/reports", Ct))!;
        Assert.All(imported, r => Assert.Equal("eve", r.OwnerName));
        Assert.False(imported.Single(r => r.Title == "Errors weekly").Enabled);
        Assert.Equal(
            WithoutOwners(WithoutSecrets(exported)),
            WithoutOwners(WithoutSecrets(await target.GetStringAsync("/api/templates/export", Ct))));

        // Again: nothing to do, and nothing recorded but the import.
        var audited = await CountAuditAsync(server, AuditActions.ReportUpdate);
        var again = await ImportAsync(target, await target.GetStringAsync("/api/templates/export", Ct));
        Assert.Equal(new TemplateSummary(0, 0, 11, 0, 0), again.Summary);
        Assert.Equal(audited, await CountAuditAsync(server, AuditActions.ReportUpdate));
        Assert.Equal(2, await CountAuditAsync(server, AuditActions.ReportCreate));
    }

    [Fact]
    public async Task A_report_import_updates_by_name_makes_the_importer_its_owner_and_keeps_whether_it_is_enabled()
    {
        var server = Server();
        var admin = server.CreateAuthenticatedClient();
        await SeedAsync(admin);
        await SeedReportsAsync(admin);
        var bundle = JsonNode.Parse(await admin.GetStringAsync("/api/templates/export?kinds=reports", Ct))!;
        var weekly = bundle["reports"]![0]!;
        weekly["title"] = "ERRORS WEEKLY";
        weekly["timeRange"] = "previous-week";
        weekly["enabled"] = true;

        // Imported by someone else, each report reads as them, as a save makes it: the other one changes only that.
        var editor = server.CreateAuthenticatedClient(Role.Editor, "eve");
        var result = await ImportAsync(editor, bundle.ToJsonString());
        Assert.Equal(new TemplateSummary(0, 2, 0, 0, 0), result.Summary);
        Assert.Equal([new TemplateChange("owner", "admin", "eve")], Item(result, ReportItem, "Ops daily").Changes);
        var item = Item(result, ReportItem, "ERRORS WEEKLY");
        Assert.Equal(
            [new TemplateChange("title", "Errors weekly", "ERRORS WEEKLY"), new TemplateChange("timeRange", "7d", "previous-week"), new TemplateChange("owner", "admin", "eve")],
            item.Changes.OrderByDescending(c => c.Field == "title").ThenByDescending(c => c.Field == "timeRange"));
        Assert.Contains("is ignored", Assert.Single(item.Warnings), StringComparison.Ordinal);

        var saved = (await admin.GetFromJsonAsync<List<ReportDto>>("/api/reports", Ct))!.Single(r => r.Title == "ERRORS WEEKLY");
        Assert.Equal("eve", saved.OwnerName);
        Assert.False(saved.Enabled);
        Assert.Equal("previous-week", saved.TimeRange);

        // The same template from its owner changes nothing; its owner named as them (in any case) isn't a warning.
        weekly["owner"] = "EVE";
        var again = await ImportAsync(editor, bundle.ToJsonString());
        Assert.Equal("unchanged", Item(again, ReportItem, "ERRORS WEEKLY").Action);
        Assert.Empty(Item(again, ReportItem, "ERRORS WEEKLY").Warnings);

        await using var scope = server.Services.CreateAsyncScope();
        var entries = await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().AuditEntries.AsNoTracking()
            .Where(e => e.Action == AuditActions.ReportUpdate).ToDictionaryAsync(e => e.TargetName!, e => e.Details, Ct);
        Assert.Equal("Imported from a template; changed title, timeRange, owner", entries["ERRORS WEEKLY"]);
        Assert.Equal("Imported from a template; changed owner", entries["Ops daily"]);
    }

    [Fact]
    public async Task A_variable_set_to_all_or_left_to_its_default_is_a_change()
    {
        var client = Server().CreateAuthenticatedClient();
        await SeedAsync(client);
        await SeedReportsAsync(client);
        var bundle = JsonNode.Parse(await client.GetStringAsync("/api/templates/export?kinds=reports", Ct))!;
        var daily = bundle["reports"]![1]!;

        // An empty list is All, not the dashboard's starting value.
        daily["variables"] = new JsonObject { ["service"] = new JsonArray() };
        var all = await ImportAsync(client, bundle.ToJsonString());
        Assert.Equal([new TemplateChange("variables.service", "api", "[]")], Item(all, ReportItem, "Ops daily").Changes);
        Assert.Equal([], (await ReportsAsync(client)).Single(r => r.Title == "Ops daily").Variables["service"]);

        daily.AsObject().Remove("variables");
        var startingValue = await ImportAsync(client, bundle.ToJsonString());
        Assert.Equal([new TemplateChange("variables.service", "[]", null)], Item(startingValue, ReportItem, "Ops daily").Changes);
        Assert.Empty((await ReportsAsync(client)).Single(r => r.Title == "Ops daily").Variables);
    }

    [Fact]
    public void A_list_of_objects_filled_or_emptied_shows_as_its_items_fields_only()
    {
        var empty = new DashboardTemplate("Ops", Panels: []);
        var full = new DashboardTemplate("Ops", Panels: [new PanelTemplate("Count", "select count(*)", "value", 3, 1)]);
        Assert.DoesNotContain(TemplateService.Diff(empty, full), c => c.Field == "panels");
        Assert.DoesNotContain(TemplateService.Diff(full, empty), c => c.Field == "panels");
        Assert.Contains(new TemplateChange("panels[0].title", "Count", null), TemplateService.Diff(full, empty));
        Assert.Empty(TemplateService.Diff(empty, empty));
        Assert.Equal([new TemplateChange("title", null, "Ops")], TemplateService.Diff(null, empty));

        // A list of values keeps [] as a value: a report's variable set to All.
        var all = new ReportTemplate("R", "dashboard", Variables: new Dictionary<string, IReadOnlyList<string>> { ["env"] = [] });
        Assert.Equal([new TemplateChange("variables.env", null, "[]")], TemplateService.Diff(new ReportTemplate("R", "dashboard"), all));

        // Values with a comma (or a literal []) read as JSON, so different lists never read the same.
        ReportTemplate With(params string[] values) => new("R", "dashboard", Variables: new Dictionary<string, IReadOnlyList<string>> { ["env"] = values });
        Assert.Equal([new TemplateChange("variables.env", "eu, us", "[\"eu, us\"]")], TemplateService.Diff(With("eu", "us"), With("eu, us")));
        Assert.Equal([new TemplateChange("variables.env", "[]", "[\"[]\"]")], TemplateService.Diff(all, With("[]")));
    }

    [Fact]
    public async Task Another_user_of_the_owners_name_is_a_change_of_owner()
    {
        var server = Server();
        var admin = server.CreateAuthenticatedClient();
        await SeedAsync(admin);
        const string Template = """{"kind":"Report","version":1,"spec":{"title":"Mine","kind":"query","format":"csv","intervalMinutes":60,"timeRange":"24h","channels":["Mail"]}}""";
        var first = server.CreateAuthenticatedClient(Role.Editor, "alice");
        await ImportAsync(first, Template);

        // Alice is deleted, and someone else is given her name: the report still reads as the first one.
        var users = (await admin.GetFromJsonAsync<List<UserEndpoints.UserSummary>>("/api/users", Ct))!;
        (await admin.DeleteAsync($"/api/users/{users.Single(u => u.UserName == "alice").Id}", Ct)).EnsureSuccessStatusCode();
        var second = server.CreateAuthenticatedClient(Role.Editor, "alice");
        var result = await ImportAsync(second, Template);
        var item = Item(result, ReportItem, "Mine");
        Assert.Equal("update", item.Action);
        Assert.Equal([new TemplateChange("owner", "alice (a user since deleted or renamed)", "alice")], item.Changes);
        Assert.Equal(new TemplateSummary(0, 1, 0, 0, 0), result.Summary);
    }

    [Fact]
    public async Task A_startup_update_says_when_the_owner_it_keeps_cant_run_the_report()
    {
        var server = Server();
        var admin = server.CreateAuthenticatedClient();
        await SeedAsync(admin);
        const string Template = """{"kind":"Report","version":1,"spec":{"title":"Mine","kind":"query","format":"csv","intervalMinutes":60,"timeRange":"24h","channels":["Mail"],"owner":"admin"}}""";
        await ImportAsync(server.CreateAuthenticatedClient(Role.Editor, "eve"), Template);
        var eve = (await admin.GetFromJsonAsync<List<UserEndpoints.UserSummary>>("/api/users", Ct))!.Single(u => u.UserName == "eve");
        (await admin.PatchAsJsonAsync($"/api/users/{eve.Id}", new { disabled = true }, Ct)).EnsureSuccessStatusCode();

        var errors = new List<TemplateError>();
        var bundle = TemplateDocuments.Parse(Template, "mine.json", errors)!;
        await using var scope = server.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<TemplateService>().ImportAsync(
            bundle, new TemplateImportOptions(Actor: TemplateStartup.Actor, Source: "startup", OwnersFromTemplate: true), Ct);
        var item = Item(result, ReportItem, "Mine");
        Assert.Equal("unchanged", item.Action);
        Assert.Equal(
            [
                "Its owner in the template (admin) is ignored: it reads as eve, and an update keeps its owner.",
                $"It reads as eve, who is no longer an enabled Editor or Admin (an update keeps its owner). {TemplateService.NeedsOwner}",
            ],
            item.Warnings);

        // Without OwnersFromTemplate (and no importer), a template never picks who a report reads as.
        var other = TemplateDocuments.Parse(Template.Replace("Mine", "Theirs", StringComparison.Ordinal), "theirs.json", errors)!;
        var plain = await scope.ServiceProvider.GetRequiredService<TemplateService>().ImportAsync(
            other, new TemplateImportOptions(Actor: TemplateStartup.Actor, Source: "startup"), Ct);
        Assert.Equal(TemplateService.NeedsOwner, Assert.Single(Item(plain, ReportItem, "Theirs").Warnings));
        Assert.Null((await ReportsAsync(admin)).Single(r => r.Title == "Theirs").OwnerName);
    }

    [Fact]
    public async Task Report_references_resolve_by_name_and_what_doesnt_resolve_or_check_is_an_error_on_its_field()
    {
        var client = Server().CreateAuthenticatedClient();
        await SeedAsync(client);
        var bundle = """
            {
              "kind": "Bundle",
              "version": 1,
              "dashboards": [ { "title": "Broken", "panels": [ { "title": "Count", "query": "not a select", "visualization": "chart", "width": 6, "height": 2 } ] } ],
              "reports": [
                { "title": "No board", "kind": "dashboard", "dashboard": "Nowhere", "format": "pdf", "intervalMinutes": 60, "timeRange": "24h", "channels": ["Mail"] },
                { "title": "Broken board", "kind": "dashboard", "dashboard": "broken", "format": "pdf", "intervalMinutes": 60, "timeRange": "24h", "channels": ["Mail"] },
                { "title": "To Slack", "kind": "query", "format": "csv", "intervalMinutes": 60, "timeRange": "24h", "channels": ["slack"] },
                { "title": "No signal", "kind": "query", "signals": ["Nope"], "format": "csv", "intervalMinutes": 60, "timeRange": "24h", "recipients": "a@example.test" },
                { "title": "Mixed", "kind": "query", "dashboard": "Ops", "format": "csv", "intervalMinutes": 60, "timeRange": "24h", "recipients": "a@example.test" },
                { "title": "Bad schedule", "kind": "dashboard", "dashboard": "ops", "variables": { "nope": [] }, "format": "csv", "cron": "never", "timeRange": "24h", "recipients": "a@example.test" },
                { "title": "Fine", "kind": "query", "query": "@Level = 'Error'", "signals": ["errors"], "format": "csv", "intervalMinutes": 60, "timeRange": "24h", "channels": ["MAIL"] }
              ]
            }
            """;
        var result = await ImportAsync(client, bundle, HttpStatusCode.UnprocessableEntity);
        Assert.False(result.Applied);
        Assert.Contains("No dashboard named “Nowhere”", Item(result, ReportItem, "No board").Errors["dashboard"].Single(), StringComparison.Ordinal);
        Assert.Contains("can't be imported", Item(result, ReportItem, "Broken board").Errors["dashboard"].Single(), StringComparison.Ordinal);
        Assert.Contains("email channels only", Item(result, ReportItem, "To Slack").Errors["channels"].Single(), StringComparison.Ordinal);
        Assert.Contains("No signal named “Nope”", Item(result, ReportItem, "No signal").Errors["signals"].Single(), StringComparison.Ordinal);
        Assert.Contains("has no dashboard", Item(result, ReportItem, "Mixed").Errors["dashboard"].Single(), StringComparison.Ordinal);
        var bad = Item(result, ReportItem, "Bad schedule").Errors;
        Assert.Equal(["cron", "format", "variables.nope"], bad.Keys.Order(StringComparer.Ordinal));
        Assert.Empty(Item(result, ReportItem, "Fine").Errors);
        Assert.Empty((await client.GetFromJsonAsync<List<ReportDto>>("/api/reports", Ct))!);
    }

    [Fact]
    public async Task Reports_count_against_the_servers_limit_and_need_email_unless_disabled()
    {
        var client = Server(new Dictionary<string, string> { ["Reports:MaxReports"] = "1" }).CreateAuthenticatedClient();
        await SeedAsync(client);
        static string Report(string title) =>
            $$$"""{"kind":"Report","version":1,"spec":{"title":"{{{title}}}","kind":"query","format":"csv","intervalMinutes":60,"timeRange":"24h","channels":["Mail"]}}""";
        var result = await ImportAsync(client, $"[{Report("One")}, {Report("Two")}]", HttpStatusCode.UnprocessableEntity);
        Assert.Empty(Item(result, ReportItem, "One").Errors);
        Assert.Contains("at most 1 reports", Item(result, ReportItem, "Two").Errors["title"].Single(), StringComparison.Ordinal);

        var noEmail = Server(new Dictionary<string, string> { ["Alerts:Email:Host"] = "" }).CreateAuthenticatedClient();
        var toAddress = Report("One").Replace("\"channels\":[\"Mail\"]", "\"recipients\":\"ops@example.test\"", StringComparison.Ordinal);
        var refused = await ImportAsync(noEmail, toAddress, HttpStatusCode.UnprocessableEntity);
        Assert.Contains("Email isn't set up", Item(refused, ReportItem, "One").Errors["recipients"].Single(), StringComparison.Ordinal);
        var disabled = await ImportAsync(noEmail, toAddress.Replace("\"timeRange\"", "\"enabled\":false,\"timeRange\"", StringComparison.Ordinal));
        Assert.Equal("create", Assert.Single(disabled.Items, i => i.Kind == ReportItem).Action);
    }

    [Fact]
    public async Task Startup_creates_a_report_as_its_templates_owner_or_without_one_and_an_update_keeps_its_owner()
    {
        var data = Folder();
        var folder = Folder();
        Directory.CreateDirectory(Path.Combine(folder, "reports"));
        await File.WriteAllTextAsync(
            Path.Combine(folder, "mail.json"), """{"kind":"Channel","version":1,"spec":{"name":"Mail","kind":"email","recipients":"ops@example.test"}}""", Ct);
        async Task WriteAsync(string title, string? owner, string timeRange = "24h") => await File.WriteAllTextAsync(
            Path.Combine(folder, "reports", $"{TemplateDocuments.Slug(title)}.json"),
            TemplateDocuments.Single(
                TemplateFormat.Report,
                new ReportTemplate(title, "query", Format: "csv", IntervalMinutes: 60, TimeRange: timeRange, Channels: ["Mail"], Owner: owner)),
            Ct);
        await WriteAsync("Alices", "ALICE");
        await WriteAsync("Nobodys", null);
        await WriteAsync("Admins", TellTailFactory.AdminUserName);
        var settings = new Dictionary<string, string>(AlertTests.Settings())
        {
            ["Alerts:Email:Host"] = "localhost",
            ["Alerts:Email:From"] = "telltail@example.test",
            ["Templates:Directory"] = folder,
            ["Templates:ApplyOnStartup"] = "true",
            ["Templates:Strict"] = "true",
        };

        // A fresh environment: nobody exists yet, so every report needs an owner, and a strict apply still starts.
        var first = TellTailFactory.WithDataPath(data, settings);
        _servers.Add(first);
        var admin = first.CreateAuthenticatedClient();
        Assert.All(await ReportsAsync(admin), r => Assert.Null(r.OwnerName));
        (await admin.PostAsJsonAsync("/api/users", new { userName = "alice", password = TellTailFactory.AdminPassword, role = Role.Editor }, Ct)).EnsureSuccessStatusCode();
        (await admin.PostAsJsonAsync("/api/users", new { userName = "viv", password = TellTailFactory.AdminPassword, role = Role.Viewer }, Ct)).EnsureSuccessStatusCode();

        // Its owner exists now: an ownerless report takes them; a Viewer can't own one.
        await File.WriteAllTextAsync(
            Path.Combine(folder, "reports", "viewers.json"),
            TemplateDocuments.Single(TemplateFormat.Report, new ReportTemplate("Viewers", "query", Format: "csv", IntervalMinutes: 60, TimeRange: "24h", Channels: ["Mail"], Owner: "viv")),
            Ct);
        var second = await RestartAsync(first);
        admin = second.CreateAuthenticatedClient();
        var owners = (await ReportsAsync(admin)).ToDictionary(r => r.Title, r => r.OwnerName);
        Assert.Equal("alice", owners["Alices"]);
        Assert.Equal(TellTailFactory.AdminUserName, owners["Admins"]);
        Assert.Null(owners["Nobodys"]);
        Assert.Null(owners["Viewers"]);

        // Someone saves it in the UI: it reads as them, and a changed template keeps that.
        var editor = second.CreateAuthenticatedClient(Role.Editor, "eve");
        var alices = (await ReportsAsync(admin)).Single(r => r.Title == "Alices");
        var save = await editor.PutAsJsonAsync(
            $"/api/reports/{alices.Id}",
            new { title = "Alices", kind = "query", query = "", format = "csv", intervalMinutes = 60, timeRange = "24h", channels = alices.Channels },
            Ct);
        Assert.True(save.IsSuccessStatusCode, await save.Content.ReadAsStringAsync(Ct));
        await WriteAsync("Alices", "alice", timeRange: "7d");
        var third = await RestartAsync(second);
        var saved = (await ReportsAsync(third.CreateAuthenticatedClient())).Single(r => r.Title == "Alices");
        Assert.Equal("7d", saved.TimeRange);
        Assert.Equal("eve", saved.OwnerName);

        // Startup imports are the system's, per object too.
        Assert.Equal(4, await CountAuditAsync(third, AuditActions.ReportCreate, AuditActorType.System));

        async Task<TellTailFactory> RestartAsync(TellTailFactory server)
        {
            await server.DisposeAsync();
            SqliteConnection.ClearAllPools();
            _servers.Remove(server);
            var next = TellTailFactory.WithDataPath(data, settings);
            _servers.Add(next);
            return next;
        }
    }

    [Fact]
    public async Task A_startup_report_without_an_owner_warns_that_it_needs_one()
    {
        var folder = Folder();
        await File.WriteAllTextAsync(
            Path.Combine(folder, "bundle.json"),
            """
            {"kind":"Bundle","version":1,
             "channels":[{"name":"Mail","kind":"email","recipients":"ops@example.test"}],
             "reports":[{"title":"Daily","kind":"query","format":"csv","intervalMinutes":60,"timeRange":"24h","channels":["Mail"],"owner":"ghost"}]}
            """,
            Ct);
        var server = Server();
        await using var scope = server.Services.CreateAsyncScope();
        var errors = new List<TemplateError>();
        var bundle = TemplateDocuments.ReadDirectory(folder, errors)!;
        var result = await scope.ServiceProvider.GetRequiredService<TemplateService>().ImportAsync(
            bundle, new TemplateImportOptions(Actor: TemplateStartup.Actor, Source: folder, OwnersFromTemplate: true), Ct);
        var item = Item(result, ReportItem, "Daily");
        Assert.Equal(
            $"No enabled Editor or Admin is named “ghost” on this server. {TemplateService.NeedsOwner}",
            Assert.Single(item.Warnings));
        Assert.True(result.Applied);

        // Sign-in off: it reads as the server, which works.
        var open = Server(new Dictionary<string, string> { ["Auth:Enabled"] = "false" });
        await using var openScope = open.Services.CreateAsyncScope();
        var openResult = await openScope.ServiceProvider.GetRequiredService<TemplateService>().ImportAsync(
            bundle, new TemplateImportOptions(Actor: TemplateStartup.Actor, Source: folder, OwnersFromTemplate: true), Ct);
        Assert.Empty(Item(openResult, ReportItem, "Daily").Warnings);
    }

    [Fact]
    public void Report_templates_write_to_their_folder_and_read_back_with_sorted_references()
    {
        var bundle = new TemplateBundle(Reports:
        [
            new ReportTemplate(
                "Weekly",
                "dashboard",
                Dashboard: "Ops",
                Variables: new Dictionary<string, IReadOnlyList<string>> { ["zone"] = ["b", "a"], ["Env"] = ["prod"] },
                Format: "pdf",
                Cron: "0 8 * * 1",
                TimeRange: "previous-week",
                Channels: ["b", "A"],
                Enabled: false,
                Owner: "alice"),
        ]);
        var file = Assert.Single(TemplateDocuments.ToFiles(bundle));
        Assert.Equal("reports/weekly.json", file.Path);
        Assert.Contains("\"kind\": \"Report\"", file.Json, StringComparison.Ordinal);

        var errors = new List<TemplateError>();
        var read = Assert.Single(TemplateDocuments.Parse(file.Json, "weekly.json", errors)!.Reports!);
        Assert.Empty(errors);
        Assert.Equal(["A", "b"], read.Channels);
        Assert.Equal(["Env", "zone"], read.Variables!.Keys);
        Assert.Equal(["b", "a"], read.Variables["zone"]);

        TemplateDocuments.Parse("""{"kind":"Report","version":1,"spec":{"title":"X","kind":"query","lastSlot":"2026-01-01"}}""", "x.json", errors);
        Assert.Equal("$.spec.lastSlot", Assert.Single(errors).Path);
    }

    private const string ReportItem = TemplateService.ReportItem;

    /// <summary>
    /// A dashboard report of “Ops” (a variable chosen) to the “Mail” channel, and a disabled query report narrowed by the
    /// “Errors” signal to a recipient; <see cref="SeedAsync"/> first.
    /// </summary>
    private static async Task SeedReportsAsync(HttpClient client)
    {
        var signals = await client.GetFromJsonAsync<List<SignalEndpoints.SignalDto>>("/api/signals", Ct);
        var channels = await client.GetFromJsonAsync<List<AlertChannelEndpoints.ChannelDto>>("/api/alerts/channels", Ct);
        var dashboards = await client.GetFromJsonAsync<List<DashboardEndpoints.DashboardDto>>("/api/dashboards", Ct);
        foreach (var report in new object[]
        {
            new
            {
                title = "Ops daily", kind = "dashboard", dashboardId = dashboards!.Single(d => d.Title == "Ops").Id,
                variables = new Dictionary<string, string[]> { ["service"] = ["api"] },
                format = "pdf", cron = "0 8 * * *", timeZone = "Europe/Berlin", timeRange = "previous-day",
                channels = channels!.Where(c => c.Name == "Mail").Select(c => c.Id).ToArray(),
            },
            new
            {
                title = "Errors weekly", kind = "query", query = "select count(*) group by @Service",
                signals = signals!.Where(s => s.Title == "Errors").Select(s => s.Id).ToArray(),
                format = "csv", intervalMinutes = 10080, timeRange = "7d", recipients = "lead@example.test", enabled = false,
            },
        })
        {
            var response = await client.PostAsJsonAsync("/api/reports", report, Ct);
            Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        }
    }

    private static async Task<List<ReportDto>> ReportsAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<List<ReportDto>>("/api/reports", Ct))!;

    /// <summary>The export with each report's <c>owner</c> left out (an import makes the importer its owner).</summary>
    private static string WithoutOwners(string export)
    {
        var bundle = JsonNode.Parse(export)!;
        foreach (var report in bundle["reports"]!.AsArray())
        {
            report!.AsObject().Remove("owner");
        }

        return bundle.ToJsonString();
    }
}
