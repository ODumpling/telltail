using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Data.Audit;
using TellTail.Data.Tenants;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>The super-admins' console: who gets in, what an access token may do, and that everything is on record.</summary>
public sealed class TenantConsoleTests : IAsyncDisposable
{
    private const string NewPassword = "another long password";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TellTailFactory _server = TellTailFactory.With(Tenancy.Settings());

    public ValueTask DisposeAsync() => _server.DisposeAsync();

    private IReadOnlyList<RouteEndpoint> Endpoints() =>
        [.. _server.Services.GetRequiredService<TenantSupervisor>().Console!.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<EndpointNameMetadata>() is not null)];

    private static string NameOf(RouteEndpoint endpoint) => endpoint.Metadata.GetMetadata<EndpointNameMetadata>()!.EndpointName;

    private static string MethodOf(RouteEndpoint endpoint) => Assert.Single(endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods);

    [Fact]
    public async Task The_audit_log_goes_back_a_year()
    {
        var folder = Directory.CreateTempSubdirectory("telltail-registry-").FullName;
        try
        {
            var clock = new ShiftedTime();
            var registry = new TenantRegistry(new TenantStorage(new ConfigurationBuilder().Build(), folder), clock);
            await registry.InitializeAsync(Ct);
            await AppendAsync("old");
            clock.Advance(TimeSpan.FromDays(300));
            await AppendAsync("newer");
            await registry.PruneAuditAsync(Ct);
            Assert.Equal(["newer", "old"], (await registry.AuditAsync(null, 10, Ct)).Select(e => e.ActorName));
            clock.Advance(TimeSpan.FromDays(66));
            await registry.PruneAuditAsync(Ct);
            Assert.Equal(["newer"], (await registry.AuditAsync(null, 10, Ct)).Select(e => e.ActorName));

            Task AppendAsync(string name) => registry.AppendAsync(
                new AuditEntry { Timestamp = clock.GetUtcNow(), ActorType = AuditActorType.Anonymous, ActorName = name, Action = TenantAuditActions.SignIn, Outcome = AuditOutcome.Failure }, Ct);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task Every_endpoint_but_the_sign_in_needs_a_super_admin_and_every_change_the_csrf_header()
    {
        await _server.SuperAdminAsync();
        var anonymous = _server.At(Tenancy.ConsoleHost, cookies: false);
        foreach (var endpoint in Endpoints())
        {
            var path = endpoint.RoutePattern.RawText!.Replace("{slug}", "acme", StringComparison.Ordinal).Replace("{id:int}", "1", StringComparison.Ordinal);
            using var request = new HttpRequestMessage(new HttpMethod(MethodOf(endpoint)), path) { Content = MethodOf(endpoint) == "GET" ? null : JsonContent.Create(new { }) };
            var status = (await anonymous.SendAsync(request, Ct)).StatusCode;
            if (NameOf(endpoint) is "GetConsoleVersion" or "GetConsoleState" or "SuperAdminSignIn")
            {
                Assert.NotNull(endpoint.Metadata.GetMetadata<IAllowAnonymous>());
            }
            else
            {
                Assert.True(status == HttpStatusCode.Unauthorized, $"{NameOf(endpoint)}: {status}");
            }

            if (MethodOf(endpoint) != "GET")
            {
                // Even signed in, and the sign-in itself: another site's form can send it, but not the header.
                var cookie = await CookieAsync();
                using var forged = new HttpRequestMessage(new HttpMethod(MethodOf(endpoint)), $"http://{Tenancy.ConsoleHost}{path}") { Content = JsonContent.Create(new { }) };
                forged.Headers.Add("Cookie", cookie);
                var refused = await _server.CreateClient().SendAsync(forged, Ct);
                Assert.True(refused.StatusCode == HttpStatusCode.BadRequest, $"{NameOf(endpoint)}: {refused.StatusCode}");
                Assert.Equal("Missing CSRF header", (await refused.JsonAsync()).GetProperty("title").GetString());
            }
        }

        // Paths nothing serves are 404 (the app's fallback pages aside), not a sign-in prompt.
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync("/api/events", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.PostAsync("/api/ingest/json", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _server.CreateClient().PostAsync($"http://{Tenancy.ConsoleHost}/api/ingest/json", null, Ct)).StatusCode);
        Assert.Contains(TellTailFactory.IndexMarker, await anonymous.GetStringAsync("/tenants", Ct), StringComparison.Ordinal);
    }

    private async Task<string> CookieAsync(string password = Tenancy.SuperAdminPassword)
    {
        var response = await _server.At(Tenancy.ConsoleHost, cookies: false).PostAsJsonAsync("/api/console/session", new { userName = "ROOT ", password }, Ct);
        response.EnsureSuccessStatusCode();
        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith(SuperAdminAuthentication.CookieName + "=", cookie, StringComparison.Ordinal);
        Assert.Contains("; httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("; samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("domain=", cookie, StringComparison.OrdinalIgnoreCase);
        return cookie.Split(';')[0];
    }

    [Fact]
    public async Task The_state_says_it_is_the_console_and_whether_anyone_can_sign_in()
    {
        await _server.ConsoleAsync();
        var client = _server.At(Tenancy.ConsoleHost);
        var console = (await client.GetFromJsonAsync<JsonElement>("/api/auth/state", Ct)).GetProperty("console");
        Assert.True(console.GetProperty("noSuperAdmins").GetBoolean());
        Assert.Equal(Tenancy.Domain, console.GetProperty("baseDomain").GetString());

        var root = await _server.SuperAdminAsync();
        console = (await root.GetFromJsonAsync<JsonElement>("/api/auth/state", Ct)).GetProperty("console");
        Assert.Equal(Tenancy.SuperAdmin, console.GetProperty("user").GetProperty("userName").GetString());
        var page = await client.GetAsync("/", Ct);
        Assert.Equal("frame-ancestors 'none'", Assert.Single(page.Headers.GetValues("Content-Security-Policy")));

        Assert.Equal(HttpStatusCode.NoContent, (await root.DeleteAsync("/api/console/session", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await root.GetAsync("/api/tenants", Ct)).StatusCode);
        console = (await root.GetFromJsonAsync<JsonElement>("/api/auth/state", Ct)).GetProperty("console");
        Assert.Equal((JsonValueKind.Null, false), (console.GetProperty("user").ValueKind, console.GetProperty("noSuperAdmins").GetBoolean()));
    }

    [Fact]
    public async Task Wrong_passwords_lock_a_super_admin_out_and_never_say_who_exists()
    {
        var root = await _server.SuperAdminAsync();
        var client = _server.At(Tenancy.ConsoleHost);
        string? refusal = null;
        for (var i = 0; i < TenantRegistry.MaxFailedSignIns; i++)
        {
            foreach (var userName in new[] { Tenancy.SuperAdmin, "nobody" })
            {
                var wrong = await client.PostAsJsonAsync("/api/console/session", new { userName, password = "wrong" }, Ct);
                Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
                var body = string.Join(',', (await wrong.JsonAsync()).EnumerateObject().Where(p => p.Name != "traceId"));
                Assert.Equal(refusal ??= body, body);
            }
        }

        // The right password doesn't help now; the session from before goes on.
        var locked = await client.PostAsJsonAsync("/api/console/session", new { userName = Tenancy.SuperAdmin, password = Tenancy.SuperAdminPassword }, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, locked.StatusCode);
        Assert.Equal(refusal, string.Join(',', (await locked.JsonAsync()).EnumerateObject().Where(p => p.Name != "traceId")));
        var entries = (await root.GetFromJsonAsync<JsonElement>("/api/console/audit", Ct)).GetProperty("entries").EnumerateArray()
            .Where(e => e.GetProperty("outcome").GetString() == "failure").Select(e => (e.GetProperty("actor").GetProperty("name").GetString(), e.GetProperty("details").GetString())).ToList();
        Assert.Contains((Tenancy.SuperAdmin, "Wrong password"), entries);
        Assert.Contains(("nobody", "Unknown user name"), entries);
        Assert.Contains((Tenancy.SuperAdmin, "Locked out after too many failed attempts"), entries);
    }

    [Fact]
    public async Task An_access_token_manages_tenants_but_not_who_gets_in()
    {
        var root = await _server.SuperAdminAsync();
        var created = await (await root.PostAsJsonAsync("/api/console/tokens", new { name = "ci", expiresInDays = 7 }, Ct)).JsonAsync();
        var token = created.GetProperty("token").GetString()!;
        Assert.StartsWith("tts_", token, StringComparison.Ordinal);

        // No CSRF header: a browser can't be made to send the token.
        var client = _server.CreateClient(new() { BaseAddress = new Uri($"http://{Tenancy.ConsoleHost}/"), HandleCookies = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/tenants", Tenancy.NewTenant("acme"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync("/api/tenants/acme", new { name = "Acme Inc." }, Ct)).StatusCode);
        foreach (var refused in new[]
        {
            await client.PostAsJsonAsync("/api/console/super-admins", new { userName = "eve", password = NewPassword }, Ct),
            await client.PutAsJsonAsync("/api/console/super-admins/1/password", new { password = NewPassword }, Ct),
            await client.DeleteAsync("/api/console/super-admins/1", Ct),
            await client.PostAsJsonAsync("/api/console/tokens", new { name = "more" }, Ct),
            await client.PostAsJsonAsync("/api/tenants/acme/admins", new { userName = "eve", password = NewPassword }, Ct),
        })
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }

        // It is a super-admin's at the console alone.
        foreach (var host in new[] { "localhost", "acme.logs.test" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://{host}/api/events");
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(request, Ct)).StatusCode);
        }

        // The list never shows it again, the log says it was used, and revoking it ends it.
        Assert.DoesNotContain(token, await root.GetStringAsync("/api/console/tokens", Ct), StringComparison.Ordinal);
        Assert.Contains("via access token 'ci'", await root.GetStringAsync("/api/console/audit", Ct), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.NoContent, (await root.DeleteAsync($"/api/console/tokens/{created.GetProperty("accessToken").GetProperty("id").GetInt32()}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/tenants", Ct)).StatusCode);
    }

    [Fact]
    public async Task A_new_password_ends_sessions_and_tokens_and_the_last_super_admin_stays()
    {
        var root = await _server.SuperAdminAsync();
        Assert.Equal(HttpStatusCode.Conflict, (await root.DeleteAsync("/api/console/super-admins/1", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await root.PostAsJsonAsync("/api/console/super-admins", new { userName = "Root", password = NewPassword }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await root.PostAsJsonAsync("/api/console/super-admins", new { userName = "ann", password = "short" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await root.PostAsJsonAsync("/api/console/super-admins", new { userName = "ann", password = NewPassword }, Ct)).StatusCode);
        var ann = _server.At(Tenancy.ConsoleHost);
        (await ann.PostAsJsonAsync("/api/console/session", new { userName = "ann", password = NewPassword }, Ct)).EnsureSuccessStatusCode();
        var token = (await (await ann.PostAsJsonAsync("/api/console/tokens", new { name = "cli" }, Ct)).JsonAsync()).GetProperty("token").GetString()!;

        Assert.Equal(HttpStatusCode.NoContent, (await root.PutAsJsonAsync("/api/console/super-admins/2/password", new { password = NewPassword + "!" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await ann.GetAsync("/api/tenants", Ct)).StatusCode);
        using var bearer = new HttpRequestMessage(HttpMethod.Get, $"http://{Tenancy.ConsoleHost}/api/tenants") { Headers = { Authorization = new("Bearer", token) } };
        Assert.Equal(HttpStatusCode.Unauthorized, (await _server.CreateClient().SendAsync(bearer, Ct)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await root.DeleteAsync("/api/console/super-admins/2", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await root.DeleteAsync("/api/console/super-admins/2", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await root.GetAsync("/api/tenants", Ct)).StatusCode);
    }

    [Fact]
    public async Task A_sign_in_or_token_that_was_under_way_when_the_password_changed_doesnt_outlive_it()
    {
        await _server.SuperAdminAsync();
        var registry = _server.Services.GetRequiredService<TenantRegistry>();
        var ann = (await registry.AddSuperAdminAsync("ann", NewPassword, Ct))!;

        // Its password was checked, then changed, and only then the session made; likewise a token made in a session.
        var (result, checkedAnn) = await registry.CheckPasswordAsync("ann", NewPassword, Ct);
        Assert.Equal(SuperAdminSignIn.Succeeded, result);
        var session = (await registry.FindTokenAsync((await registry.CreateSessionAsync(checkedAnn!, Ct))!, SuperAdminTokenKind.Session, Ct))!;
        Assert.NotNull(await registry.CreateTokenAsync(ann.Id, session.Id, "before", TimeSpan.FromDays(1), Ct));
        Assert.NotNull(await registry.SetPasswordAsync(ann.Id, NewPassword + "!", Ct));
        Assert.Null(await registry.CreateSessionAsync(checkedAnn!, Ct));
        Assert.Null(await registry.CreateTokenAsync(ann.Id, session.Id, "after", TimeSpan.FromDays(1), Ct));
        Assert.Empty(await registry.ListTokensAsync(ann.Id, Ct));

        // Nor one made in a session that ran out meanwhile, or with another access token.
        var secret = (await registry.CreateSessionAsync((await registry.CheckPasswordAsync("ann", NewPassword + "!", Ct)).Admin!, Ct))!;
        session = (await registry.FindTokenAsync(secret, SuperAdminTokenKind.Session, Ct))!;
        var (token, _) = (await registry.CreateTokenAsync(ann.Id, session.Id, "in time", TimeSpan.FromDays(1), Ct))!.Value;
        Assert.Null(await registry.CreateTokenAsync(ann.Id, token.Id, "of a token", TimeSpan.FromDays(1), Ct));
        var clock = new MovableClock();
        clock.Advance(TenantRegistry.SessionLifetime);
        var later = new TenantRegistry(_server.Services.GetRequiredService<TenantStorage>(), clock);
        Assert.Null(await later.CreateTokenAsync(ann.Id, session.Id, "late", TimeSpan.FromDays(1), Ct));

        // Nor when it runs out while the token waits for a change to the super-admin.
        var waiting = new TenantRegistry(_server.Services.GetRequiredService<TenantStorage>(), new JumpingClock(TenantRegistry.SessionLifetime));
        Assert.Null(await waiting.CreateTokenAsync(ann.Id, session.Id, "waited", TimeSpan.FromDays(1), Ct));
    }

    /// <summary>The time now when first asked, and then <paramref name="by"/> later.</summary>
    private sealed class JumpingClock(TimeSpan by) : TimeProvider
    {
        private int _asked;

        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + (Interlocked.Increment(ref _asked) == 1 ? TimeSpan.Zero : by);
    }

    /// <summary>As AuditTests does for the server's own endpoints: a new one that changes something needs a recipe here.</summary>
    [Fact]
    public async Task Every_change_is_recorded_without_secrets()
    {
        var root = await _server.SuperAdminAsync();
        const string secret = "a secret pass phrase";
        var token = "";
        var recipes = new List<(string Endpoint, string Action, Func<Task<HttpResponseMessage>> Send)>
        {
            ("SuperAdminSignIn", TenantAuditActions.SignIn, () => root.PostAsJsonAsync("/api/console/session", new { userName = Tenancy.SuperAdmin, password = Tenancy.SuperAdminPassword }, Ct)),
            ("CreateSuperAdmin", TenantAuditActions.SuperAdminCreate, () => root.PostAsJsonAsync("/api/console/super-admins", new { userName = "ann", password = secret }, Ct)),
            ("SetSuperAdminPassword", TenantAuditActions.SuperAdminPasswordReset, () => root.PutAsJsonAsync("/api/console/super-admins/2/password", new { password = secret }, Ct)),
            ("DeleteSuperAdmin", TenantAuditActions.SuperAdminDelete, () => root.DeleteAsync("/api/console/super-admins/2", Ct)),
            ("CreateSuperAdminToken", TenantAuditActions.TokenCreate, async () =>
            {
                var response = await root.PostAsJsonAsync("/api/console/tokens", new { name = "ci" }, Ct);
                token = (await response.JsonAsync()).GetProperty("token").GetString()!;
                return response;
            }),
            ("DeleteSuperAdminToken", TenantAuditActions.TokenRevoke, async () =>
                await root.DeleteAsync($"/api/console/tokens/{(await root.GetFromJsonAsync<JsonElement>("/api/console/tokens", Ct))[0].GetProperty("id").GetInt32()}", Ct)),
            ("CreateTenant", TenantAuditActions.TenantCreate, () => root.PostAsJsonAsync("/api/tenants", new { slug = "acme", admin = new { userName = "admin", password = secret } }, Ct)),
            ("RenameTenant", TenantAuditActions.TenantRename, () => root.PutAsJsonAsync("/api/tenants/acme", new { name = "Acme Inc." }, Ct)),
            ("AddTenantAdmin", TenantAuditActions.TenantAdminCreate, () => root.PostAsJsonAsync("/api/tenants/acme/admins", new { userName = "second", password = secret }, Ct)),
            ("DisableTenant", TenantAuditActions.TenantDisable, () => root.PostAsync("/api/tenants/acme/disable", null, Ct)),
            ("EnableTenant", TenantAuditActions.TenantEnable, () => root.PostAsync("/api/tenants/acme/enable", null, Ct)),
            ("DeleteTenant", TenantAuditActions.TenantDelete, async () =>
            {
                (await root.PostAsync("/api/tenants/acme/disable", null, Ct)).EnsureSuccessStatusCode();
                return await root.DeleteAsync("/api/tenants/acme?confirm=acme", Ct);
            }),
            ("SuperAdminSignOut", TenantAuditActions.SignOut, () => root.DeleteAsync("/api/console/session", Ct)),
        };
        Assert.Equal(Endpoints().Where(e => MethodOf(e) != "GET").Select(NameOf).Order(), recipes.Select(r => r.Endpoint).Order());

        var registry = _server.Services.GetRequiredService<TenantRegistry>();
        foreach (var (endpoint, action, send) in recipes)
        {
            var last = (await registry.AuditAsync(null, 1, Ct)).FirstOrDefault()?.Id ?? 0;
            var response = await send();
            Assert.True(response.IsSuccessStatusCode, $"{endpoint}: {response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
            var entry = (await registry.AuditAsync(null, 5, Ct)).FirstOrDefault(e => e.Id > last && e.Action == action);
            Assert.True(entry is not null, $"{endpoint} recorded no {action}");
            Assert.Equal((AuditActorType.User, Tenancy.SuperAdmin, AuditOutcome.Success), (entry.ActorType, entry.ActorName, entry.Outcome));
        }

        var log = JsonSerializer.Serialize(await registry.AuditAsync(null, 500, Ct));
        Assert.DoesNotContain(secret, log, StringComparison.Ordinal);
        Assert.DoesNotContain(token, log, StringComparison.Ordinal);
        Assert.DoesNotContain(Tenancy.SuperAdminPassword, log, StringComparison.Ordinal);
        Assert.Contains(AuditTargets.SuperAdmin, log, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_admin_added_by_a_super_admin_can_sign_in_and_the_tenant_is_told()
    {
        var root = await _server.SuperAdminAsync();
        var acme = await _server.CreateTenantAsync(root, "acme");
        Assert.Equal(HttpStatusCode.BadRequest, (await root.PostAsJsonAsync("/api/tenants/acme/admins", new { userName = "admin", password = NewPassword }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await root.PostAsJsonAsync("/api/tenants/nobody/admins", new { userName = "support", password = NewPassword }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await root.PostAsJsonAsync("/api/tenants/acme/admins", new { userName = "support", password = NewPassword }, Ct)).StatusCode);
        (await _server.Tenant("acme").PostAsJsonAsync("/api/auth/login", new { userName = "support", password = NewPassword }, Ct)).EnsureSuccessStatusCode();

        var entry = (await acme.GetFromJsonAsync<JsonElement>("/api/audit?action=user.create", Ct)).GetProperty("entries")[0];
        Assert.Equal("support", entry.GetProperty("target").GetProperty("name").GetString());
        Assert.Equal("Added an Admin", entry.GetProperty("details").GetString());
        Assert.Equal("system", entry.GetProperty("actor").GetProperty("type").GetString());
        Assert.Equal($"super-admin {Tenancy.SuperAdmin}", entry.GetProperty("actor").GetProperty("name").GetString());
    }
}
