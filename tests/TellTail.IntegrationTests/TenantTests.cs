using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TellTail.Data.Tenants;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// Tenants' lives (<c>Tenants:Enabled</c>) on the embedded stores: made, served at their host names, disabled, enabled and
/// deleted by super-admins, kept over restarts, and failing without taking anything else down.
/// </summary>
public sealed class TenantTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _data = Directory.CreateTempSubdirectory("telltail-tenants-").FullName;

    private TellTailFactory Server(params (string Key, string Value)[] settings) => TellTailFactory.WithDataPath(_data, Tenancy.Settings(settings));

    private string[] TenantFolders() => [.. Directory.EnumerateDirectories(Path.Combine(_data, TenantStorage.FolderName)).Select(f => Path.GetFileName(f)!)];

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_data, recursive: true);
    }

    [Fact]
    public async Task A_tenant_is_made_with_an_admin_and_its_numbers_are_the_super_admins_to_see()
    {
        await using var server = Server(("Alerts:PublicUrl", "https://logs.test:8443/"));
        var root = await server.SuperAdminAsync();
        var created = await root.PostAsJsonAsync("/api/tenants", Tenancy.NewTenant("acme", "Acme Inc."), Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("/api/tenants/acme", created.Headers.Location!.OriginalString);
        var acme = await server.SignInAsync("acme");
        var key = await Tenancy.ApiKeyAsync(acme);

        Assert.Equal(HttpStatusCode.Unauthorized, await Tenancy.IngestAsync(server.Tenant("acme"), null, "no key"));
        Assert.Equal(HttpStatusCode.OK, await Tenancy.IngestAsync(server.Tenant("acme"), key, "one", "two"));
        Assert.Equal(["one", "two"], await Tenancy.MessagesAsync(acme));
        Assert.Empty(await Tenancy.MessagesAsync(server.CreateAuthenticatedClient()));

        var tenant = (await root.GetFromJsonAsync<JsonElement>("/api/tenants/acme", Ct))!;
        Assert.Equal("Acme Inc.", tenant.GetProperty("name").GetString());
        Assert.Equal("http://acme.logs.test/", tenant.GetProperty("url").GetString());
        Assert.Equal("active", tenant.GetProperty("state").GetString());
        Assert.Equal("running", tenant.GetProperty("status").GetString());
        Assert.Equal("Embedded", tenant.GetProperty("storageProvider").GetString());
        Assert.Equal("Sqlite", tenant.GetProperty("metadataProvider").GetString());
        Assert.Equal(0, tenant.GetProperty("errors").GetInt64());

        // Cached for a moment: the creation's answer had it with no events yet.
        await Tenancy.EventuallyAsync(
            async () => (await root.GetFromJsonAsync<JsonElement>("/api/tenants/acme", Ct)).GetProperty("overview").GetProperty("events").GetInt64() == 2, "the overview");
        var list = await root.GetFromJsonAsync<JsonElement>("/api/tenants", Ct);
        Assert.Equal(10, list.GetProperty("limit").GetInt32());
        var overview = Assert.Single(list.GetProperty("tenants").EnumerateArray()).GetProperty("overview");
        Assert.Equal(1, overview.GetProperty("users").GetInt32());
        Assert.Equal(0.4, overview.GetProperty("eventsPerMinute").GetDouble(), 3);
        Assert.True(overview.GetProperty("storageBytes").GetInt64() > 0);
        Assert.InRange(overview.GetProperty("lastEventAt").GetDateTimeOffset(), DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(1));

        // Its links lead to its own host.
        Assert.Equal("https://acme.logs.test:8443/", server.TenantServices("acme").GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()["Alerts:PublicUrl"]);
    }

    /// <summary>Host name → who answers: the default tenant (which asks for setup here), acme, the console, or nobody (404).</summary>
    [Fact]
    public async Task The_host_name_alone_says_whose_a_request_is()
    {
        await using var server = Server(("Tenants:DefaultHosts:0", "Old-Name.example.com"), ("Tenants:BaseDomain", "Logs.Test"));
        var root = await server.SuperAdminAsync();
        await server.CreateTenantAsync(root, "acme");
        (string Host, string Who)[] hosts =
        [
            ("localhost", "default"), ("localhost:5341", "default"), ("127.0.0.1", "default"), ("10.1.2.3:5341", "default"), ("[::1]", "default"),
            ("logs.test", "default"), ("LOGS.test.", "default"), ("old-name.example.com", "default"),
            ("acme.logs.test", "acme"), ("ACME.Logs.Test:5341", "acme"), ("acme.logs.test.", "acme"),
            ("admin.logs.test", "console"), ("Admin.logs.test:80", "console"),
            ("nobody.logs.test", "nobody"), ("acme", "nobody"), ("acme.example.com", "nobody"), ("x.acme.logs.test", "nobody"), ("acmelogs.test", "nobody"),
            ("acme.logs.test.evil.com", "nobody"), ("con.logs.test", "nobody"), ("acme_.logs.test", "nobody"), ("xn--acme-x.logs.test", "nobody"),
        ];
        foreach (var (host, who) in hosts)
        {
            Assert.Equal((host, who), (host, await WhoAnswers(server, host)));
        }

        // Nothing else a client can say changes it.
        var client = server.At("nobody.logs.test");
        foreach (var header in new[] { "X-Forwarded-Host", "X-Original-Host", "X-Tenant", "Origin" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth/state");
            request.Headers.Add(header, "acme.logs.test");
            Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(request, Ct)).StatusCode);
        }
    }

    private static async Task<string> WhoAnswers(TellTailFactory server, string host)
    {
        var context = await server.Server.SendAsync(http =>
        {
            http.Request.Method = "GET";
            http.Request.Path = "/api/auth/state";
            http.Request.Headers.Host = host;
        }, Ct);
        if (context.Response.StatusCode == 404)
        {
            return "nobody";
        }

        Assert.Equal(200, context.Response.StatusCode);
        var state = await JsonSerializer.DeserializeAsync<JsonElement>(context.Response.Body, cancellationToken: Ct);
        return state.TryGetProperty("console", out _) ? "console" : state.GetProperty("setupRequired").GetBoolean() ? "default" : "acme";
    }

    [Fact]
    public async Task Disabling_ends_whats_running_keeps_the_data_and_enabling_brings_it_back()
    {
        await using var server = Server();
        var root = await server.SuperAdminAsync();
        var acme = await server.CreateTenantAsync(root, "acme");
        var globex = await server.CreateTenantAsync(root, "globex");
        var key = await Tenancy.ApiKeyAsync(acme);
        Assert.Equal(HttpStatusCode.OK, await Tenancy.IngestAsync(server.Tenant("acme"), key, "kept"));
        await using var tail = server.Tail("acme.logs.test", ("Cookie", await server.CookieAsync("acme.logs.test")));
        var closed = new TaskCompletionSource();
        tail.Closed += _ =>
        {
            closed.TrySetResult();
            return Task.CompletedTask;
        };
        await tail.StartAsync(Ct);
        await LiveTailTests.TailAsync(tail, Ct);

        // A request that is still sending its body when the tenant is disabled: it is let finish.
        var sending = new SlowContent("""{"title":"in flight","filter":"@Level = 'Error'"}""");
        sending.Headers.ContentType = new("application/json");
        var slowAnswer = acme.PostAsync("/api/signals", sending, Ct);
        await sending.Started;

        var disabling = root.PostAsync("/api/tenants/acme/disable", null, Ct);
        await Tenancy.EventuallyAsync(async () => await Status(server, "acme") == HttpStatusCode.NotFound, "the route to close");
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.False(disabling.IsCompleted);
        sending.Finish();
        Assert.Equal(HttpStatusCode.Created, (await slowAnswer).StatusCode);
        var disabled = await (await disabling).JsonAsync();
        Assert.Equal("disabled", disabled.GetProperty("state").GetString());
        Assert.Equal("stopped", disabled.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, disabled.GetProperty("overview").ValueKind);

        // The same answer as for a tenant there never was, and the others don't notice.
        Assert.Equal(await Answer(server, "nobody"), await Answer(server, "acme"));
        Assert.Equal(HttpStatusCode.NotFound, await Tenancy.IngestAsync(server.Tenant("acme"), key, "refused"));
        Assert.Empty(await Tenancy.MessagesAsync(globex));
        Assert.Equal(HttpStatusCode.Conflict, (await root.PostAsync("/api/tenants/acme/disable", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await root.PostAsJsonAsync("/api/tenants/acme/admins", new { userName = "eve", password = TellTailFactory.AdminPassword }, Ct)).StatusCode);

        var enabled = await (await root.PostAsync("/api/tenants/acme/enable", null, Ct)).JsonAsync();
        Assert.Equal("running", enabled.GetProperty("status").GetString());
        Assert.Equal(["kept"], await Tenancy.MessagesAsync(acme));
        Assert.Single((await acme.GetFromJsonAsync<JsonElement>("/api/signals", Ct)).EnumerateArray());
        Assert.Equal(HttpStatusCode.OK, await Tenancy.IngestAsync(server.Tenant("acme"), key, "again"));
        Assert.Equal(HttpStatusCode.Conflict, (await root.PostAsync("/api/tenants/acme/enable", null, Ct)).StatusCode);

        // The tenant's Admins see it in their own log.
        var log = (await acme.GetFromJsonAsync<JsonElement>("/api/audit", Ct)).GetProperty("entries").EnumerateArray()
            .Select(e => (Action: e.GetProperty("action").GetString(), Actor: e.GetProperty("actor").GetProperty("name").GetString(), Ip: e.GetProperty("ipAddress").GetString())).ToList();
        Assert.Contains(("tenant.disable", $"super-admin {Tenancy.SuperAdmin}", null), log);
        Assert.Contains(("tenant.enable", $"super-admin {Tenancy.SuperAdmin}", null), log);
        Assert.Contains(("user.create", $"super-admin {Tenancy.SuperAdmin}", null), log);
    }

    private sealed class SlowContent(string body) : HttpContent
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _finish = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public void Finish() => _finish.TrySetResult();

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(body);
            await stream.WriteAsync(bytes.AsMemory(0, 5), Ct);
            await stream.FlushAsync(Ct);
            _started.TrySetResult();
            await _finish.Task;
            await stream.WriteAsync(bytes.AsMemory(5), Ct);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    [Fact]
    public async Task Deleting_removes_everything_and_a_new_tenant_of_the_name_starts_empty()
    {
        await using var server = Server();
        var root = await server.SuperAdminAsync();
        var acme = await server.CreateTenantAsync(root, "acme");
        var key = await Tenancy.ApiKeyAsync(acme);
        Assert.Equal(HttpStatusCode.OK, await Tenancy.IngestAsync(server.Tenant("acme"), key, "gone soon"));
        var folder = Assert.Single(TenantFolders());
        Assert.StartsWith("acme-", folder, StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.BadRequest, (await root.DeleteAsync("/api/tenants/acme", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await root.DeleteAsync("/api/tenants/acme?confirm=globex", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await root.DeleteAsync("/api/tenants/acme?confirm=acme", Ct)).StatusCode);
        Assert.Equal(["gone soon"], await Tenancy.MessagesAsync(acme));
        (await root.PostAsync("/api/tenants/acme/disable", null, Ct)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NoContent, (await root.DeleteAsync("/api/tenants/acme?confirm=acme", Ct)).StatusCode);
        Assert.Empty(TenantFolders());
        Assert.Equal(HttpStatusCode.NotFound, (await root.GetAsync("/api/tenants/acme", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, await Status(server, "acme"));

        // Nothing of the first one works in the second: not its data, its sign-ins or its keys.
        var again = await server.CreateTenantAsync(root, "acme");
        Assert.NotEqual(folder, Assert.Single(TenantFolders()));
        Assert.Empty(await Tenancy.MessagesAsync(again));
        Assert.Equal(HttpStatusCode.Unauthorized, (await acme.GetAsync("/api/events", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await Tenancy.IngestAsync(server.Tenant("acme"), key, "old key"));
    }

    [Theory]
    [InlineData("", "slug")]
    [InlineData("Acme", "slug")]
    [InlineData("-acme", "slug")]
    [InlineData("a.b", "slug")]
    [InlineData("../acme", "slug")]
    [InlineData("admin", "slug")]
    [InlineData("nul", "slug")]
    [InlineData("xn--80ak6aa92e", "slug")]
    [InlineData("www", "slug")] // a default host here
    [InlineData("a-name-of-thirty-three-characters", "slug")]
    public async Task A_name_that_cant_be_a_host_or_is_taken_is_refused(string slug, string field)
    {
        await using var server = Server(("Tenants:DefaultHosts:0", "www.logs.test"));
        var root = await server.SuperAdminAsync();
        var response = await root.PostAsJsonAsync("/api/tenants", Tenancy.NewTenant(slug), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await response.JsonAsync()).GetProperty("errors").TryGetProperty(field, out _));
        Assert.Empty(TenantFolders());
    }

    [Fact]
    public async Task A_creation_that_fails_leaves_nothing_behind()
    {
        await using var server = Server(("Tenants:MaxTenants", "1"), ("Tenants:Settings:broken:Storage:MemoryBytes", "5"));
        var root = await server.SuperAdminAsync();

        // The tenant's own rules for its users refuse the Admin.
        foreach (var (userName, password, field) in new[] { ("jo", "short", "password"), ("in valid", TellTailFactory.AdminPassword, "userName"), ("", TellTailFactory.AdminPassword, "userName"), ("jo", "", "password") })
        {
            var refused = await root.PostAsJsonAsync("/api/tenants", new { slug = "acme", admin = new { userName, password } }, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.True((await refused.JsonAsync()).GetProperty("errors").TryGetProperty(field, out _), $"{userName}: no error for {field}");
            Assert.Empty(TenantFolders());
        }

        // Its settings can't be used.
        var broken = await root.PostAsJsonAsync("/api/tenants", Tenancy.NewTenant("broken"), Ct);
        Assert.Equal(HttpStatusCode.InternalServerError, broken.StatusCode);
        Assert.Contains("MemoryBytes must be at least", (await broken.JsonAsync()).GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Empty(TenantFolders());
        Assert.Empty((await root.GetFromJsonAsync<JsonElement>("/api/tenants", Ct)).GetProperty("tenants").EnumerateArray());

        // The name is free again, and there is room for one.
        await server.CreateTenantAsync(root, "acme");
        Assert.Equal(HttpStatusCode.Conflict, (await root.PostAsJsonAsync("/api/tenants", Tenancy.NewTenant("globex"), Ct)).StatusCode);
        Assert.Single(TenantFolders());
    }

    [Fact]
    public async Task Turning_tenants_on_leaves_an_existing_install_as_it_was_and_off_again_too()
    {
        string key;
        await using (var before = TellTailFactory.WithDataPath(_data, requireApiKey: true))
        {
            key = await Tenancy.ApiKeyAsync(before.CreateAuthenticatedClient());
            Assert.Equal(HttpStatusCode.OK, await Tenancy.IngestAsync(before.CreateClient(), key, "before"));
            Assert.Null(before.Services.GetService<TenantRegistry>());
            Assert.Empty(before.Services.GetServices<IHostedService>().OfType<TenantSupervisor>());

            // Any host name is this server's while tenants are off.
            Assert.Equal(HttpStatusCode.OK, await Status(before, "anything"));
            Assert.False(Directory.Exists(Path.Combine(_data, TenantStorage.FolderName)));
        }

        List<string> routes;
        await using (var off = TellTailFactory.WithDataPath(_data))
        {
            routes = Routes(off);
        }

        await using (var on = TellTailFactory.WithDataPath(_data, Tenancy.Settings(), requireApiKey: true))
        {
            Assert.Equal(["before"], await Tenancy.MessagesAsync(on.CreateAuthenticatedClient()));
            Assert.Equal(HttpStatusCode.OK, await Tenancy.IngestAsync(on.At("logs.test"), key, "on"));

            // No new endpoint: what manages tenants is at the console's host alone.
            Assert.Equal(routes, Routes(on));
            var acme = await on.CreateTenantAsync(await on.SuperAdminAsync(), "acme");
            Assert.Equal(HttpStatusCode.OK, await Tenancy.IngestAsync(on.Tenant("acme"), await Tenancy.ApiKeyAsync(acme), "acme's"));
            foreach (var client in new[] { on.CreateAuthenticatedClient(), acme })
            {
                Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/tenants", Ct)).StatusCode);
                Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/console/super-admins", Ct)).StatusCode);
            }
        }

        await using (var off = TellTailFactory.WithDataPath(_data, requireApiKey: true))
        {
            Assert.Equal(["before", "on"], await Tenancy.MessagesAsync(off.CreateAuthenticatedClient()));
        }

        // Tenants were kept meanwhile.
        await using (var on = TellTailFactory.WithDataPath(_data, Tenancy.Settings()))
        {
            await Running(on, "acme");
            Assert.Equal(["acme's"], await Tenancy.MessagesAsync(await on.SignInAsync("acme")));
        }

        static List<string> Routes(TellTailFactory server) =>
            [.. server.Services.GetRequiredService<EndpointDataSource>().Endpoints.Select(e => e.DisplayName!).Order(StringComparer.Ordinal)];
    }

    [Fact]
    public async Task A_tenant_that_cant_start_fails_alone_says_why_and_is_tried_again()
    {
        await using (var server = Server())
        {
            var root = await server.SuperAdminAsync();
            foreach (var slug in new[] { "acme", "globex" })
            {
                var admin = await server.CreateTenantAsync(root, slug);
                Assert.Equal(HttpStatusCode.OK, await Tenancy.IngestAsync(server.Tenant(slug), await Tenancy.ApiKeyAsync(admin), $"{slug}'s"));
            }
        }

        // Its folder isn't there: a volume that isn't mounted, say. It must not start empty in its place.
        var folder = Path.Combine(_data, TenantStorage.FolderName, TenantFolders().Single(f => f.StartsWith("acme-", StringComparison.Ordinal)));
        Directory.Move(folder, folder + ".away");
        await using (var server = Server())
        {
            var root = await server.SuperAdminAsync();
            await Running(server, "globex");
            Assert.Equal(["globex's"], await Tenancy.MessagesAsync(await server.SignInAsync("globex")));
            Assert.Equal(HttpStatusCode.OK, await Status(server.CreateClient(), "/api/version"));
            JsonElement tenant = default;
            await Tenancy.EventuallyAsync(
                async () => (tenant = await root.GetFromJsonAsync<JsonElement>("/api/tenants/acme", Ct)).GetProperty("status").GetString() == "failed", "acme to fail");
            Assert.Contains("isn't there", tenant.GetProperty("error").GetString(), StringComparison.Ordinal);
            Assert.True(tenant.GetProperty("nextAttemptAt").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddSeconds(-5));
            var answer = await server.Tenant("acme").GetAsync("/api/version", Ct);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, answer.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(5), answer.Headers.RetryAfter!.Delta);
            Assert.False(Directory.Exists(folder));

            // Back: the next attempt finds it.
            Directory.Move(folder + ".away", folder);
            await Running(server, "acme");
            Assert.Equal(["acme's"], await Tenancy.MessagesAsync(await server.SignInAsync("acme")));
        }

        // Another tenant's data in its place isn't served as its own.
        var other = Path.Combine(_data, TenantStorage.FolderName, TenantFolders().Single(f => f.StartsWith("globex-", StringComparison.Ordinal)));
        Directory.Move(folder, folder + ".away");
        Directory.Move(other, folder);
        await using (var server = Server())
        {
            var root = await server.SuperAdminAsync();
            JsonElement tenant = default;
            await Tenancy.EventuallyAsync(
                async () => (tenant = await root.GetFromJsonAsync<JsonElement>("/api/tenants/acme", Ct)).GetProperty("status").GetString() == "failed", "acme to fail");
            Assert.Contains("belongs to another tenant", tenant.GetProperty("error").GetString(), StringComparison.Ordinal);

            // Nor deleted with it.
            (await root.PostAsync("/api/tenants/acme/disable", null, Ct)).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.InternalServerError, (await root.DeleteAsync("/api/tenants/acme?confirm=acme", Ct)).StatusCode);
            Assert.True(File.Exists(Path.Combine(folder, "telltail.db")));
        }
    }

    [Fact]
    public async Task A_tenant_that_stops_by_itself_is_started_again_and_the_rest_goes_on()
    {
        await using var server = Server();
        var root = await server.SuperAdminAsync();
        var acme = await server.CreateTenantAsync(root, "acme");

        // What the host does when one of its background jobs throws.
        server.TenantServices("acme").GetRequiredService<IHostApplicationLifetime>().StopApplication();
        JsonElement tenant = default;
        await Tenancy.EventuallyAsync(
            async () => (tenant = await root.GetFromJsonAsync<JsonElement>("/api/tenants/acme", Ct)).GetProperty("status").GetString() == "failed", "acme to fail");
        Assert.Contains("stopped by itself", tenant.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await Status(server, "acme"));
        Assert.Equal(HttpStatusCode.OK, await Status(server.CreateClient(), "/api/version"));
        await Running(server, "acme");
        Assert.Equal(HttpStatusCode.OK, await Status(acme, "/api/users"));
    }

    [Fact]
    public async Task A_creation_cut_off_by_a_crash_can_only_be_deleted()
    {
        await using var server = Server();
        var root = await server.SuperAdminAsync();
        var registry = server.Services.GetRequiredService<TenantRegistry>();
        var tenant = (await registry.AddAsync("acme", "Acme", Ct))!;
        var storage = server.Services.GetRequiredService<TenantStorage>();
        await storage.CreateAsync(storage.Of(tenant), Ct);
        await server.Services.GetRequiredService<TenantSupervisor>().ReconcileAsync(Ct);

        Assert.Equal(HttpStatusCode.NotFound, await Status(server, "acme"));
        Assert.Equal("provisioning", (await root.GetFromJsonAsync<JsonElement>("/api/tenants/acme", Ct)).GetProperty("state").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await root.PostAsJsonAsync("/api/tenants", Tenancy.NewTenant("acme"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await root.PostAsync("/api/tenants/acme/enable", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await root.DeleteAsync("/api/tenants/acme?confirm=acme", Ct)).StatusCode);
        Assert.Empty(TenantFolders());
        await server.CreateTenantAsync(root, "acme");
    }

    [Fact]
    public async Task A_tenant_cant_reach_the_servers_own_network_until_the_operator_lets_it()
    {
        await using var receiver = await WebhookReceiver.StartAsync();
        await using (var server = Server())
        {
            var acme = await server.CreateTenantAsync(await server.SuperAdminAsync(), "acme");
            var (delivered, error) = await Test(acme);
            Assert.False(delivered);
            Assert.StartsWith("Blocked: ", error, StringComparison.Ordinal);
            Assert.Empty(receiver.Deliveries);

            // The server's own Admins, whom the operator trusts with its network, can as before.
            Assert.True((await Test(server.CreateAuthenticatedClient())).Delivered);
        }

        await using (var server = Server(("Tenants:Settings:acme:Alerts:Webhook:AllowLoopback", "true")))
        {
            await server.ConsoleAsync();
            await Tenancy.EventuallyAsync(async () => (await server.Tenant("acme").GetAsync("/api/version", Ct)).IsSuccessStatusCode, "the tenant");
            Assert.True((await Test(await server.SignInAsync("acme"))).Delivered);
        }

        async Task<(bool Delivered, string? Error)> Test(HttpClient admin)
        {
            var output = await admin.PostAsJsonAsync("/api/forwarding/outputs", new { name = Guid.NewGuid().ToString("N"), kind = "clef", url = $"{receiver.Url}/ingest/clef", enabled = false }, Ct);
            Assert.True(output.IsSuccessStatusCode, await output.Content.ReadAsStringAsync(Ct));
            var id = (await output.JsonAsync()).GetProperty("id").GetRawText();
            var result = await (await admin.PostAsync($"/api/forwarding/outputs/{id}/test", null, Ct)).JsonAsync();
            return (result.GetProperty("delivered").GetBoolean(), result.GetProperty("error").GetString());
        }
    }

    [Fact]
    public async Task What_a_tenant_logs_says_whose_it_is_and_errors_are_counted()
    {
        var logs = new ListLoggerProvider();
        await using var server = TellTailFactory.WithDataPath(_data, Tenancy.Settings(), services: services => services.AddSingleton<ILoggerProvider>(logs));
        var apps = server.Services.GetRequiredService<TenantApps>();
        apps.ConfigureServices = (services, _) => services.AddSingleton<Microsoft.AspNetCore.Hosting.IStartupFilter, Failing>();
        var root = await server.SuperAdminAsync();
        var acme = await server.CreateTenantAsync(root, "acme");
        Assert.Contains(logs.Messages, m => m.Text.StartsWith("[acme] ", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Messages, m => m.Text.Contains("[acme] Now listening", StringComparison.Ordinal));

        await Assert.ThrowsAnyAsync<Exception>(() => acme.GetAsync("/fail", Ct));
        var tenant = await root.GetFromJsonAsync<JsonElement>("/api/tenants/acme", Ct);
        Assert.Equal(1, tenant.GetProperty("errors").GetInt64());
        Assert.InRange(tenant.GetProperty("lastErrorAt").GetDateTimeOffset(), DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddSeconds(5));
    }

    [Fact]
    public async Task Snapshots_go_to_a_folder_for_each_tenant_that_its_admins_arent_shown()
    {
        var destination = Directory.CreateTempSubdirectory("telltail-tenant-snapshots-").FullName;
        try
        {
            await using var server = Server(("Tenants:Defaults:Snapshots:Destination", destination));
            var acme = await server.CreateTenantAsync(await server.SuperAdminAsync(), "acme");
            var started = await acme.PostAsync("/api/admin/snapshots", null, Ct);
            Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
            Assert.Equal(JsonValueKind.Null, (await started.JsonAsync()).GetProperty("destination").ValueKind);

            JsonElement status = default;
            await Tenancy.EventuallyAsync(
                async () => (status = await acme.GetFromJsonAsync<JsonElement>("/api/admin/snapshots", Ct)).GetProperty("lastRun").ValueKind != JsonValueKind.Null, "the snapshot");
            Assert.True(status.GetProperty("lastRun").GetProperty("succeeded").GetBoolean(), status.ToString());
            Assert.True(status.GetProperty("configured").GetBoolean());
            Assert.Equal(JsonValueKind.Null, status.GetProperty("destination").ValueKind);
            Assert.StartsWith("acme-", Path.GetFileName(Assert.Single(Directory.GetDirectories(destination))), StringComparison.Ordinal);

            var audit = await acme.GetFromJsonAsync<JsonElement>("/api/audit?action=snapshot", Ct);
            var details = audit.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("details").GetString()!).ToList();
            Assert.Equal(2, details.Count);
            Assert.All(details, text => Assert.DoesNotContain(Path.GetFileName(destination), text, StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(destination, recursive: true);
        }
    }

    private sealed class Failing : Microsoft.AspNetCore.Hosting.IStartupFilter
    {
        public Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> Configure(Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> next) => app =>
        {
            Microsoft.AspNetCore.Builder.UseExtensions.Use(app, (http, continueWith) =>
                http.Request.Path == "/fail" ? throw new InvalidOperationException("on purpose") : continueWith(http));
            next(app);
        };
    }

    [Theory]
    [InlineData("Tenants:BaseDomain", "", "Tenants:BaseDomain")]
    [InlineData("Tenants:BaseDomain", "10.0.0.1", "Tenants:BaseDomain")]
    [InlineData("Tenants:DefaultHosts:0", "https://logs.test", "Tenants:DefaultHosts")]
    [InlineData("Tenants:DefaultHosts:0", "admin.logs.test", "super-admins' console")]
    [InlineData("Tenants:RefreshInterval", "00:05:00", "Tenants:RefreshInterval")]
    [InlineData("Tenants:MemoryBytes", "1000", "Tenants:MemoryBytes")]
    [InlineData("Tenants:Defaults:Storage:DataPath", "/data", "Storage:DataPath can't be set")]
    [InlineData("Tenants:Defaults:Cluster:Enabled", "true", "Cluster:Enabled can't be set")]
    [InlineData("Tenants:Defaults:Auth:Oidc:Authority", "https://idp.test", "can't be set for every tenant")]
    public async Task Settings_that_cant_be_used_stop_the_server_from_starting(string key, string value, string message)
    {
        var settings = Tenancy.Settings((key, value));
        settings["Storage:DataPath"] = _data;
        var (exitCode, output) = await StartupTests.RunServerAsync(settings);
        Assert.Equal(1, exitCode);
        Assert.Contains(message, output, StringComparison.Ordinal);
    }

    private static async Task Running(TellTailFactory server, string slug) =>
        await Tenancy.EventuallyAsync(async () => await Status(server, slug) == HttpStatusCode.OK, $"{slug} to run");

    private static Task<HttpStatusCode> Status(TellTailFactory server, string slug) => Status(server.Tenant(slug), "/api/version");

    private static async Task<HttpStatusCode> Status(HttpClient client, string path) => (await client.GetAsync(path, Ct)).StatusCode;

    /// <summary>All of an answer a client can tell from another: the status, headers and body.</summary>
    private static async Task<string> Answer(TellTailFactory server, string slug)
    {
        var response = await server.Tenant(slug).GetAsync("/api/events", Ct);
        return $"{response.StatusCode}\n{response.Headers}{response.Content.Headers}\n{await response.Content.ReadAsStringAsync(Ct)}";
    }
}
