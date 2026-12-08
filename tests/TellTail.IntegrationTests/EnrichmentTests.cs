using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TellTail.Core.Pipelines;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.LookupTables;
using TellTail.Data.Users;
using TellTail.Ingest.Pipelines;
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

        // Reduced Android user agents name no model: "K" is the same on every device.
        var reduced = await ParseAsync("Mozilla/5.0 (Linux; Android 10; K) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Mobile Safari/537.36");
        Assert.Equal("mobile", reduced.GetProperty("device_type").GetString());
        Assert.False(reduced.TryGetProperty("device_model", out _));

        // Televisions and streaming sticks (a Samsung Tizen TV, an LG webOS TV, a Fire TV stick).
        string[] tvs =
        [
            "Mozilla/5.0 (SMART-TV; LINUX; Tizen 6.0) AppleWebKit/537.36 (KHTML, like Gecko) 76.0.3809.146/6.0 TV Safari/537.36",
            "Mozilla/5.0 (Web0S; Linux/SmartTV) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/79.0.3945.79 Safari/537.36 WebAppManager",
            "Mozilla/5.0 (Linux; Android 9; AFTMM Build/PS7633.3445N; wv) AppleWebKit/537.36 (KHTML, like Gecko) Version/4.0 Chrome/131.0.6778.135 Mobile Safari/537.36",
        ];
        foreach (var tv in tvs)
        {
            Assert.Equal("tv", (await ParseAsync(tv)).GetProperty("device_type").GetString());
        }

        // Desktops can name a brand and model too.
        var mac = await ParseAsync("Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.5 Safari/605.1.15");
        Assert.Equal("desktop", mac.GetProperty("device_type").GetString());
        Assert.Equal("Apple", mac.GetProperty("device_brand").GetString());
        Assert.Equal("Mac", mac.GetProperty("device_model").GetString());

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
        Assert.Contains("@Level can't start with @", (await ErrorsAsync(await admin.PutAsync("/api/lookup-tables/bad", Csv("key,@Level\n1,Error\n"), Ct)))["file"][0], StringComparison.Ordinal);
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

        // After the interval, ingest starts a refresh in the background: a batch soon after sees it.
        clock.Offset = LookupTableCache.RefreshInterval;
        Assert.Equal("two", await TeamOnceChangedAsync(factory, "one"));
    }

    // Ingest never waits for a refresh (but the first load): a slow store holds up the refresh, not the events.
    [Fact]
    public async Task Only_tables_pipelines_use_are_held_and_ingest_doesnt_wait_for_a_refresh()
    {
        var clock = new OffsetTime();
        var reads = new LookupTableReads();
        await using var factory = TellTailFactory.With(new Dictionary<string, string>(), services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.ConfigureDbContext<SqliteMetadataDbContext>(o => o.AddInterceptors(reads));
        });
        var admin = factory.CreateAuthenticatedClient();
        var cache = factory.Services.GetRequiredService<LookupTableCache>();
        Assert.Equal(HttpStatusCode.Created, (await admin.PutAsync("/api/lookup-tables/teams", Csv("service,team\nbilling,one\n"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await admin.PutAsync("/api/lookup-tables/unused", Csv("a,b\n1,2\n"), Ct)).StatusCode);
        Assert.Null(cache.Get("teams"));

        // Saving a pipeline that uses a table reads it (on that request): ingest finds it held.
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync(
            "/api/pipelines", new { processors = new[] { new { type = "lookup", field = "svc", table = "teams", keyColumn = "service" } } }, Ct)).StatusCode);
        Assert.NotNull(cache.Get("teams"));
        Assert.Null(cache.Get("unused"));
        var run = await IngestAsync(factory, """{"svc":"billing"}""");
        Assert.Equal("one", Assert.Single(await EventsOfRun(factory, run)).Attributes["team"].GetString());

        // Another node replaces it; this node's store reads are slow from now on.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<LookupTableService>().SaveAsync(
                "teams", ["service", "team"], 1, "service,team\nbilling,two\n", 25, clock.GetUtcNow(), Ct);
        }

        reads.Delay = TimeSpan.FromSeconds(3);
        clock.Offset = LookupTableCache.RefreshInterval;
        var started = Stopwatch.GetTimestamp();
        run = await IngestAsync(factory, """{"svc":"billing"}""");
        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(2), $"Ingest took {Stopwatch.GetElapsedTime(started)}.");
        Assert.Equal("one", Assert.Single(await EventsOfRun(factory, run)).Attributes["team"].GetString());

        reads.Delay = TimeSpan.Zero;
        Assert.Equal("two", await TeamOnceChangedAsync(factory, "one"));
    }

    // The version poll (every 10 s on every node), listing tables and replacing or deleting one never read the tables'
    // contents (up to 50 MiB) out of the store.
    [Fact]
    public async Task Polling_listing_replacing_and_deleting_tables_dont_read_their_contents()
    {
        var reads = new LookupTableReads();
        await using var factory = TellTailFactory.With(
            new Dictionary<string, string>(), services => services.ConfigureDbContext<SqliteMetadataDbContext>(o => o.AddInterceptors(reads)));
        var admin = factory.CreateAuthenticatedClient();
        Assert.Equal(HttpStatusCode.Created, (await admin.PutAsync("/api/lookup-tables/teams", Csv("service,team\nbilling,one\n"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await admin.PutAsync("/api/lookup-tables/other", Csv("a,b\n1,2\n"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync(
            "/api/pipelines", new { processors = new[] { new { type = "lookup", field = "svc", table = "teams", keyColumn = "service" } } }, Ct)).StatusCode);
        reads.Commands.Clear();

        var cache = factory.Services.GetRequiredService<LookupTableCache>();
        cache.Invalidate();
        await cache.RefreshAsync(Ct);
        Assert.Contains((await admin.GetFromJsonAsync<List<LookupTableEndpoints.LookupTableDto>>("/api/lookup-tables", Ct))!, t => t.Name == "teams");
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsync("/api/lookup-tables/other", Csv("a,b\n3,4\n"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync("/api/lookup-tables/other", Ct)).StatusCode);

        var selects = reads.Commands.Where(c => c.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Contains(selects, c => c.Contains("\"Version\"", StringComparison.Ordinal));
        Assert.All(selects, c => Assert.DoesNotContain("\"Content\"", c, StringComparison.Ordinal));
    }

    // A stored table that doesn't parse (saved by a version with other rules, or changed in the store) is read once per
    // version, not again at every refresh, nor by every lookup that misses it.
    [Fact]
    public async Task A_table_that_doesnt_parse_is_read_once_per_version()
    {
        var reads = new LookupTableReads();
        var logs = new ListLoggerProvider();
        await using var factory = TellTailFactory.With(new Dictionary<string, string>(), services =>
        {
            services.AddSingleton<ILoggerProvider>(logs);
            services.ConfigureDbContext<SqliteMetadataDbContext>(o => o.AddInterceptors(reads));
        });
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<LookupTableService>().SaveAsync("bad", ["a"], 1, "a,a\n1,2\n", 8, DateTimeOffset.UtcNow, Ct);
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            (await db.PipelineSettings.SingleAsync(Ct)).Processors = [new LookupProcessor { Field = "a", Table = "bad", KeyColumn = "a" }];
            await db.SaveChangesAsync(Ct);
        }

        var cache = factory.Services.GetRequiredService<LookupTableCache>();
        int ContentReads() => reads.Commands.Count(c =>
            c.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) && c.Contains("\"Content\"", StringComparison.Ordinal));
        for (var i = 0; i < 3; i++)
        {
            cache.Invalidate();
            await cache.RefreshAsync(Ct);
            Assert.Null(cache.Find("bad"));
        }

        await Task.Delay(TimeSpan.FromSeconds(1.2), Ct);
        Assert.Null(cache.Find("bad"));
        await Task.Delay(TimeSpan.FromMilliseconds(300), Ct);
        Assert.Equal(1, ContentReads());
        Assert.Single(logs.Messages, m => m.Text.StartsWith("Lookup table bad can't be read", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Messages, m => m.Text.Contains("doesn't exist", StringComparison.Ordinal));
    }

    // Uploads, deletes and pipeline saves hold one lock from their checks to their commit. Here the test holds it and
    // makes a change meanwhile: what waits for it checks what the test committed, not what was there before.
    [Fact]
    public async Task Table_changes_and_pipeline_saves_wait_for_each_other()
    {
        await using var factory = new TellTailFactory();
        var admin = factory.CreateAuthenticatedClient();
        Assert.Equal(HttpStatusCode.Created, (await admin.PutAsync("/api/lookup-tables/teams", Csv("service,team\nbilling,one\n"), Ct)).StatusCode);
        object[] processors = [new { type = "lookup", field = "svc", table = "teams", keyColumn = "service" }];

        // A delete waiting for a pipeline save that starts using the table: refused.
        var deleted = await WhileLockedAsync(
            factory,
            () => admin.DeleteAsync("/api/lookup-tables/teams", Ct),
            async db => (await db.PipelineSettings.SingleAsync(Ct)).Processors = [new LookupProcessor { Field = "svc", Table = "teams", KeyColumn = "service" }]);
        Assert.Equal(HttpStatusCode.Conflict, deleted.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/pipelines", new { processors = Array.Empty<object>() }, Ct)).StatusCode);

        // A pipeline save waiting for the table's delete: refused.
        var saved = await WhileLockedAsync(
            factory,
            () => admin.PutAsJsonAsync("/api/pipelines", new { processors }, Ct),
            async db => db.LookupTables.Remove(await db.LookupTables.SingleAsync(t => t.Name == "teams", Ct)));
        Assert.Contains("There is no lookup table named teams", (await ErrorsAsync(saved))["processors[0].table"][0], StringComparison.Ordinal);

        // An upload waiting for another counts it in the limit on all tables.
        var uploaded = await WhileLockedAsync(
            factory,
            () => admin.PutAsync("/api/lookup-tables/late", Csv("a\n1\n"), Ct),
            db =>
            {
                db.LookupTables.Add(new LookupTable
                {
                    Name = "big",
                    Columns = ["a"],
                    Rows = 1,
                    Content = "a\n1\n",
                    Bytes = LookupTables.MaxTotalBytes,
                    Version = Guid.NewGuid(),
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                });
                return Task.CompletedTask;
            });
        Assert.Equal(HttpStatusCode.Conflict, uploaded.StatusCode);
        Assert.Contains("at most 50 MiB together", await TitleAsync(uploaded), StringComparison.Ordinal);
    }

    // Runs the request while the test holds the lookup table lock: it must wait until change (made under the lock) commits.
    private static async Task<HttpResponseMessage> WhileLockedAsync(TellTailFactory factory, Func<Task<HttpResponseMessage>> request, Func<MetadataDbContext, Task> change)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        Task<HttpResponseMessage> waiting;
        await using (var locked = await db.LockLookupTablesAsync(Ct))
        {
            Assert.True(db.HoldsLookupTableLock());
            waiting = Task.Run(request, Ct);
            await Task.WhenAny(waiting, Task.Delay(TimeSpan.FromMilliseconds(500), Ct));
            Assert.False(waiting.IsCompleted, "It didn't wait for the lock.");
            await change(db);
            await db.SaveChangesAsync(Ct);
            await locked.CommitAsync(Ct);
        }

        return await waiting;
    }

    /// <summary>Ingests until the lookup gives another team than <paramref name="before"/> (a refresh in the background); returns it.</summary>
    private static async Task<string?> TeamOnceChangedAsync(TellTailFactory factory, string before)
    {
        for (var attempt = 0; ; attempt++)
        {
            var run = await IngestAsync(factory, """{"svc":"billing"}""");
            var team = Assert.Single(await EventsOfRun(factory, run)).Attributes["team"].GetString();
            if (team != before || attempt == 100)
            {
                return team;
            }

            await Task.Delay(100, Ct);
        }
    }

    // A lookup's columns (a user id's email, ...) can say who someone is: a warning. A coarse location or parsed user agent
    // kept while the address or header is masked is a common privacy setup: said, without asking for a change.
    [Fact]
    public async Task Enrichment_from_a_redacted_field_stored_where_no_rule_redacts_it_is_a_warning_for_lookups_and_said_for_the_rest()
    {
        await using var factory = new TellTailFactory();
        var admin = factory.CreateAuthenticatedClient();
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync(
            "/api/redaction",
            new { rules = new[] { new { pattern = "client_ip", action = "mask" }, new { pattern = "user_id", action = "drop" }, new { pattern = "ua", action = "mask" } } },
            Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await admin.PutAsync("/api/lookup-tables/users", Csv("id,email,team\n7,ada@example.com,x\n"), Ct)).StatusCode);
        object[] processors =
        [
            new { type = "geoip", field = "client_ip" },
            new { type = "useragent", field = "ua" },
            new { type = "lookup", field = "user_id", table = "users", keyColumn = "id", prefix = "user." },
            new { type = "useragent", field = "agent" },
        ];

        var saved = await admin.PutAsJsonAsync("/api/pipelines", new { processors }, Ct);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var warnings = (await saved.Content.ReadFromJsonAsync<PipelineEndpoints.PipelineDto>(Ct))!.Warnings!;
        Assert.Equal(
            "Redaction masks client_ip; the approximate location and network looked up from it are stored in client_ip_geo.",
            Assert.Single(warnings["processors[0].field"]));
        Assert.Equal(
            "Redaction masks ua; the browser, system and device parsed from it are stored in ua_ua.",
            Assert.Single(warnings["processors[1].field"]));
        Assert.Equal(
            "Redaction drops user_id, but no rule matches user.email, user.team: the columns looked up with it are stored unredacted. "
                + "Add a rule for them, or remove the processor if they shouldn't be kept.",
            Assert.Single(warnings["processors[2].field"]));
        Assert.False(warnings.ContainsKey("processors[3].field"));
    }

    // A pattern's time limit can be hit on an ordinary string when the server is busy: a failure isn't kept, but tried
    // again within seconds; one that keeps failing (a hostile string) less and less often, at most a minute apart.
    [Fact]
    public void A_user_agent_that_failed_to_parse_is_tried_again_soon_then_less_often()
    {
        var clock = new SteppedTime();
        var real = UAParser.Parser.GetDefault();
        var calls = 0;
        var failing = true;
        var parser = new UserAgents(
            NullLogger<UserAgents>.Instance,
            clock,
            ua =>
            {
                calls++;
                return failing ? throw new RegexMatchTimeoutException() : real.Parse(ua);
            },
            TimeSpan.FromMinutes(10));

        Assert.True(parser.Parse("curl/8.5.0")!.IsEmpty);
        Assert.True(parser.Parse("curl/8.5.0")!.IsEmpty);
        Assert.Equal(1, calls); // not tried again at once

        Assert.Equal(
            [5, 10, 20, 40, 60, 60],
            Enumerable.Range(1, 6).Select(n => UserAgents.RetryAfter(n).TotalSeconds));
        Assert.Equal(UserAgents.FirstRetryAfter, UserAgents.RetryAfter(1));
        Assert.Equal(UserAgents.MaxRetryAfter, UserAgents.RetryAfter(int.MaxValue));
        for (var failures = 1; failures <= 6; failures++)
        {
            clock.Offset += UserAgents.RetryAfter(failures) - TimeSpan.FromSeconds(1);
            Assert.True(parser.Parse("curl/8.5.0")!.IsEmpty);
            Assert.Equal(failures, calls); // not yet

            clock.Offset += TimeSpan.FromSeconds(1);
            Assert.True(parser.Parse("curl/8.5.0")!.IsEmpty);
            Assert.Equal(failures + 1, calls); // tried again, and failed again
        }

        failing = false;
        clock.Offset += UserAgents.MaxRetryAfter;
        Assert.Equal("curl", parser.Parse("curl/8.5.0")!.Browser);
        Assert.Equal("curl", parser.Parse("curl/8.5.0")!.Browser);
        Assert.Equal(8, calls); // one that parsed is kept
    }

    // ua-parser gives up on a pattern past its time limit without saying so: that part comes back unknown (as Other). A
    // parse that took at least half the limit and left a part unknown may have run out of time: what it recognized is
    // used (also until the string is tried again), but isn't kept, and the string is tried again soon.
    [Fact]
    public void A_slow_user_agent_parse_that_left_a_part_unrecognized_is_used_but_not_kept()
    {
        var clock = new SteppedTime();
        var real = UAParser.Parser.GetDefault();
        var limit = TimeSpan.FromMinutes(10);
        var calls = 0;
        var slow = true;
        var logs = new ListLoggerProvider();
        using var loggers = new LoggerFactory([logs]);
        var parser = new UserAgents(
            loggers.CreateLogger<UserAgents>(),
            clock,
            ua =>
            {
                calls++;
                if (slow)
                {
                    clock.Offset += limit / 2;
                }

                return real.Parse(ua);
            },
            limit);

        // curl names no system or device.
        var first = parser.Parse("curl/8.5.0")!;
        Assert.Equal("curl", first.Browser);
        Assert.Null(first.Os);
        Assert.Empty(logs.Messages); // once can be a pause

        // Not kept, but what it recognized is given until it is tried again.
        clock.Offset += UserAgents.FirstRetryAfter - TimeSpan.FromSeconds(1);
        Assert.Same(first, parser.Parse("curl/8.5.0"));
        Assert.Equal(1, calls);

        // Slow and partial again: now it's worth a warning (once).
        clock.Offset += TimeSpan.FromSeconds(1);
        Assert.Equal("curl", parser.Parse("curl/8.5.0")!.Browser);
        Assert.Equal(2, calls);
        Assert.Contains("may have run out of time", Assert.Single(logs.Messages).Text, StringComparison.Ordinal);
        Assert.Equal("curl", parser.Parse("curl/8.5.0")!.Browser);
        Assert.Equal(2, calls);

        slow = false;
        clock.Offset += UserAgents.RetryAfter(2);
        Assert.Equal("curl", parser.Parse("curl/8.5.0")!.Browser);
        Assert.Equal("curl", parser.Parse("curl/8.5.0")!.Browser);
        Assert.Equal(3, calls); // one that came out quickly is kept
        Assert.Single(logs.Messages);
    }

    // A throw counts toward the wait before a retry, but not toward the "slow and partial twice in a row" warning.
    [Fact]
    public void A_throw_then_a_slow_partial_parse_is_not_warned_about_as_slow_twice()
    {
        var clock = new SteppedTime();
        var real = UAParser.Parser.GetDefault();
        var limit = TimeSpan.FromMinutes(10);
        var calls = 0;
        var logs = new ListLoggerProvider();
        using var loggers = new LoggerFactory([logs]);
        var parser = new UserAgents(
            loggers.CreateLogger<UserAgents>(),
            clock,
            ua =>
            {
                if (++calls == 1)
                {
                    throw new InvalidOperationException("first");
                }

                clock.Offset += limit / 2;
                return real.Parse(ua);
            },
            limit);

        Assert.True(parser.Parse("curl/8.5.0")!.IsEmpty);
        Assert.Contains("InvalidOperationException", Assert.Single(logs.Messages).Text, StringComparison.Ordinal);

        clock.Offset += UserAgents.RetryAfter(1);
        Assert.Equal("curl", parser.Parse("curl/8.5.0")!.Browser);
        Assert.Equal(2, calls);
        Assert.Single(logs.Messages); // slow and partial once, after a throw: not twice in a row

        clock.Offset += UserAgents.RetryAfter(2);
        Assert.Equal("curl", parser.Parse("curl/8.5.0")!.Browser);
        Assert.Equal(3, calls);
        Assert.Equal(2, logs.Messages.Count);
        Assert.Contains("may have run out of time", logs.Messages.Last().Text, StringComparison.Ordinal);
    }

    // A desktop browser's device is Other, so a slow parse of one is never kept: its fields stay on later events while
    // it waits to be tried again, and a quick parse then keeps it.
    [Fact]
    public void A_slow_desktop_browser_keeps_its_fields_until_it_is_tried_again()
    {
        const string Desktop = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
        var clock = new SteppedTime();
        var real = UAParser.Parser.GetDefault();
        var limit = TimeSpan.FromMinutes(10);
        var calls = 0;
        var slow = true;
        var parser = new UserAgents(
            NullLogger<UserAgents>.Instance,
            clock,
            ua =>
            {
                calls++;
                if (slow)
                {
                    clock.Offset += limit;
                }

                return real.Parse(ua);
            },
            limit);

        var first = parser.Parse(Desktop)!;
        Assert.Equal(("Chrome", "Windows", "desktop"), (first.Browser, first.Os, first.DeviceType));
        for (var i = 0; i < 3; i++)
        {
            clock.Offset += TimeSpan.FromSeconds(1);
            Assert.Same(first, parser.Parse(Desktop));
        }

        Assert.Equal(1, calls);

        slow = false;
        clock.Offset += UserAgents.FirstRetryAfter;
        var kept = parser.Parse(Desktop)!;
        Assert.Equal(("Chrome", "Windows", "desktop"), (kept.Browser, kept.Os, kept.DeviceType));
        Assert.Same(kept, parser.Parse(Desktop));
        Assert.Equal(2, calls);
    }

    // Telling the device type runs a pattern with a time limit of its own: if that throws, it is a failure like the
    // parse's own (nothing, tried again later), never an exception for the processor.
    [Fact]
    public void A_user_agent_whose_classification_throws_parses_as_nothing_and_is_tried_again()
    {
        var clock = new SteppedTime();
        var real = UAParser.Parser.GetDefault();
        var describes = 0;
        var failing = true;
        var logs = new ListLoggerProvider();
        using var loggers = new LoggerFactory([logs]);
        var parser = new UserAgents(
            loggers.CreateLogger<UserAgents>(),
            clock,
            ua => real.Parse(ua),
            TimeSpan.FromMinutes(10),
            (client, ua) =>
            {
                describes++;
                return failing
                    ? throw new RegexMatchTimeoutException(ua, "pattern", TimeSpan.FromMilliseconds(100))
                    : new UserAgentInfo(browser: client.Browser.Family);
            });

        Assert.True(parser.Parse("curl/8.5.0")!.IsEmpty);
        Assert.Contains("RegexMatchTimeoutException", Assert.Single(logs.Messages).Text, StringComparison.Ordinal);
        Assert.True(parser.Parse("curl/8.5.0")!.IsEmpty);
        Assert.Equal(1, describes); // waits to be tried again

        clock.Offset += UserAgents.FirstRetryAfter - TimeSpan.FromSeconds(1);
        Assert.True(parser.Parse("curl/8.5.0")!.IsEmpty);
        Assert.Equal(1, describes);

        clock.Offset += TimeSpan.FromSeconds(1);
        Assert.True(parser.Parse("curl/8.5.0")!.IsEmpty);
        Assert.Equal(2, describes); // tried again, failed again: twice as long now

        failing = false;
        clock.Offset += UserAgents.RetryAfter(2) - TimeSpan.FromSeconds(1);
        Assert.True(parser.Parse("curl/8.5.0")!.IsEmpty);
        Assert.Equal(2, describes);

        clock.Offset += TimeSpan.FromSeconds(1);
        Assert.Equal("curl", parser.Parse("curl/8.5.0")!.Browser);
        Assert.Equal("curl", parser.Parse("curl/8.5.0")!.Browser);
        Assert.Equal(3, describes);
        Assert.Single(logs.Messages);
    }

    // A slow parse that recognized the browser, system and device is kept, because every part was recognized (a pause,
    // the patterns' background compilation): it isn't warned about.
    [Fact]
    public void A_slow_user_agent_parse_that_recognized_everything_is_kept()
    {
        const string IPhone = "Mozilla/5.0 (iPhone; CPU iPhone OS 17_5 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.5 Mobile/15E148 Safari/604.1";
        var clock = new SteppedTime();
        var real = UAParser.Parser.GetDefault();
        var limit = TimeSpan.FromMinutes(10);
        var calls = 0;
        var logs = new ListLoggerProvider();
        using var loggers = new LoggerFactory([logs]);
        var parser = new UserAgents(
            loggers.CreateLogger<UserAgents>(),
            clock,
            ua =>
            {
                calls++;
                clock.Offset += limit;
                return real.Parse(ua);
            },
            limit);

        Assert.Equal("Mobile Safari", parser.Parse(IPhone)!.Browser);
        Assert.Equal("iOS", parser.Parse(IPhone)!.Os);
        Assert.Equal("iPhone", parser.Parse(IPhone)!.DeviceModel);
        Assert.Equal(1, calls);
        Assert.Empty(logs.Messages);
    }

    // At a string's first sighting, and when it is tried again, the callers asking for it at once share one parse.
    [Fact]
    public async Task A_user_agent_is_parsed_once_however_many_ask_for_it_at_once()
    {
        var clock = new SteppedTime();
        var real = UAParser.Parser.GetDefault();
        var calls = 0;
        var failing = false;
        using var started = new SemaphoreSlim(0);
        using var release = new ManualResetEventSlim();
        var parser = new UserAgents(
            NullLogger<UserAgents>.Instance,
            clock,
            ua =>
            {
                Interlocked.Increment(ref calls);
                started.Release();
                release.Wait(TimeSpan.FromSeconds(30));
                return failing ? throw new RegexMatchTimeoutException() : real.Parse(ua);
            },
            TimeSpan.FromMinutes(10));

        async Task<UserAgentInfo?[]> AllAtOnceAsync()
        {
            release.Reset();
            var parses = Enumerable.Range(0, 8).Select(_ => Task.Run(() => parser.Parse("curl/8.5.0"))).ToList();
            Assert.True(await started.WaitAsync(TimeSpan.FromSeconds(30), Ct));
            // Give the others time to ask while the first parse is running.
            await Task.Delay(200, Ct);
            release.Set();
            return await Task.WhenAll(parses);
        }

        failing = true;
        Assert.All(await AllAtOnceAsync(), info => Assert.True(info!.IsEmpty));
        Assert.Equal(1, calls);

        failing = false;
        clock.Offset += UserAgents.FirstRetryAfter;
        Assert.All(await AllAtOnceAsync(), info => Assert.Equal("curl", info!.Browser));
        Assert.Equal(2, calls);
        Assert.Equal("curl", parser.Parse("curl/8.5.0")!.Browser);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task A_database_of_the_wrong_kind_is_a_warning_and_failed_lookups_are_logged_again_after_a_reload()
    {
        var logs = new ListLoggerProvider();
        new MmdbWriter("GeoLite2-ASN").Add("81.2.69.0/24", MmdbWriter.Asn(64500, "Example Net")).Write(Path.Combine(_dataPath, "geo", "asn.mmdb"));
        var broken = Path.Combine(_dataPath, "geo", "broken.mmdb");
        WriteBroken(broken, "not a number");
        var settings = new Dictionary<string, string>
        {
            ["Enrichment:GeoIp:CityDatabase"] = "geo/asn.mmdb", // the wrong way round
            ["Enrichment:GeoIp:AsnDatabase"] = "geo/broken.mmdb",
        };
        await using var factory = TellTailFactory.WithDataPath(_dataPath, settings, services: services => services.AddSingleton<ILoggerProvider>(logs));
        var admin = factory.CreateAuthenticatedClient();
        var geo = factory.Services.GetRequiredService<GeoIpDatabases>();
        await geo.WhenLoadedAsync(Ct);

        var saved = await admin.PutAsJsonAsync("/api/pipelines", new { processors = new[] { new { type = "geoip", field = "client" } } }, Ct);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal(
            "On this server the city database (Enrichment:GeoIp:CityDatabase) is a GeoLite2-ASN database, not a city or country one: it finds no locations. "
                + "Set it as the other database.",
            Assert.Single((await saved.Content.ReadFromJsonAsync<PipelineEndpoints.PipelineDto>(Ct))!.Warnings!["processors[0].type"]));
        Assert.Contains(logs.Messages, m => m.Text.Contains("is a GeoLite2-ASN database, not a city or country one", StringComparison.Ordinal));

        // A failed lookup is logged once per database loaded: again after a reload.
        static int Failed(ListLoggerProvider logs) => logs.Messages.Count(m => m.Text.StartsWith("A GeoIP lookup failed", StringComparison.Ordinal));
        await IngestAsync(factory, """{"client":"81.2.69.160"}""", """{"client":"81.2.69.161"}""");
        Assert.Equal(1, Failed(logs));
        WriteBroken(broken, "still not a number");
        geo.Check();
        await IngestAsync(factory, """{"client":"81.2.69.160"}""");
        Assert.Equal(2, Failed(logs));
    }

    // An ASN database whose record has text where the number goes: it loads, but a lookup in it fails.
    private static void WriteBroken(string path, string number) =>
        new MmdbWriter("GeoLite2-ASN").Add("81.2.69.0/24", new Dictionary<string, object> { ["autonomous_system_number"] = number }).Write(path);

    private static void WriteCity(string path, string city) => new MmdbWriter("GeoLite2-City")
        .Add("81.2.69.0/24", MmdbWriter.City("NO", "Norway", "03", "Oslo", city, 59.9127, 10.7461))
        .Add("2a02:ff00::/32", MmdbWriter.City("DE", "Germany", "BE", "Berlin", "Berlin", 52.52, 13.405))
        .Write(path);

    // A held table keeps only the indexes saved pipelines look up by: a test or a save's warnings by other key columns
    // build theirs in a temporary view, and an index no pipeline uses any more goes at the next refresh.
    [Fact]
    public async Task Tests_and_save_warnings_never_add_indexes_to_held_tables_and_unused_ones_are_dropped()
    {
        var clock = new OffsetTime();
        await using var factory = TellTailFactory.With(new Dictionary<string, string>(), services => services.AddSingleton<TimeProvider>(clock));
        var admin = factory.CreateAuthenticatedClient();
        var cache = factory.Services.GetRequiredService<LookupTableCache>();
        var csv = new StringBuilder("service,team,owner\n");
        for (var i = 0; i < 2000; i++)
        {
            csv.Append(CultureInfo.InvariantCulture, $"svc{i},team{i % 7},owner{i}\n");
        }

        Assert.Equal(HttpStatusCode.Created, (await admin.PutAsync("/api/lookup-tables/teams", Csv(csv.ToString()), Ct)).StatusCode);
        object[] byService = [new { type = "lookup", field = "svc", table = "teams", keyColumn = "service" }];
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/pipelines", new { processors = byService }, Ct)).StatusCode);
        var held = cache.Get("teams")!;
        var bytes = held.MemoryBytes;
        Assert.True(held.IsIndexed(0, ignoreCase: false));

        // The test pane, by two other key columns (its warnings count repeated keys by them too).
        var result = await TestAsync(admin, new
        {
            processors = new object[]
            {
                new { type = "lookup", field = "t", table = "teams", keyColumn = "team", prefix = "a_" },
                new { type = "lookup", field = "o", table = "teams", keyColumn = "owner", ignoreCase = true, prefix = "b_" },
            },
            @event = new { message = "m", t = "team3", o = "OWNER5" },
        });
        Assert.Equal("svc3", result.GetProperty("output").GetProperty("attributes").GetProperty("a_service").GetString());
        Assert.Equal("svc5", result.GetProperty("output").GetProperty("attributes").GetProperty("b_service").GetString());
        Assert.Contains("1993 rows repeat", result.GetProperty("warnings").GetProperty("processors[0].keyColumn")[0].GetString(), StringComparison.Ordinal);

        // A save's warnings, by other key columns.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var enrichment = scope.ServiceProvider.GetRequiredService<PipelineEnrichment>();
            var warnings = new Dictionary<string, string[]>();
            await enrichment.WarnAsync(
                [new LookupProcessor { Field = "t", Table = "teams", KeyColumn = "team", IgnoreCase = true }, new LookupProcessor { Field = "o", Table = "teams", KeyColumn = "owner" }],
                await factory.Services.GetRequiredService<IngestRedaction>().GetAsync(null, Ct),
                await enrichment.TablesAsync(Ct),
                warnings,
                Ct);
            Assert.Contains("1993 rows repeat", warnings["processors[0].keyColumn"][0], StringComparison.Ordinal);
        }

        Assert.Same(held, cache.Get("teams"));
        Assert.Equal(bytes, held.MemoryBytes);
        Assert.Equal(new[] { (0, false) }, held.Indexed);

        // A pipeline that looks up by another column: its index is built, and the old one is kept for the batches still
        // running the old pipeline; changed back, each is dropped once unused for KeepUnusedFor.
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync(
            "/api/pipelines", new { processors = new[] { new { type = "lookup", field = "t", table = "teams", keyColumn = "team", ignoreCase = true } } }, Ct)).StatusCode);
        Assert.Equal(new[] { (0, false), (1, true) }, cache.Get("teams")!.Indexed.Order());
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/pipelines", new { processors = byService }, Ct)).StatusCode);
        Assert.Equal(new[] { (0, false), (1, true) }, cache.Get("teams")!.Indexed.Order());
        clock.Offset = LookupTableCache.KeepUnusedFor;
        cache.Invalidate();
        await cache.RefreshAsync(Ct);
        Assert.Equal(new[] { (0, false) }, cache.Get("teams")!.Indexed);
        Assert.Equal(bytes, cache.Get("teams")!.MemoryBytes);
    }

    // The probe: another node changes the pipeline's key column. This node's tables refresh first (on their own timer):
    // the old index stays, so the old pipeline, still cached here, loses no lookups; once the pipelines reload, the new
    // column is indexed already. A table no pipeline uses any more is kept as long.
    [Fact]
    public async Task A_key_column_or_table_change_loses_no_lookups_while_the_old_pipeline_still_runs()
    {
        var clock = new OffsetTime();
        var logs = new ListLoggerProvider();
        await using var factory = TellTailFactory.With(new Dictionary<string, string>(), services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<ILoggerProvider>(logs);
        });
        var admin = factory.CreateAuthenticatedClient();
        var cache = factory.Services.GetRequiredService<LookupTableCache>();
        Assert.Equal(HttpStatusCode.Created, (await admin.PutAsync("/api/lookup-tables/teams", Csv("service,team\nbilling,one\nsearch,two\n"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await admin.PutAsync("/api/lookup-tables/owners", Csv("team,owner\none,ann\n"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync(
            "/api/pipelines", new { processors = new[] { new { type = "lookup", field = "svc", table = "teams", keyColumn = "service" } } }, Ct)).StatusCode);
        var run = await IngestAsync(factory, """{"svc":"billing"}""");
        Assert.Equal("one", Assert.Single(await EventsOfRun(factory, run)).Attributes["team"].GetString());

        async Task SaveElsewhereAsync(LookupProcessor processor)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            (await db.PipelineSettings.SingleAsync(Ct)).Processors = [processor];
            await db.SaveChangesAsync(Ct);
        }

        // Another node looks it up by team now; this node's tables refresh before its pipelines do.
        await SaveElsewhereAsync(new LookupProcessor { Field = "t", Table = "teams", KeyColumn = "team", Prefix = "by_" });
        clock.Offset = TimeSpan.FromSeconds(1);
        cache.Invalidate();
        await cache.RefreshAsync(Ct);
        Assert.Equal(new[] { (0, false), (1, false) }, cache.Get("teams")!.Indexed.Order());
        var events = Enumerable.Range(0, 10).Select(_ => """{"svc":"billing"}""").ToArray();
        run = await IngestAsync(factory, events);
        Assert.All(await EventsOfRun(factory, run), e => Assert.Equal("one", e.Attributes["team"].GetString()));

        // The pipelines reload: the new column was indexed already.
        clock.Offset = TimeSpan.FromSeconds(1) + ParsingPipelines.RefreshInterval;
        run = await IngestAsync(factory, """{"t":"two"}""");
        Assert.Equal("search", Assert.Single(await EventsOfRun(factory, run)).Attributes["by_service"].GetString());

        // Then it uses another table: the one it used before is kept as long, and both dropped after.
        await SaveElsewhereAsync(new LookupProcessor { Field = "t", Table = "owners", KeyColumn = "team" });
        cache.Invalidate();
        await cache.RefreshAsync(Ct);
        run = await IngestAsync(factory, """{"t":"two"}""");
        Assert.Equal("search", Assert.Single(await EventsOfRun(factory, run)).Attributes["by_service"].GetString());
        Assert.NotNull(cache.Get("owners"));

        clock.Offset += LookupTableCache.KeepUnusedFor;
        cache.Invalidate();
        await cache.RefreshAsync(Ct);
        Assert.Null(cache.Get("teams"));
        run = await IngestAsync(factory, """{"t":"one"}""");
        Assert.Equal("ann", Assert.Single(await EventsOfRun(factory, run)).Attributes["owner"].GetString());
        Assert.DoesNotContain(logs.Messages, m => m.Text.Contains("found no index", StringComparison.Ordinal));
    }

    // A pipeline's save holds and indexes what it will use before it commits, so it never runs here without it; one that
    // isn't saved after all keeps it only for KeepUnusedFor.
    [Fact]
    public async Task A_save_indexes_what_its_lookups_use_before_it_commits()
    {
        var clock = new OffsetTime();
        await using var factory = TellTailFactory.With(new Dictionary<string, string>(), services => services.AddSingleton<TimeProvider>(clock));
        var admin = factory.CreateAuthenticatedClient();
        var cache = factory.Services.GetRequiredService<LookupTableCache>();
        Assert.Equal(HttpStatusCode.Created, (await admin.PutAsync("/api/lookup-tables/teams", Csv("service,team\nbilling,one\n"), Ct)).StatusCode);

        await cache.PrepareAsync([new LookupProcessor { Field = "t", Table = "teams", KeyColumn = "team", IgnoreCase = true }], Ct);
        Assert.Equal(new[] { (1, true) }, cache.Get("teams")!.Indexed);

        clock.Offset = LookupTableCache.KeepUnusedFor;
        cache.Invalidate();
        await cache.RefreshAsync(Ct);
        Assert.Null(cache.Get("teams"));
    }

    // While the store is down, lookups that miss (a table or index not held) never refresh more often than the interval.
    [Fact]
    public async Task Misses_dont_refresh_more_often_than_the_interval_while_the_store_fails_or_once_a_refresh_couldnt_help()
    {
        var clock = new OffsetTime();
        var reads = new LookupTableReads();
        var logs = new ListLoggerProvider();
        await using var factory = TellTailFactory.With(new Dictionary<string, string>(), services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<ILoggerProvider>(logs);
            services.ConfigureDbContext<SqliteMetadataDbContext>(o => o.AddInterceptors(reads));
        });
        var admin = factory.CreateAuthenticatedClient();
        var cache = factory.Services.GetRequiredService<LookupTableCache>();
        Assert.Equal(HttpStatusCode.Created, (await admin.PutAsync("/api/lookup-tables/teams", Csv("service,team,owner\nbilling,one,ann\n"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await admin.PutAsync("/api/lookup-tables/later", Csv("a,b\n1,2\n"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync(
            "/api/pipelines", new { processors = new[] { new { type = "lookup", field = "svc", table = "teams", keyColumn = "service" } } }, Ct)).StatusCode);

        // A lookup by a column no saved pipeline uses (a pipeline loaded before a change): one refresh, then none, though
        // it goes on missing; logged once, and again once a refresh finds no pipeline uses it.
        reads.Commands.Clear();
        async Task<int> RefreshesAfterAsync(Action miss, int expected)
        {
            for (var second = 2; second <= 8; second++)
            {
                clock.Offset += TimeSpan.FromSeconds(1);
                miss();
                await Task.Delay(100, Ct);
                for (var wait = 0; wait < 50 && reads.Commands.Count < expected; wait++)
                {
                    await Task.Delay(20, Ct);
                }
            }

            await Task.Delay(200, Ct);
            return reads.Commands.Count;
        }

        Assert.Equal(1, await RefreshesAfterAsync(() => cache.NotIndexed("teams", "owner", ignoreCase: false), 1));
        Assert.Equal(2, logs.Messages.Count(m => m.Text.Contains("found no index for that column", StringComparison.Ordinal)));

        // The store fails: a refresh fails, then misses don't refresh again within the interval.
        clock.Offset += LookupTableCache.RefreshInterval;
        reads.Fail = true;
        cache.Invalidate();
        await cache.RefreshAsync(Ct);
        reads.Commands.Clear();
        Assert.Equal(0, await RefreshesAfterAsync(
            () =>
            {
                Assert.Null(cache.Find("later"));
                cache.NotIndexed("teams", "team", ignoreCase: true);
            },
            0));

        // An interval after the failure, a miss tries again.
        clock.Offset += LookupTableCache.RefreshInterval;
        Assert.Null(cache.Find("later"));
        for (var wait = 0; wait < 100 && reads.Commands.IsEmpty; wait++)
        {
            await Task.Delay(20, Ct);
        }

        Assert.Single(reads.Commands);
        reads.Fail = false;
    }

    // Save warnings read a table once for all the lookups on it; a table kept for tests goes once a minute old, also when
    // no refresh runs.
    [Fact]
    public async Task Save_warnings_read_a_table_once_and_kept_tables_go_after_a_minute()
    {
        var clock = new OffsetTime();
        var reads = new LookupTableReads();
        await using var factory = TellTailFactory.With(new Dictionary<string, string>(), services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.ConfigureDbContext<SqliteMetadataDbContext>(o => o.AddInterceptors(reads));
        });
        var admin = factory.CreateAuthenticatedClient();
        var cache = factory.Services.GetRequiredService<LookupTableCache>();
        Assert.Equal(HttpStatusCode.Created, (await admin.PutAsync("/api/lookup-tables/teams", Csv("service,team\nbilling,one\nbilling,two\n"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await admin.PutAsync("/api/lookup-tables/other", Csv("a,b\n1,2\n"), Ct)).StatusCode);
        reads.Commands.Clear();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var enrichment = scope.ServiceProvider.GetRequiredService<PipelineEnrichment>();
            var tables = await enrichment.TablesAsync(Ct);
            reads.Commands.Clear();
            var warnings = new Dictionary<string, string[]>();
            await enrichment.WarnAsync(
                [
                    new LookupProcessor { Field = "a", Table = "teams", KeyColumn = "service" },
                    new LookupProcessor { Field = "b", Table = "teams", KeyColumn = "service", Prefix = "b_" },
                    new LookupProcessor { Field = "c", Table = "teams", KeyColumn = "service", Prefix = "c_" },
                ],
                await factory.Services.GetRequiredService<IngestRedaction>().GetAsync(null, Ct),
                tables,
                warnings,
                Ct);
            Assert.Equal(3, warnings.Count);
            Assert.Equal(2, reads.Commands.Count);
        }

        Assert.Equal(1, cache.RecentCount);
        clock.Offset = LookupTableCache.RecentFor;
        Assert.NotNull(await cache.GetOrReadAsync("other", Ct));
        Assert.Equal(1, cache.RecentCount);
    }

    // A pipeline saved on another node can look a held table up by a column this node hasn't indexed: ingest never builds
    // the index; that event goes without, it's logged once, and a refresh in the background builds it.
    [Fact]
    public async Task A_lookup_by_a_column_not_indexed_here_yet_does_nothing_until_a_background_refresh_indexes_it()
    {
        var clock = new OffsetTime();
        var logs = new ListLoggerProvider();
        var reads = new LookupTableReads();
        await using var factory = TellTailFactory.With(new Dictionary<string, string>(), services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<ILoggerProvider>(logs);
            services.ConfigureDbContext<SqliteMetadataDbContext>(o => o.AddInterceptors(reads));
        });
        var admin = factory.CreateAuthenticatedClient();
        var cache = factory.Services.GetRequiredService<LookupTableCache>();
        Assert.Equal(HttpStatusCode.Created, (await admin.PutAsync("/api/lookup-tables/teams", Csv("service,team\nbilling,one\n"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync(
            "/api/pipelines", new { processors = new[] { new { type = "lookup", field = "svc", table = "teams", keyColumn = "service" } } }, Ct)).StatusCode);
        var held = cache.Get("teams")!;
        var bytes = held.MemoryBytes;

        // Another node saves a pipeline that looks it up by team; this node's pipelines see it before its tables refresh.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            (await db.PipelineSettings.SingleAsync(Ct)).Processors = [new LookupProcessor { Field = "t", Table = "teams", KeyColumn = "team", Prefix = "by_" }];
            await db.SaveChangesAsync(Ct);
        }

        // The refresh it starts is held up (a slow store), so what ingest itself did is seen alone: it built nothing.
        factory.Services.GetRequiredService<ParsingPipelines>().Invalidate();
        clock.Offset = TimeSpan.FromSeconds(2);
        reads.Delay = TimeSpan.FromSeconds(2);
        var run = await IngestAsync(factory, """{"t":"one"}""");
        Assert.False(Assert.Single(await EventsOfRun(factory, run)).Attributes.ContainsKey("by_service"));
        Assert.Equal(bytes, held.MemoryBytes);
        Assert.False(held.IsIndexed(1, ignoreCase: false));
        reads.Delay = TimeSpan.Zero;

        string? service = null;
        for (var attempt = 0; attempt < 100 && service is null; attempt++)
        {
            run = await IngestAsync(factory, """{"t":"one"}""");
            service = Assert.Single(await EventsOfRun(factory, run)).Attributes.TryGetValue("by_service", out var found) ? found.GetString() : null;
            await Task.Delay(50, Ct);
        }

        Assert.Equal("billing", service);
        Assert.Equal(new[] { (0, false), (1, false) }, cache.Get("teams")!.Indexed.Order());
        Assert.Single(logs.Messages, m => m.Text.Contains("found no index for that column", StringComparison.Ordinal));
    }

    // While the first load after startup is slow, batches wait until one deadline (5 s from the first that waited), then
    // none waits; it's logged once.
    [Fact]
    public async Task Ingest_waits_for_the_first_load_until_one_shared_deadline_and_logs_it_once()
    {
        var reads = new LookupTableReads();
        var logs = new ListLoggerProvider();
        await using var factory = TellTailFactory.With(new Dictionary<string, string>(), services =>
        {
            services.AddSingleton<ILoggerProvider>(logs);
            services.ConfigureDbContext<SqliteMetadataDbContext>(o => o.AddInterceptors(reads));
        });
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<LookupTableService>().SaveAsync(
                "teams", ["service", "team"], 1, "service,team\nbilling,one\n", 25, DateTimeOffset.UtcNow, Ct);
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            (await db.PipelineSettings.SingleAsync(Ct)).Processors = [new LookupProcessor { Field = "svc", Table = "teams", KeyColumn = "service" }];
            await db.SaveChangesAsync(Ct);
        }

        reads.Delay = TimeSpan.FromSeconds(8);
        var started = Stopwatch.GetTimestamp();
        var run = await IngestAsync(factory, """{"svc":"billing"}""");
        var first = Stopwatch.GetElapsedTime(started);
        Assert.InRange(first, TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(7.5));
        Assert.False(Assert.Single(await EventsOfRun(factory, run)).Attributes.ContainsKey("team"));

        started = Stopwatch.GetTimestamp();
        await IngestAsync(factory, """{"svc":"billing"}""");
        await IngestAsync(factory, """{"svc":"billing"}""");
        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(2), $"Ingest took {Stopwatch.GetElapsedTime(started)}.");
        Assert.Single(logs.Messages, m => m.Text.StartsWith("The lookup tables weren't read within 5 s", StringComparison.Ordinal));
        reads.Delay = TimeSpan.Zero;
    }

    // What is stored is unknown until a read succeeds: a failed first read never says a table doesn't exist.
    [Fact]
    public async Task A_failed_first_read_doesnt_call_a_table_missing()
    {
        var reads = new LookupTableReads();
        var logs = new ListLoggerProvider();
        await using var factory = TellTailFactory.With(new Dictionary<string, string>(), services =>
        {
            services.AddSingleton<ILoggerProvider>(logs);
            services.ConfigureDbContext<SqliteMetadataDbContext>(o => o.AddInterceptors(reads));
        });
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            (await db.PipelineSettings.SingleAsync(Ct)).Processors = [new LookupProcessor { Field = "svc", Table = "teams", KeyColumn = "service" }];
            await db.SaveChangesAsync(Ct);
        }

        var cache = factory.Services.GetRequiredService<LookupTableCache>();
        reads.Fail = true;
        cache.Invalidate();
        await cache.RefreshAsync(Ct);
        Assert.Null(cache.Find("teams"));
        await Task.Delay(TimeSpan.FromSeconds(1.2), Ct);
        Assert.Null(cache.Find("teams"));
        Assert.Single(logs.Messages, m => m.Text.StartsWith("Couldn't read the lookup tables", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Messages, m => m.Text.Contains("doesn't exist", StringComparison.Ordinal));

        reads.Fail = false;
        cache.Invalidate();
        await cache.RefreshAsync(Ct);
        Assert.Null(cache.Find("teams"));
        Assert.Single(logs.Messages, m => m.Text.StartsWith("Lookup table teams is used by a parsing pipeline but doesn't exist", StringComparison.Ordinal));
    }

    // A table no pipeline uses, read for tests and save warnings, is kept (by version) for a minute instead of read each time.
    [Fact]
    public async Task A_table_no_pipeline_uses_is_read_once_a_minute_for_tests()
    {
        var clock = new OffsetTime();
        var reads = new LookupTableReads();
        await using var factory = TellTailFactory.With(new Dictionary<string, string>(), services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.ConfigureDbContext<SqliteMetadataDbContext>(o => o.AddInterceptors(reads));
        });
        var admin = factory.CreateAuthenticatedClient();
        Assert.Equal(HttpStatusCode.Created, (await admin.PutAsync("/api/lookup-tables/teams", Csv("service,team\nbilling,one\n"), Ct)).StatusCode);
        reads.Commands.Clear();
        int ContentReads() => reads.Commands.Count(c =>
            c.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) && c.Contains("\"Content\"", StringComparison.Ordinal));
        async Task<string?> TeamAsync() => (await TestAsync(admin, new
        {
            processors = new[] { new { type = "lookup", field = "svc", table = "teams", keyColumn = "service" } },
            @event = new { message = "m", svc = "billing" },
        })).GetProperty("output").GetProperty("attributes").GetProperty("team").GetString();

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal("one", await TeamAsync());
        }

        Assert.Equal(1, ContentReads());
        Assert.Null(factory.Services.GetRequiredService<LookupTableCache>().Get("teams"));

        // A new version is read again, and so is one kept for a minute.
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsync("/api/lookup-tables/teams", Csv("service,team\nbilling,two\n"), Ct)).StatusCode);
        Assert.Equal("two", await TeamAsync());
        Assert.Equal(2, ContentReads());
        clock.Offset = LookupTableCache.RecentFor;
        Assert.Equal("two", await TeamAsync());
        Assert.Equal(3, ContentReads());
    }

    // A Fire TV model is looked for in the whole device part, not only where "aft" first appears.
    [Fact]
    public void A_fire_tv_model_is_found_past_an_earlier_aft()
    {
        var nothing = UAParser.Parser.GetDefault().Parse("curl/8.5.0");
        var parser = new UserAgents(NullLogger<UserAgents>.Instance, TimeProvider.System, _ => nothing, TimeSpan.FromMinutes(10));
        Assert.Equal("tv", parser.Parse("Minecraft/1.0 (Linux; Android 9; AFTKA Build/PS7633.3445N)")!.DeviceType);
        Assert.Equal("tv", parser.Parse("App/2.0 (Linux; Android 9; aftermath; AFTMM)")!.DeviceType);
        Assert.Null(parser.Parse("Minecraft/1.0 (Windows NT 10.0; Win64)")!.DeviceType);
        Assert.Null(parser.Parse("App/2.0 (Linux; aftkm; AFTERx)")!.DeviceType);
        Assert.Null(parser.Parse("AFTMM/1.0 (Linux)")!.DeviceType);
    }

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

    /// <summary>Records the store's reads of lookup tables, and can make them slow.</summary>
    private sealed class LookupTableReads : DbCommandInterceptor
    {
        public ConcurrentQueue<string> Commands { get; } = new();

        public TimeSpan Delay { get; set; }

        /// <summary>Whether reads fail (the store unavailable).</summary>
        public bool Fail { get; set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("\"LookupTables\"", StringComparison.Ordinal))
            {
                Commands.Enqueue(command.CommandText);
                if (Fail)
                {
                    throw new InvalidOperationException("The store is unavailable.");
                }

                if (Delay > TimeSpan.Zero)
                {
                    await Task.Delay(Delay, cancellationToken);
                }
            }

            return result;
        }
    }

    /// <summary>The system clock moved forward by <see cref="Offset"/>.</summary>
    private sealed class OffsetTime : TimeProvider
    {
        public TimeSpan Offset { get; set; }

        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + Offset;
    }

    /// <summary>
    /// A stopped clock whose timestamps (elapsed time) move only when <see cref="Offset"/> does, so a pause on a busy
    /// machine can't carry a test past a deadline it checks. Its wall clock runs backward as they move forward (as if it
    /// were set back): a wait measured on the wall clock would never end.
    /// </summary>
    private sealed class SteppedTime : TimeProvider
    {
        private readonly DateTimeOffset _start = System.GetUtcNow();

        public TimeSpan Offset { get; set; }

        public override DateTimeOffset GetUtcNow() => _start - Offset;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Offset.Ticks;
    }
}
