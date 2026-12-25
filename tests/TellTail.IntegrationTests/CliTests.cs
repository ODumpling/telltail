extern alias cli;

using System.CommandLine;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using cli::TellTail.Cli;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Data.Users;
using TellTail.Server;
using static TellTail.Server.AccessTokenEndpoints;

namespace TellTail.IntegrationTests;

/// <summary>
/// The <c>telltail</c> command-line client against an in-memory server (API key required for ingest): sign-in and
/// profiles, search and query output, ingest from standard input and files, management round trips, live tail and exit codes.
/// </summary>
public sealed class CliTests(KeyRequiredFactory factory) : IClassFixture<KeyRequiredFactory>, IDisposable
{
    private const string Server = "http://localhost/";

    private readonly HttpClient _admin = factory.CreateAuthenticatedClient();
    private readonly string _folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "telltail-cli-it-" + Guid.NewGuid().ToString("N"))).FullName;
    private readonly Dictionary<string, string> _environment = new(StringComparer.Ordinal) { ["TELLTAIL_SERVER"] = Server };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string ConfigPath => Path.Combine(_folder, "config", "cli.json");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Login_with_a_password_saves_an_access_token_and_logout_revokes_it()
    {
        await _admin.PostAsJsonAsync("/api/users", new { userName = "cli-editor", password = TellTailFactory.AdminPassword, role = Role.Editor }, Ct);

        var login = await RunAsync(["login", "--server", "http://localhost", "--user", "cli-editor"], secrets: [TellTailFactory.AdminPassword]);
        Assert.Equal(0, login.Code);
        Assert.Contains("Signed in to http://localhost/ as cli-editor (Editor)", login.Error, StringComparison.Ordinal);

        var profile = JsonDocument.Parse(await File.ReadAllTextAsync(ConfigPath, Ct)).RootElement;
        Assert.Equal("default", profile.GetProperty("currentProfile").GetString());
        var token = profile.GetProperty("profiles").GetProperty("default").GetProperty("token").GetString()!;
        Assert.StartsWith("ttu_", token, StringComparison.Ordinal);
        Assert.DoesNotContain(token, login.Out + login.Error, StringComparison.Ordinal);
        Assert.Equal("http://localhost/", profile.GetProperty("profiles").GetProperty("default").GetProperty("server").GetString());

        // The profile is used when no server or token is given; the token is named after the machine.
        _environment.Remove("TELLTAIL_SERVER");
        var whoami = await RunAsync(["whoami"]);
        Assert.Equal(0, whoami.Code);
        Assert.Contains("cli-editor (Editor)", whoami.Out, StringComparison.Ordinal);
        var tokens = await Bearer(token).GetFromJsonAsync<List<TokenDto>>("/api/auth/tokens", Ct);
        Assert.Equal("cli on test-box", Assert.Single(tokens!).Name);

        var profiles = await RunAsync(["profiles", "list"]);
        Assert.Contains("* default", profiles.Out, StringComparison.Ordinal);
        Assert.Contains("access token", profiles.Out, StringComparison.Ordinal);
        Assert.DoesNotContain(token, profiles.Out, StringComparison.Ordinal);

        var logout = await RunAsync(["logout"]);
        Assert.Equal(0, logout.Code);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Bearer(token).GetAsync("/api/auth/tokens", Ct)).StatusCode);
        Assert.False(JsonDocument.Parse(await File.ReadAllTextAsync(ConfigPath, Ct)).RootElement.GetProperty("profiles").TryGetProperty("default", out _));
    }

    [Fact]
    public async Task Login_with_a_wrong_password_or_token_exits_with_the_auth_code()
    {
        var wrong = await RunAsync(["login", "--user", TellTailFactory.AdminUserName], secrets: ["not the password"]);
        Assert.Equal(ExitCodes.Auth, wrong.Code);
        Assert.Contains("--token", wrong.Error, StringComparison.Ordinal);

        var token = await RunAsync(["login", "--token", "ttu_not-a-real-token"]);
        Assert.Equal(ExitCodes.Auth, token.Code);
        Assert.False(File.Exists(ConfigPath));
    }

    [Fact]
    public async Task Login_with_a_token_from_standard_input_saves_it_under_a_named_profile()
    {
        var token = await AccessTokenAsync();
        var login = await RunAsync(["login", "--token", "-", "--profile", "work"], stdin: token + "\n");
        Assert.Equal(0, login.Code);
        Assert.Contains("as admin (Admin)", login.Error, StringComparison.Ordinal);

        var config = JsonDocument.Parse(await File.ReadAllTextAsync(ConfigPath, Ct)).RootElement;
        Assert.Equal("work", config.GetProperty("currentProfile").GetString());
        Assert.Equal(token, config.GetProperty("profiles").GetProperty("work").GetProperty("token").GetString());

        // A profile's token isn't sent to another server.
        _environment["TELLTAIL_SERVER"] = "http://elsewhere.invalid/";
        var global = new GlobalOptions();
        var root = new RootCommand { global.Server, global.Token, global.Profile };
        var elsewhere = CliContext.Resolve(Host([], [], TextWriter.Null, TextWriter.Null), global, root.Parse([]));
        Assert.Equal("work", elsewhere.ProfileName);
        Assert.Null(elsewhere.Token);
        _environment["TELLTAIL_SERVER"] = Server;
        Assert.Equal(token, CliContext.Resolve(Host([], [], TextWriter.Null, TextWriter.Null), global, root.Parse([])).Token);
    }

    [Fact]
    public async Task Ingested_lines_are_found_by_search_in_every_output_format()
    {
        var run = Guid.NewGuid().ToString("N");
        var key = await ApiKeyAsync("ingest", "read");
        var lines = new StringBuilder()
            .AppendLine("""{"@t":"2026-12-01T10:00:00Z","@l":"Warning","@mt":"Disk {Disk} is low","Disk":"C"}""")
            .AppendLine("""{"timestamp":"2026-12-01T10:00:01Z","message":"json line","level":"error","user":"ana"}""")
            .AppendLine("2026-12-01T10:00:02Z ERROR plain, \"quoted\" line")
            .AppendLine()
            .ToString();

        var ingest = await RunAsync(["ingest", "--api-key", key, "-p", $"run={run}", "--batch-size", "2"], stdin: lines);
        Assert.Equal(0, ingest.Code);
        Assert.Contains("Sent 3 events", ingest.Error, StringComparison.Ordinal);

        var json = await SearchAsync(key, run, 3);
        var events = json.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement).ToList();
        Assert.Equal(["2026-12-01T10:00:02Z ERROR plain, \"quoted\" line", "json line", "Disk C is low"], events.Select(e => e.GetProperty("message").GetString()));
        Assert.Equal(["Error", "Error", "Warning"], events.Select(e => e.GetProperty("level").GetString()));
        Assert.All(events, e => Assert.Equal(run, e.GetProperty("attributes").GetProperty("run").GetString()));

        var csv = await RunAsync(["search", $"run = '{run}'", "--token", key, "--output", "csv", "--columns", "user,@Id"]);
        var rows = csv.Out.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("timestamp,level,message,user,'@Id", rows[0]); // A spreadsheet would run @Id as a formula.
        Assert.Equal(4, rows.Length);
        Assert.StartsWith("2026-12-01T10:00:02", rows[1], StringComparison.Ordinal);
        Assert.Contains(",Error,\"2026-12-01T10:00:02Z ERROR plain, \"\"quoted\"\" line\",,", rows[1], StringComparison.Ordinal);
        Assert.Contains(",json line,ana,", rows[2], StringComparison.Ordinal);

        var text = await RunAsync(["search", $"run = '{run}'", "--token", key, "--limit", "1"]);
        Assert.Equal("2026-12-01T10:00:02.000Z [ERR] 2026-12-01T10:00:02Z ERROR plain, \"quoted\" line", text.Out.TrimEnd());

        // CLEF output goes back in as is.
        var clef = await RunAsync(["search", $"run = '{run}'", "--token", key, "--output", "clef"]);
        var copy = Guid.NewGuid().ToString("N");
        Assert.Equal(0, (await RunAsync(["ingest", "--api-key", key, "--format", "clef", "-p", $"run={copy}"], stdin: clef.Out)).Code);
        var copied = await SearchAsync(key, copy, 3);
        Assert.Contains("Disk C is low", copied.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Search_pages_through_more_events_than_a_page()
    {
        var run = Guid.NewGuid().ToString("N");
        var key = await ApiKeyAsync("ingest", "read");
        var lines = string.Concat(Enumerable.Range(0, 25).Select(i => $"line {i:00}\n"));
        Assert.Equal(0, (await RunAsync(["ingest", "--api-key", key, "-p", $"run={run}", "--batch-size", "7"], stdin: lines)).Code);

        await SearchAsync(key, run, 25);
        var all = await RunAsync(["search", $"run = '{run}'", "--token", key, "--limit", "0", "--output", "json"], pageSize: 10);
        Assert.Equal(25, all.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries).Distinct().Count());

        var some = await RunAsync(["search", $"run = '{run}'", "--token", key, "--limit", "12"], pageSize: 5);
        Assert.Equal(12, some.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public async Task Search_with_relevance_puts_the_best_word_matches_first()
    {
        var run = Guid.NewGuid().ToString("N");
        var key = await ApiKeyAsync("ingest", "read");
        // Newest last, so time order would put the best match last.
        Assert.Equal(0, (await RunAsync(["ingest", "--api-key", key, "-p", $"run={run}"], stdin: "retry retry retry\nretry once\nno match\n")).Code);
        await SearchAsync(key, run, 3);

        var ranked = await RunAsync(["search", $"run = '{run}' and @Message search 'retry'", "--token", key, "--relevance", "--output", "json"]);
        Assert.Equal(0, ranked.Code);
        Assert.Equal(
            ["retry retry retry", "retry once"],
            ranked.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement.GetProperty("message").GetString()));

        Assert.Equal(ExitCodes.Usage, (await RunAsync(["search", "--token", key, "--relevance", "--limit", "1001"])).Code);
    }

    [Fact]
    public async Task Ingest_reads_files_detects_formats_and_joins_stack_traces()
    {
        var run = Guid.NewGuid().ToString("N");
        var key = await ApiKeyAsync("ingest", "read");
        var file = Path.Combine(_folder, "app.log");
        await File.WriteAllTextAsync(
            file,
            "INFO starting\nERROR failed\nSystem.InvalidOperationException: boom\n   at App.Main()\n{\"message\":\"done\",\"n\":1}\n",
            Ct);
        var other = Path.Combine(_folder, "other.log");
        await File.WriteAllTextAsync(other, "[warn] second file\n", Ct);

        var ingest = await RunAsync(["ingest", file, other, "--api-key", key, "--multiline", "-p", $"run={run}"]);
        Assert.Equal(0, ingest.Code);
        var found = await SearchAsync(key, run, 4);
        var events = found.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement).ToList();
        var messages = events.Select(e => e.GetProperty("message").GetString()).ToList();
        Assert.Contains("ERROR failed\nSystem.InvalidOperationException: boom\n   at App.Main()", messages);
        Assert.Contains("done", messages);
        Assert.Contains("[warn] second file", messages);
        Assert.Equal("Warning", events.Single(e => e.GetProperty("message").GetString() == "[warn] second file").GetProperty("level").GetString());

        // --level sets text events' level.
        var level = Guid.NewGuid().ToString("N");
        Assert.Equal(0, (await RunAsync(["ingest", "--api-key", key, "--level", "debug", "--format", "plain", "-p", $"run={level}"], stdin: "ERROR but debug\n")).Code);
        Assert.Contains("\"level\":\"Debug\"", (await SearchAsync(key, level, 1)).Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ingest_fails_on_a_bad_line_a_user_token_or_a_missing_file()
    {
        var key = await ApiKeyAsync("ingest");
        var bad = await RunAsync(["ingest", "--api-key", key, "--format", "json"], stdin: "{\"message\":\"ok\"}\nnot json\n");
        Assert.Equal(ExitCodes.Invalid, bad.Code);
        Assert.Contains("standard input, line 2", bad.Error, StringComparison.Ordinal);

        // Ingest takes API keys only; an access token alone is refused, with a hint.
        var token = await AccessTokenAsync();
        var refused = await RunAsync(["ingest", "--token", token], stdin: "hello\n");
        Assert.Equal(ExitCodes.Auth, refused.Code);
        Assert.Contains("--api-key", refused.Error, StringComparison.Ordinal);

        var missing = await RunAsync(["ingest", Path.Combine(_folder, "missing.log"), "--api-key", key]);
        Assert.Equal(ExitCodes.Error, missing.Code);
        Assert.Contains("Can't read", missing.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Query_prints_a_table_json_or_csv_and_reports_errors_with_the_position()
    {
        var run = Guid.NewGuid().ToString("N");
        var key = await ApiKeyAsync("ingest", "read");
        Assert.Equal(0, (await RunAsync(["ingest", "--api-key", key, "-p", $"run={run}"], stdin: "ERROR a\nERROR b\nINFO c\n")).Code);
        await SearchAsync(key, run, 3);

        var query = $"select count(*) where run = '{run}' group by @Level order by count(*) desc";
        var table = await RunAsync(["query", query, "--token", key]);
        Assert.True(table.Code == 0, table.Error);
        var lines = table.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(["@Level       count(*)", "Error        2", "Information  1"], lines);

        var csv = await RunAsync(["query", query, "--token", key, "--output", "csv"]);
        Assert.Equal("'@Level,count(*)\r\nError,2\r\nInformation,1\r\n", csv.Out);

        var json = JsonDocument.Parse((await RunAsync(["query", query, "--token", key, "-o", "json"])).Out).RootElement;
        Assert.Equal(2, json.GetProperty("rows").GetArrayLength());

        var invalid = await RunAsync(["query", "select nope(", "--token", key]);
        Assert.Equal(ExitCodes.Invalid, invalid.Code);
        Assert.Contains("Invalid query", invalid.Error, StringComparison.Ordinal);
        Assert.Contains("at character", invalid.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Signals_and_dashboards_round_trip_through_create_get_update_and_delete()
    {
        var token = await AccessTokenAsync();
        var file = Path.Combine(_folder, "signal.json");
        await File.WriteAllTextAsync(file, """{"title":"CLI errors","filter":"@Level = 'Error'"}""", Ct);

        var created = await RunAsync(["signals", "create", "-f", file, "--token", token]);
        Assert.Equal(0, created.Code);
        var id = JsonDocument.Parse(created.Out).RootElement.GetProperty("id").GetInt32();

        var list = await RunAsync(["signals", "list", "--token", token]);
        Assert.Contains("CLI errors", list.Out, StringComparison.Ordinal);
        Assert.StartsWith("ID", list.Out, StringComparison.Ordinal);

        var got = await RunAsync(["signals", "get", id.ToString(System.Globalization.CultureInfo.InvariantCulture), "--token", token]);
        var edited = got.Out.Replace("CLI errors", "CLI errors v2", StringComparison.Ordinal);
        var updated = await RunAsync(["signals", "update", $"{id}", "-f", "-", "--token", token], stdin: edited);
        Assert.Equal(0, updated.Code);
        Assert.Equal("CLI errors v2", JsonDocument.Parse(updated.Out).RootElement.GetProperty("title").GetString());

        Assert.Equal(0, (await RunAsync(["signals", "delete", $"{id}", "--token", token])).Code);
        var gone = await RunAsync(["signals", "get", $"{id}", "--token", token]);
        Assert.Equal(ExitCodes.NotFound, gone.Code);

        var dashboard = await RunAsync(
            ["dashboards", "create", "-f", "-", "--token", token],
            stdin: """{"title":"CLI board","timeRange":"1h","panels":[{"title":"Errors","query":"select count(*) group by time(5m)","visualization":"chart","width":12,"height":2}]}""");
        Assert.Equal(0, dashboard.Code);
        var dashboardId = JsonDocument.Parse(dashboard.Out).RootElement.GetProperty("id").GetInt32();
        Assert.Contains("CLI board", (await RunAsync(["dashboards", "list", "--token", token, "-o", "json"])).Out, StringComparison.Ordinal);
        Assert.Equal(0, (await RunAsync(["dashboards", "delete", $"{dashboardId}", "--token", token])).Code);

        var invalid = await RunAsync(["signals", "create", "-f", "-", "--token", token], stdin: """{"title":"","filter":"@Level ="}""");
        Assert.Equal(ExitCodes.Invalid, invalid.Code);
        var notJson = await RunAsync(["signals", "create", "-f", "-", "--token", token], stdin: "{title:");
        Assert.Equal(ExitCodes.Usage, notJson.Code);
    }

    [Fact]
    public async Task Reports_round_trip_through_create_get_update_send_and_delete()
    {
        // A server with email set up (reports need it), its mail caught.
        var mailer = new FakeReportMailer();
        await using var server = TellTailFactory.With(
            new Dictionary<string, string>
            {
                ["Alerts:Enabled"] = "false",
                ["Reports:Enabled"] = "false",
                ["Alerts:Email:Host"] = "127.0.0.1",
                ["Alerts:Email:From"] = "TellTail <alerts@telltail.test>",
            },
            services => services.AddSingleton<IReportMailer>(mailer));
        var tokenResponse = await server.CreateAuthenticatedClient().PostAsJsonAsync("/api/auth/tokens", new { name = "cli test" }, Ct);
        var token = (await tokenResponse.Content.ReadFromJsonAsync<CreatedToken>(Ct))!.Token;
        async Task<(int Code, string Out, string Error)> Run(string[] args, string? stdin = null)
        {
            var output = new StringWriter();
            var error = new StringWriter();
            var host = Host(stdin is null ? [] : Encoding.UTF8.GetBytes(stdin), [], output, error, handler: server.Server.CreateHandler());
            return (await CliApp.RunAsync([.. args, "--token", token], host, Ct), output.ToString(), error.ToString());
        }

        var created = await Run(
            ["reports", "create", "-f", "-"],
            """{"title":"CLI errors","kind":"query","query":"@Level = 'Error'","format":"csv","intervalMinutes":60,"timeRange":"1h","recipients":"ops@example.com"}""");
        Assert.True(created.Code == 0, created.Error);
        var id = JsonDocument.Parse(created.Out).RootElement.GetProperty("id").GetInt32();

        var list = await Run(["reports", "list"]);
        Assert.StartsWith("ID", list.Out, StringComparison.Ordinal);
        Assert.Contains("CLI errors", list.Out, StringComparison.Ordinal);
        Assert.Contains("query (csv)", list.Out, StringComparison.Ordinal);

        // What get prints, update takes back (its version guards against a save in between).
        var got = await Run(["reports", "get", $"{id}"]);
        var updated = await Run(["reports", "update", $"{id}", "-f", "-"], got.Out.Replace("CLI errors", "CLI errors v2", StringComparison.Ordinal));
        Assert.True(updated.Code == 0, updated.Error);
        Assert.Equal("CLI errors v2", JsonDocument.Parse(updated.Out).RootElement.GetProperty("title").GetString());
        var stale = await Run(["reports", "update", $"{id}", "-f", "-"], got.Out);
        Assert.NotEqual(0, stale.Code);

        var sent = await Run(["reports", "send", $"{id}"]);
        Assert.True(sent.Code == 0, sent.Error);
        Assert.Equal("sent", JsonDocument.Parse(sent.Out).RootElement.GetProperty("status").GetString());
        Assert.Equal("ops@example.com", Assert.Single(mailer.Messages).To.ToString());

        // Send now that doesn't reach everyone exits 1, with how it went.
        mailer.Failing["recipients"] = "mailbox full";
        var failed = await Run(["reports", "send", $"{id}"]);
        Assert.Equal(ExitCodes.Error, failed.Code);
        Assert.Equal("failed", JsonDocument.Parse(failed.Out).RootElement.GetProperty("status").GetString());

        Assert.Equal(0, (await Run(["reports", "delete", $"{id}"])).Code);
        Assert.Equal(ExitCodes.NotFound, (await Run(["reports", "get", $"{id}"])).Code);
    }

    [Fact]
    public async Task Rollups_are_created_listed_rebuilt_and_deleted()
    {
        var token = await AccessTokenAsync();

        var created = await RunAsync(
            ["rollups", "create", "-f", "-", "--token", token], stdin: """{"name":"Levels","query":"select count(*) group by @Level","interval":"5m"}""");
        Assert.Equal(0, created.Code);
        var id = JsonDocument.Parse(created.Out).RootElement.GetProperty("id").GetInt32();

        var list = await RunAsync(["rollups", "list", "--token", token]);
        Assert.StartsWith("ID", list.Out, StringComparison.Ordinal);
        Assert.Contains("INTERVAL", list.Out, StringComparison.Ordinal);
        Assert.Contains("Levels", list.Out, StringComparison.Ordinal);
        Assert.Contains("select count(*) group by @Level", list.Out, StringComparison.Ordinal);

        var rebuilt = await RunAsync(["rollups", "rebuild", $"{id}", "--token", token]);
        Assert.Equal(0, rebuilt.Code);
        Assert.Contains($"Rebuilding rollup {id}", rebuilt.Error, StringComparison.Ordinal);
        Assert.Equal(ExitCodes.NotFound, (await RunAsync(["rollups", "rebuild", "999", "--token", token])).Code);

        var invalid = await RunAsync(
            ["rollups", "create", "-f", "-", "--token", token], stdin: """{"name":"P95","query":"select percentile(Elapsed, 95)","interval":"5m"}""");
        Assert.Equal(ExitCodes.Invalid, invalid.Code);

        Assert.Equal(0, (await RunAsync(["rollups", "delete", $"{id}", "--token", token])).Code);
        Assert.Equal(ExitCodes.NotFound, (await RunAsync(["rollups", "get", $"{id}", "--token", token])).Code);
    }

    [Fact]
    public async Task Templates_export_to_a_directory_and_import_back_with_a_dry_run_first()
    {
        var token = await AccessTokenAsync();
        (await _admin.PostAsJsonAsync("/api/signals", new { title = "CLI template", filter = "@Level = 'Error'" }, Ct)).EnsureSuccessStatusCode();
        var dir = Path.Combine(_folder, "templates");
        Directory.CreateDirectory(Path.Combine(dir, "signals"));
        await File.WriteAllTextAsync(Path.Combine(dir, "signals", "deleted-since.json"), "{}", Ct);

        var export = await RunAsync(["templates", "export", "--dir", dir, "--kind", "signals", "--token", token]);
        Assert.Equal(0, export.Code);
        var file = Path.Combine(dir, "signals", "cli-template.json");
        Assert.Contains("\"kind\": \"Signal\"", await File.ReadAllTextAsync(file, Ct), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(dir, "signals", "deleted-since.json")));
        Assert.False(Directory.Exists(Path.Combine(dir, "dashboards")));

        var bundle = await RunAsync(["templates", "export", "--token", token]);
        Assert.StartsWith("{\n  \"kind\": \"Bundle\",", bundle.Out, StringComparison.Ordinal);

        await File.WriteAllTextAsync(file, (await File.ReadAllTextAsync(file, Ct)).Replace("@Level = 'Error'", "@Level = 'Fatal'", StringComparison.Ordinal), Ct);
        var plan = await RunAsync(["templates", "import", dir, "--dry-run", "--token", token]);
        Assert.Equal(0, plan.Code);
        Assert.Matches(@"update\s+signal\s+CLI template\s+filter", plan.Out);
        Assert.Contains("Dry run: 0 to create, 1 to update", plan.Error, StringComparison.Ordinal);
        Assert.Contains(await Signals(), s => s is { Title: "CLI template", Filter: "@Level = 'Error'" });

        var applied = await RunAsync(["templates", "import", file, "--token", token]);
        Assert.Equal(0, applied.Code);
        Assert.Contains("Applied: 0 created, 1 updated", applied.Error, StringComparison.Ordinal);
        Assert.Contains(await Signals(), s => s is { Title: "CLI template", Filter: "@Level = 'Fatal'" });

        // Problems are reported before anything is sent (naming the file), or by the server for each object (nothing saved).
        var broken = Path.Combine(_folder, "broken.json");
        await File.WriteAllTextAsync(broken, """{"kind":"Signal","version":1,"spec":{"title":"No filter"}}""", Ct);
        var invalid = await RunAsync(["templates", "import", broken, "--token", token]);
        Assert.Equal(ExitCodes.Invalid, invalid.Code);
        Assert.Contains("broken.json", invalid.Error, StringComparison.Ordinal);

        var refused = await RunAsync(
            ["templates", "import", "-", "--token", token],
            stdin: """{"kind":"AlertRule","version":1,"spec":{"title":"CLI rule","query":"count","operator":">","threshold":1,"window":"5m","interval":"1m","channels":["No such channel"]}}""");
        Assert.Equal(ExitCodes.Invalid, refused.Code);
        Assert.Contains("error: alert \"CLI rule\": channels: No channel named", refused.Error, StringComparison.Ordinal);
        Assert.Contains("Not applied: 1 invalid. Nothing was saved.", refused.Error, StringComparison.Ordinal);

        async Task<List<SignalEndpoints.SignalDto>> Signals() => (await _admin.GetFromJsonAsync<List<SignalEndpoints.SignalDto>>("/api/signals", Ct))!;
    }

    [Fact]
    public async Task Templates_export_reports_to_their_folder_and_import_them_as_the_caller()
    {
        var token = await AccessTokenAsync();
        var created = await _admin.PostAsJsonAsync(
            "/api/reports",
            new { title = "CLI report", kind = "query", query = "", format = "csv", intervalMinutes = 60, timeRange = "24h", recipients = "ops@telltail.test", enabled = false },
            Ct);
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        var dir = Path.Combine(_folder, "report-templates");

        var export = await RunAsync(["templates", "export", "--dir", dir, "--kind", "reports", "--token", token]);
        Assert.Equal(0, export.Code);
        var file = Path.Combine(dir, "reports", "cli-report.json");
        Assert.Contains("\"kind\": \"Report\"", await File.ReadAllTextAsync(file, Ct), StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(dir, "signals")));

        await File.WriteAllTextAsync(file, (await File.ReadAllTextAsync(file, Ct)).Replace("\"24h\"", "\"7d\"", StringComparison.Ordinal), Ct);
        var plan = await RunAsync(["templates", "import", dir, "--dry-run", "--token", token]);
        Assert.Equal(0, plan.Code);
        Assert.Matches(@"update\s+report\s+CLI report\s+timeRange", plan.Out);
        Assert.Contains("Dry run: 0 to create, 1 to update", plan.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Templates_export_rollups_to_their_own_folder_and_import_them_back()
    {
        var token = await AccessTokenAsync();
        (await _admin.PostAsJsonAsync("/api/rollups", new { name = "Levels", query = "select count(*) group by @Level", interval = "5m", retainDays = 30 }, Ct)).EnsureSuccessStatusCode();
        var dir = Path.Combine(_folder, "rollup-templates");

        var export = await RunAsync(["templates", "export", "--dir", dir, "--kind", "rollups", "--token", token]);
        Assert.Equal(0, export.Code);
        var file = Path.Combine(dir, "rollups", "levels.json");
        var text = await File.ReadAllTextAsync(file, Ct);
        Assert.Contains("\"kind\": \"Rollup\"", text, StringComparison.Ordinal);
        Assert.Contains("\"retainDays\": 30", text, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(dir, "signals")));

        await File.WriteAllTextAsync(file, text.Replace("\"5m\"", "\"1h\"", StringComparison.Ordinal), Ct);
        var plan = await RunAsync(["templates", "import", dir, "--dry-run", "--token", token]);
        Assert.Equal(0, plan.Code);
        Assert.Matches(@"update\s+rollup\s+Levels\s+interval", plan.Out);
        Assert.Contains("buckets are built again", plan.Out, StringComparison.Ordinal);

        var list = await RunAsync(["rollups", "list", "--token", token]);
        Assert.Contains("MANAGED", list.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Api_keys_are_created_from_options_listed_and_revoked()
    {
        var token = await AccessTokenAsync();
        var created = await RunAsync(["apikeys", "create", "--title", "cli key", "--permission", "ingest", "--permission", "read", "--property", "team=ops", "--token", token]);
        Assert.Equal(0, created.Code);
        var body = JsonDocument.Parse(created.Out).RootElement;
        var secret = body.GetProperty("token").GetString()!;
        var id = body.GetProperty("apiKey").GetProperty("id").GetInt32();
        Assert.Equal(["ingest", "read"], body.GetProperty("apiKey").GetProperty("permissions").EnumerateArray().Select(p => p.GetString()));
        Assert.Equal("ops", body.GetProperty("apiKey").GetProperty("appliedProperties").GetProperty("team").GetString());

        var list = await RunAsync(["apikeys", "list", "--token", token]);
        Assert.Contains("cli key", list.Out, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, list.Out, StringComparison.Ordinal);
        Assert.Equal(0, (await RunAsync(["apikeys", "get", $"{id}", "--token", token])).Code);
        Assert.Equal(ExitCodes.NotFound, (await RunAsync(["apikeys", "get", "999999", "--token", token])).Code);

        Assert.Equal(0, (await RunAsync(["apikeys", "revoke", $"{id}", "--token", token])).Code);
        Assert.Equal(ExitCodes.Auth, (await RunAsync(["search", "--token", secret])).Code);
    }

    [Fact]
    public async Task Public_api_keys_are_created_with_their_origins_and_rate_limits()
    {
        var token = await AccessTokenAsync();
        var created = await RunAsync(
        [
            "apikeys", "create", "--title", "web shop", "--origin", "https://shop.example.com", "--origin", "https://*.shop.example.com",
            "--requests-per-minute", "600", "--client-requests-per-minute", "30", "--token", token,
        ]);
        Assert.Equal(0, created.Code);
        var key = JsonDocument.Parse(created.Out).RootElement.GetProperty("apiKey");
        Assert.True(key.GetProperty("public").GetBoolean());
        Assert.Equal(["https://shop.example.com", "https://*.shop.example.com"], key.GetProperty("allowedOrigins").EnumerateArray().Select(o => o.GetString()));
        Assert.Equal(600, key.GetProperty("requestsPerMinute").GetInt32());
        Assert.Equal(30, key.GetProperty("clientRequestsPerMinute").GetInt32());

        var secret = await RunAsync(["apikeys", "create", "--title", "server", "--requests-per-minute", "600", "--token", token]);
        Assert.Equal(ExitCodes.Usage, secret.Code);
        Assert.Contains("--origin", secret.Error, StringComparison.Ordinal);

        var shared = await RunAsync(["apikeys", "create", "--title", "pages", "--origin", "https://*.github.io", "--token", token]);
        Assert.Equal(ExitCodes.Invalid, shared.Code);
        Assert.Contains("shared", shared.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Exit_codes_tell_usage_auth_and_role_failures_apart()
    {
        Assert.Equal(ExitCodes.Usage, (await RunAsync(["search", "--no-such-option"])).Code);
        Assert.Equal(ExitCodes.Usage, (await RunAsync(["search", "--range", "soon"])).Code);
        _environment.Remove("TELLTAIL_SERVER");
        var noServer = await RunAsync(["search"]);
        Assert.Equal(ExitCodes.Usage, noServer.Code);
        Assert.Contains("--server", noServer.Error, StringComparison.Ordinal);
        _environment["TELLTAIL_SERVER"] = Server;

        Assert.Equal(ExitCodes.Auth, (await RunAsync(["signals", "list"])).Code);
        Assert.Equal(ExitCodes.Auth, (await RunAsync(["search", "--token", "ttu_revoked"])).Code);

        var viewer = factory.CreateAuthenticatedClient(Role.Viewer, "cli-viewer");
        var created = await viewer.PostAsJsonAsync("/api/auth/tokens", new { name = "viewer" }, Ct);
        var viewerToken = (await created.Content.ReadFromJsonAsync<CreatedToken>(Ct))!.Token;
        var forbidden = await RunAsync(["signals", "create", "-f", "-", "--token", viewerToken], stdin: """{"title":"x","filter":"@Level = 'Error'"}""");
        Assert.Equal(ExitCodes.Auth, forbidden.Code);
        Assert.Contains("isn't allowed", forbidden.Error, StringComparison.Ordinal);
        Assert.Equal(0, (await RunAsync(["signals", "list", "--token", viewerToken])).Code);
    }

    [Fact]
    public async Task Tail_prints_events_as_they_arrive_until_cancelled()
    {
        var run = Guid.NewGuid().ToString("N");
        var key = await ApiKeyAsync("ingest", "read");
        var output = new LockedWriter();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var host = Host([], [], output, new StringWriter());
        var tail = CliApp.RunAsync(["tail", $"run = '{run}'", "--token", key, "--output", "json"], host, stop.Token);

        // The subscription starts asynchronously: send until one arrives.
        for (var i = 0; !output.ToString().Contains("tailed", StringComparison.Ordinal); i++)
        {
            Assert.True(i < 100, "No event arrived through tail.");
            Assert.False(tail.IsCompleted, "tail ended early.");
            Assert.Equal(0, (await RunAsync(["ingest", "--api-key", key, "-p", $"run={run}"], stdin: $"tailed {i}\n")).Code);
            Assert.Equal(0, (await RunAsync(["ingest", "--api-key", key, "-p", "run=other"], stdin: "not tailed\n")).Code);
            await Task.Delay(100, Ct);
        }

        await stop.CancelAsync();
        Assert.Equal(0, await tail);
        Assert.DoesNotContain("not tailed", output.ToString(), StringComparison.Ordinal);
        Assert.Contains(run, output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tail_with_an_invalid_filter_or_token_fails()
    {
        var key = await ApiKeyAsync("read");
        Assert.Equal(ExitCodes.Invalid, (await RunAsync(["tail", "@Level =", "--token", key])).Code);
        Assert.Equal(ExitCodes.Auth, (await RunAsync(["tail", "--token", "ttu_not-a-token"])).Code);
    }

    [Fact]
    public async Task Tail_goes_through_the_clis_handler_and_never_follows_a_redirect()
    {
        var redirects = new RedirectHandler();
        var error = new StringWriter();
        var host = new CliHost
        {
            Out = TextWriter.Null,
            Error = error,
            GetEnvironmentVariable = name => _environment.GetValueOrDefault(name),
            DefaultConfigPath = ConfigPath,
            CreateHandler = () => redirects,
        };

        Assert.Equal(ExitCodes.Error, await CliApp.RunAsync(["tail", "--token", "ttu_secret"], host, Ct));
        Assert.Equal(["http://localhost/hubs/tail/negotiate"], redirects.Requests.Select(u => u.GetLeftPart(UriPartial.Path)).Distinct());
        Assert.Contains("can't connect", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ingest_sends_slow_input_before_it_ends_and_what_it_holds_on_ctrl_c()
    {
        var run = Guid.NewGuid().ToString("N");
        var key = await ApiKeyAsync("ingest", "read");
        var stdin = new System.IO.Pipelines.Pipe();
        var error = new LockedWriter();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var host = Host([], [], TextWriter.Null, error, openStdin: () => stdin.Reader.AsStream());
        var ingest = CliApp.RunAsync(
            ["ingest", "--api-key", key, "--multiline", "--flush-interval", "0.2s", "-p", $"run={run}"], host, stop.Token);

        // tail -f: a line, and the input stays open. It arrives within the flush interval, not once 1000 lines are read.
        await stdin.Writer.WriteAsync(Encoding.UTF8.GetBytes("first slow line\n"), Ct);
        Assert.Contains("first slow line", (await SearchAsync(key, run, 1)).Out, StringComparison.Ordinal);
        Assert.False(ingest.IsCompleted);

        // Ctrl+C sends what is held: here a --multiline event still collecting lines (it would wait for the next line).
        await stdin.Writer.WriteAsync(Encoding.UTF8.GetBytes("ERROR boom\n   at App.Main()\n"), Ct);
        await Task.Delay(50, Ct);
        await stop.CancelAsync();
        Assert.Equal(ExitCodes.Interrupted, await ingest.WaitAsync(TimeSpan.FromSeconds(20), Ct));
        Assert.Contains("Interrupted: sent 2 events", error.ToString(), StringComparison.Ordinal);
        Assert.Contains("ERROR boom\\n   at App.Main()", (await SearchAsync(key, run, 2)).Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ingest_on_ctrl_c_sends_held_events_even_with_a_long_flush_interval()
    {
        var run = Guid.NewGuid().ToString("N");
        var key = await ApiKeyAsync("ingest", "read");
        var stdin = new System.IO.Pipelines.Pipe();
        var error = new LockedWriter();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var host = Host([], [], TextWriter.Null, error, openStdin: () => stdin.Reader.AsStream());
        var ingest = CliApp.RunAsync(["ingest", "--api-key", key, "--flush-interval", "1h", "-p", $"run={run}"], host, stop.Token);

        await stdin.Writer.WriteAsync(Encoding.UTF8.GetBytes("one\ntwo\nthree\n"), Ct);
        await Task.Delay(300, Ct);
        await stop.CancelAsync();
        Assert.Equal(ExitCodes.Interrupted, await ingest.WaitAsync(TimeSpan.FromSeconds(20), Ct));
        Assert.Contains("Interrupted: sent 3 events", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("not sent", error.ToString(), StringComparison.Ordinal);
        await SearchAsync(key, run, 3);
        Assert.Equal(ExitCodes.Usage, (await RunAsync(["ingest", "--flush-interval", "soon"])).Code);
    }

    [Fact]
    public async Task Ingest_on_ctrl_c_after_a_split_resends_only_the_unsent_part()
    {
        // 413 for the batch of 4; its first half is taken, the second half's request hangs until Ctrl+C.
        var server = new IngestHandler(tooLarge: [1], block: [3]);
        var stdin = new System.IO.Pipelines.Pipe();
        var error = new LockedWriter();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var host = Host([], [], TextWriter.Null, error, openStdin: () => stdin.Reader.AsStream(), handler: server);
        var ingest = CliApp.RunAsync(["ingest", "--api-key", "tt_x", "--batch-size", "4", "--flush-interval", "1h"], host, stop.Token);

        await stdin.Writer.WriteAsync(Encoding.UTF8.GetBytes("a1\nb2\nc3\nd4\n"), Ct);
        await server.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        await stop.CancelAsync();
        Assert.Equal(ExitCodes.Interrupted, await ingest.WaitAsync(TimeSpan.FromSeconds(20), Ct));

        Assert.Equal([["a1", "b2"], ["c3", "d4"]], server.Taken);
        Assert.Contains("Interrupted: sent 4 events", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("not sent", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ingest_on_ctrl_c_skips_a_line_that_isnt_json_and_sends_the_rest()
    {
        // The first request hangs until Ctrl+C, while more lines (one not JSON) wait to be sent.
        var server = new IngestHandler(tooLarge: [], block: [1]);
        var stdin = new System.IO.Pipelines.Pipe();
        var error = new LockedWriter();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var host = Host([], [], TextWriter.Null, error, openStdin: () => stdin.Reader.AsStream(), handler: server);
        var ingest = CliApp.RunAsync(["ingest", "--api-key", "tt_x", "--format", "json", "--batch-size", "1"], host, stop.Token);

        await stdin.Writer.WriteAsync(Encoding.UTF8.GetBytes("{\"message\":\"m1\"}\n"), Ct);
        await server.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        await stdin.Writer.WriteAsync(Encoding.UTF8.GetBytes("not json\n{\"message\":\"m3\"}\n{\"message\":\"m4\"}\n"), Ct);
        await Task.Delay(300, Ct);
        await stop.CancelAsync();
        Assert.Equal(ExitCodes.Interrupted, await ingest.WaitAsync(TimeSpan.FromSeconds(20), Ct));

        Assert.Equal([["m1"], ["m3"], ["m4"]], server.Taken);
        Assert.Contains("standard input, line 2: not JSON", error.ToString(), StringComparison.Ordinal);
        Assert.Contains("Interrupted: sent 3 events", error.ToString(), StringComparison.Ordinal);
        Assert.Contains("1 not sent", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Text_and_table_output_show_control_characters_instead_of_running_them()
    {
        var run = Guid.NewGuid().ToString("N");
        var key = await ApiKeyAsync("ingest", "read");
        var line = JsonSerializer.Serialize(new { message = "red \u001b[31mtext\u0007 c1\u009b bidi\u202e zw\u200b\u2060\ufeff sep\u2028\r\nnext\tline\n2026-12-06T10:00:00.000Z [ERR] forged", exception = "Boom\u001b]0;title\u0007\n   at Forged()", run });
        Assert.Equal(0, (await RunAsync(["ingest", "--api-key", key, "--format", "json"], stdin: line + "\n")).Code);
        await SearchAsync(key, run, 1);

        var text = await RunAsync(["search", $"run = '{run}'", "--token", key]);
        Assert.Equal(0, text.Code);
        Assert.Contains(@"red \u001b[31mtext\u0007 c1\u009b bidi\u202e zw\u200b\u2060\ufeff sep\u2028" + "\n  next\tline\n  2026-12-06T10:00:00.000Z [ERR] forged", text.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("\n2026-12-06T10:00:00.000Z [ERR] forged", text.Out, StringComparison.Ordinal);
        Assert.Contains(@"  Boom\u001b]0;title\u0007" + "\n     at Forged()", text.Out, StringComparison.Ordinal);
        Assert.DoesNotContain(text.Out, c => c is '\u001b' or '\u0007' or '\u009b' or '\u202e' or '\u200b' or '\u2060' or '\ufeff' or '\u2028');

        // JSON keeps the data as it is.
        Assert.Contains(@"\u001b[31m", (await RunAsync(["search", $"run = '{run}'", "--token", key, "-o", "json"])).Out, StringComparison.OrdinalIgnoreCase);

        var table = new StringWriter();
        Table.Write(table, ["name\u001b"], [["a\u001b[2Jb\tc\u009b"]]);
        Assert.Equal("name\\u001b\na\\u001b[2Jb\\u0009c\\u009b\n", table.ToString().ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task Server_messages_in_errors_are_escaped()
    {
        var error = new StringWriter();
        var host = new CliHost
        {
            Out = TextWriter.Null,
            Error = error,
            GetEnvironmentVariable = name => _environment.GetValueOrDefault(name),
            DefaultConfigPath = ConfigPath,
            CreateHandler = () => new ProblemHandler("""{"title":"Bad \u001b[2J title","detail":"line\nforged","errors":{"name":["x\u0007"]}}"""),
        };

        Assert.Equal(ExitCodes.Invalid, await CliApp.RunAsync(["signals", "list", "--token", "ttu_x"], host, Ct));
        var text = error.ToString();
        Assert.Contains(@"Bad \u001b[2J title line\u000aforged", text, StringComparison.Ordinal);
        Assert.Contains(@"name: x\u0007", text, StringComparison.Ordinal);
        Assert.DoesNotContain(text, c => c is '\u001b' or '\u0007');
    }

    [Fact]
    public async Task A_field_error_that_is_the_detail_is_printed_once()
    {
        var error = new StringWriter();
        var host = new CliHost
        {
            Out = TextWriter.Null,
            Error = error,
            GetEnvironmentVariable = name => _environment.GetValueOrDefault(name),
            DefaultConfigPath = ConfigPath,
            CreateHandler = () => new ProblemHandler(
                """{"title":"Signals and filter too large","detail":"Too large: select fewer.","code":"signals_too_large","errors":{"signals":["Too large: select fewer."],"other":["Else."]}}"""),
        };

        Assert.Equal(ExitCodes.Invalid, await CliApp.RunAsync(["signals", "list", "--token", "ttu_x"], host, Ct));
        var text = error.ToString();
        Assert.Equal(2, text.Split("Too large: select fewer.").Length);
        Assert.Contains("other: Else.", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Login_with_a_user_ignores_the_token_environment_and_asks_for_a_token_on_a_terminal()
    {
        await _admin.PostAsJsonAsync("/api/users", new { userName = "cli-env", password = TellTailFactory.AdminPassword, role = Role.Viewer }, Ct);
        _environment["TELLTAIL_TOKEN"] = "ttu_from-the-environment";

        var login = await RunAsync(["login", "--user", "cli-env"], secrets: [TellTailFactory.AdminPassword]);
        Assert.Equal(0, login.Code);
        Assert.Contains("TELLTAIL_TOKEN is ignored", login.Error, StringComparison.Ordinal);
        Assert.Contains("as cli-env (Viewer)", login.Error, StringComparison.Ordinal);
        Assert.Equal(ExitCodes.Usage, (await RunAsync(["login", "--user", "cli-env", "--token", "ttu_x"])).Code);
        _environment.Remove("TELLTAIL_TOKEN");

        // `--token -` on a terminal asks without echo (never on the command line, so never in shell history).
        var token = await AccessTokenAsync();
        var prompted = await RunAsync(["login", "--token", "-", "--profile", "prompted"], secrets: [token]);
        Assert.Equal(0, prompted.Code);
        Assert.Equal(token, JsonDocument.Parse(await File.ReadAllTextAsync(ConfigPath, Ct)).RootElement
            .GetProperty("profiles").GetProperty("prompted").GetProperty("token").GetString());
    }

    [Fact]
    public async Task Login_revokes_the_new_token_when_the_profile_cannot_be_saved()
    {
        await _admin.PostAsJsonAsync("/api/users", new { userName = "cli-unsaved", password = TellTailFactory.AdminPassword, role = Role.Viewer }, Ct);
        var blocker = Path.Combine(_folder, "not-a-folder");
        await File.WriteAllTextAsync(blocker, "", Ct);
        _environment["TELLTAIL_CONFIG"] = Path.Combine(blocker, "cli.json");

        var login = await RunAsync(["login", "--user", "cli-unsaved"], secrets: [TellTailFactory.AdminPassword]);
        Assert.Equal(ExitCodes.Error, login.Code);
        Assert.Contains("Can't save the profile", login.Error, StringComparison.Ordinal);
        Assert.Contains("The new access token was revoked.", login.Error, StringComparison.Ordinal);
        var id = (await _admin.GetFromJsonAsync<List<UserEndpoints.UserSummary>>("/api/users", Ct))!.Single(u => u.UserName == "cli-unsaved").Id;
        Assert.Empty((await _admin.GetFromJsonAsync<List<TokenDto>>($"/api/users/{id}/tokens", Ct))!);
    }

    [Fact]
    public void Profiles_file_is_written_through_a_new_owner_only_temporary_file()
    {
        var path = Path.Combine(_folder, "saved", "cli.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".tmp", "left over");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path + ".tmp", (UnixFileMode)0b110_110_110);
        }

        var config = new CliConfig { CurrentProfile = "default" };
        config.Profiles["default"] = new CliProfile { Server = Server, Token = "ttu_secret" };
        config.Save(path);

        Assert.False(File.Exists(path + ".tmp"));
        Assert.Equal("ttu_secret", CliConfig.Load(path).Profiles["default"].Token);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }
    }

    /// <summary>Searches (JSON lines, newest first) until <paramref name="expected"/> events of the run are found.</summary>
    private async Task<(int Code, string Out, string Error)> SearchAsync(string key, string run, int expected)
    {
        for (var attempt = 0; ; attempt++)
        {
            var result = await RunAsync(["search", $"run = '{run}'", "--token", key, "--output", "json", "--limit", "0"]);
            Assert.Equal(0, result.Code);
            if (result.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length >= expected || attempt >= 50)
            {
                return result;
            }

            await Task.Delay(100, Ct);
        }
    }

    private async Task<(int Code, string Out, string Error)> RunAsync(string[] args, string? stdin = null, string[]? secrets = null, int pageSize = 1000)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var host = Host(stdin is null ? [] : Encoding.UTF8.GetBytes(stdin), secrets ?? [], output, error, pageSize);
        var code = await CliApp.RunAsync(args, host, Ct);
        return (code, output.ToString(), error.ToString());
    }

    private CliHost Host(
        byte[] stdin, string[] secrets, TextWriter output, TextWriter error, int pageSize = 1000, Func<Stream>? openStdin = null, HttpMessageHandler? handler = null)
    {
        var answers = new Queue<string>(secrets);
        return new CliHost
        {
            Out = output,
            Error = error,
            OpenStandardInput = openStdin ?? (() => new MemoryStream(stdin)),
            IsInputRedirected = () => openStdin is not null || stdin.Length > 0,
            GetEnvironmentVariable = name => _environment.GetValueOrDefault(name),
            DefaultConfigPath = ConfigPath,
            CreateHandler = () => handler ?? factory.Server.CreateHandler(),
            ConfigureHub = options =>
            {
                options.Transports = HttpTransportType.LongPolling;
                options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
            },
            Prompt = _ => null,
            PromptSecret = _ => answers.TryDequeue(out var answer) ? answer : null,
            MachineName = "test-box",
            SearchPageSize = pageSize,
        };
    }

    private async Task<string> ApiKeyAsync(params string[] permissions)
    {
        var response = await _admin.PostAsJsonAsync("/api/apikeys", new { title = "cli", permissions }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ApiKeyEndpoints.CreatedApiKey>(Ct))!.Token;
    }

    private async Task<string> AccessTokenAsync()
    {
        var response = await _admin.PostAsJsonAsync("/api/auth/tokens", new { name = "cli test" }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CreatedToken>(Ct))!.Token;
    }

    private HttpClient Bearer(string token)
    {
        var client = factory.CreateClient(new() { HandleCookies = false });
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    /// <summary>Answers every request with a redirect elsewhere, and records what it was asked.</summary>
    private sealed class RedirectHandler : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests)
            {
                Requests.Add(request.RequestUri!);
            }

            var response = new HttpResponseMessage(HttpStatusCode.Found) { RequestMessage = request };
            response.Headers.Location = new Uri("http://elsewhere.invalid/steal");
            return Task.FromResult(response);
        }
    }

    /// <summary>Answers every request with a 400 problem of <paramref name="json"/>.</summary>
    private sealed class ProblemHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                RequestMessage = request,
                Content = new StringContent(json, Encoding.UTF8, "application/problem+json"),
            });
    }

    /// <summary>
    /// An ingest endpoint: request numbers (from 1) in <paramref name="tooLarge"/> get 413, those in <paramref name="block"/>
    /// hang until cancelled, the rest are taken (<see cref="Taken"/>: each request's event messages).
    /// </summary>
    private sealed class IngestHandler(int[] tooLarge, int[] block) : HttpMessageHandler
    {
        private int _requests;

        public List<string[]> Taken { get; } = [];

        public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var number = Interlocked.Increment(ref _requests);
            if (tooLarge.Contains(number))
            {
                return new HttpResponseMessage(HttpStatusCode.RequestEntityTooLarge) { RequestMessage = request };
            }

            if (block.Contains(number))
            {
                Blocked.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            lock (Taken)
            {
                Taken.Add([.. body.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement.GetProperty("@m").GetString()!)]);
            }

            return new HttpResponseMessage(HttpStatusCode.Created) { RequestMessage = request };
        }
    }

    /// <summary>Output written by a running command (tail) and read by the test meanwhile.</summary>
    private sealed class LockedWriter : TextWriter
    {
        private readonly StringBuilder _text = new();

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            lock (_text)
            {
                _text.Append(value);
            }
        }

        public override void Write(string? value)
        {
            lock (_text)
            {
                _text.Append(value);
            }
        }

        public override string ToString()
        {
            lock (_text)
            {
                return _text.ToString();
            }
        }
    }
}
