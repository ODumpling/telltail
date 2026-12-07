using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TellTail.Core.Pipelines;
using TellTail.Data.Audit;
using TellTail.Data.LookupTables;
using TellTail.Data.Users;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// Enrichment processors in parsing pipelines: <c>geoip</c> (with made-up MaxMind DB files written by
/// <see cref="MmdbWriter"/>), <c>useragent</c>, and <c>lookup</c> with the lookup table API (<c>/api/lookup-tables</c>).
/// </summary>
public sealed class EnrichmentTests : IDisposable
{
    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-data-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dataPath, recursive: true);
    }

    [Fact]
    public async Task Geoip_enriches_events_from_the_configured_databases_and_reloads_a_replaced_file()
    {
        var city = Path.Combine(_dataPath, "geo", "city.mmdb");
        WriteCity(city, "Oslo");
        new MmdbWriter("GeoLite2-ASN").Add("81.2.69.0/24", MmdbWriter.Asn(64500, "Example Net")).Write(Path.Combine(_dataPath, "geo", "asn.mmdb"));
        var settings = new Dictionary<string, string>
        {
            ["Enrichment:GeoIp:CityDatabase"] = "geo/city.mmdb",
            ["Enrichment:GeoIp:AsnDatabase"] = Path.Combine(_dataPath, "geo", "asn.mmdb"),
        };
        await using var factory = TellTailFactory.WithDataPath(_dataPath, settings);
        var admin = factory.CreateAuthenticatedClient();
        var geo = factory.Services.GetRequiredService<GeoIpDatabases>();
        await geo.WhenLoadedAsync(Ct);

        var saved = await admin.PutAsJsonAsync("/api/pipelines", new { processors = new[] { new { type = "geoip", field = "client" } } }, Ct);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Empty((await saved.Content.ReadFromJsonAsync<PipelineEndpoints.PipelineDto>(Ct))!.Warnings ?? new Dictionary<string, string[]>());

        var run = await IngestAsync(factory, """{"client":"81.2.69.160:51234"}""", """{"client":"[2a02:ff00::5]:443"}""", """{"client":"10.0.0.1"}""", """{"client":"nope"}""");
        var events = await EventsOfRun(factory, run);

        var oslo = Assert.Single(events, e => e.Attributes["client"].GetString() == "81.2.69.160:51234").Attributes["client_geo"];
        Assert.Equal(
            """{"country_code":"NO","country":"Norway","region_code":"03","region":"Oslo","city":"Oslo","latitude":59.9127,"longitude":10.7461,"asn":64500,"as_org":"Example Net"}""",
            oslo.GetRawText());
        var berlin = Assert.Single(events, e => e.Attributes["client"].GetString() == "[2a02:ff00::5]:443").Attributes["client_geo"];
        Assert.Equal("DE", berlin.GetProperty("country_code").GetString());
        Assert.False(berlin.TryGetProperty("asn", out _)); // the ASN database doesn't know it

        var local = Assert.Single(events, e => e.Attributes["client"].GetString() == "10.0.0.1");
        Assert.False(local.Attributes.ContainsKey("client_geo"));
        Assert.False(local.Attributes.ContainsKey(Pipeline.ErrorAttribute));
        var nope = Assert.Single(events, e => e.Attributes["client"].GetString() == "nope");
        Assert.Equal("global[0] geoip: not an IP address", nope.Attributes[Pipeline.ErrorAttribute].GetString());

        // An update replaces the file (as a cron job would): it is read again at the next check.
        WriteCity(city, "Bergen");
        geo.Check();
        run = await IngestAsync(factory, """{"client":"81.2.69.160"}""");
        Assert.Equal("Bergen", Assert.Single(await EventsOfRun(factory, run)).Attributes["client_geo"].GetProperty("city").GetString());

        // One that doesn't read (half written, or not a database) leaves the one loaded before in use.
        await File.WriteAllTextAsync(city, "not a database", Ct);
        geo.Check();
        run = await IngestAsync(factory, """{"client":"81.2.69.160"}""");
        Assert.Equal("Bergen", Assert.Single(await EventsOfRun(factory, run)).Attributes["client_geo"].GetProperty("city").GetString());
    }

    [Fact]
    public async Task Without_a_database_geoip_is_accepted_with_a_warning_and_does_nothing()
    {
        var logs = new ListLoggerProvider();
        await using var factory = TellTailFactory.With(new Dictionary<string, string>(), services => services.AddSingleton<ILoggerProvider>(logs));
        var admin = factory.CreateAuthenticatedClient();

        var saved = await admin.PutAsJsonAsync("/api/pipelines", new { processors = new[] { new { type = "geoip", field = "client" } } }, Ct);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var warnings = (await saved.Content.ReadFromJsonAsync<PipelineEndpoints.PipelineDto>(Ct))!.Warnings!;
        Assert.Contains("No GeoIP database is configured", Assert.Single(warnings["processors[0].type"]), StringComparison.Ordinal);

        var run = await IngestAsync(factory, """{"client":"81.2.69.160"}""", """{"client":"81.2.69.161"}""");
        Assert.All(await EventsOfRun(factory, run), e =>
        {
            Assert.False(e.Attributes.ContainsKey("client_geo"));
            Assert.False(e.Attributes.ContainsKey(Pipeline.ErrorAttribute));
        });
        Assert.Single(logs.Messages, m => m.Text.Contains("no GeoIP database is loaded", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_configured_database_that_isnt_there_is_a_warning_naming_it()
    {
        await using var factory = TellTailFactory.WithDataPath(_dataPath, new Dictionary<string, string> { ["Enrichment:GeoIp:CityDatabase"] = "missing.mmdb" });
        var admin = factory.CreateAuthenticatedClient();
        await factory.Services.GetRequiredService<GeoIpDatabases>().WhenLoadedAsync(Ct);

        var result = await TestAsync(admin, new { processors = new[] { new { type = "geoip", field = "ip" } }, @event = new { message = "m", ip = "81.2.69.160" } });
        Assert.Contains(
            "the city database (Enrichment:GeoIp:CityDatabase) isn't loaded: the file isn't there",
            Assert.Single(result.GetProperty("warnings").GetProperty("processors[0].type").EnumerateArray()).GetString(),
            StringComparison.Ordinal);
        Assert.Equal("nothing", Assert.Single(result.GetProperty("steps").EnumerateArray()).GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task Useragent_parses_browsers_systems_devices_and_bots()
    {
        await using var factory = new TellTailFactory();
        var admin = factory.CreateAuthenticatedClient();
        async Task<JsonElement> ParseAsync(string userAgent)
        {
            var result = await TestAsync(admin, new { processors = new[] { new { type = "useragent", field = "ua" } }, @event = new { message = "m", ua = userAgent } });
            return result.GetProperty("output").GetProperty("attributes").GetProperty("ua_ua");
        }

        var chrome = await ParseAsync("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        Assert.Equal("Chrome", chrome.GetProperty("browser").GetString());
        Assert.Equal("131.0.0", chrome.GetProperty("browser_version").GetString());
        Assert.Equal("Windows", chrome.GetProperty("os").GetString());
        Assert.Equal("10", chrome.GetProperty("os_version").GetString());
        Assert.Equal("desktop", chrome.GetProperty("device_type").GetString());

        var iphone = await ParseAsync("Mozilla/5.0 (iPhone; CPU iPhone OS 17_5 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.5 Mobile/15E148 Safari/604.1");
        Assert.Equal("Mobile Safari", iphone.GetProperty("browser").GetString());
        Assert.Equal("iOS", iphone.GetProperty("os").GetString());
        Assert.Equal("17.5", iphone.GetProperty("os_version").GetString());
        Assert.Equal("mobile", iphone.GetProperty("device_type").GetString());
        Assert.Equal("Apple", iphone.GetProperty("device_brand").GetString());
        Assert.Equal("iPhone", iphone.GetProperty("device_model").GetString());

        var tablet = await ParseAsync("Mozilla/5.0 (Linux; Android 14; SM-X710) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        Assert.Equal("tablet", tablet.GetProperty("device_type").GetString());
        Assert.False(tablet.TryGetProperty("device_brand", out _)); // not one the regexes place: no made-up "Generic" brand

        var ipad = await ParseAsync("Mozilla/5.0 (iPad; CPU OS 17_5 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.5 Mobile/15E148 Safari/604.1");
        Assert.Equal("tablet", ipad.GetProperty("device_type").GetString());
        Assert.Equal("Apple", ipad.GetProperty("device_brand").GetString());
        Assert.Equal("iPad", ipad.GetProperty("device_model").GetString());

        var bot = await ParseAsync("Mozilla/5.0 (compatible; Googlebot/2.1; +http://www.google.com/bot.html)");
        Assert.Equal("Googlebot", bot.GetProperty("browser").GetString());
        Assert.Equal("bot", bot.GetProperty("device_type").GetString());
        Assert.False(bot.TryGetProperty("device_brand", out _));

        // Ingest stores the same.
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync(
            "/api/pipelines", new { processors = new[] { new { type = "useragent", field = "ua", target = "client" } } }, Ct)).StatusCode);
        var run = await IngestAsync(factory, """{"ua":"curl/8.5.0"}""");
        var curl = Assert.Single(await EventsOfRun(factory, run)).Attributes["client"];
        Assert.Equal("""{"browser":"curl","browser_version":"8.5.0"}""", curl.GetRawText());
    }

    [Fact]
    public async Task Lookup_tables_are_uploaded_listed_downloaded_replaced_and_deleted_by_admins()
    {
        await using var factory = new TellTailFactory();
        var admin = factory.CreateAuthenticatedClient();
        foreach (var role in new[] { Role.Editor, Role.Viewer })
        {
            var other = factory.CreateAuthenticatedClient(role);
            Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync("/api/lookup-tables", Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await other.PutAsync("/api/lookup-tables/teams", Csv("a\n1\n"), Ct)).StatusCode);
        }

        // Uploaded as a multipart file (as the UI does), with a byte order mark and CRLF.
        using (var form = new MultipartFormDataContent())
        {
            var file = new ByteArrayContent([.. Encoding.UTF8.GetPreamble(), .. "service,team,owner\r\nbilling,payments,ada\r\ncheckout,\"shop, web\",grace\r\n"u8]);
            form.Add(file, "file", "teams.csv");
            var created = await admin.PutAsync("/api/lookup-tables/teams", form, Ct);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var table = await created.Content.ReadFromJsonAsync<LookupTableEndpoints.LookupTableDto>(Ct);
            Assert.Equal(["service", "team", "owner"], table!.Columns);
            Assert.Equal(2, table.Rows);
            Assert.Empty(table.UsedBy);
        }

        var listed = Assert.Single((await admin.GetFromJsonAsync<List<LookupTableEndpoints.LookupTableDto>>("/api/lookup-tables", Ct))!);
        Assert.Equal("teams", listed.Name);
        Assert.Null(listed.Preview);
        var one = (await admin.GetFromJsonAsync<LookupTableEndpoints.LookupTableDto>("/api/lookup-tables/teams", Ct))!;
        Assert.Equal([["billing", "payments", "ada"], ["checkout", "shop, web", "grace"]], one.Preview!);
        var download = await admin.GetAsync("/api/lookup-tables/teams/csv", Ct);
        Assert.Equal("text/csv", download.Content.Headers.ContentType!.MediaType);
        Assert.Equal("teams.csv", download.Content.Headers.ContentDisposition!.FileNameStar ?? download.Content.Headers.ContentDisposition.FileName);
        Assert.Equal("service,team,owner\r\nbilling,payments,ada\r\ncheckout,\"shop, web\",grace\r\n", await download.Content.ReadAsStringAsync(Ct));

        // Replaced with the body as the file.
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsync("/api/lookup-tables/teams", Csv("service,team,owner\nbilling,billing-team,ada\n"), Ct)).StatusCode);
        Assert.Equal(1, (await admin.GetFromJsonAsync<LookupTableEndpoints.LookupTableDto>("/api/lookup-tables/teams", Ct))!.Rows);

        // Refusals: names, files that aren't CSV a table can be, and sizes.
        Assert.Contains("name", await ErrorsAsync(await admin.PutAsync("/api/lookup-tables/Teams", Csv("a\n1\n"), Ct)));
        Assert.Contains("Line 2 has 3 cells", (await ErrorsAsync(await admin.PutAsync("/api/lookup-tables/bad", Csv("a,b\n1,2,3\n"), Ct)))["file"][0], StringComparison.Ordinal);
        Assert.Contains("isn't closed", (await ErrorsAsync(await admin.PutAsync("/api/lookup-tables/bad", Csv("a,b\n\"1,2\n"), Ct)))["file"][0], StringComparison.Ordinal);
        Assert.Contains("UTF-8", (await ErrorsAsync(await admin.PutAsync("/api/lookup-tables/bad", new ByteArrayContent([0x61, 0x0a, 0xff, 0xfe, 0x0a]), Ct)))["file"][0], StringComparison.Ordinal);
        Assert.Contains("file", await ErrorsAsync(await admin.PutAsync("/api/lookup-tables/bad", Csv(""), Ct)));
        var huge = new ByteArrayContent(Encoding.UTF8.GetBytes("a\n" + new string('x', LookupTables.MaxBytes)));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await admin.PutAsync("/api/lookup-tables/bad", huge, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/api/lookup-tables/bad", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync("/api/lookup-tables/bad", Ct)).StatusCode);

        // Without the CSRF header, a cookie request is refused.
        var noCsrf = factory.CreateAuthenticatedClient();
        noCsrf.DefaultRequestHeaders.Remove("X-TellTail-Csrf");
        Assert.Equal(HttpStatusCode.BadRequest, (await noCsrf.PutAsync("/api/lookup-tables/teams", Csv("a\n1\n"), Ct)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync("/api/lookup-tables/teams", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/api/lookup-tables/teams", Ct)).StatusCode);
        Assert.Empty((await admin.GetFromJsonAsync<List<LookupTableEndpoints.LookupTableDto>>("/api/lookup-tables", Ct))!);

        // Audited by shape, never contents.
        var entries = (await admin.GetFromJsonAsync<JsonElement>("/api/audit?action=lookup_table", Ct)).GetProperty("entries").EnumerateArray()
            .Select(e => (Action: e.GetProperty("action").GetString(), Details: e.GetProperty("details").GetString())).ToList();
        Assert.Equal(
            [
                (AuditActions.LookupTableDelete, "3 columns, 1 row, 1 KiB"),
                (AuditActions.LookupTableUpdate, "3 columns, 1 row, 1 KiB; was 3 columns, 2 rows, 1 KiB"),
                (AuditActions.LookupTableCreate, "3 columns, 2 rows, 1 KiB"),
            ],
            entries);
    }

    [Fact]
    public async Task Lookup_processors_copy_columns_and_see_a_replaced_table_at_once()
    {
        await using var factory = new TellTailFactory();
        var admin = factory.CreateAuthenticatedClient();

        // A pipeline can only use a table (and columns) that exist.
        object[] processors = [new { type = "lookup", field = "svc", table = "teams", keyColumn = "service", columns = new[] { "team", "owner" }, prefix = "svc.", ignoreCase = true }];
        var missing = await ErrorsAsync(await admin.PutAsJsonAsync("/api/pipelines", new { processors }, Ct));
        Assert.Contains("There is no lookup table named teams", missing["processors[0].table"][0], StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.Created, (await admin.PutAsync("/api/lookup-tables/teams", Csv("service,team\nbilling,payments\nBILLING,other\n"), Ct)).StatusCode);
        var noColumn = await ErrorsAsync(await admin.PutAsJsonAsync("/api/pipelines", new { processors }, Ct));
        Assert.Equal("Table teams has no column owner; its columns are service, team.", noColumn["processors[0].columns"][0]);
        var noKey = await ErrorsAsync(await admin.PutAsJsonAsync(
            "/api/pipelines", new { processors = new[] { new { type = "lookup", field = "svc", table = "teams", keyColumn = "id" } } }, Ct));
        Assert.Contains("Table teams has no column id", noKey["processors[0].keyColumn"][0], StringComparison.Ordinal);

        // Keys repeating (here, ignoring case) are a warning: the first row wins.
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsync("/api/lookup-tables/teams", Csv("service,team,owner\nbilling,payments,ada\nBILLING,other,x\n"), Ct)).StatusCode);
        var saved = await admin.PutAsJsonAsync("/api/pipelines", new { processors }, Ct);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var warnings = (await saved.Content.ReadFromJsonAsync<PipelineEndpoints.PipelineDto>(Ct))!.Warnings!;
        Assert.Equal(
            "In table teams, 1 row repeats an earlier row's service (ignoring case): only the first row of each key matches.",
            Assert.Single(warnings["processors[0].keyColumn"]));

        var run = await IngestAsync(factory, """{"svc":"Billing"}""", """{"svc":"unknown"}""");
        var events = await EventsOfRun(factory, run);
        var billing = Assert.Single(events, e => e.Attributes["svc"].GetString() == "Billing");
        Assert.Equal("payments", billing.Attributes["svc.team"].GetString());
        Assert.Equal("ada", billing.Attributes["svc.owner"].GetString());
        var unknown = Assert.Single(events, e => e.Attributes["svc"].GetString() == "unknown");
        Assert.False(unknown.Attributes.ContainsKey("svc.team"));
        Assert.False(unknown.Attributes.ContainsKey(Pipeline.ErrorAttribute));

        // Replaced here: the next batch sees it.
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsync("/api/lookup-tables/teams", Csv("owner,team,service\nlin,platform,billing\n"), Ct)).StatusCode);
        run = await IngestAsync(factory, """{"svc":"billing"}""");
        Assert.Equal("platform", Assert.Single(await EventsOfRun(factory, run)).Attributes["svc.team"].GetString());

        // The test pane uses tables too.
        var tested = await TestAsync(admin, new { processors, @event = new { message = "m", svc = "billing" } });
        Assert.Equal("lin", tested.GetProperty("output").GetProperty("attributes").GetProperty("svc.owner").GetString());
    }

    [Fact]
    public async Task A_table_in_use_cant_be_deleted_or_lose_the_columns_its_pipelines_use()
    {
        await using var factory = new TellTailFactory();
        var admin = factory.CreateAuthenticatedClient();
        Assert.Equal(HttpStatusCode.Created, (await admin.PutAsync("/api/lookup-tables/codes", Csv("code,meaning,group\n404,Not found,4xx\n"), Ct)).StatusCode);
        var key = (await (await admin.PostAsJsonAsync("/api/apikeys", new { title = "edge" }, Ct)).Content.ReadFromJsonAsync<ApiKeyEndpoints.CreatedApiKey>(Ct))!;
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync(
            "/api/pipelines", new { processors = new object[] { new { type = "kv" }, new { type = "lookup", field = "status", table = "codes", keyColumn = "code" } } }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync(
            $"/api/apikeys/{key.ApiKey.Id}/pipeline",
            new { processors = new[] { new { type = "lookup", field = "status", table = "codes", keyColumn = "code", columns = new[] { "group" } } } },
            Ct)).StatusCode);

        var listed = Assert.Single((await admin.GetFromJsonAsync<List<LookupTableEndpoints.LookupTableDto>>("/api/lookup-tables", Ct))!);
        Assert.Equal([new LookupTableEndpoints.LookupTableUseDto(null, null, 1), new LookupTableEndpoints.LookupTableUseDto(key.ApiKey.Id, "edge", 0)], listed.UsedBy);

        var deleted = await admin.DeleteAsync("/api/lookup-tables/codes", Ct);
        Assert.Equal(HttpStatusCode.Conflict, deleted.StatusCode);
        Assert.Equal(
            "Table codes is used by the global pipeline (processors[1]), API key edge's pipeline (processors[0]). Remove those processors first.",
            await TitleAsync(deleted));

        var replaced = await admin.PutAsync("/api/lookup-tables/codes", Csv("code,meaning\n404,Not found\n"), Ct);
        Assert.Equal(HttpStatusCode.Conflict, replaced.StatusCode);
        Assert.Contains("API key edge's pipeline (processors[0]) uses group", await TitleAsync(replaced), StringComparison.Ordinal);

        // With the columns they use, a replacement is fine; once nothing uses it, it can go.
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsync("/api/lookup-tables/codes", Csv("group,code\n5xx,500\n"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/pipelines", new { processors = Array.Empty<object>() }, Ct)).StatusCode);
        (await admin.DeleteAsync($"/api/apikeys/{key.ApiKey.Id}", Ct)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync("/api/lookup-tables/codes", Ct)).StatusCode);
    }

    [Fact]
    public async Task Another_nodes_table_change_applies_after_the_refresh_interval()
    {
        var clock = new OffsetTime();
        await using var factory = TellTailFactory.With(new Dictionary<string, string>(), services => services.AddSingleton<TimeProvider>(clock));
        var admin = factory.CreateAuthenticatedClient();
        Assert.Equal(HttpStatusCode.Created, (await admin.PutAsync("/api/lookup-tables/teams", Csv("service,team\nbilling,one\n"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync(
            "/api/pipelines", new { processors = new[] { new { type = "lookup", field = "svc", table = "teams", keyColumn = "service" } } }, Ct)).StatusCode);
        var run = await IngestAsync(factory, """{"svc":"billing"}""");
        Assert.Equal("one", Assert.Single(await EventsOfRun(factory, run)).Attributes["team"].GetString());

        // Another node replaces it (straight in the metadata store, so this node isn't told).
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<LookupTableService>().SaveAsync(
                "teams", ["service", "team"], 1, "service,team\nbilling,two\n", 25, clock.GetUtcNow(), Ct);
        }

        run = await IngestAsync(factory, """{"svc":"billing"}""");
        Assert.Equal("one", Assert.Single(await EventsOfRun(factory, run)).Attributes["team"].GetString());
        clock.Offset = LookupTableCache.RefreshInterval;
        run = await IngestAsync(factory, """{"svc":"billing"}""");
        Assert.Equal("two", Assert.Single(await EventsOfRun(factory, run)).Attributes["team"].GetString());
    }

    [Fact]
    public async Task Enrichment_from_a_redacted_field_stored_where_no_rule_redacts_it_is_a_warning()
    {
        await using var factory = new TellTailFactory();
        var admin = factory.CreateAuthenticatedClient();
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync(
            "/api/redaction", new { rules = new[] { new { pattern = "client_ip", action = "mask" }, new { pattern = "user_id", action = "drop" } } }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await admin.PutAsync("/api/lookup-tables/users", Csv("id,email,team\n7,ada@example.com,x\n"), Ct)).StatusCode);
        object[] processors =
        [
            new { type = "geoip", field = "client_ip" },
            new { type = "useragent", field = "ua" },
            new { type = "lookup", field = "user_id", table = "users", keyColumn = "id", prefix = "user." },
        ];

        var saved = await admin.PutAsJsonAsync("/api/pipelines", new { processors }, Ct);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var warnings = (await saved.Content.ReadFromJsonAsync<PipelineEndpoints.PipelineDto>(Ct))!.Warnings!;
        Assert.StartsWith(
            "Redaction masks client_ip, but no rule matches client_ip_geo: the location and network looked up from it are stored unredacted.",
            Assert.Single(warnings["processors[0].field"]),
            StringComparison.Ordinal);
        Assert.False(warnings.ContainsKey("processors[1].field"));
        Assert.StartsWith(
            "Redaction drops user_id, but no rule matches user.email, user.team: the columns looked up with it are stored unredacted.",
            Assert.Single(warnings["processors[2].field"]),
            StringComparison.Ordinal);
    }

    private static void WriteCity(string path, string city) => new MmdbWriter("GeoLite2-City")
        .Add("81.2.69.0/24", MmdbWriter.City("NO", "Norway", "03", "Oslo", city, 59.9127, 10.7461))
        .Add("2a02:ff00::/32", MmdbWriter.City("DE", "Germany", "BE", "Berlin", "Berlin", 52.52, 13.405))
        .Write(path);

    private static StringContent Csv(string csv) => new(csv, Encoding.UTF8, "text/csv");

    private static async Task<Dictionary<string, string[]>> ErrorsAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ValidationProblem>(Ct))!.Errors;
    }

    private static async Task<string?> TitleAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("title").GetString();

    private static async Task<JsonElement> TestAsync(HttpClient admin, object request)
    {
        var response = await admin.PostAsJsonAsync("/api/pipelines/test", request, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    /// <summary>Ingests JSON events (objects) tagged with a new run id; returns it.</summary>
    private static async Task<string> IngestAsync(TellTailFactory factory, params string[] events)
    {
        var run = Guid.NewGuid().ToString("N");
        var body = "[" + string.Join(',', events.Select(e => e.TrimEnd('}') + $$""","message":"m","Run":"{{run}}"}""")) + "]";
        var content = new StringContent(body, Encoding.UTF8, "application/json");
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        Assert.Equal(HttpStatusCode.OK, (await factory.CreateClient().PostAsync("/api/ingest/json", content, Ct)).StatusCode);
        return run;
    }

    private static async Task<List<EventDto>> EventsOfRun(TellTailFactory factory, string run)
    {
        var page = await factory.CreateAuthenticatedClient().GetFromJsonAsync<EventPageDto>("/api/events?limit=1000", Ct);
        return [.. page!.Events.Where(e => e.Attributes.TryGetValue("Run", out var r) && r.ValueKind == JsonValueKind.String && r.GetString() == run)];
    }

    private sealed record ValidationProblem(Dictionary<string, string[]> Errors);

    /// <summary>The system clock moved forward by <see cref="Offset"/>.</summary>
    private sealed class OffsetTime : TimeProvider
    {
        public TimeSpan Offset { get; set; }

        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + Offset;
    }
}
