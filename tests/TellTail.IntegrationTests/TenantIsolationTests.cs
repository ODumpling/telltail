using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;
using TellTail.Alerts;
using TellTail.Data.Users;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// The default tenant and two others (<c>acme</c>, <c>globex</c>) in one server, each with one of everything, all of it
/// marked with whose it is. The ids are the same in each (every store counts from 1), so a read or a change that reached
/// another tenant's would find something there.
/// </summary>
public abstract class TenantIsolationFixture : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>One tenant: its host, its marker, clients of it (an Admin's, and one with no sign-in) and what was made in it.</summary>
    public sealed record Home(string Host, string Marker, HttpClient Admin, HttpClient Anonymous, FakeReportMailer Mailer)
    {
        public string Key { get; set; } = "";

        public string ReadKey { get; set; } = "";

        public string AccessToken { get; set; } = "";

        public string Cookie { get; set; } = "";

        /// <summary>What the GET endpoints' paths need, by name.</summary>
        public Dictionary<string, string> Ids { get; } = [];
    }

    public TellTailFactory Server { get; private set; } = null!;

    public HttpClient SuperAdmin { get; private set; } = null!;

    public IReadOnlyList<Home> Homes { get; private set; } = [];

    public FakeLlmServer Llm { get; private set; } = null!;

    /// <summary>Why the stores can't be had, or null.</summary>
    protected virtual string? Unavailable => null;

    protected abstract Task<Dictionary<string, string>> StoreSettingsAsync();

    public virtual async ValueTask InitializeAsync()
    {
        var stores = await StoreSettingsAsync();
        if (Unavailable is not null)
        {
            return;
        }

        Llm = await FakeLlmServer.StartAsync();
        var settings = Tenancy.Settings(
            ("Assistant:AllowLoopback", "true"), ("Tenants:Defaults:Assistant:AllowLoopback", "true"),
            ("HttpChecks:AllowLoopback", "true"), ("Tenants:Defaults:HttpChecks:AllowLoopback", "true"),
            // Email set up, so reports can be saved; they go through a FakeReportMailer.
            ("Alerts:Email:Host", "127.0.0.1"), ("Alerts:Email:From", "TellTail <alerts@telltail.test>"),
            ("Tenants:Defaults:Alerts:Email:Host", "127.0.0.1"), ("Tenants:Defaults:Alerts:Email:From", "{tenant} <alerts@telltail.test>"),
            ("Storage:Retention:Interval", "1.00:00:00"));
        foreach (var (key, value) in stores)
        {
            settings[key] = value;
        }

        var mailers = new Dictionary<string, FakeReportMailer> { [""] = new(), ["acme"] = new(), ["globex"] = new() };
        Server = TellTailFactory.With(settings, services => services.AddSingleton<IReportMailer>(mailers[""]));
        Server.Services.GetRequiredService<TenantApps>().ConfigureServices = (services, slug) => services.AddSingleton<IReportMailer>(mailers.GetValueOrDefault(slug) ?? new());
        SuperAdmin = await Server.SuperAdminAsync();

        var homes = new List<Home> { new("localhost", "markdefault", Server.CreateAuthenticatedClient(), Server.At("localhost", cookies: false), mailers[""]) };
        foreach (var slug in new[] { "acme", "globex" })
        {
            homes.Add(new($"{slug}.{Tenancy.Domain}", $"mark{slug}", await Server.CreateTenantAsync(SuperAdmin, slug), Server.Tenant(slug, cookies: false), mailers[slug]));
        }

        Homes = homes;
        foreach (var home in homes)
        {
            await SeedAsync(home);
        }
    }

    public virtual async ValueTask DisposeAsync()
    {
        if (Server is not null)
        {
            await Server.DisposeAsync();
            await Llm.DisposeAsync();
        }

        GC.SuppressFinalize(this);
    }

    public void SkipIfUnavailable()
    {
        if (Unavailable is { } why)
        {
            Assert.Skip(why);
        }
    }

    public Home Default => Homes[0];

    public Home Acme => Homes[1];

    public Home Globex => Homes[2];

    /// <summary>The services of a home's container.</summary>
    public IServiceProvider Services(Home home) => home == Default ? Server.Services : Server.TenantServices(home.Host.Split('.')[0]);

    /// <summary>One of everything there is an endpoint to read, made the way its users would.</summary>
    private async Task SeedAsync(Home home)
    {
        var (admin, mark) = (home.Admin, home.Marker);
        home.Key = await Tenancy.ApiKeyAsync(admin);
        home.ReadKey = await Tenancy.ApiKeyAsync(admin, "read");
        home.Cookie = await Server.CookieAsync(home.Host);
        home.AccessToken = (await Post("/api/auth/tokens", new { name = mark, expiresInDays = 30 })).GetProperty("token").GetString()!;

        var user = await Post("/api/users", new { userName = mark, password = TellTailFactory.AdminPassword, role = "Viewer" });
        home.Ids["user"] = user.GetProperty("id").GetString()!;
        home.Ids["key"] = (await Post("/api/apikeys", new { title = mark, permissions = new[] { "ingest" } })).GetProperty("apiKey").GetProperty("id").ToString();
        await Put("/api/ingest-filters", new { filters = new[] { new { filter = $"Dropped = '{mark}'", mode = "drop" } } });
        await Put("/api/redaction", new { rules = new[] { new { pattern = $"{mark}_secret", action = "drop" } } });
        var table = new StringContent($"service,team\nbilling,{mark}\n", Encoding.UTF8, "text/csv");
        (await admin.PutAsync("/api/lookup-tables/teams", table, Ct)).EnsureSuccessStatusCode();
        await Put("/api/pipelines", new { processors = new object[] { new { type = "set", field = "pipeline", value = mark, condition = "Missing = true" } } });

        // Telemetry: events (one with an exception), spans, metric points and a profile.
        var events = new object[]
        {
            new { message = $"hello from {mark}", level = "Error", service = mark, timestamp = DateTimeOffset.UtcNow, owner = mark, dropped = "no", elapsed = 5, host = mark },
            new { message = $"failed in {mark}", level = "Error", service = mark, timestamp = DateTimeOffset.UtcNow, exception = $"System.InvalidOperationException: {mark}\n   at {mark}.Run()" },
        };
        await Send("/api/ingest/json", JsonContent.Create(events));
        home.Ids["trace"] = Convert.ToHexStringLower(Guid.NewGuid().ToByteArray());
        var spans = OtlpTraceTests.Request(home.Ids["trace"]);
        foreach (var resource in spans.ResourceSpans)
        {
            resource.Resource.Attributes.Single(a => a.Key == "service.name").Value.StringValue = mark;
        }

        await Send("/v1/traces", ProfileIngestTests.Protobuf(spans));
        await Send("/v1/metrics", OtlpMetricTests.Protobuf(OtlpMetricTests.Request(mark)));
        await Send("/v1development/profiles", ProfileIngestTests.Protobuf(ProfileIngestTests.Request(mark)));

        var messages = (await admin.GetFromJsonAsync<JsonElement>($"/api/events?limit=10&filter={Uri.EscapeDataString("has(owner)")}", Ct)).GetProperty("events");
        home.Ids["event"] = messages[0].GetProperty("id").GetString()!;
        await Tenancy.EventuallyAsync(
            async () =>
            {
                var groups = (await admin.GetFromJsonAsync<JsonElement>("/api/errors?from=2026-12-01T00:00:00Z", Ct)).GetProperty("groups").EnumerateArray()
                    .Where(g => g.GetRawText().Contains(mark, StringComparison.Ordinal)).ToList();
                home.Ids["fingerprint"] = groups.Count == 0 ? "" : groups[0].GetProperty("fingerprint").GetString()!;
                return groups.Count > 0;
            },
            "the error group");

        var channel = await Id("/api/alerts/channels", new { name = mark, kind = "email", recipients = $"{mark}@example.com" });
        home.Ids["channel"] = channel;
        home.Ids["signal"] = await Id("/api/signals", new { title = mark, filter = $"@Service = '{mark}'" });
        home.Ids["alert"] = await Id("/api/alerts", new
        {
            title = mark,
            query = "select count(*) group by @Service",
            @operator = ">",
            threshold = 100000,
            window = "1h",
            interval = "1m",
            suppressFor = "0s",
            channelIds = new[] { int.Parse(channel, null) },
        });
        await Services(home).GetRequiredService<AlertRunner>().EvaluateAsync(int.Parse(home.Ids["alert"], null), DateTimeOffset.UtcNow.AddSeconds(1), Ct);
        home.Ids["anomaly"] = await Id("/api/alerts", new
        {
            title = $"{mark} anomaly",
            query = "select count(*) group by @Service",
            window = "1h",
            interval = "1m",
            suppressFor = "5m",
            anomaly = new { sensitivity = 4, direction = "above", minHistory = "3d" },
        });
        home.Ids["dashboard"] = await Id("/api/dashboards", new
        {
            title = mark,
            panels = new[] { new { title = mark, query = "select count(*) group by @Service", visualization = "table", width = 6, height = 2 } },
        });
        home.Ids["field"] = await Id("/api/computed-fields", new { name = "who", kind = "expression", expression = "@Service", description = mark });
        home.Ids["rollup"] = await Id("/api/rollups", new { name = mark, query = "select count(*) group by @Service", interval = "5m", retainDays = 400 });
        home.Ids["policy"] = await Id("/api/access-policies", new { name = mark, filter = $"@Service = '{mark}'", hiddenAttributes = new[] { "Email" }, roles = new[] { "Viewer" } });
        home.Ids["output"] = await Id("/api/forwarding/outputs", new { name = mark, kind = "clef", url = $"https://{mark}.example.com/ingest/clef", enabled = false });
        home.Ids["check"] = await Id("/api/http-checks", new { name = mark, url = $"http://localhost:9/{mark}", enabled = false });
        home.Ids["report"] = await Id("/api/reports", new
        {
            title = mark,
            kind = "query",
            query = "select count(*) group by @Service",
            format = "csv",
            intervalMinutes = 60,
            timeRange = "24h",
            recipients = $"{mark}@example.com",
            enabled = true,
        });
        home.Ids["workspace"] = await Id("/api/workspaces", new
        {
            title = mark,
            shared = true,
            signalIds = new[] { int.Parse(home.Ids["signal"], null) },
            queries = new[] { new { title = mark, kind = "events", query = "@Level = 'Error'" } },
        });
        await Post("/api/pins", new { eventId = home.Ids["event"], note = mark });
        (await admin.PostAsJsonAsync("/api/query-history", new { kind = "events", query = $"@Service = '{mark}'" }, Ct)).EnsureSuccessStatusCode();
        await Put("/api/assistant/settings", new { enabled = true, provider = "anthropic", baseUrl = Llm.Url, model = $"model-{mark}", apiKey = $"key-{mark}", dataSharing = true });
        (await admin.PostAsJsonAsync("/api/admin/backup", new { passphrase = "backup passphrase" }, Ct)).EnsureSuccessStatusCode();

        async Task<JsonElement> Post(string path, object body)
        {
            var response = await admin.PostAsJsonAsync(path, body, Ct);
            Assert.True(response.IsSuccessStatusCode, $"{home.Host}{path}: {response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
            return await response.JsonAsync();
        }

        async Task<string> Id(string path, object body) => (await Post(path, body)).GetProperty("id").ToString();

        async Task Put(string path, object body)
        {
            var response = await admin.PutAsJsonAsync(path, body, Ct);
            Assert.True(response.IsSuccessStatusCode, $"{home.Host}{path}: {response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
        }

        async Task Send(string path, HttpContent content)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
            request.Headers.Authorization = new("Bearer", home.Key);
            var response = await home.Anonymous.SendAsync(request, Ct);
            Assert.True(response.IsSuccessStatusCode, $"{home.Host}{path}: {response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
        }
    }

    /// <summary>Whether an answer must hold the tenant's marker, may have nothing of its own to show, or may even be an error.</summary>
    public enum Shows
    {
        Marker,
        Nothing,
        Error,
    }

    private const string Range = "from=2026-12-01T00:00:00Z&to={now+1h}";

    // One end for all reads of a run, so the same read answers the same while nothing changes.
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    /// <summary>Every GET endpoint by name: where to read what <see cref="SeedAsync"/> made. A new endpoint needs a row.</summary>
    public static readonly Dictionary<string, (Shows Shows, string Path)> Reads = new()
    {
        ["GetVersion"] = (Shows.Nothing, "/api/version"),
        ["GetAuthState"] = (Shows.Nothing, "/api/auth/state"),
        ["ListUsers"] = (Shows.Marker, "/api/users"),
        ["ListAccessTokens"] = (Shows.Marker, "/api/auth/tokens"),
        ["ListUserAccessTokens"] = (Shows.Nothing, "/api/users/{user}/tokens"),
        ["ListApiKeys"] = (Shows.Marker, "/api/apikeys"),
        ["ListAccessPolicies"] = (Shows.Marker, "/api/access-policies"),
        ["GetAccessPolicy"] = (Shows.Marker, "/api/access-policies/{policy}"),
        ["GetIngestFilters"] = (Shows.Marker, "/api/ingest-filters"),
        ["GetRedaction"] = (Shows.Marker, "/api/redaction"),
        ["GetPipeline"] = (Shows.Marker, "/api/pipelines"),
        ["GetPipelinePatterns"] = (Shows.Nothing, "/api/pipelines/patterns"),
        ["ListLookupTables"] = (Shows.Nothing, "/api/lookup-tables"),
        ["GetLookupTable"] = (Shows.Marker, "/api/lookup-tables/teams"),
        ["DownloadLookupTable"] = (Shows.Marker, "/api/lookup-tables/teams/csv"),
        ["ListComputedFields"] = (Shows.Marker, "/api/computed-fields"),
        ["GetComputedField"] = (Shows.Marker, "/api/computed-fields/{field}"),
        ["SearchEvents"] = (Shows.Marker, "/api/events?limit=1000"),
        ["ExportEvents"] = (Shows.Marker, "/api/events/export?format=csv"),
        ["GetEvent"] = (Shows.Marker, "/api/events/{event}"),
        ["GetEventComputedFields"] = (Shows.Marker, "/api/events/{event}/computed"),
        ["GetEventContext"] = (Shows.Marker, "/api/events/{event}/context"),
        ["ListEventPatterns"] = (Shows.Marker, $"/api/events/patterns?{Range}"),
        ["AnalyzeRateChange"] = (Shows.Marker, "/api/events/rate-change?from={now-1h}&to={now+1h}"),
        ["ListErrorGroups"] = (Shows.Marker, $"/api/errors?{Range}"),
        ["GetErrorGroup"] = (Shows.Marker, $"/api/errors/{{fingerprint}}?{Range}"),
        ["ListProperties"] = (Shows.Marker, "/api/properties"),
        ["ListTraces"] = (Shows.Marker, $"/api/traces?{Range}"),
        ["GetTrace"] = (Shows.Marker, "/api/traces/{trace}"),
        ["GetServiceMap"] = (Shows.Marker, $"/api/traces/service-map?{Range}"),
        ["ListServicePerformance"] = (Shows.Marker, $"/api/traces/services?{Range}"),
        ["ListServiceOperations"] = (Shows.Nothing, $"/api/traces/services/{{mark}}/operations?{Range}"),
        ["GetServiceLatency"] = (Shows.Nothing, $"/api/traces/services/{{mark}}/latency?{Range}"),
        ["GetServiceSeries"] = (Shows.Nothing, $"/api/traces/services/{{mark}}/series?{Range}"),
        ["ListMetrics"] = (Shows.Marker, $"/api/metrics?{Range}"),
        ["ListMetricAttributes"] = (Shows.Nothing, $"/api/metrics/attributes?name=test.{{mark}}.cpu&{Range}"),
        ["ListProfileTypes"] = (Shows.Marker, $"/api/profiles/types?{Range}"),
        ["GetFlameGraph"] = (Shows.Nothing, $"/api/profiles/flamegraph?type=cpu:nanoseconds&{Range}"),
        ["GetProfileSeries"] = (Shows.Nothing, $"/api/profiles/series?type=cpu:nanoseconds&{Range}"),
        ["ListPins"] = (Shows.Marker, "/api/pins"),
        ["GetPin"] = (Shows.Marker, "/api/pins/{event}"),
        ["ListQueryHistory"] = (Shows.Marker, "/api/query-history"),
        ["ListSignals"] = (Shows.Marker, "/api/signals"),
        ["GetSignal"] = (Shows.Marker, "/api/signals/{signal}"),
        ["ListDashboards"] = (Shows.Marker, "/api/dashboards"),
        ["GetDashboard"] = (Shows.Marker, "/api/dashboards/{dashboard}"),
        ["ListWorkspaces"] = (Shows.Marker, "/api/workspaces"),
        ["GetWorkspace"] = (Shows.Marker, "/api/workspaces/{workspace}"),
        ["ListRollups"] = (Shows.Marker, "/api/rollups"),
        ["GetRollup"] = (Shows.Marker, "/api/rollups/{rollup}"),
        ["ListAlertChannels"] = (Shows.Marker, "/api/alerts/channels"),
        ["ListAlerts"] = (Shows.Marker, "/api/alerts"),
        ["GetAlert"] = (Shows.Marker, "/api/alerts/{alert}"),
        ["GetAlertHistory"] = (Shows.Nothing, "/api/alerts/{alert}/history"),
        ["ListAlertGroups"] = (Shows.Marker, "/api/alerts/{alert}/groups"),
        ["GetAlertAnomaly"] = (Shows.Error, "/api/alerts/{anomaly}/anomaly"),
        ["ListReports"] = (Shows.Marker, "/api/reports"),
        ["GetReportConfig"] = (Shows.Nothing, "/api/reports/config"),
        ["GetReport"] = (Shows.Marker, "/api/reports/{report}"),
        ["ListHttpChecks"] = (Shows.Marker, "/api/http-checks"),
        ["GetHttpCheckConfig"] = (Shows.Nothing, "/api/http-checks/config"),
        ["GetHttpCheck"] = (Shows.Marker, "/api/http-checks/{check}"),
        ["ListForwardingOutputs"] = (Shows.Marker, "/api/forwarding/outputs"),
        ["ListPlugins"] = (Shows.Nothing, "/api/plugins"),
        ["ListPluginInstances"] = (Shows.Nothing, "/api/plugins/instances"),
        ["ListPluginNotifiers"] = (Shows.Nothing, "/api/plugins/notifiers"),
        ["GetAssistant"] = (Shows.Nothing, "/api/assistant"),
        ["GetAssistantSettings"] = (Shows.Marker, "/api/assistant/settings"),
        ["ExportTemplates"] = (Shows.Marker, "/api/templates/export"),
        ["GetRetention"] = (Shows.Nothing, "/api/retention"),
        ["SearchAudit"] = (Shows.Marker, "/api/audit?limit=500"),
        ["GetBackupStatus"] = (Shows.Nothing, "/api/admin/backup"),
        ["GetSnapshotStatus"] = (Shows.Error, "/api/admin/snapshots"),
        ["GetStorage"] = (Shows.Nothing, "/api/admin/storage"),
        ["GetStorageUsage"] = (Shows.Marker, $"/api/admin/storage/usage?by=service&{Range}"),
        ["GetStorageMigration"] = (Shows.Nothing, "/api/admin/storage/migration"),
    };

    /// <summary>The path of an endpoint with the ids of <paramref name="ids"/>.</summary>
    public static string PathOf(string endpoint, Home ids)
    {
        var path = Reads[endpoint].Path
            .Replace("{mark}", ids.Marker, StringComparison.Ordinal)
            .Replace("{now-1h}", Now.AddHours(-1).ToString("yyyy-MM-ddTHH:mm:ssZ"), StringComparison.Ordinal)
            .Replace("{now+1h}", Now.AddHours(1).ToString("yyyy-MM-ddTHH:mm:ssZ"), StringComparison.Ordinal);
        foreach (var (name, id) in ids.Ids)
        {
            path = path.Replace($"{{{name}}}", id, StringComparison.Ordinal);
        }

        return path;
    }
}

/// <summary>Tenants in one server read, get and change nothing of each other's, or of the default tenant's. Subclasses pick the stores.</summary>
public abstract class TenantIsolationTests(TenantIsolationFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task Every_endpoint_that_reads_answers_with_the_tenants_own_data()
    {
        fixture.SkipIfUnavailable();
        var problems = new List<string>();
        foreach (var home in fixture.Homes)
        {
            foreach (var endpoint in Endpoints(home))
            {
                if (!TenantIsolationFixture.Reads.TryGetValue(endpoint, out var read))
                {
                    problems.Add($"{endpoint}: add it to TenantIsolationFixture.Reads, so it is checked too");
                    continue;
                }

                var (status, body) = await Get(home.Admin, TenantIsolationFixture.PathOf(endpoint, home));
                if (read.Shows != TenantIsolationFixture.Shows.Error && status != HttpStatusCode.OK)
                {
                    problems.Add($"{home.Host} {endpoint}: {status} {body}");
                }
                else if (read.Shows == TenantIsolationFixture.Shows.Marker && !body.Contains(home.Marker, StringComparison.Ordinal))
                {
                    problems.Add($"{home.Host} {endpoint} shows nothing of its own: {body}");
                }

                AssertNothingOfOthers(home, endpoint, body);

                // Where the server keeps things is the operator's business, not a tenant's.
                if (home != fixture.Default && body.Replace(@"\\", @"\", StringComparison.Ordinal).Contains(fixture.Server.DataPath, StringComparison.OrdinalIgnoreCase))
                {
                    problems.Add($"{home.Host} {endpoint} shows a path on the server: {body}");
                }
            }
        }

        Assert.True(problems.Count == 0, string.Join('\n', problems));
    }

    [Fact]
    public async Task Ids_of_another_tenant_find_nothing_of_it()
    {
        fixture.SkipIfUnavailable();
        foreach (var home in fixture.Homes)
        {
            foreach (var other in fixture.Homes.Where(h => h != home))
            {
                foreach (var endpoint in Endpoints(home))
                {
                    var (status, body) = await Get(home.Admin, TenantIsolationFixture.PathOf(endpoint, other));

                    // What the request named itself is echoed at most.
                    if (!TenantIsolationFixture.Reads[endpoint].Path.Contains("{mark}", StringComparison.Ordinal))
                    {
                        AssertNothingOfOthers(home, endpoint, body);
                    }

                    // Ids that aren't counted from 1 in each are of nothing here.
                    if (endpoint is "GetEvent" or "GetEventComputedFields" or "GetEventContext" or "GetPin" or "GetTrace" or "ListUserAccessTokens")
                    {
                        Assert.True(status == HttpStatusCode.NotFound, $"{home.Host} {endpoint}: {status} {body}");
                    }
                }
            }
        }
    }

    [Fact]
    public async Task Queries_and_the_assistant_see_only_the_tenants_own()
    {
        fixture.SkipIfUnavailable();
        foreach (var home in fixture.Homes)
        {
            foreach (var query in new[] { "select count(*) group by @Service", "select count(*) group by @Message", $"metric avg(test.{home.Marker}.cpu) group by @Service" })
            {
                var result = await home.Admin.PostAsJsonAsync("/api/query", new { query, from = "2026-12-01T00:00:00Z" }, Ct);
                var body = await result.Content.ReadAsStringAsync(Ct);
                Assert.True(result.IsSuccessStatusCode, body);
                AssertNothingOfOthers(home, query, body);
            }

            foreach (var other in fixture.Homes.Where(h => h != home))
            {
                var foreign = await home.Admin.PostAsJsonAsync("/api/query", new { query = $"metric avg(test.{other.Marker}.cpu)", from = "2026-12-01T00:00:00Z" }, Ct);
                Assert.Equal(0, (await foreign.JsonAsync()).GetProperty("rows").EnumerateArray().Count(r => r.EnumerateArray().Any(v => v.ValueKind == JsonValueKind.Number)));
            }

            var alert = await home.Admin.PostAsJsonAsync("/api/alerts/preview", new { query = "select count(*) group by @Service", @operator = ">", threshold = 0, window = "1d" }, Ct);
            AssertNothingOfOthers(home, "PreviewAlert", await alert.Content.ReadAsStringAsync(Ct));

            fixture.Llm.Requests.Clear();
            (await home.Admin.PostAsJsonAsync("/api/assistant/query", new { question = "What failed?" }, Ct)).EnsureSuccessStatusCode();
            (await home.Admin.PostAsJsonAsync("/api/assistant/explain", new { eventId = home.Ids["event"] }, Ct)).EnsureSuccessStatusCode();
            Assert.All(fixture.Llm.Requests, r =>
            {
                // Its own model, key, and data.
                Assert.Contains($"model-{home.Marker}", r.Body, StringComparison.Ordinal);
                Assert.Equal($"key-{home.Marker}", r.Headers["x-api-key"]);
                AssertNothingOfOthers(home, "assistant", r.Body);
            });
            Assert.Contains(fixture.Llm.Requests, r => r.Body.Contains($"hello from {home.Marker}", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task A_tenants_credentials_are_worth_nothing_elsewhere()
    {
        fixture.SkipIfUnavailable();
        foreach (var home in fixture.Homes)
        {
            Assert.Equal(HttpStatusCode.OK, await Status(home, "/api/events", bearer: home.ReadKey));
            Assert.Equal(HttpStatusCode.OK, await Status(home, "/api/users", bearer: home.AccessToken));
            Assert.Equal(HttpStatusCode.OK, await Status(home, "/api/users", cookie: home.Cookie));
            foreach (var other in fixture.Homes.Where(h => h != home))
            {
                var before = await Tenancy.MessagesAsync(home.Admin);
                Assert.Equal(HttpStatusCode.Unauthorized, await Status(home, "/api/events", bearer: other.ReadKey));
                Assert.Equal(HttpStatusCode.Unauthorized, await Status(home, "/api/users", bearer: other.AccessToken));
                Assert.Equal(HttpStatusCode.Unauthorized, await Status(home, "/api/users", cookie: other.Cookie));
                Assert.Equal(HttpStatusCode.Unauthorized, await Tenancy.IngestAsync(home.Anonymous, other.Key, "stolen"));
                Assert.Equal(StatusCode.Unauthenticated, await Export(home, other.Key));
                await Assert.ThrowsAnyAsync<Exception>(() => Connect(home, ("Cookie", other.Cookie)));
                await Assert.ThrowsAnyAsync<Exception>(() => Connect(home, ("Authorization", $"Bearer {other.AccessToken}")));

                // A user of the other, with the right password, isn't one here.
                // In capitals (names are the same in any case): this tenant's audit log keeps what was typed, and other tests look for the marker in it.
                var account = new { userName = other.Marker.ToUpperInvariant(), password = TellTailFactory.AdminPassword };
                Assert.Equal(HttpStatusCode.OK, (await other.Anonymous.PostAsJsonAsync("/api/auth/login", account, Ct)).StatusCode);
                Assert.Equal(HttpStatusCode.Unauthorized, (await home.Anonymous.PostAsJsonAsync("/api/auth/login", account, Ct)).StatusCode);
                Assert.Equal(before, await Tenancy.MessagesAsync(home.Admin));
            }

            // Nor is any of them a super-admin's, at the console.
            var console = fixture.Server.At(Tenancy.ConsoleHost, cookies: false);
            foreach (var header in new[] { ("Cookie", home.Cookie), ("Authorization", $"Bearer {home.AccessToken}"), ("Authorization", $"Bearer {home.ReadKey}"), ("X-Api-Key", home.Key) })
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "/api/tenants");
                request.Headers.TryAddWithoutValidation(header.Item1, header.Item2);
                Assert.Equal(HttpStatusCode.Unauthorized, (await console.SendAsync(request, Ct)).StatusCode);
            }
        }

        async Task Connect(TenantIsolationFixture.Home home, (string, string) header)
        {
            await using var hub = fixture.Server.Tail(home.Host, header);
            await hub.StartAsync(Ct);
        }
    }

    [Fact]
    public async Task Telemetry_over_grpc_and_live_tails_stay_in_the_tenant_whose_host_took_it()
    {
        fixture.SkipIfUnavailable();
        var hubs = new List<HubConnection>();
        try
        {
            var tails = new List<System.Threading.Channels.ChannelReader<LiveTailBatch>>();
            foreach (var home in fixture.Homes)
            {
                var hub = fixture.Server.Tail(home.Host, ("Cookie", home.Cookie));
                hubs.Add(hub);
                await hub.StartAsync(Ct);
                tails.Add(await LiveTailTests.TailAsync(hub, Ct));
            }

            foreach (var home in fixture.Homes)
            {
                Assert.Equal(StatusCode.OK, await Export(home, home.Key, $"grpc {home.Marker}"));
                Assert.Equal(HttpStatusCode.OK, await Tenancy.IngestAsync(home.Anonymous, home.Key, $"tail {home.Marker}"));
            }

            foreach (var (home, tail) in fixture.Homes.Zip(tails))
            {
                // The batches until its own two are there, and whatever else comes for a moment after.
                var seen = new List<string>();
                while (seen.Count < 2)
                {
                    seen.AddRange((await tail.ReadAsync(Ct).AsTask().WaitAsync(Timeout, Ct)).Events.Select(e => e.Message));
                }

                await Task.Delay(300, Ct);
                while (tail.TryRead(out var more))
                {
                    seen.AddRange(more.Events.Select(e => e.Message));
                }

                Assert.Equal(["Order 1042 failed", $"tail {home.Marker}"], seen.Order());
                Assert.Single(await Tenancy.MessagesAsync(home.Admin), m => m.StartsWith("tail ", StringComparison.Ordinal));
                var exported = await home.Admin.GetFromJsonAsync<JsonElement>($"/api/events?filter={Uri.EscapeDataString("@Message like 'Order%'")}", Ct);
                Assert.Equal($"grpc {home.Marker}", Assert.Single(exported.GetProperty("events").EnumerateArray()).GetProperty("attributes").GetProperty("Run").GetString());
            }
        }
        finally
        {
            foreach (var hub in hubs)
            {
                await hub.DisposeAsync();
            }

            // So the other tests find what SeedAsync made.
            foreach (var home in fixture.Homes)
            {
                (await home.Admin.DeleteAsync($"/api/events?filter={Uri.EscapeDataString("@Message like 'tail%' or @Message like 'Order%'")}", Ct)).Dispose();
            }
        }
    }

    [Fact]
    public async Task Jobs_read_and_tell_only_their_own_tenant()
    {
        fixture.SkipIfUnavailable();
        foreach (var home in fixture.Homes)
        {
            while (home.Mailer.Messages.TryDequeue(out _))
            {
            }
        }

        foreach (var home in fixture.Homes)
        {
            (await home.Admin.PostAsync($"/api/reports/{home.Ids["report"]}/send", null, Ct)).EnsureSuccessStatusCode();
        }

        foreach (var home in fixture.Homes)
        {
            var message = Assert.Single(home.Mailer.Messages);
            Assert.Equal($"{home.Marker}@example.com", Assert.Single(message.To.Mailboxes).Address);
            var csv = Encoding.UTF8.GetString(FakeReportMailer.Attachment(message).Content);
            Assert.Contains(home.Marker, csv, StringComparison.Ordinal);
            AssertNothingOfOthers(home, "report", csv);
            AssertNothingOfOthers(home, "report", message.ToString());

            // The rule's groups after an evaluation: the services with events, so this tenant's alone.
            var services = fixture.Services(home);
            await services.GetRequiredService<AlertRunner>().EvaluateAsync(int.Parse(home.Ids["alert"], null), DateTimeOffset.UtcNow.AddSeconds(1), Ct);
            AssertNothingOfOthers(home, "alert", (await Get(home.Admin, $"/api/alerts/{home.Ids["alert"]}/groups")).Body);
        }
    }

    [Fact]
    public async Task Changes_in_one_tenant_leave_the_others_as_they_were()
    {
        fixture.SkipIfUnavailable();
        var (acme, others) = (fixture.Acme, new[] { fixture.Default, fixture.Globex });
        var admin = acme.Admin;
        var before = await Dump(others);

        // A tenant to wreck, so this test needs nothing put back: a copy of acme's metadata, with events of its own.
        var victim = await fixture.Server.CreateTenantAsync(fixture.SuperAdmin, "victim");
        var backup = await (await admin.PostAsJsonAsync("/api/admin/backup", new { passphrase = "backup passphrase" }, Ct)).Content.ReadAsByteArrayAsync(Ct);
        using var upload = new MultipartFormDataContent { { new ByteArrayContent(backup), "archive", "backup.tar.gz" }, { new StringContent("backup passphrase"), "passphrase" } };
        var restored = await victim.PostAsync("/api/admin/backup/restore", upload, Ct);
        Assert.True(restored.IsSuccessStatusCode, $"{restored.StatusCode} {await restored.Content.ReadAsStringAsync(Ct)}");
        victim = await fixture.Server.SignInAsync("victim");
        Assert.Contains(acme.Marker, (await Get(victim, "/api/signals")).Body, StringComparison.Ordinal);
        AssertUnchanged(before, await Dump(others));

        foreach (var path in new[]
        {
            $"/api/reports/{acme.Ids["report"]}", $"/api/alerts/{acme.Ids["alert"]}", $"/api/alerts/{acme.Ids["anomaly"]}", $"/api/alerts/channels/{acme.Ids["channel"]}",
            $"/api/workspaces/{acme.Ids["workspace"]}", $"/api/dashboards/{acme.Ids["dashboard"]}", $"/api/signals/{acme.Ids["signal"]}", $"/api/rollups/{acme.Ids["rollup"]}",
            $"/api/computed-fields/{acme.Ids["field"]}", $"/api/access-policies/{acme.Ids["policy"]}", $"/api/forwarding/outputs/{acme.Ids["output"]}", $"/api/http-checks/{acme.Ids["check"]}",
            "/api/lookup-tables/teams", $"/api/apikeys/{acme.Ids["key"]}", $"/api/users/{acme.Ids["user"]}",
        })
        {
            var response = await victim.DeleteAsync(path, Ct);
            Assert.True(response.IsSuccessStatusCode, $"{path}: {response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
        }

        // Retention that keeps nothing of 2026-12-03 (metrics, spans and profiles are from then in every tenant).
        (await victim.PutAsJsonAsync("/api/retention", new { eventsDays = 1, spansDays = 1, metricsDays = 1, profilesDays = 1, auditDays = 1 }, Ct)).EnsureSuccessStatusCode();
        (await victim.PostAsync("/api/retention/run", null, Ct)).EnsureSuccessStatusCode();
        AssertUnchanged(before, await Dump(others));

        (await fixture.SuperAdmin.PostAsync("/api/tenants/victim/disable", null, Ct)).EnsureSuccessStatusCode();
        AssertUnchanged(before, await Dump(others));
    }

    private static void AssertUnchanged(Dictionary<string, string> before, Dictionary<string, string> after) =>
        Assert.True(
            before.All(b => after[b.Key] == b.Value),
            string.Join('\n', before.Where(b => after[b.Key] != b.Value).Select(b => $"{b.Key}\n  before: {b.Value}\n  after:  {after[b.Key]}")));

    /// <summary>What the tenants' endpoints answer, without what changes by itself.</summary>
    private static async Task<Dictionary<string, string>> Dump(IEnumerable<TenantIsolationFixture.Home> homes)
    {
        var answers = new Dictionary<string, string>();
        foreach (var home in homes)
        {
            foreach (var endpoint in TenantIsolationFixture.Reads.Keys.Except(["SearchAudit", "AnalyzeRateChange", "GetStorage", "ListApiKeys", "ListAccessTokens", "ListUsers", "GetAlertAnomaly", "ListQueryHistory"]))
            {
                answers[$"{home.Host} {endpoint}"] = (await Get(home.Admin, TenantIsolationFixture.PathOf(endpoint, home))).Body;
            }

            // These say when something was last used; the rest of them counts.
            foreach (var path in new[] { "/api/apikeys", "/api/users", "/api/auth/tokens" })
            {
                var list = await home.Admin.GetFromJsonAsync<JsonElement>(path, Ct);
                answers[$"{home.Host} {path}"] = string.Join(',', list.EnumerateArray().Select(e => e.GetProperty("id").ToString()));
            }
        }

        return answers;
    }

    /// <summary>The GET endpoints of a home's own route table. The same in all: a tenant is the whole server.</summary>
    private List<string> Endpoints(TenantIsolationFixture.Home home)
    {
        var names = fixture.Services(home).GetRequiredService<EndpointDataSource>().Endpoints
            .Where(e => e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("GET") == true)
            .Select(e => e.Metadata.GetMetadata<EndpointNameMetadata>()?.EndpointName)
            .OfType<string>()
            .ToList();
        Assert.True(names.Count > 60, $"{names.Count} endpoints");
        return names;
    }

    private void AssertNothingOfOthers(TenantIsolationFixture.Home home, string what, string body)
    {
        foreach (var other in fixture.Homes.Where(h => h != home))
        {
            Assert.False(body.Contains(other.Marker, StringComparison.Ordinal), $"{home.Host} {what} shows {other.Marker}: {body}");
        }
    }

    private static async Task<(HttpStatusCode Status, string Body)> Get(HttpClient client, string path)
    {
        var response = await client.GetAsync(path, Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    private static async Task<HttpStatusCode> Status(TenantIsolationFixture.Home home, string path, string? bearer = null, string? cookie = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = bearer is null ? null : new AuthenticationHeaderValue("Bearer", bearer);
        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }

        return (await home.Anonymous.SendAsync(request, Ct)).StatusCode;
    }

    /// <summary>Sends a log record over OTLP/gRPC to the tenant's host name.</summary>
    private async Task<StatusCode> Export(TenantIsolationFixture.Home home, string key, string run = "stolen")
    {
        using var channel = GrpcChannel.ForAddress($"http://{home.Host}", new GrpcChannelOptions { HttpHandler = fixture.Server.Server.CreateHandler() });
        try
        {
            await channel.CreateCallInvoker().AsyncUnaryCall(
                OtlpGrpc.ExportLogs, null, new(new Metadata { { "authorization", $"Bearer {key}" } }, cancellationToken: Ct), OtlpIngestTests.Request(run));
            return StatusCode.OK;
        }
        catch (RpcException ex)
        {
            return ex.StatusCode;
        }
    }
}

public sealed class EmbeddedTenantFixture : TenantIsolationFixture
{
    protected override Task<Dictionary<string, string>> StoreSettingsAsync() => Task.FromResult(new Dictionary<string, string>());
}

/// <summary>Tenants with a data folder each: DuckDB and SQLite.</summary>
public sealed class EmbeddedTenantIsolationTests(EmbeddedTenantFixture fixture) : TenantIsolationTests(fixture), IClassFixture<EmbeddedTenantFixture>;

/// <summary>Scaled mode: one ClickHouse, Postgres and Redis for every tenant.</summary>
public sealed class ClusterTenantFixture : TenantIsolationFixture
{
    private readonly ClusterFixture _cluster = new();
    private string? _unavailable;

    protected override string? Unavailable => _unavailable;

    protected override async Task<Dictionary<string, string>> StoreSettingsAsync()
    {
        await _cluster.InitializeAsync();
        if (!_cluster.Available)
        {
            _unavailable = "Docker is not available.";
            return [];
        }

        return _cluster.ClusterSettings();
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await _cluster.DisposeAsync();
    }
}

/// <summary>Tenants with a database each in one ClickHouse and one Postgres, and one Redis for their live tails.</summary>
public sealed class ClusterTenantIsolationTests(ClusterTenantFixture fixture) : TenantIsolationTests(fixture), IClassFixture<ClusterTenantFixture>;
