using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using TellTail.Alerts;
using TellTail.Alerts.Anomaly;
using TellTail.Core.Events;
using TellTail.Data.Tenants;
using TellTail.Server;
using TellTail.Storage.Embedded;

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

    private async Task RegistryAsync(string sql)
    {
        await using var registry = new SqliteConnection($"Data Source={Path.Combine(_data, TenantStorage.FolderName, "registry.db")};Pooling=False");
        await registry.OpenAsync(Ct);
        await using var command = registry.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Ct);
    }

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
    public async Task A_creation_whose_last_step_was_done_but_not_answered_isnt_undone()
    {
        await using var server = Server();
        var root = await server.SuperAdminAsync();

        // Fails, but keeps what the statement did: the tenant is active, and other nodes may serve it already.
        await RegistryAsync("CREATE TRIGGER unanswered AFTER UPDATE OF State ON Tenants WHEN NEW.State = 'Active' BEGIN SELECT RAISE(FAIL, 'connection lost'); END");
        await server.CreateTenantAsync(root, "acme");
        Assert.Equal(HttpStatusCode.OK, await Status(await server.SignInAsync("acme"), "/api/users"));
        Assert.Equal("active", (await root.GetFromJsonAsync<JsonElement>("/api/tenants/acme", Ct)).GetProperty("state").GetString());
        Assert.Single(TenantFolders());
    }

    [Fact]
    public async Task A_creation_whose_answer_was_lost_doesnt_serve_a_tenant_that_was_disabled_since()
    {
        // As long as this node doesn't read the registry by itself.
        await using var server = Server(("Tenants:RefreshInterval", "00:00:30"));
        var root = await server.SuperAdminAsync();
        await RegistryAsync(
            """
            CREATE TRIGGER unanswered AFTER UPDATE OF State ON Tenants WHEN NEW.State = 'Active'
            BEGIN UPDATE Tenants SET State = 'Disabled' WHERE Id = NEW.Id; SELECT RAISE(FAIL, 'connection lost'); END
            """);
        (await root.PostAsJsonAsync("/api/tenants", Tenancy.NewTenant("acme"), Ct)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, await Status(server.Tenant("acme"), "/api/version"));
        var tenant = await root.GetFromJsonAsync<JsonElement>("/api/tenants/acme", Ct);
        Assert.Equal(("disabled", "stopped"), (tenant.GetProperty("state").GetString(), tenant.GetProperty("status").GetString()));

        // It is all there.
        await RegistryAsync("DROP TRIGGER unanswered");
        (await root.PostAsync("/api/tenants/acme/enable", null, Ct)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, await Status(await server.SignInAsync("acme"), "/api/users"));
    }

    [Fact]
    public void A_node_that_cant_read_the_registry_knows_in_time_that_it_must_stop_its_tenants()
    {
        // Whatever the interval, with reads that all take as long as they may to fail: when is what was read stale?
        for (var interval = 1; interval <= 30; interval++)
        {
            var since = TimeSpan.Zero;
            while (since < TenantSupervisor.StaleAfter)
            {
                since += TenantSupervisor.NextRead(TimeSpan.FromSeconds(interval), since) + TenantSupervisor.ReadTimeout;
            }

            Assert.True(since <= TenantSupervisor.StaleAfter + TenantSupervisor.ReadTimeout, $"every {interval} s: after {since}");
        }

        // Then their requests are let finish, or cut off, and their jobs stopped, before another node may delete one's data.
        var stopping = 2 * TenantApp.DrainTimeout + new HostOptions().ShutdownTimeout;
        Assert.True(TenantSupervisor.StaleAfter + TenantSupervisor.ReadTimeout + stopping <= TenantSupervisor.StoppedAfter);
        Assert.Equal(TimeSpan.FromSeconds(5), TenantSupervisor.NextRead(TimeSpan.FromSeconds(5), TimeSpan.FromHours(1)));
    }

    [Fact]
    public async Task What_was_decided_about_a_tenant_doesnt_hold_for_one_that_changed_since()
    {
        await using var server = Server();
        var root = await server.SuperAdminAsync();
        await server.CreateTenantAsync(root, "acme");
        var registry = server.Services.GetRequiredService<TenantRegistry>();
        var supervisor = server.Services.GetRequiredService<TenantSupervisor>();
        (await root.PostAsync("/api/tenants/acme/disable", null, Ct)).EnsureSuccessStatusCode();
        var seen = (await registry.FindAsync("acme", Ct))!;

        // Enabled and disabled again while a delete looked at it: other nodes may be stopping it just now.
        (await root.PostAsync("/api/tenants/acme/enable", null, Ct)).EnsureSuccessStatusCode();
        (await root.PostAsync("/api/tenants/acme/disable", null, Ct)).EnsureSuccessStatusCode();
        Assert.Equal((int)HttpStatusCode.Conflict, (await supervisor.DeleteAsync(seen, Ct))!.StatusCode);
        Assert.Single(TenantFolders());

        // Replaced by another of its name: not whom the Admin was meant for.
        Assert.Equal(HttpStatusCode.NoContent, (await root.DeleteAsync("/api/tenants/acme?confirm=acme", Ct)).StatusCode);
        var acme = await server.CreateTenantAsync(root, "acme");
        var (refusal, _) = await supervisor.AddAdminAsync(seen, "mallory", TellTailFactory.AdminPassword, AuditActor.System("test"), Ct);
        Assert.Equal((int)HttpStatusCode.Conflict, refusal!.StatusCode);
        Assert.DoesNotContain("mallory", await acme.GetStringAsync("/api/users", Ct), StringComparison.Ordinal);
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

            // Disabled on another node, it is stopped here, not failed.
            var registry = server.Services.GetRequiredService<TenantRegistry>();
            var id = (await registry.FindAsync("acme", Ct))!.Id;
            Assert.NotNull(await registry.SetStateAsync(id, [TenantState.Active], TenantState.Disabled, Ct));
            await Tenancy.EventuallyAsync(
                async () => (tenant = await root.GetFromJsonAsync<JsonElement>("/api/tenants/acme", Ct)).GetProperty("status").GetString() == "stopped", "acme to be stopped");
            Assert.Equal(JsonValueKind.Null, tenant.GetProperty("error").ValueKind);
            Assert.NotNull(await registry.SetStateAsync(id, [TenantState.Disabled], TenantState.Active, Ct));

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
    public async Task A_tenant_disabled_on_another_node_while_this_one_starts_is_stopped_not_starting()
    {
        // Read before the server listens, then disabled before it starts any tenant.
        await using var server = Server(("Tenants:RefreshInterval", "00:00:30"));
        var root = await server.SuperAdminAsync();
        var registry = server.Services.GetRequiredService<TenantRegistry>();
        var supervisor = server.Services.GetRequiredService<TenantSupervisor>();
        var tenant = (await registry.AddAsync("acme", "Acme", Ct, TenantState.Active))!;
        await supervisor.LoadAsync(Ct);
        Assert.Equal("starting", await StatusAsync());
        await registry.SetStateAsync(tenant.Id, [TenantState.Active], TenantState.Disabled, Ct);
        await supervisor.ReconcileAsync(Ct);
        await Tenancy.EventuallyAsync(async () => await StatusAsync() == "stopped", "acme to be stopped");

        async Task<string?> StatusAsync() => (await root.GetFromJsonAsync<JsonElement>("/api/tenants/acme", Ct)).GetProperty("status").GetString();
    }

    [Fact]
    public async Task While_the_server_starts_and_stops_its_tenants_are_unavailable_not_unknown()
    {
        await using (var server = Server())
        {
            await server.CreateTenantAsync(await server.SuperAdminAsync(), "acme");
        }

        await using (var server = Server())
        {
            // An agent takes 404 for a wrong address, and drops what it was sending.
            var first = await Status(server, "acme");
            Assert.True(first is HttpStatusCode.ServiceUnavailable or HttpStatusCode.OK, $"The first answer: {first}");
            Assert.Equal(HttpStatusCode.NotFound, await Status(server, "nobody"));
            await Running(server, "acme");
            await server.Services.GetRequiredService<TenantSupervisor>().StopAsync(Ct);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, await Status(server, "acme"));
        }
    }

    [Fact]
    public async Task A_tenant_that_keeps_stopping_is_started_ever_later_until_it_has_run_for_a_while()
    {
        var clock = new MovableClock();
        var settings = Tenancy.Settings();
        await using var server = TellTailFactory.With(settings, services => services.AddSingleton<TimeProvider>(clock));
        var root = await server.SuperAdminAsync();
        await server.CreateTenantAsync(root, "acme");
        Assert.Equal(5, await StopAsync());
        Assert.Equal(10, await StopAsync());
        Assert.Equal(20, await StopAsync());

        // Long enough to call it well again.
        clock.Advance(TenantSupervisor.LastRetry);
        Assert.Equal(5, await StopAsync());

        // Seconds until it is tried again.
        async Task<double> StopAsync()
        {
            server.TenantServices("acme").GetRequiredService<IHostApplicationLifetime>().StopApplication();
            var tenant = default(JsonElement);
            await Tenancy.EventuallyAsync(
                async () => (tenant = await root.GetFromJsonAsync<JsonElement>("/api/tenants/acme", Ct)).GetProperty("status").GetString() == "failed", "acme to fail");
            var wait = tenant.GetProperty("nextAttemptAt").GetDateTimeOffset() - clock.GetUtcNow();
            clock.Advance(wait);
            await Running(server, "acme");
            return Math.Round(wait.TotalSeconds / 5) * 5;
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

    [Theory]
    [InlineData("nothing")]
    [InlineData("an empty folder")]
    [InlineData("half a marker")]
    [InlineData("a marker being written")]
    [InlineData("a marked folder")]
    public async Task A_creation_cut_off_by_a_crash_can_only_be_deleted(string left)
    {
        await using var server = Server();
        var root = await server.SuperAdminAsync();
        var registry = server.Services.GetRequiredService<TenantRegistry>();
        var tenant = (await registry.AddAsync("acme", "Acme", Ct))!;
        var storage = server.Services.GetRequiredService<TenantStorage>();
        var folder = storage.Of(tenant).DataPath;
        switch (left)
        {
            case "an empty folder":
                Directory.CreateDirectory(folder);
                break;
            case "half a marker" or "a marker being written":
                Directory.CreateDirectory(folder);
                await File.WriteAllTextAsync(Path.Combine(folder, left == "half a marker" ? "tenant.json" : "tenant.json.tmp"), "", Ct);
                break;
            case "a marked folder":
                await storage.CreateAsync(storage.Of(tenant), Ct);
                break;
        }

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
    public async Task Data_that_isnt_marked_as_the_tenants_is_left_for_the_operator_to_remove()
    {
        await using var server = Server();
        var root = await server.SuperAdminAsync();
        await server.CreateTenantAsync(root, "acme");
        (await root.PostAsync("/api/tenants/acme/disable", null, Ct)).EnsureSuccessStatusCode();
        var folder = Path.Combine(_data, TenantStorage.FolderName, Assert.Single(TenantFolders()));
        File.Delete(Path.Combine(folder, TenantStorage.OwnerFileName));

        var refused = await root.DeleteAsync("/api/tenants/acme?confirm=acme", Ct);
        Assert.Equal(HttpStatusCode.InternalServerError, refused.StatusCode);
        Assert.Contains("remove it yourself, then delete the tenant again", (await refused.JsonAsync()).GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(folder, "telltail.db")));

        Directory.Delete(folder, recursive: true);
        Assert.Equal(HttpStatusCode.NoContent, (await root.DeleteAsync("/api/tenants/acme?confirm=acme", Ct)).StatusCode);
    }

    [Fact]
    public async Task Two_creations_at_once_dont_go_past_the_limit()
    {
        await using var server = Server(("Tenants:MaxTenants", "1"));
        var root = await server.SuperAdminAsync();
        var answers = await Task.WhenAll(new[] { "acme", "globex", "initech" }.Select(slug => root.PostAsJsonAsync("/api/tenants", Tenancy.NewTenant(slug), Ct)));
        Assert.Single(answers, a => a.StatusCode == HttpStatusCode.Created);
        Assert.Equal(2, answers.Count(a => a.StatusCode == HttpStatusCode.Conflict));
        Assert.Single(TenantFolders());
    }

    [Fact]
    public async Task Tenants_in_sqlite_arent_lost_sight_of_when_the_server_moves_to_postgres()
    {
        await using (var server = Server())
        {
            await server.CreateTenantAsync(await server.SuperAdminAsync(), "acme");
        }

        // Nothing answers at that address: it isn't asked before this is settled.
        var settings = Tenancy.Settings(
            ("Storage:DataPath", _data), ("Metadata:Provider", "Postgres"), ("Metadata:ConnectionString", "Host=127.0.0.1;Port=1;Database=telltail;Username=x;Password=x;Timeout=2"));
        var storage = new TenantStorage(new ConfigurationBuilder().AddInMemoryCollection(settings!).Build(), _data);
        var registry = new TenantRegistry(storage, TimeProvider.System);
        var refused = await Assert.ThrowsAsync<TenantStorageException>(() => registry.InitializeAsync(Ct));
        Assert.Contains("There is 1 tenant in the registry in SQLite", refused.Message, StringComparison.Ordinal);
        Assert.Contains("TellTail.Server migrate registry --to postgres", refused.Message, StringComparison.Ordinal);
        Assert.Contains("set Metadata:Provider back to Sqlite", refused.Message, StringComparison.Ordinal);

        // Told to go on without them, it does.
        SqliteConnection.ClearAllPools();
        var file = Path.Combine(_data, TenantStorage.FolderName, "registry.db");
        File.Move(file, file + ".old");
        Assert.IsNotType<TenantStorageException>(await Record.ExceptionAsync(() => registry.InitializeAsync(Ct)));
    }

    [Fact]
    public async Task Errors_on_the_server_dont_tell_a_tenants_admins_where_it_keeps_things()
    {
        // A file where the folders should go.
        var elsewhere = Directory.CreateTempSubdirectory("telltail-blocked-").FullName;
        var blocked = Path.Combine(elsewhere, "file");
        await File.WriteAllTextAsync(blocked, "", Ct);
        var settings = new[] { "Backup:Enabled=true", $"Backup:Directory={blocked}", "Backup:Passphrase=a passphrase that is long", $"Snapshots:Destination={blocked}" }
            .Select(s => s.Split('=', 2)).ToList();
        await using var server = Server([.. settings.SelectMany(s => new[] { (s[0], s[1]), ($"Tenants:Defaults:{s[0]}", s[1]) })]);
        var acme = await server.CreateTenantAsync(await server.SuperAdminAsync(), "acme");
        foreach (var (admin, services, shown) in new[] { (server.CreateAuthenticatedClient(), server.Services, true), (acme, server.TenantServices("acme"), false) })
        {
            Assert.False((await services.GetRequiredService<MetadataBackups>().RunScheduledAsync(Ct)).Succeeded);
            Assert.False((await services.GetRequiredService<EventSnapshotService>().RunScheduledAsync(Ct)).Succeeded);
            foreach (var path in new[] { "/api/admin/backup", "/api/admin/snapshots", "/api/audit?action=backup.create" })
            {
                var answer = await admin.GetStringAsync(path, Ct);
                Assert.True(answer.Contains("telltail-blocked-", StringComparison.Ordinal) == shown, $"{path}: {answer}");
                Assert.True(answer.Contains(TenantFailureText.Unexplained, StringComparison.Ordinal) != shown, $"{path}: {answer}");
            }
        }

        Directory.Delete(elsewhere, recursive: true);
    }

    [Fact]
    public async Task A_store_that_cant_be_read_tells_a_tenants_viewers_no_paths_through_its_alerts()
    {
        await using var server = Server();
        var acme = await server.CreateTenantAsync(await server.SuperAdminAsync(), "acme");
        var services = server.TenantServices("acme");
        Assert.Equal(HttpStatusCode.OK, await Tenancy.IngestAsync(server.Tenant("acme"), await Tenancy.ApiKeyAsync(acme), "one", "two"));
        await services.GetRequiredService<DuckDbEventStore>().SealAsync(Ct);
        var channel = await AlertTests.CreateChannel(acme, "Hook", "webhook", "https://hooks.example.com/x");
        var threshold = await RuleAsync(new { title = "Any", query = "@Message = 'one'", @operator = ">", threshold = 0, window = "1h", interval = "1m", suppressFor = "0s", channelIds = new[] { channel } });
        var anomaly = await RuleAsync(new { title = "Odd", query = "@Message = 'one'", window = "1h", interval = "1m", suppressFor = "5m", channelIds = new[] { channel }, anomaly = new { sensitivity = 4, direction = "above", minHistory = "3d" } });
        // Its baselines are learned once it has been evaluated.
        await services.GetRequiredService<AlertRunner>().EvaluateAsync(anomaly, DateTimeOffset.UtcNow, Ct);
        foreach (var segment in Directory.GetFiles(_data, "*.parquet", SearchOption.AllDirectories))
        {
            File.Delete(segment);
        }

        await services.GetRequiredService<AlertRunner>().EvaluateAsync(threshold, DateTimeOffset.UtcNow, Ct);
        await using (var scope = services.CreateAsyncScope())
        {
            // Learned from whole windows: by then the events' is over.
            Assert.True(await scope.ServiceProvider.GetRequiredService<AnomalyBaselines>().RefreshAsync(anomaly, DateTimeOffset.UtcNow.AddHours(2), Ct));
        }

        foreach (var id in new[] { threshold, anomaly })
        {
            var rule = await acme.GetStringAsync($"/api/alerts/{id}", Ct);
            Assert.True(rule.Contains(TenantFailureText.Unexplained, StringComparison.Ordinal), rule);
            Assert.DoesNotContain("parquet", rule, StringComparison.Ordinal);
        }

        async Task<int> RuleAsync(object rule)
        {
            var created = await acme.PostAsJsonAsync("/api/alerts", rule, Ct);
            Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
            return (await created.JsonAsync()).GetProperty("id").GetInt32();
        }
    }

    [Fact]
    public void What_a_tenants_users_arent_told_is_in_the_log_once_an_hour()
    {
        var clock = new MovableClock();
        var log = new Lines();
        var texts = new TenantFailureText(clock, log);
        Assert.Equal("Too much.", texts.Of(new QueryTooLargeException("Too much.")));
        Assert.Empty(log.Errors);
        foreach (var path in new[] { "/data/a", "/data/a", "/data/b", "/data/a" })
        {
            Assert.Equal(TenantFailureText.Unexplained, texts.Of(new IOException(path)));
        }

        clock.Advance(TenantFailureText.LogInterval);
        texts.Of(new IOException("/data/a"));
        Assert.Equal(["/data/a", "/data/b", "/data/a"], log.Errors);
    }

    private sealed class Lines : ILogger<TenantFailureText>
    {
        public List<string> Errors { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Errors.Add(exception!.Message);
    }

    [Fact]
    public async Task A_tenant_isnt_deleted_while_the_server_cant_reach_its_data()
    {
        await using (var server = Server())
        {
            await server.CreateTenantAsync(await server.SuperAdminAsync(), "acme");
        }

        // As if it had been created while events were in ClickHouse.
        await SetProviderAsync("ClickHouse");
        await using (var server = Server())
        {
            var root = await server.SuperAdminAsync();
            JsonElement tenant = default;
            await Tenancy.EventuallyAsync(
                async () => (tenant = await root.GetFromJsonAsync<JsonElement>("/api/tenants/acme", Ct)).GetProperty("status").GetString() == "failed", "acme to fail");
            Assert.EndsWith("change the settings back (to delete the tenant too).", tenant.GetProperty("error").GetString(), StringComparison.Ordinal);
            (await root.PostAsync("/api/tenants/acme/disable", null, Ct)).EnsureSuccessStatusCode();
            var refused = await root.DeleteAsync("/api/tenants/acme?confirm=acme", Ct);
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Contains("Set Storage:Provider (and its connection string) back", (await refused.JsonAsync()).GetProperty("detail").GetString(), StringComparison.Ordinal);
            Assert.Equal("disabled", (await root.GetFromJsonAsync<JsonElement>("/api/tenants/acme", Ct)).GetProperty("state").GetString());
            Assert.Single(TenantFolders());

            await SetProviderAsync("Embedded");
            Assert.Equal(HttpStatusCode.NoContent, (await root.DeleteAsync("/api/tenants/acme?confirm=acme", Ct)).StatusCode);
            Assert.Empty(TenantFolders());
        }

        async Task SetProviderAsync(string provider)
        {
            await using var registry = new SqliteConnection($"Data Source={Path.Combine(_data, TenantStorage.FolderName, "registry.db")};Pooling=False");
            await registry.OpenAsync(Ct);
            await using var command = registry.CreateCommand();
            command.CommandText = "UPDATE Tenants SET StorageProvider = $provider";
            command.Parameters.AddWithValue("$provider", provider);
            Assert.Equal(1, await command.ExecuteNonQueryAsync(Ct));
        }
    }

    [Fact]
    public async Task Every_tenants_metrics_are_exported()
    {
        // More than the exporter takes unless told otherwise (1,000 streams).
        var exporter = new Exported();
        using var reader = new BaseExportingMetricReader(exporter);
        await using var server = TellTailFactory.WithDataPath(
            _data, Tenancy.Settings(), services: services => services.ConfigureOpenTelemetryMeterProvider(metrics => metrics.AddReader(reader)));
        await server.ConsoleAsync();
        var factories = Enumerable.Range(0, 30).Select(i => new TenantMeterFactory($"t{i}")).ToList();
        foreach (var factory in factories)
        {
            var meter = factory.Create(new MeterOptions(IngestMetrics.MeterName));
            for (var i = 0; i < 100; i++)
            {
                meter.CreateCounter<long>($"test.{i}").Add(1);
            }
        }

        Assert.True(reader.Collect());
        Assert.Equal(3000, exporter.Names.Count(n => n.StartsWith("test.", StringComparison.Ordinal)));
        factories.ForEach(f => f.Dispose());
    }

    private sealed class Exported : BaseExporter<Metric>
    {
        public List<string> Names { get; } = [];

        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
            {
                Names.Add(metric.Name);
            }

            return ExportResult.Success;
        }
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
    public async Task A_tenant_past_its_ingest_rate_is_throttled_while_another_ingests_freely()
    {
        await using var server = Server(("Tenants:Settings:acme:Ingest:MaxRecordsPerSecond", "1"), ("Tenants:Defaults:Query:MaxConcurrent", "2"));
        var root = await server.SuperAdminAsync();
        var acme = await server.CreateTenantAsync(root, "acme");
        var globex = await server.CreateTenantAsync(root, "globex");
        var (acmeKey, globexKey) = (await Tenancy.ApiKeyAsync(acme), await Tenancy.ApiKeyAsync(globex));

        // Twenty at one a second: acme's next request waits about nineteen seconds, far longer than this test takes.
        string[] batch = [.. Enumerable.Range(1, 20).Select(i => $"a{i}")];
        Assert.Equal(HttpStatusCode.OK, await Tenancy.IngestAsync(server.Tenant("acme"), acmeKey, batch));
        using var next = new HttpRequestMessage(HttpMethod.Post, "/api/ingest/json") { Content = JsonContent.Create(new[] { new { message = "a6" } }) };
        next.Headers.Authorization = new("Bearer", acmeKey);
        var refused = await server.Tenant("acme").SendAsync(next, Ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.InRange(refused.Headers.RetryAfter!.Delta!.Value, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(20));

        // The other tenant has no limit of its own: its allowance is its own, not acme's.
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.OK, await Tenancy.IngestAsync(server.Tenant("globex"), globexKey, "g1", "g2", "g3", "g4", "g5"));
        }

        Assert.Equal(15, (await Tenancy.MessagesAsync(globex)).Count);
        Assert.Equal(batch.Order(), await Tenancy.MessagesAsync(acme));

        // Each has its own query gate, from the defaults.
        var (acmeGate, globexGate) = (server.TenantServices("acme").GetRequiredService<QueryGate>(), server.TenantServices("globex").GetRequiredService<QueryGate>());
        Assert.NotSame(acmeGate, globexGate);
        Assert.Equal((2, 2), (acmeGate.MaxConcurrent, globexGate.MaxConcurrent));
        Assert.Equal(0, server.Services.GetRequiredService<QueryGate>().MaxConcurrent);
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
    [InlineData("Tenants:DatabaseUsers:Enabled", "true", "Tenants:DatabaseUsers:Secret must be set")]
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
