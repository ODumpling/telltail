using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Data.Users;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// Windows integrated sign-in with <see cref="FakeNegotiateHandler"/> standing in for the Kerberos/NTLM handshake:
/// provisioning, linking, role mapping (token SIDs and names, directory groups), refusals, redirects and audit. The last
/// tests run the real Negotiate handler, which only the login path reaches.
/// </summary>
public sealed class WindowsSignInTests : IAsyncDisposable
{
    private const string Domain = "S-1-5-21-1004336348-1177238915-682003330";
    private const string AliceSid = $"{Domain}-1104";
    private const string AdminsGroup = $"{Domain}-2101";
    private const string EditorsGroup = $"{Domain}-2102";
    private const string LoginPath = "/api/auth/windows/login";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeWindowsGroupNames _groupNames = new();
    private readonly FakeLdapDirectory _directory = new();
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
    public async Task Without_configuration_there_is_no_windows_sign_in()
    {
        var server = Track(new TellTailFactory());
        server.CreateAuthenticatedClient();

        Assert.Null((await server.CreateClient().GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.Windows);
        Assert.Equal(HttpStatusCode.NotFound, (await Browser(server).GetAsync(LoginPath, Ct)).StatusCode);
    }

    [Fact]
    public async Task Without_credentials_the_browser_is_challenged_with_a_way_back_to_the_login_page()
    {
        var server = Server(("DisplayName", "Contoso"), ("AutoSignIn", "true"));
        server.CreateAuthenticatedClient();
        Assert.Equal(new WindowsDto("Contoso", true), (await server.CreateClient().GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.Windows);

        var response = await Browser(server).GetAsync($"{LoginPath}?redirect=%2Ftraces%3Fq%3D1", Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("Negotiate", Assert.Single(response.Headers.WwwAuthenticate).ToString());
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        var page = await response.Content.ReadAsStringAsync(Ct);
        Assert.Contains("""<meta http-equiv="refresh" content="0; url=/login?error=windows&amp;redirect=%2Ftraces%3Fq%3D1">""", page, StringComparison.Ordinal);

        // A redirect off the app is dropped here too.
        page = await (await Browser(server).GetAsync($"{LoginPath}?redirect=https%3A%2F%2Fevil.example%2F", Ct)).Content.ReadAsStringAsync(Ct);
        Assert.Contains("url=/login?error=windows&amp;redirect=%2Fevents", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Over_http2_the_browser_is_asked_to_retry_over_http11()
    {
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, LoginPath) { Version = HttpVersion.Version20 };
        request.Headers.Authorization = new FakeWindowsAccount(@"CORP\alice", AliceSid).Header();

        // HTTP_1_1_REQUIRED (RFC 9113, 0xd): Negotiate authenticates the connection, which HTTP/2 shares between requests.
        var error = await Assert.ThrowsAnyAsync<Exception>(() => Browser(server).SendAsync(request, Ct));
        Assert.Contains("error code 13", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(await Users(admin), u => u.UserName == "alice");
    }

    [Fact]
    public async Task Auto_provisions_a_kerberos_user_and_finds_it_again_by_its_sid()
    {
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();

        var (response, browser) = await SignInAsync(server, new FakeWindowsAccount(@"CORP\alice", AliceSid), "/traces?q=1");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/traces?q=1", response.Headers.Location?.OriginalString);
        Assert.Equal(new UserDto("alice", "Viewer"), (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/events", Ct)).StatusCode);

        // Renamed in the domain: the same SID is the same user.
        (response, browser) = await SignInAsync(server, new FakeWindowsAccount(@"CORP\alice.smith", AliceSid));
        Assert.Equal("/events", response.Headers.Location?.OriginalString);
        Assert.Equal("alice", (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User!.UserName);

        var users = await Users(admin);
        Assert.Equal(2, users.Count);
        var alice = Assert.Single(users, u => u.UserName == "alice");
        Assert.True(alice.Windows);
        Assert.False(alice.Sso);
        Assert.False(alice.Ldap);
        Assert.Equal(
            [
                ("auth.login", "user", "alice", "Windows (Kerberos)"),
                ("auth.login", "user", "alice", "Windows (Kerberos)"),
                ("user.create", "system", "Windows sign-in", "Role: Viewer; auto-provisioned"),
            ],
            (await Audit(admin, "")).Take(3));
    }

    [Theory]
    [InlineData("//evil.example/x")]
    [InlineData("https://evil.example/")]
    [InlineData("/api/auth/logout")]
    [InlineData("\\\\evil.example")]
    public async Task Only_same_app_pages_are_followed_after_sign_in(string redirect)
    {
        var server = Server(("AutoProvision", "true"));
        server.CreateAuthenticatedClient();

        var (response, _) = await SignInAsync(server, new FakeWindowsAccount(@"CORP\alice", AliceSid), redirect);

        Assert.Equal("/events", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task Qualified_user_names_keep_the_domain_and_principals_without_a_sid_are_keyed_by_name()
    {
        var server = Server(("AutoProvision", "true"), ("UserNameFormat", "Qualified"));
        var admin = server.CreateAuthenticatedClient();

        await SignInAsync(server, new FakeWindowsAccount(@"CORP\bob", $"{Domain}-1105"));
        await SignInAsync(server, new FakeWindowsAccount("carol@CORP.EXAMPLE.COM"));

        // A Kerberos principal (a server off Windows) is matched ignoring case.
        var (_, browser) = await SignInAsync(server, new FakeWindowsAccount("Carol@corp.example.com"));
        Assert.Equal("carol@CORP.EXAMPLE.COM", (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User!.UserName);

        Assert.Equal(["admin", "bob@CORP", "carol@CORP.EXAMPLE.COM"], (await Users(admin)).Select(u => u.UserName));
    }

    [Fact]
    public async Task Without_auto_provisioning_unknown_users_are_refused()
    {
        var server = Server();
        var admin = server.CreateAuthenticatedClient();

        var (response, browser) = await SignInAsync(server, new FakeWindowsAccount(@"CORP\erin", $"{Domain}-1106"));

        Assert.Equal("/login?error=denied", response.Headers.Location?.OriginalString);
        Assert.Null((await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User);
        Assert.Single(await Users(admin));
        Assert.Equal(
            [("auth.login", "anonymous", @"CORP\erin", "Windows: unknown user and auto-provisioning is off")],
            await Audit(admin, "outcome=failure"));
    }

    [Fact]
    public async Task Ntlm_is_refused_unless_allowed_and_only_kerberos_and_ntlm_are_accepted()
    {
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();

        var (response, _) = await SignInAsync(server, new FakeWindowsAccount(@"CORP\alice", AliceSid, Protocol: "NTLM"));
        Assert.Equal("/login?error=ntlm", response.Headers.Location?.OriginalString);
        (response, _) = await SignInAsync(server, new FakeWindowsAccount(@"CORP\alice", AliceSid, Protocol: "Negotiate"));
        Assert.Equal("/login?error=denied", response.Headers.Location?.OriginalString);

        Assert.Single(await Users(admin));
        Assert.Equal(
            [
                ("auth.login", "anonymous", @"CORP\alice", "Windows: unsupported protocol 'Negotiate'"),
                ("auth.login", "anonymous", @"CORP\alice", "Windows: NTLM isn't allowed (Auth:Windows:AllowNtlm)"),
            ],
            await Audit(admin, "outcome=failure"));

        var allowing = Server(("AutoProvision", "true"), ("AllowNtlm", "true"));
        admin = allowing.CreateAuthenticatedClient();
        (response, _) = await SignInAsync(allowing, new FakeWindowsAccount(@"CORP\alice", AliceSid, Protocol: "NTLM"));
        Assert.Equal("/events", response.Headers.Location?.OriginalString);
        Assert.Equal(("auth.login", "user", "alice", "Windows (NTLM)"), (await Audit(admin, ""))[0]);
    }

    [Theory]
    [InlineData(@"NT AUTHORITY\ANONYMOUS LOGON", "S-1-5-7", "anonymous logon")]
    [InlineData(@"CORP\Guest", $"{Domain}-501", "a guest account")]
    [InlineData(@"CORP\WS01$", $"{Domain}-1107", "a computer or managed service account")]
    [InlineData(@"CORP\", $"{Domain}-1108", "the account has no name")]
    public async Task Anonymous_guest_and_computer_accounts_never_sign_in(string name, string sid, string reason)
    {
        var server = Server(("AutoProvision", "true"), ("AllowNtlm", "true"));
        var admin = server.CreateAuthenticatedClient();

        var (response, _) = await SignInAsync(server, new FakeWindowsAccount(name, sid, Protocol: "NTLM"));

        Assert.Equal("/login?error=denied", response.Headers.Location?.OriginalString);
        Assert.Single(await Users(admin));
        Assert.Equal($"Windows: {reason}", (await Audit(admin, "outcome=failure"))[0].Item4);
    }

    [Fact]
    public async Task Bad_tokens_go_back_to_the_login_page()
    {
        var server = Server(("AutoProvision", "true"));
        server.CreateAuthenticatedClient();
        var browser = Browser(server);
        browser.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Negotiate not-a-token");

        var response = await browser.GetAsync(LoginPath, Ct);

        Assert.Equal("/login?error=failed", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task Maps_roles_from_group_sids_and_names_on_every_sign_in()
    {
        _groupNames.Names[EditorsGroup] = @"CORP\TellTail Editors";
        var server = Server(
            ("AutoProvision", "true"),
            ("Roles:Admin:0", AdminsGroup.ToLowerInvariant()),
            ("Roles:Editor:0", @"corp\telltail editors"),
            ("DefaultRole", "none"));
        var admin = server.CreateAuthenticatedClient();

        var (_, browser) = await SignInAsync(server, new FakeWindowsAccount(@"CORP\hana", $"{Domain}-1109", [EditorsGroup]));
        Assert.Equal("Editor", (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User!.Role);

        (_, browser) = await SignInAsync(server, new FakeWindowsAccount(@"CORP\hana", $"{Domain}-1109", [EditorsGroup, AdminsGroup]));
        Assert.Equal("Admin", (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User!.Role);
        Assert.Contains(("user.role_change", "system", "Windows sign-in", "Role: Editor → Admin (role mapping)"), await Audit(admin, ""));

        // In no mapped group, with DefaultRole none: refused, and the role is left as it was.
        var (response, _) = await SignInAsync(server, new FakeWindowsAccount(@"CORP\hana", $"{Domain}-1109", [$"{Domain}-513"]));
        Assert.Equal("/login?error=denied", response.Headers.Location?.OriginalString);
        Assert.Equal("Admin", (await Users(admin)).Single(u => u.UserName == "hana").Role);
        Assert.Equal(("auth.login", "user", "hana", "Windows: no group grants a role"), (await Audit(admin, "outcome=failure"))[0]);

        // Nor is a new user created.
        (response, _) = await SignInAsync(server, new FakeWindowsAccount(@"CORP\ivan", $"{Domain}-1110"));
        Assert.Equal("/login?error=denied", response.Headers.Location?.OriginalString);
        Assert.DoesNotContain(await Users(admin), u => u.UserName == "ivan");
    }

    [Fact]
    public async Task Group_names_are_looked_up_only_when_a_role_is_mapped_by_name_and_a_failed_lookup_decides_nothing()
    {
        var bySid = Server(("AutoProvision", "true"), ("Roles:Admin:0", AdminsGroup));
        bySid.CreateAuthenticatedClient();
        await SignInAsync(bySid, new FakeWindowsAccount(@"CORP\alice", AliceSid, [EditorsGroup]));
        Assert.Equal(0, _groupNames.Calls);

        var byName = Server(("AutoProvision", "true"), ("Roles:Admin:0", @"CORP\TellTail Admins"));
        var admin = byName.CreateAuthenticatedClient();
        _groupNames.Fail = true;

        var (response, _) = await SignInAsync(byName, new FakeWindowsAccount(@"CORP\alice", AliceSid, [AdminsGroup]));

        Assert.Equal("/login?error=failed", response.Headers.Location?.OriginalString);
        Assert.Single(await Users(admin));
        Assert.Equal(
            ("auth.login", "anonymous", @"CORP\alice", "Windows: couldn't look up the names of the account's groups"),
            (await Audit(admin, "outcome=failure"))[0]);
    }

    [Fact]
    public async Task Role_mapping_never_demotes_the_last_enabled_admin()
    {
        var server = Server(("AutoProvision", "true"), ("Roles:Admin:0", AdminsGroup));
        var admin = server.CreateAuthenticatedClient();
        var (_, alice) = await SignInAsync(server, new FakeWindowsAccount(@"CORP\alice", AliceSid, [AdminsGroup]));
        alice.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");

        // Alice (Admin by her group) disables the local admin: she is the last enabled Admin.
        var localAdmin = (await Users(admin)).Single(u => u.UserName == "admin");
        (await alice.PatchAsJsonAsync($"/api/users/{localAdmin.Id}", new { disabled = true }, Ct)).EnsureSuccessStatusCode();

        // Out of the group: the mapping would make her a Viewer, but she stays Admin.
        var (response, browser) = await SignInAsync(server, new FakeWindowsAccount(@"CORP\alice", AliceSid));
        Assert.Equal("/events", response.Headers.Location?.OriginalString);
        Assert.Equal("Admin", (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User!.Role);
        Assert.DoesNotContain(await Audit(browser, "action=user.role_change"), e => e.Item3 == "Windows sign-in");
    }

    [Fact]
    public async Task Disabled_users_are_refused()
    {
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();
        await SignInAsync(server, new FakeWindowsAccount(@"CORP\alice", AliceSid));
        var alice = (await Users(admin)).Single(u => u.UserName == "alice");
        (await admin.PatchAsJsonAsync($"/api/users/{alice.Id}", new { disabled = true }, Ct)).EnsureSuccessStatusCode();

        var (response, browser) = await SignInAsync(server, new FakeWindowsAccount(@"CORP\alice", AliceSid));

        Assert.Equal("/login?error=denied", response.Headers.Location?.OriginalString);
        Assert.Null((await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User);
        Assert.Equal(("auth.login", "user", "alice", "Windows: the user is disabled"), (await Audit(admin, "outcome=failure"))[0]);
    }

    [Fact]
    public async Task Links_a_local_user_of_the_same_name_only_when_allowed_and_removes_their_password()
    {
        var refusing = Server(("AutoProvision", "true"));
        var admin = refusing.CreateAuthenticatedClient();
        await CreateUserAsync(admin, "carol", "Viewer");
        var (response, _) = await SignInAsync(refusing, new FakeWindowsAccount(@"CORP\carol", $"{Domain}-1111"));
        Assert.Equal("/login?error=denied", response.Headers.Location?.OriginalString);
        Assert.Equal(
            ("auth.login", "user", "carol", "Windows: a user with that name exists and isn't linked to this Windows account"),
            (await Audit(admin, "outcome=failure"))[0]);

        var server = Server(("LinkLocalUsers", "true"));
        admin = server.CreateAuthenticatedClient();
        await CreateUserAsync(admin, "carol", "Editor");

        (response, var browser) = await SignInAsync(server, new FakeWindowsAccount(@"CORP\Carol", $"{Domain}-1111"));

        Assert.Equal("/events", response.Headers.Location?.OriginalString);
        Assert.Equal(new UserDto("carol", "Editor"), (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User);
        var carol = (await Users(admin)).Single(u => u.UserName == "carol");
        Assert.True(carol.Windows);
        Assert.Equal(HttpStatusCode.Unauthorized, await PasswordLoginAsync(server, "carol"));
        Assert.Contains(("user.link", "system", "Windows sign-in", @"Linked to Windows account CORP\Carol by user name; password removed"), await Audit(admin, ""));
    }

    [Fact]
    public async Task Never_links_an_admin_or_a_user_with_another_sign_in()
    {
        var server = Server(("LinkLocalUsers", "true"), ("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();
        await CreateUserAsync(admin, "dave", "Viewer");
        await using (var scope = server.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<TellTailUser>>();
            var dave = await users.FindByNameAsync("dave");
            (await users.AddLoginAsync(dave!, new UserLoginInfo("https://idp.example", "dave-sub", "SSO"))).AssertSucceeded();
        }

        foreach (var (name, rid) in new[] { ("admin", 1112), ("dave", 1113) })
        {
            var (response, _) = await SignInAsync(server, new FakeWindowsAccount($@"CORP\{name}", $"{Domain}-{rid}"));
            Assert.Equal("/login?error=denied", response.Headers.Location?.OriginalString);
        }

        // The local admin keeps their password.
        Assert.Equal(HttpStatusCode.OK, await PasswordLoginAsync(server, "admin"));
        Assert.All((await Users(admin)).Where(u => u.UserName is "admin" or "dave"), u => Assert.False(u.Windows));
    }

    [Fact]
    public async Task Is_refused_until_setup_is_complete()
    {
        var server = Server(("AutoProvision", "true"));

        var (response, _) = await SignInAsync(server, new FakeWindowsAccount(@"CORP\alice", AliceSid));

        Assert.Equal("/login?error=denied", response.Headers.Location?.OriginalString);
        Assert.True((await server.CreateClient().GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.SetupRequired);
        var admin = server.CreateAuthenticatedClient();
        Assert.Equal(("auth.login", "anonymous", @"CORP\alice", "Windows: setup isn't complete"), (await Audit(admin, "outcome=failure"))[0]);
    }

    [Fact]
    public async Task Maps_roles_from_directory_groups_for_a_kerberos_principal()
    {
        const string admins = "CN=TellTail Admins,OU=Groups,DC=corp,DC=example,DC=com";
        _directory.Add("alice", "unused", groups: [admins]);
        var server = Server(
            [("AutoProvision", "true"), ("LdapGroups", "true"), ("Roles:Admin:0", "cn=telltail admins, ou=groups,dc=corp,dc=example,dc=com")],
            ldap: true);
        var admin = server.CreateAuthenticatedClient();

        var (_, browser) = await SignInAsync(server, new FakeWindowsAccount("alice@CORP.EXAMPLE.COM"));

        Assert.Equal(new UserDto("alice", "Admin"), (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User);
        Assert.Equal("(&(objectCategory=person)(objectClass=user)(sAMAccountName=alice))", Assert.Single(_directory.Lookups));
        Assert.Equal(0, _directory.Binds);

        // Not in the directory: refused. Directory down: nothing decided.
        var (response, _) = await SignInAsync(server, new FakeWindowsAccount("bob@CORP.EXAMPLE.COM"));
        Assert.Equal("/login?error=denied", response.Headers.Location?.OriginalString);
        _directory.Unavailable = true;
        (response, _) = await SignInAsync(server, new FakeWindowsAccount("alice@CORP.EXAMPLE.COM"));
        Assert.Equal("/login?error=failed", response.Headers.Location?.OriginalString);
        Assert.Equal(
            [
                ("auth.login", "anonymous", "alice@CORP.EXAMPLE.COM", "Windows: the directory is unavailable"),
                ("auth.login", "anonymous", "bob@CORP.EXAMPLE.COM", "Windows: no directory entry matches the account"),
            ],
            await Audit(admin, "outcome=failure"));
    }

    [Fact]
    public async Task Has_its_own_rate_limit_that_sends_the_browser_back_to_the_login_page()
    {
        var server = Server([("AutoProvision", "true")], extra: [("Auth:LoginAttemptsPerMinute", "1")]);
        server.CreateAuthenticatedClient();

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await Browser(server).GetAsync(LoginPath, Ct)).StatusCode);
        }

        var response = await Browser(server).GetAsync(LoginPath, Ct);
        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        Assert.Equal("/login?error=busy", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task The_real_negotiate_handler_reads_only_the_login_path()
    {
        // No fake: the Negotiate handler itself. The in-memory test server has no connections to hold a handshake, so on
        // the login path a Negotiate token fails, and goes back to the login page; elsewhere it isn't even read.
        var server = Track(TellTailFactory.With(new Dictionary<string, string> { ["Auth:Windows:Enabled"] = "true" }));
        var admin = server.CreateAuthenticatedClient();
        var browser = Browser(server);
        browser.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Negotiate YWJj");

        var api = await browser.GetAsync("/api/events", Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, api.StatusCode);
        Assert.DoesNotContain(api.Headers.WwwAuthenticate, h => h.Scheme == "Negotiate");
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/events", Ct)).StatusCode);

        var login = await browser.GetAsync(LoginPath, Ct);
        Assert.Equal("/login?error=failed", login.Headers.Location?.OriginalString);
        Assert.StartsWith("Windows: the handshake failed", (await Audit(admin, "outcome=failure"))[0].Item4, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Roles:Admin:0", "Domain Admins", "is a directory group")]
    [InlineData("Roles:Admin:0", "CN=Admins,DC=corp,DC=example,DC=com", "is a directory group")]
    [InlineData("Roles:Admin:0", "S-1-5-x", "is neither a SID")]
    [InlineData("Roles:Admin:0", @"CORP\Admins\x", "is neither a SID")]
    [InlineData("Roles:Owner:0", @"CORP\Admins", "is not a role")]
    [InlineData("DefaultRole", "none", "set Auth:Windows:Roles too")]
    [InlineData("DefaultRole", "Owner", "must be one of")]
    [InlineData("LdapGroups", "true", "set Auth:Ldap:Url too")]
    public void Startup_refuses_settings_it_cant_apply(string key, string value, string message)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Validate(ldapEnabled: false, (key, value)));

        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("LdapUserFilter", "(sAMAccountName=alice)", "must contain {0}")]
    [InlineData("LdapUserFilter", "(&(sAMAccountName={0})", "has a '(' without its ')'")]
    public void Startup_checks_the_directory_lookup_filter(string key, string value, string message)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Validate(ldapEnabled: true, ("LdapGroups", "true"), (key, value)));

        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Startup_accepts_sids_account_names_and_with_a_directory_dns_and_group_names()
    {
        var options = Validate(
            ldapEnabled: true,
            ("LdapGroups", "true"),
            ("Roles:Admin:0", AdminsGroup),
            ("Roles:Admin:1", @"CORP\TellTail Admins"),
            ("Roles:Editor:0", @"CN=Editors\, Europe,OU=Groups,DC=corp,DC=example,DC=com"),
            ("Roles:Viewer:0", "TellTail Viewers"),
            ("DefaultRole", "none"));

        Assert.Null(options.DefaultRole);
        Assert.Equal(WindowsUserNameFormat.Account, options.UserNameFormat);
    }

    private static WindowsSignInOptions Validate(bool ldapEnabled, params (string Key, string Value)[] settings)
    {
        var options = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => KeyValuePair.Create(s.Key, (string?)s.Value)))
            .Build()
            .Get<WindowsSignInOptions>() ?? new WindowsSignInOptions();
        WindowsAuthentication.Validate(options, ldapEnabled);
        return options;
    }

    private TellTailFactory Server(params (string Key, string Value)[] windows) => Server(windows, ldap: false);

    private TellTailFactory Server((string Key, string Value)[] windows, bool ldap = false, (string Key, string Value)[]? extra = null)
    {
        var settings = new Dictionary<string, string> { ["Auth:Windows:Enabled"] = "true" };
        foreach (var (key, value) in windows)
        {
            settings[$"Auth:Windows:{key}"] = value;
        }

        if (ldap)
        {
            settings["Auth:Ldap:Url"] = "ldaps://ldap.example.org";
            settings["Auth:Ldap:SearchBase"] = "dc=corp,dc=example,dc=com";
        }

        foreach (var (key, value) in extra ?? [])
        {
            settings[key] = value;
        }

        return Track(TellTailFactory.With(settings, services =>
        {
            FakeNegotiateHandler.Use(services);
            services.AddSingleton<IWindowsGroupNames>(_groupNames);
            services.AddSingleton<ILdapDirectory>(_directory);
        }));
    }

    private TellTailFactory Track(TellTailFactory server)
    {
        _servers.Add(server);
        return server;
    }

    /// <summary>A browser: keeps cookies, doesn't follow redirects (so tests see where sign-in sends it).</summary>
    private static HttpClient Browser(TellTailFactory server) =>
        server.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    /// <summary>Goes to the login path as <paramref name="account"/>; returns the answer and the browser (signed in or not).</summary>
    private static async Task<(HttpResponseMessage Response, HttpClient Browser)> SignInAsync(
        TellTailFactory server, FakeWindowsAccount account, string? redirect = null)
    {
        var browser = Browser(server);
        using var request = new HttpRequestMessage(HttpMethod.Get, redirect is null ? LoginPath : $"{LoginPath}?redirect={Uri.EscapeDataString(redirect)}");
        request.Headers.Authorization = account.Header();
        var response = await browser.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return (response, browser);
    }

    private static async Task CreateUserAsync(HttpClient admin, string userName, string role) =>
        (await admin.PostAsJsonAsync("/api/users", new { userName, password = TellTailFactory.AdminPassword, role }, Ct)).EnsureSuccessStatusCode();

    private static async Task<HttpStatusCode> PasswordLoginAsync(TellTailFactory server, string userName)
    {
        var client = server.CreateClient();
        client.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
        return (await client.PostAsJsonAsync("/api/auth/login", new { userName, password = TellTailFactory.AdminPassword }, Ct)).StatusCode;
    }

    private static async Task<List<(string, string, string?, string?)>> Audit(HttpClient admin, string query) =>
        [.. (await admin.GetFromJsonAsync<AuditEndpoints.AuditPage>($"/api/audit?{query}", Ct))!.Entries
            .Select(e => (e.Action, e.Actor.Type, e.Actor.Name, e.Details))];

    private static async Task<List<UserEndpoints.UserSummary>> Users(HttpClient admin) =>
        (await admin.GetFromJsonAsync<List<UserEndpoints.UserSummary>>("/api/users", Ct))!;

    private sealed record AuthStateDto(bool Enabled, bool SetupRequired, UserDto? User, WindowsDto? Windows);

    private sealed record WindowsDto(string DisplayName, bool AutoSignIn);

    private sealed record UserDto(string UserName, string? Role);
}

internal static class IdentityResultAssertions
{
    public static void AssertSucceeded(this IdentityResult result) =>
        Assert.True(result.Succeeded, string.Join("; ", result.Errors.Select(e => e.Description)));
}
