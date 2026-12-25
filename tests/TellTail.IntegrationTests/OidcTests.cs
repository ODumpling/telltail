using System.Net;
using System.Net.Http.Json;
using System.Web;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>OIDC sign-in against <see cref="FakeOidcProvider"/>: provisioning, linking, role mapping, refusals.</summary>
public sealed class OidcTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeOidcProvider _provider = new();
    private readonly List<TellTailFactory> _servers = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var server in _servers)
        {
            await server.DisposeAsync();
        }

        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task Without_configuration_there_is_no_oidc_sign_in()
    {
        var server = Track(new TellTailFactory());
        var client = server.CreateClient();

        Assert.Null((await client.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.Oidc);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/auth/oidc/login", Ct)).StatusCode);
    }

    [Fact]
    public async Task Auto_provisioned_user_names_fit_the_column_with_room_for_a_suffix()
    {
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();
        var longName = new string('n', 300);

        await SignInAsync(server, Identity("long-1", "one@corp.test", verified: false, userName: longName));
        await SignInAsync(server, Identity("long-2", "two@corp.test", verified: false, userName: longName));

        var names = (await Users(admin)).Select(u => u.UserName).Where(n => n.StartsWith('n')).Order().ToList();
        Assert.Equal([new string('n', 244), new string('n', 244) + "-2"], names);
    }

    [Fact]
    public async Task Auto_provisions_a_new_user_with_the_default_role_and_reuses_it_next_time()
    {
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();
        Assert.Equal("Acme SSO", (await admin.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.Oidc!.DisplayName);

        var (browser, response) = await SignInAsync(server, Identity("u1", "dana@corp.test", verified: true), redirect: "/traces?x=1");

        Assert.Equal("/traces?x=1", response.Headers.Location!.OriginalString);
        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith(UserAuthentication.CookieName + "=", StringComparison.Ordinal));
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(new UserDto("dana@corp.test", "Viewer"), (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/events", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.GetAsync("/api/users", Ct)).StatusCode);

        await SignInAsync(server, Identity("u1", "dana@corp.test", verified: true));
        var users = await Users(admin);
        var dana = Assert.Single(users, u => u.UserName == "dana@corp.test");
        Assert.Equal(
            [
                ("auth.login", "user", "dana@corp.test", "Single sign-on"),
                ("auth.login", "user", "dana@corp.test", "Single sign-on"),
                ("user.create", "system", "single sign-on", "Role: Viewer; auto-provisioned"),
            ],
            (await Audit(admin, "")).Take(3));
        Assert.True(dana.Sso);
        Assert.Equal("Viewer", dana.Role);
        Assert.Equal(2, users.Count);
    }

    [Fact]
    public async Task Default_role_is_configurable()
    {
        var server = Server(("AutoProvision", "true"), ("DefaultRole", "editor"));
        server.CreateAuthenticatedClient();

        var (browser, _) = await SignInAsync(server, Identity("u1", "erin@corp.test", verified: true));

        Assert.Equal("Editor", (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User!.Role);
    }

    [Fact]
    public async Task Without_auto_provisioning_unknown_users_are_refused_even_with_a_mapped_role()
    {
        var server = Server(("Roles:Editor:0", "telltail-editors"), ("Roles:Admin:0", "telltail-admins"));
        var admin = server.CreateAuthenticatedClient();

        var (_, refused) = await SignInAsync(server, Identity("u1", "a@corp.test", verified: true, groups: ["telltail-admins"]));
        Assert.Equal("/login?error=denied", refused.Headers.Location!.OriginalString);
        Assert.False(refused.Headers.TryGetValues("Set-Cookie", out var cookies) && cookies.Any(c => c.StartsWith(UserAuthentication.CookieName + "=", StringComparison.Ordinal)));
        Assert.Single(await Users(admin));

        // A pre-created user is linked by verified email and gets the highest mapped role.
        (await admin.PostAsJsonAsync("/api/users", new { userName = "b@corp.test", password = TellTailFactory.AdminPassword, role = "Viewer" }, Ct))
            .EnsureSuccessStatusCode();
        var (browser, _) = await SignInAsync(server, Identity("u2", "b@corp.test", verified: true, groups: ["telltail-editors", "telltail-admins"]));
        Assert.Equal(new UserDto("b@corp.test", "Admin"), (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User);

        Assert.Equal(
            [
                ("auth.login", "user", "b@corp.test", "Single sign-on"),
                ("user.groups_change", "system", "single sign-on", "Groups: +2 −0 (OIDC sign-in); added: telltail-editors, telltail-admins"),
                ("user.role_change", "system", "single sign-on", "Role: Viewer → Admin (role mapping)"),
                ("user.link", "system", "single sign-on", "Linked by verified email"),
            ],
            (await Audit(admin, "")).Take(4));
        Assert.Equal(
            [("auth.login", "anonymous", "a@corp.test", "Single sign-on refused: unknown user and auto-provisioning is off")],
            await Audit(admin, "outcome=failure"));
    }

    [Fact]
    public async Task Role_mapping_is_applied_again_at_every_sign_in()
    {
        var server = Server(("AutoProvision", "true"), ("RoleClaim", "roles"), ("Roles:Editor:0", "editors"));
        var admin = server.CreateAuthenticatedClient();

        await SignInAsync(server, Identity("u1", "c@corp.test", verified: true));
        Assert.Equal("Viewer", (await Users(admin)).Single(u => u.UserName == "c@corp.test").Role);

        var claims = Identity("u1", "c@corp.test", verified: true);
        claims["roles"] = new[] { "editors" };
        var (browser, _) = await SignInAsync(server, claims);
        Assert.Equal("Editor", (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User!.Role);

        // Claim gone: back to the default role.
        await SignInAsync(server, Identity("u1", "c@corp.test", verified: true));
        Assert.Equal("Viewer", (await Users(admin)).Single(u => u.UserName == "c@corp.test").Role);
    }

    [Fact]
    public async Task Every_value_of_the_role_claim_is_stored_as_the_users_groups_at_every_sign_in()
    {
        // No role mapping: groups are still recorded, for access policies.
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();

        await SignInAsync(server, Identity("u1", "h@corp.test", verified: true, groups: ["ops", "staff", "ops"]));
        var user = (await admin.GetFromJsonAsync<List<UserEndpoints.UserSummary>>("/api/users", Ct))!.Single(u => u.UserName == "h@corp.test");
        Assert.Equal(["ops", "staff"], user.Groups);
        Assert.Equal("OIDC", user.GroupsProvider);
        Assert.NotNull(user.GroupsUpdatedAt);

        await SignInAsync(server, Identity("u1", "h@corp.test", verified: true, groups: ["ops"]));
        await SignInAsync(server, Identity("u1", "h@corp.test", verified: true, groups: ["ops"]));
        user = (await admin.GetFromJsonAsync<List<UserEndpoints.UserSummary>>("/api/users", Ct))!.Single(u => u.UserName == "h@corp.test");
        Assert.Equal(["ops"], user.Groups);

        // Audited when the set changes only.
        Assert.Equal(
            [
                ("user.groups_change", "system", "single sign-on", "Groups: +0 −1 (OIDC sign-in); removed: staff"),
                ("user.groups_change", "system", "single sign-on", "Groups: +2 −0 (OIDC sign-in); added: ops, staff"),
            ],
            await Audit(admin, "action=user.groups_change"));
    }

    [Fact]
    public async Task Groups_the_provider_left_out_of_the_token_leave_the_recorded_ones_as_they_were()
    {
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();
        await SignInAsync(server, Identity("u1", "o@corp.test", verified: true, groups: ["ops"]));
        var before = (await admin.GetFromJsonAsync<List<UserEndpoints.UserSummary>>("/api/users", Ct))!.Single(u => u.UserName == "o@corp.test");

        // Too many groups for the token: a distributed claim points elsewhere for them (group overage).
        var overage = Identity("u1", "o@corp.test", verified: true);
        overage["_claim_names"] = new Dictionary<string, string> { ["groups"] = "src1" };
        overage["_claim_sources"] = new Dictionary<string, object> { ["src1"] = new Dictionary<string, string> { ["endpoint"] = "https://graph.example/groups" } };
        await SignInAsync(server, overage);
        var hasGroups = Identity("u1", "o@corp.test", verified: true);
        hasGroups["hasgroups"] = true;
        await SignInAsync(server, hasGroups);

        var after = (await admin.GetFromJsonAsync<List<UserEndpoints.UserSummary>>("/api/users", Ct))!.Single(u => u.UserName == "o@corp.test");
        Assert.Equal(["ops"], after.Groups);
        Assert.Equal(before.GroupsUpdatedAt, after.GroupsUpdatedAt);
    }

    [Fact]
    public async Task Group_overage_says_nothing_of_another_role_claim_so_its_values_are_still_recorded()
    {
        var server = Server(("AutoProvision", "true"), ("RoleClaim", "roles"));
        var admin = server.CreateAuthenticatedClient();

        // The groups claim overflowed, the roles claim (the one TellTail reads) didn't.
        var identity = Identity("u1", "r@corp.test", verified: true);
        identity["roles"] = new[] { "Log.Reader" };
        identity["hasgroups"] = true;
        identity["_claim_names"] = new Dictionary<string, string> { ["groups"] = "src1" };
        identity["_claim_sources"] = new Dictionary<string, object> { ["src1"] = new Dictionary<string, string> { ["endpoint"] = "https://graph.example/groups" } };
        await SignInAsync(server, identity);

        var user = (await admin.GetFromJsonAsync<List<UserEndpoints.UserSummary>>("/api/users", Ct))!.Single(u => u.UserName == "r@corp.test");
        Assert.Equal(["Log.Reader"], user.Groups);
        Assert.NotNull(user.GroupsUpdatedAt);
    }

    [Fact]
    public async Task Role_mapping_never_demotes_the_last_enabled_admin()
    {
        var server = Server(("AutoProvision", "true"), ("Roles:Admin:0", "admins"));
        var local = server.CreateAuthenticatedClient();
        var (sso, _) = await SignInAsync(server, Identity("u1", "g@corp.test", verified: true, groups: ["admins"]));
        var localId = (await Users(local)).Single(u => u.UserName == TellTailFactory.AdminUserName).Id;
        (await sso.PatchAsJsonAsync($"/api/users/{localId}", new { disabled = true }, Ct)).EnsureSuccessStatusCode();

        var (again, _) = await SignInAsync(server, Identity("u1", "g@corp.test", verified: true));

        Assert.Equal("Admin", (await again.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User!.Role);
    }

    [Fact]
    public async Task Links_a_local_user_by_verified_email_only()
    {
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();
        (await admin.PostAsJsonAsync("/api/users", new { userName = "alice@corp.test", password = TellTailFactory.AdminPassword, role = "Editor" }, Ct))
            .EnsureSuccessStatusCode();

        // Unverified email: never linked, a separate Viewer is created instead.
        var (unverified, _) = await SignInAsync(server, Identity("u1", "alice@corp.test", verified: false, userName: "mallory"));
        Assert.Equal(new UserDto("mallory", "Viewer"), (await unverified.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User);

        var (verified, _) = await SignInAsync(server, Identity("u2", "Alice@Corp.test", verified: true));
        Assert.Equal(new UserDto("alice@corp.test", "Editor"), (await verified.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User);
        Assert.True((await Users(admin)).Single(u => u.UserName == "alice@corp.test").Sso);

        // A linked user is no longer a link target for another identity with the same email.
        var (other, _) = await SignInAsync(server, Identity("u3", "alice@corp.test", verified: true));
        Assert.Equal("alice@corp.test-2", (await other.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User!.UserName);
        Assert.Equal(4, (await Users(admin)).Count);
    }

    [Fact]
    public async Task Disabled_users_cannot_sign_in_and_their_sessions_end()
    {
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();
        var (browser, _) = await SignInAsync(server, Identity("u1", "d@corp.test", verified: true));
        var id = (await Users(admin)).Single(u => u.UserName == "d@corp.test").Id;

        (await admin.PatchAsJsonAsync($"/api/users/{id}", new { disabled = true }, Ct)).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/events", Ct)).StatusCode);
        var (_, refused) = await SignInAsync(server, Identity("u1", "d@corp.test", verified: true));
        Assert.Equal("/login?error=denied", refused.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Refused_until_setup_is_done()
    {
        var server = Server(("AutoProvision", "true"), ("Roles:Admin:0", "admins"));

        var (_, refused) = await SignInAsync(server, Identity("u1", "e@corp.test", verified: true, groups: ["admins"]));

        Assert.Equal("/login?error=denied", refused.Headers.Location!.OriginalString);
        Assert.True((await server.CreateClient().GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.SetupRequired);
    }

    [Fact]
    public async Task Rejects_a_forged_state_or_nonce_and_never_redirects_off_site()
    {
        var server = Server(("AutoProvision", "true"));
        server.CreateAuthenticatedClient();
        var browser = Browser(server);

        var start = await browser.GetAsync("/api/auth/oidc/login?redirect=//evil.test/x", Ct);
        var authorize = HttpUtility.ParseQueryString(start.Headers.Location!.Query);
        Assert.Null(authorize["response_mode"]); // query, the default for the code flow: Lax cookies reach the callback
        Assert.Equal("code", authorize["response_type"]);
        Assert.Equal("S256", authorize["code_challenge_method"]);
        Assert.All(start.Headers.GetValues("Set-Cookie"), c => Assert.Contains("samesite=lax", c, StringComparison.OrdinalIgnoreCase));

        // Wrong state: refused.
        var code = _provider.IssueCode(Identity("u1", "f@corp.test", verified: true), authorize["nonce"]!, authorize["code_challenge"]!);
        var forgedState = await browser.GetAsync($"/api/auth/oidc/callback?code={code}&state=forged", Ct);
        Assert.Equal("/login?error=failed", forgedState.Headers.Location!.OriginalString);

        // Token minted for another nonce: refused.
        start = await browser.GetAsync("/api/auth/oidc/login?redirect=//evil.test/x", Ct);
        authorize = HttpUtility.ParseQueryString(start.Headers.Location!.Query);
        code = _provider.IssueCode(Identity("u1", "f@corp.test", verified: true), "other-nonce", authorize["code_challenge"]!);
        var forgedNonce = await browser.GetAsync($"/api/auth/oidc/callback?code={code}&state={Uri.EscapeDataString(authorize["state"]!)}", Ct);
        Assert.Equal("/login?error=failed", forgedNonce.Headers.Location!.OriginalString);

        // A real sign-in started with an off-site redirect lands on Events.
        foreach (var offSite in new[] { "//evil.test/x", "/\t/evil.test/x", "/\\evil.test", "https://evil.test", "~/events" })
        {
            var (_, ok) = await SignInAsync(server, Identity("u1", "f@corp.test", verified: true), redirect: offSite);
            Assert.Equal("/events", ok.Headers.Location!.OriginalString);
        }
    }

    private TellTailFactory Server(params (string Key, string Value)[] oidc)
    {
        var settings = new Dictionary<string, string>
        {
            ["Auth:Oidc:Authority"] = FakeOidcProvider.Issuer,
            ["Auth:Oidc:ClientId"] = FakeOidcProvider.ClientId,
            ["Auth:Oidc:ClientSecret"] = FakeOidcProvider.ClientSecret,
            ["Auth:Oidc:DisplayName"] = "Acme SSO",
        };
        foreach (var (key, value) in oidc)
        {
            settings[$"Auth:Oidc:{key}"] = value;
        }

        return Track(TellTailFactory.With(settings, services =>
            services.Configure<OpenIdConnectOptions>(OidcAuthentication.Scheme, o => o.BackchannelHttpHandler = _provider)));
    }

    private TellTailFactory Track(TellTailFactory server)
    {
        _servers.Add(server);
        return server;
    }

    private static HttpClient Browser(TellTailFactory server)
    {
        var client = server.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
        return client;
    }

    /// <summary>Runs the browser side of a sign-in; returns the client (with cookies) and the callback's response.</summary>
    private async Task<(HttpClient Browser, HttpResponseMessage Callback)> SignInAsync(
        TellTailFactory server, Dictionary<string, object> claims, string redirect = "/events")
    {
        var browser = Browser(server);
        var start = await browser.GetAsync($"/api/auth/oidc/login?redirect={Uri.EscapeDataString(redirect)}", Ct);
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        var location = start.Headers.Location!;
        Assert.StartsWith($"{FakeOidcProvider.Issuer}/authorize?", location.AbsoluteUri, StringComparison.Ordinal);
        var authorize = HttpUtility.ParseQueryString(location.Query);
        var callback = new Uri(authorize["redirect_uri"]!);
        Assert.Equal("/api/auth/oidc/callback", callback.AbsolutePath);

        var code = _provider.IssueCode(claims, authorize["nonce"]!, authorize["code_challenge"]!);
        var response = await browser.GetAsync($"{callback.AbsolutePath}?code={code}&state={Uri.EscapeDataString(authorize["state"]!)}", Ct);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return (browser, response);
    }

    private static Dictionary<string, object> Identity(string sub, string email, bool verified, string? userName = null, string[]? groups = null)
    {
        var claims = new Dictionary<string, object>
        {
            ["sub"] = sub,
            ["email"] = email,
            ["email_verified"] = verified,
            ["preferred_username"] = userName ?? email.Split('@')[0],
        };
        if (groups is not null)
        {
            claims["groups"] = groups;
        }

        return claims;
    }

    /// <summary>Audit entries, newest first, as (action, actor type, actor name, details).</summary>
    private static async Task<List<(string, string, string?, string?)>> Audit(HttpClient admin, string query) =>
        [.. (await admin.GetFromJsonAsync<AuditEndpoints.AuditPage>($"/api/audit?{query}", Ct))!.Entries
            .Select(e => (e.Action, e.Actor.Type, e.Actor.Name, e.Details))];

    private static async Task<List<UserRow>> Users(HttpClient admin) => (await admin.GetFromJsonAsync<List<UserRow>>("/api/users", Ct))!;

    private sealed record AuthStateDto(bool Enabled, bool SetupRequired, UserDto? User, OidcDto? Oidc);

    private sealed record OidcDto(string DisplayName);

    private sealed record UserDto(string UserName, string? Role);

    private sealed record UserRow(string Id, string UserName, string? Role, bool Disabled, bool Sso);
}
