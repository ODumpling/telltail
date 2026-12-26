using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Web;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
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
            if (NameOf(endpoint) is "GetConsoleVersion" or "GetConsoleState" or "SuperAdminSignIn" or "SuperAdminTwoFactorSignIn" or "SuperAdminOidcLogin")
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
        Assert.Equal(JsonValueKind.Null, console.GetProperty("sso").ValueKind); // no single sign-on: none, not an empty list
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
        Assert.NotNull((await registry.SetPasswordAsync(ann.Id, NewPassword + "!", Ct)).Admin);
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
        var registry = _server.Services.GetRequiredService<TenantRegistry>();
        List<string> codes = [];
        string key = "";
        var recipes = new List<(string Endpoint, string Action, Func<Task<HttpResponseMessage>> Send)>
        {
            ("SuperAdminSignIn", TenantAuditActions.SignIn, () => root.PostAsJsonAsync("/api/console/session", new { userName = Tenancy.SuperAdmin, password = Tenancy.SuperAdminPassword }, Ct)),
            ("CreateSuperAdmin", TenantAuditActions.SuperAdminCreate, () => root.PostAsJsonAsync("/api/console/super-admins", new { userName = "ann", password = secret }, Ct)),
            ("SetSuperAdminPassword", TenantAuditActions.SuperAdminPasswordReset, () => root.PutAsJsonAsync("/api/console/super-admins/2/password", new { password = secret }, Ct)),
            ("ResetSuperAdminTwoFactor", TenantAuditActions.SuperAdminTwoFactorReset, async () =>
            {
                Assert.True((await registry.EnableTwoFactorAsync(2, null, "not a key", 0, [], null, Ct)).Enabled);
                return await root.DeleteAsync("/api/console/super-admins/2/two-factor", Ct);
            }),
            ("DeleteSuperAdmin", TenantAuditActions.SuperAdminDelete, () => root.DeleteAsync("/api/console/super-admins/2", Ct)),
            ("EnableTwoFactor", TenantAuditActions.SuperAdminTwoFactorEnable, async () =>
            {
                var setup = await (await root.GetAsync("/api/console/two-factor/setup", Ct)).JsonAsync();
                key = setup.GetProperty("key").GetString()!;
                var code = Totp.Code(ConsoleTwoFactorTests.FromBase32(key), Totp.StepAt(DateTimeOffset.UtcNow));
                var response = await root.PutAsJsonAsync("/api/console/two-factor", new { setupToken = setup.GetProperty("setupToken").GetString(), code }, Ct);
                codes = [.. (await response.JsonAsync()).GetProperty("recoveryCodes").EnumerateArray().Select(c => c.GetString()!)];
                return response;
            }),
            ("SuperAdminTwoFactorSignIn", TenantAuditActions.SignIn, async () =>
            {
                var challenge = (await (await root.PostAsJsonAsync("/api/console/session", new { userName = Tenancy.SuperAdmin, password = Tenancy.SuperAdminPassword }, Ct)).JsonAsync())
                    .GetProperty("challenge").GetString();
                return await root.PostAsJsonAsync("/api/console/session/two-factor", new { challenge, code = codes[0] }, Ct);
            }),
            ("NewRecoveryCodes", TenantAuditActions.SuperAdminRecoveryCodes, async () =>
            {
                var response = await root.PostAsJsonAsync("/api/console/two-factor/recovery-codes", new { code = codes[1] }, Ct);
                codes = [.. codes, .. (await response.JsonAsync()).GetProperty("recoveryCodes").EnumerateArray().Select(c => c.GetString()!)];
                return response;
            }),
            ("DisableTwoFactor", TenantAuditActions.SuperAdminTwoFactorDisable, () => root.PostAsJsonAsync("/api/console/two-factor/disable", new { code = codes[^1] }, Ct)),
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
        Assert.All(codes, code => Assert.DoesNotContain(code, log, StringComparison.Ordinal));
        Assert.DoesNotContain(key.Replace("-", "", StringComparison.Ordinal), log, StringComparison.Ordinal);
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

    // Single sign-on (Tenants:Console:Oidc)

    private const string Group = "telltail-super";

    private readonly FakeOidcProvider _provider = new();

    /// <summary>A server whose console signs in with <see cref="FakeOidcProvider"/> members of <see cref="Group"/>.</summary>
    private TellTailFactory SsoServer(params (string Key, string Value)[] more) => SsoServer(console: null, more);

    private TellTailFactory SsoServer(Action<IServiceCollection>? console, params (string Key, string Value)[] more)
    {
        var settings = Tenancy.Settings(
        [
            ("Tenants:Console:Oidc:Authority", FakeOidcProvider.Issuer),
            ("Tenants:Console:Oidc:ClientId", FakeOidcProvider.ClientId),
            ("Tenants:Console:Oidc:ClientSecret", FakeOidcProvider.ClientSecret),
            ("Tenants:Console:Oidc:DisplayName", "Corp SSO"),
            ("Tenants:Console:Oidc:SuperAdminGroups:0", "someone-else"),
            ("Tenants:Console:Oidc:SuperAdminGroups:1", Group),
            .. more,
        ]);
        return TellTailFactory.With(settings, services =>
        {
            services.UseConsoleOidc(_provider, console);
            services.Configure<OpenIdConnectOptions>(OidcAuthentication.Scheme, o => o.BackchannelHttpHandler = _provider);
        });
    }

    private static Dictionary<string, object> Person(string sub, string name, params string[] groups) => new()
    {
        ["sub"] = sub,
        ["preferred_username"] = name,
        ["email"] = $"{name}@corp.test",
        ["email_verified"] = true,
        ["groups"] = groups,
    };

    /// <summary>Plays the browser's part in a sign-in at the console; returns its client (with the cookies) and the callback's answer.</summary>
    private async Task<(HttpClient Browser, HttpResponseMessage Callback)> SsoAsync(
        TellTailFactory server, Dictionary<string, object> claims, string returnUrl = "/tenants", HttpClient? browser = null)
    {
        await server.ConsoleAsync();
        browser ??= server.At(Tenancy.ConsoleHost);
        var start = await browser.GetAsync($"/api/console/oidc/login?returnUrl={Uri.EscapeDataString(returnUrl)}", Ct);
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        var authorize = HttpUtility.ParseQueryString(start.Headers.Location!.Query);
        Assert.Equal($"http://{Tenancy.ConsoleHost}/api/console/oidc/callback", authorize["redirect_uri"]);
        var code = _provider.IssueCode(claims, authorize["nonce"]!, authorize["code_challenge"]!);
        var callback = await browser.GetAsync($"/api/console/oidc/callback?code={code}&state={Uri.EscapeDataString(authorize["state"]!)}", Ct);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        return (browser, callback);
    }

    private static async Task<List<(string Action, AuditActorType Actor, string? Name, AuditOutcome Outcome, string? Details)>> LogAsync(TellTailFactory server) =>
        [.. (await server.Services.GetRequiredService<TenantRegistry>().AuditAsync(null, 100, Ct)).Select(e => (e.Action, e.ActorType, e.ActorName, e.Outcome, e.Details))];

    [Fact]
    public async Task Single_sign_on_makes_a_super_admin_of_a_group_member_and_signs_them_in()
    {
        await using var server = SsoServer();
        await server.ConsoleAsync();
        var anonymous = server.At(Tenancy.ConsoleHost);
        var console = (await anonymous.GetFromJsonAsync<JsonElement>("/api/auth/state", Ct)).GetProperty("console");
        var sso = Assert.Single(console.GetProperty("sso").EnumerateArray());
        Assert.Equal(("Corp SSO", "/api/console/oidc/login"), (sso.GetProperty("displayName").GetString(), sso.GetProperty("loginUrl").GetString()));
        Assert.False(console.GetProperty("noSuperAdmins").GetBoolean());

        // A password super-admin of the same name is never linked to: the new one is dana-2.
        await server.Services.GetRequiredService<TenantRegistry>().AddSuperAdminAsync("dana", NewPassword, Ct);
        var (browser, callback) = await SsoAsync(server, Person("u1", "dana", "other", Group), returnUrl: "/tenants/super-admins?x=1");
        Assert.Equal("/tenants/super-admins?x=1", callback.Headers.Location!.OriginalString);
        var cookie = Assert.Single(callback.Headers.GetValues("Set-Cookie"), c => c.StartsWith(SuperAdminAuthentication.CookieName + "=", StringComparison.Ordinal));
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/tenants", Ct)).StatusCode);
        var user = (await browser.GetFromJsonAsync<JsonElement>("/api/auth/state", Ct)).GetProperty("console").GetProperty("user");
        Assert.Equal(("dana-2", true), (user.GetProperty("userName").GetString(), user.GetProperty("external").GetBoolean()));

        // Again: the same super-admin.
        await SsoAsync(server, Person("u1", "dana", Group));
        var admins = (await browser.GetFromJsonAsync<JsonElement>("/api/console/super-admins", Ct)).EnumerateArray()
            .Select(a => (a.GetProperty("userName").GetString(), a.GetProperty("external").GetBoolean())).ToList();
        Assert.Equal([("dana", false), ("dana-2", true)], admins);

        // No password signs them in, and saying why stays in the log.
        var password = await anonymous.PostAsJsonAsync("/api/console/session", new { userName = "dana-2", password = "" }, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, password.StatusCode);

        // Places outside the console's pages to go back to end at its home.
        string[] outside =
        [
            "//evil.test/x", "https://evil.test", "/\\evil.test", "/api/tenants", "/events", "/tenantsx", "/tenants\\..\\x", "/tenants/../events",
            "/tenants/%2e%2E/api/tenants", "/tenants/./x",
        ];
        foreach (var offSite in outside)
        {
            Assert.Equal("/tenants", (await SsoAsync(server, Person("u1", "dana", Group), returnUrl: offSite)).Callback.Headers.Location!.OriginalString);
        }

        var log = await LogAsync(server);
        Assert.Contains((TenantAuditActions.SuperAdminCreate, AuditActorType.System, "single sign-on", AuditOutcome.Success, "Single sign-on"), log);
        Assert.Contains((TenantAuditActions.SignIn, AuditActorType.User, "dana-2", AuditOutcome.Success, "Single sign-on"), log);
        Assert.Contains((TenantAuditActions.SignIn, AuditActorType.User, "dana-2", AuditOutcome.Failure, "Has no password: signs in with single sign-on"), log);
        Assert.Single(log, e => e.Action == TenantAuditActions.SuperAdminCreate);
    }

    [Fact]
    public async Task Outside_the_super_admin_groups_single_sign_on_is_refused_and_a_session_from_before_ends()
    {
        await using var server = SsoServer();
        var (browser, _) = await SsoAsync(server, Person("u1", "dana", Group));
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/tenants", Ct)).StatusCode);

        // Left the group: refused, and let out.
        var (_, refused) = await SsoAsync(server, Person("u1", "dana", "other"));
        Assert.Equal("/login?error=denied", refused.Headers.Location!.OriginalString);
        Assert.False(refused.Headers.TryGetValues("Set-Cookie", out var cookies) && cookies.Any(c => c.StartsWith(SuperAdminAuthentication.CookieName + "=", StringComparison.Ordinal)));
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/tenants", Ct)).StatusCode);

        // Never in one: nobody is made.
        (_, refused) = await SsoAsync(server, Person("u2", "eve"));
        Assert.Equal("/login?error=denied", refused.Headers.Location!.OriginalString);
        Assert.Equal(["dana"], (await server.Services.GetRequiredService<TenantRegistry>().ListSuperAdminsAsync(Ct)).Select(a => a.UserName));

        var log = await LogAsync(server);
        Assert.Contains((TenantAuditActions.SignIn, AuditActorType.User, "dana", AuditOutcome.Failure, "Single sign-on refused: not in a super-admin group"), log);
        Assert.Contains((TenantAuditActions.SignIn, AuditActorType.Anonymous, "eve", AuditOutcome.Failure, "Single sign-on refused: not in a super-admin group"), log);
    }

    [Fact]
    public async Task A_single_sign_on_super_admin_has_no_access_tokens_and_no_password()
    {
        await using var server = SsoServer();
        var root = await server.SuperAdminAsync();
        var (browser, _) = await SsoAsync(server, Person("u1", "dana", Group));
        var dana = (await server.Services.GetRequiredService<TenantRegistry>().ListSuperAdminsAsync(Ct)).Single(a => a.UserName == "dana");

        Assert.Equal(HttpStatusCode.Forbidden, (await browser.PostAsJsonAsync("/api/console/tokens", new { name = "ci" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await root.PutAsJsonAsync($"/api/console/super-admins/{dana.Id}/password", new { password = NewPassword }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await browser.PutAsJsonAsync($"/api/console/super-admins/{dana.Id}/password", new { password = NewPassword }, Ct)).StatusCode);
        var (exitCode, output) = await TenantCommandTests.RunAsync(
            server.Services.GetRequiredService<TenantStorage>().DataPath, Tenancy.Settings(), NewPassword, "tenants", "super-admin", "set-password", "dana");
        Assert.Equal(1, exitCode);
        Assert.Contains("single sign-on", output, StringComparison.Ordinal);

        // Still signed in, with no password: none was set.
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/console/tokens", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await server.At(Tenancy.ConsoleHost).PostAsJsonAsync("/api/console/session", new { userName = "dana", password = NewPassword }, Ct)).StatusCode);

        // The password super-admin still makes tokens; and removes dana, who is made again at the next sign-in.
        Assert.Equal(HttpStatusCode.Created, (await root.PostAsJsonAsync("/api/console/tokens", new { name = "ci" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await root.DeleteAsync($"/api/console/super-admins/{dana.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/tenants", Ct)).StatusCode);
        Assert.Equal("/tenants", (await SsoAsync(server, Person("u1", "dana", Group))).Callback.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task A_tenants_single_sign_on_never_signs_anyone_in_at_the_console_nor_the_consoles_at_a_tenant()
    {
        await using var server = SsoServer(
            ("Auth:Oidc:Authority", FakeOidcProvider.Issuer),
            ("Auth:Oidc:ClientId", FakeOidcProvider.ClientId),
            ("Auth:Oidc:ClientSecret", FakeOidcProvider.ClientSecret),
            ("Auth:Oidc:AutoProvision", "true"),
            ("Auth:Oidc:Roles:Admin:0", Group));
        server.CreateAuthenticatedClient();
        await server.ConsoleAsync();
        var registry = server.Services.GetRequiredService<TenantRegistry>();

        // Each has its own routes alone.
        var console = server.At(Tenancy.ConsoleHost);
        var tenant = server.At("localhost");
        foreach (var (client, path) in new[] { (console, "/api/auth/oidc/login"), (console, "/api/auth/oidc/callback"), (tenant, "/api/console/oidc/login"), (tenant, "/api/console/oidc/callback") })
        {
            Assert.True((await client.GetAsync(path, Ct)).StatusCode == HttpStatusCode.NotFound, path);
        }

        // A sign-in begun at the default tenant, finished at the console with its cookies: refused, and nobody is made.
        var begun = await BeginAsync(tenant, "/api/auth/oidc/login?redirect=/events");
        var stolen = server.At(Tenancy.ConsoleHost, cookies: false);
        stolen.DefaultRequestHeaders.Add("Cookie", begun.Cookies);
        Assert.Equal("/login?error=failed", (await stolen.GetAsync($"/api/console/oidc/callback?{begun.Query}", Ct)).Headers.Location!.OriginalString);
        Assert.Empty(await registry.ListSuperAdminsAsync(Ct));

        // And the other way round.
        begun = await BeginAsync(console, "/api/console/oidc/login?returnUrl=/tenants");
        stolen = server.At("localhost", cookies: false);
        stolen.DefaultRequestHeaders.Add("Cookie", begun.Cookies);
        Assert.Equal("/login?error=failed", (await stolen.GetAsync($"/api/auth/oidc/callback?{begun.Query}", Ct)).Headers.Location!.OriginalString);
        var users = await server.CreateAuthenticatedClient().GetFromJsonAsync<JsonElement>("/api/users", Ct);
        Assert.Equal([TellTailFactory.AdminUserName], users.EnumerateArray().Select(u => u.GetProperty("userName").GetString()));

        async Task<(string Cookies, string Query)> BeginAsync(HttpClient client, string path)
        {
            var start = await client.GetAsync(path, Ct);
            var authorize = HttpUtility.ParseQueryString(start.Headers.Location!.Query);
            var code = _provider.IssueCode(Person("u1", "dana", Group), authorize["nonce"]!, authorize["code_challenge"]!);
            return (string.Join("; ", start.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0])), $"code={code}&state={Uri.EscapeDataString(authorize["state"]!)}");
        }
    }

    [Fact]
    public async Task The_consoles_first_key_is_made_before_any_other_hosted_service_starts()
    {
        // Data Protection's own hosted service would make it without the cluster's startup turn.
        await _server.ConsoleAsync();
        var console = _server.Services.GetRequiredService<TenantSupervisor>().Console!.Services;
        Assert.IsType<ConsoleOidc.FirstKey>(console.GetServices<IHostedService>().First());
        var key = Assert.Single(_server.Services.GetRequiredService<TenantRegistry>().ConsoleKeys());
        Assert.True(ConsoleOidc.FirstKey.Lasts([key], DateTimeOffset.UtcNow));
    }

    [Fact]
    public void A_key_ring_of_only_expired_keys_gets_its_first_key_as_an_empty_one_does()
    {
        var now = new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);
        static string Key(DateTimeOffset expires) =>
            $"<key id=\"{Guid.NewGuid()}\" version=\"1\"><creationDate>{expires.AddDays(-90):O}</creationDate>"
            + $"<activationDate>{expires.AddDays(-90):O}</activationDate><expirationDate>{expires:O}</expirationDate><descriptor /></key>";

        Assert.False(ConsoleOidc.FirstKey.Lasts([], now));
        Assert.False(ConsoleOidc.FirstKey.Lasts([Key(now.AddDays(-30)), Key(now.AddDays(-1))], now));
        Assert.False(ConsoleOidc.FirstKey.Lasts([Key(now.AddDays(1))], now));
        Assert.False(ConsoleOidc.FirstKey.Lasts([$"<revocation version=\"1\"><revocationDate>{now:O}</revocationDate></revocation>"], now));
        Assert.True(ConsoleOidc.FirstKey.Lasts([Key(now.AddDays(-1)), Key(now.AddDays(30))], now));
    }

    [Fact]
    public async Task A_sign_in_that_cant_be_finished_goes_back_to_the_sign_in_page()
    {
        // A registry the console's sign-in can't use (no tables): finding the super-admin throws.
        var broken = Directory.CreateTempSubdirectory("telltail-broken-registry-").FullName;
        try
        {
            await using (var server = SsoServer(console => console.AddSingleton(
                new TenantRegistry(new TenantStorage(new ConfigurationBuilder().Build(), broken), TimeProvider.System))))
            {
                var (_, callback) = await SsoAsync(server, Person("u1", "dana", Group));
                Assert.Equal("/login?error=failed", callback.Headers.Location!.OriginalString);
                Assert.False(callback.Headers.TryGetValues("Set-Cookie", out var cookies) && cookies.Any(c => c.StartsWith(SuperAdminAuthentication.CookieName + "=", StringComparison.Ordinal)));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(broken, recursive: true);
        }
    }

    [Fact]
    public async Task Too_many_single_sign_ons_go_back_to_the_sign_in_page_to_say_so()
    {
        await using var server = SsoServer(("Auth:LoginAttemptsPerMinute", "1"));
        await server.ConsoleAsync();
        var browser = server.At(Tenancy.ConsoleHost);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync("/api/console/oidc/login", Ct)).StatusCode);
        var busy = await browser.GetAsync("/api/console/oidc/login", Ct);
        Assert.Equal((HttpStatusCode.SeeOther, "/login?error=busy"), (busy.StatusCode, busy.Headers.Location!.OriginalString));
    }

    [Theory]
    [InlineData("Tenants:Console:Oidc:ClientId", "", "ClientId is required")]
    [InlineData("Tenants:Console:Oidc:SuperAdminGroups:1", "", "SuperAdminGroups must name at least one group")]
    public void Single_sign_on_without_a_client_or_a_group_doesnt_start(string key, string value, string problem)
    {
        var options = TenantOptions.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Tenants:BaseDomain"] = Tenancy.Domain,
            ["Tenants:Console:Oidc:Authority"] = FakeOidcProvider.Issuer,
            ["Tenants:Console:Oidc:ClientId"] = FakeOidcProvider.ClientId,
            ["Tenants:Console:Oidc:SuperAdminGroups:1"] = Group,
            [key] = value,
        }).Build());
        Assert.Contains(options.Problems(), p => p.Contains(problem, StringComparison.Ordinal));
    }
}
