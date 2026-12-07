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
    private const string AliceDn = "CN=alice,OU=Staff,DC=corp,DC=example,DC=com";
    private const string BobDn = "CN=bob,OU=Staff,DC=corp,DC=example,DC=com";
    private const string DirectoryAdmins = "CN=TellTail Admins,OU=Groups,DC=corp,DC=example,DC=com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeWindowsGroupLookup _groupLookup = new();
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
    [InlineData(@"CORP\visitor", $"{Domain}-1120", "a guest account", "S-1-5-32-546")]
    [InlineData("HTTP/web.corp.example.com@CORP.EXAMPLE.COM", null, "a service principal")]
    public async Task Anonymous_guest_computer_and_service_accounts_never_sign_in(string name, string? sid, string reason, string? group = null)
    {
        var server = Server(("AutoProvision", "true"), ("AllowNtlm", "true"));
        var admin = server.CreateAuthenticatedClient();

        var (response, _) = await SignInAsync(server, new FakeWindowsAccount(name, sid, group is null ? null : [group], Protocol: "NTLM"));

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
        _groupLookup.Sids[@"CORP\TellTail Editors"] = EditorsGroup;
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
        Assert.Equal(0, _groupLookup.Calls);

        var byName = Server(("AutoProvision", "true"), ("Roles:Admin:0", @"CORP\TellTail Admins"), ("Roles:Editor:0", AdminsGroup));
        var admin = byName.CreateAuthenticatedClient();

        // A name nothing has (a typo, a deleted group, a domain controller that can't be asked): refused, not demoted.
        var (response, _) = await SignInAsync(byName, new FakeWindowsAccount(@"CORP\alice", AliceSid, [AdminsGroup]));
        Assert.Equal("/login?error=failed", response.Headers.Location?.OriginalString);

        // The lookup itself failing: the same.
        _groupLookup.Fail = true;
        (response, _) = await SignInAsync(byName, new FakeWindowsAccount(@"CORP\alice", AliceSid, [AdminsGroup]));
        Assert.Equal("/login?error=failed", response.Headers.Location?.OriginalString);

        Assert.Single(await Users(admin));
        Assert.Equal(
            [
                ("auth.login", "anonymous", @"CORP\alice", @"Windows: couldn't look up group CORP\TellTail Admins"),
                ("auth.login", "anonymous", @"CORP\alice", @"Windows: couldn't look up group CORP\TellTail Admins"),
            ],
            await Audit(admin, "outcome=failure"));

        // Found: matched by SID against the token, and kept for later sign-ins (the lookup may ask a domain controller).
        _groupLookup.Fail = false;
        _groupLookup.Sids[@"corp\telltail admins"] = AdminsGroup;
        var calls = _groupLookup.Calls;
        var (_, browser) = await SignInAsync(byName, new FakeWindowsAccount(@"CORP\alice", AliceSid, [AdminsGroup]));
        Assert.Equal("Admin", (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User!.Role);
        _groupLookup.Fail = true;
        (_, browser) = await SignInAsync(byName, new FakeWindowsAccount(@"CORP\alice", AliceSid, [AdminsGroup]));
        Assert.Equal("Admin", (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User!.Role);
        Assert.Equal(calls + 1, _groupLookup.Calls);

        // A Kerberos principal (a server off Windows) has no token to match names against: nothing is looked up.
        await SignInAsync(byName, new FakeWindowsAccount("bob@CORP.EXAMPLE.COM"));
        Assert.Equal(calls + 1, _groupLookup.Calls);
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
        _directory.Add("alice", "unused", groups: [DirectoryAdmins], dn: AliceDn);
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
    public async Task Only_accounts_of_the_accepted_realms_sign_in()
    {
        // Realms: CORP and CORP.EXAMPLE.COM.
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();

        foreach (var (name, rid) in new[] { (@"PARTNER\alice", 1201), ("alice@PARTNER.EXAMPLE.NET", 1202), ("alice", 1203) })
        {
            var (response, _) = await SignInAsync(server, new FakeWindowsAccount(name, $"{Domain}-{rid}"));
            Assert.Equal("/login?error=denied", response.Headers.Location?.OriginalString);
        }

        Assert.Equal(
            [
                ("auth.login", "anonymous", "alice", "Windows: the account has no realm"),
                ("auth.login", "anonymous", "alice@PARTNER.EXAMPLE.NET", "Windows: realm PARTNER.EXAMPLE.NET isn't accepted"),
                ("auth.login", "anonymous", @"PARTNER\alice", "Windows: realm PARTNER isn't accepted"),
            ],
            await Audit(admin, "outcome=failure"));

        // Ignoring case.
        var (_, browser) = await SignInAsync(server, new FakeWindowsAccount(@"corp\alice", AliceSid));
        Assert.Equal("alice", (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User!.UserName);
    }

    [Fact]
    public async Task With_a_directory_another_realms_namesake_never_gets_the_directory_users_groups()
    {
        // The default with LdapGroups: the realm of Auth:Ldap:SearchBase (DC=corp,DC=example,DC=com).
        _directory.Add("alice", "unused", groups: [DirectoryAdmins], dn: AliceDn);
        var server = Server(
            [("AutoProvision", "true"), ("LdapGroups", "true"), ("UserNameFormat", "Qualified"), ("Roles:Admin:0", DirectoryAdmins)],
            ldap: true,
            defaultRealms: false);
        var admin = server.CreateAuthenticatedClient();

        var (response, _) = await SignInAsync(server, new FakeWindowsAccount("alice@PARTNER.EXAMPLE.NET"));

        Assert.Equal("/login?error=denied", response.Headers.Location?.OriginalString);
        Assert.Empty(_directory.Lookups);
        Assert.Equal(
            ("auth.login", "anonymous", "alice@PARTNER.EXAMPLE.NET", "Windows: realm PARTNER.EXAMPLE.NET isn't accepted"),
            (await Audit(admin, "outcome=failure"))[0]);

        // The directory's own realm (any case) signs in.
        (response, var browser) = await SignInAsync(server, new FakeWindowsAccount("alice@corp.example.com"));
        Assert.Equal("/events", response.Headers.Location?.OriginalString);
        Assert.Equal(new UserDto("alice@corp.example.com", "Admin"), (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User);

        // A realm accepted too, but the entry the name finds is in the other domain: refused.
        var trusting = Server(
            [("AutoProvision", "true"), ("LdapGroups", "true"), ("Realms:0", "CORP.EXAMPLE.COM"), ("Realms:1", "PARTNER.EXAMPLE.NET")],
            ldap: true,
            defaultRealms: false);
        admin = trusting.CreateAuthenticatedClient();
        (response, _) = await SignInAsync(trusting, new FakeWindowsAccount("alice@PARTNER.EXAMPLE.NET"));
        Assert.Equal("/login?error=denied", response.Headers.Location?.OriginalString);
        Assert.Equal(
            ("auth.login", "anonymous", "alice@PARTNER.EXAMPLE.NET", "Windows: the directory entry found is in another domain"),
            (await Audit(admin, "outcome=failure"))[0]);
    }

    [Fact]
    public async Task With_a_directory_windows_and_ldap_sign_in_share_the_entrys_user()
    {
        _directory.Add("alice", "alice-secret", dn: AliceDn);
        _directory.Add("bob", "bob-secret", dn: BobDn);
        var server = Server([("AutoProvision", "true"), ("LdapGroups", "true")], ldap: true, extra: [("Auth:Ldap:AutoProvision", "true")]);
        var admin = server.CreateAuthenticatedClient();

        // Alice signs in with her directory password first, then with Windows: one user.
        Assert.Equal(HttpStatusCode.OK, await PasswordLoginAsync(server, "alice", "alice-secret"));
        var (response, browser) = await SignInAsync(server, new FakeWindowsAccount("alice@CORP.EXAMPLE.COM"));
        Assert.Equal("/events", response.Headers.Location?.OriginalString);
        Assert.Equal("alice", (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User!.UserName);

        // Bob the other way round.
        (response, _) = await SignInAsync(server, new FakeWindowsAccount("bob@CORP.EXAMPLE.COM"));
        Assert.Equal("/events", response.Headers.Location?.OriginalString);
        Assert.Equal(HttpStatusCode.OK, await PasswordLoginAsync(server, "bob", "bob-secret"));

        var users = await Users(admin);
        Assert.Equal(["admin", "alice", "bob"], users.Select(u => u.UserName));
        Assert.All(users.Skip(1), u => Assert.True(u.Ldap));
    }

    [Fact]
    public async Task Turning_on_directory_groups_keeps_the_users_who_signed_in_before()
    {
        _directory.Add("alice", "unused", dn: AliceDn);
        var server = Server([("LdapGroups", "true")], ldap: true);
        var admin = server.CreateAuthenticatedClient();
        await using (var scope = server.Services.CreateAsyncScope())
        {
            // Signed in with Windows before LdapGroups: linked by principal name.
            var users = scope.ServiceProvider.GetRequiredService<UserManager<TellTailUser>>();
            var alice = new TellTailUser("alice");
            (await users.CreateAsync(alice)).AssertSucceeded();
            (await users.AddToRoleAsync(alice, "Viewer")).AssertSucceeded();
            (await users.AddLoginAsync(alice, new UserLoginInfo("windows", "name:alice@corp.example.com", "Windows"))).AssertSucceeded();
        }

        var (response, browser) = await SignInAsync(server, new FakeWindowsAccount("alice@CORP.EXAMPLE.COM"));

        Assert.Equal("/events", response.Headers.Location?.OriginalString);
        Assert.Equal("alice", (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User!.UserName);
        var summary = Assert.Single(await Users(admin), u => u.UserName == "alice");
        Assert.True(summary.Ldap);
        Assert.True(summary.Windows);
        Assert.Contains(
            ("user.link", "system", "Windows sign-in", $"Linked to directory account {AliceDn}, found for their Windows account"),
            await Audit(admin, ""));
    }

    [Fact]
    public async Task With_a_directory_a_recreated_account_of_the_same_name_isnt_the_old_ones_user()
    {
        _directory.Add("alice", "unused", id: "objectGUID:old", dn: AliceDn);
        var server = Server([("AutoProvision", "true"), ("LdapGroups", "true")], ldap: true);
        var admin = server.CreateAuthenticatedClient();
        await SignInAsync(server, new FakeWindowsAccount("alice@CORP.EXAMPLE.COM"));

        // Deleted and created again in the domain: a new entry (a new objectGUID) with the old name.
        _directory.Add("alice", "unused", id: "objectGUID:new", dn: AliceDn);
        var (response, browser) = await SignInAsync(server, new FakeWindowsAccount("alice@CORP.EXAMPLE.COM"));

        Assert.Equal("/login?error=denied", response.Headers.Location?.OriginalString);
        Assert.Null((await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User);
        Assert.Equal(
            ("auth.login", "user", "alice", "Windows: a user with that name exists and isn't linked to this Windows account"),
            (await Audit(admin, "outcome=failure"))[0]);
    }

    [Fact]
    public async Task The_directory_can_serve_windows_sign_in_without_password_sign_in()
    {
        _directory.Add("alice", "alice-secret", dn: AliceDn);
        var server = Server(
            [("AutoProvision", "true"), ("LdapGroups", "true")],
            ldap: true,
            extra: [("Auth:Ldap:PasswordSignIn", "false"), ("Auth:Ldap:AutoProvision", "true")]);
        server.CreateAuthenticatedClient();

        Assert.Null((await server.CreateClient().GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.Ldap);
        Assert.Equal(HttpStatusCode.Unauthorized, await PasswordLoginAsync(server, "alice", "alice-secret"));
        Assert.Equal(0, _directory.Calls);

        var (response, _) = await SignInAsync(server, new FakeWindowsAccount("alice@CORP.EXAMPLE.COM"));
        Assert.Equal("/events", response.Headers.Location?.OriginalString);
        Assert.Equal(1, _directory.Calls);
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
        // No fake: the Negotiate handler itself. On the login path a token that isn't one fails, and goes back to the login
        // page; elsewhere it isn't even read.
        var server = RealHandlerServer();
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

    [Fact]
    public async Task Every_step_of_the_real_handlers_handshake_counts_against_the_rate_limit()
    {
        var server = RealHandlerServer(("Auth:LoginAttemptsPerMinute", "1"));
        var admin = server.CreateAuthenticatedClient();
        var browser = Browser(server);
        browser.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Negotiate YWJj");

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal("/login?error=failed", (await browser.GetAsync(LoginPath, Ct)).Headers.Location?.OriginalString);
        }

        for (var i = 0; i < 5; i++)
        {
            var response = await browser.GetAsync(LoginPath, Ct);
            Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
            Assert.Equal("/login?error=busy", response.Headers.Location?.OriginalString);
        }

        // One audit entry (and log line) per allowed attempt, no more.
        Assert.Equal(3, (await Audit(admin, "outcome=failure")).Count(e => e.Item4?.StartsWith("Windows: the handshake failed", StringComparison.Ordinal) == true));
    }

    [Fact]
    public async Task Bare_ntlm_is_refused_before_the_real_handler_answers_it()
    {
        var server = RealHandlerServer();
        var admin = server.CreateAuthenticatedClient();
        var browser = Browser(server);
        byte[] negotiateMessage = [.. "NTLMSSP\0"u8, 1, 0, 0, 0, 0x07, 0x82, 0x08, 0xa2, .. new byte[16]];
        browser.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", $"Negotiate {Convert.ToBase64String(negotiateMessage)}");

        var response = await browser.GetAsync(LoginPath, Ct);

        // No challenge, which would name the server's host, domains and OS to anyone who asks.
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/login?error=ntlm", response.Headers.Location?.OriginalString);
        Assert.Empty(response.Headers.WwwAuthenticate);
        Assert.Equal(("auth.login", "anonymous", null, "Windows: NTLM isn't allowed (Auth:Windows:AllowNtlm)"), (await Audit(admin, "outcome=failure"))[0]);
    }

    [Theory]
    [InlineData("Negotiate TlRMTVNTUAABAAAAB4IIog==", true)]
    [InlineData("NTLM TlRMTVNTUAABAAAAB4IIog==", true)]
    [InlineData("negotiate  TlRMTVNTUAADAAAA", true)]
    [InlineData("Negotiate YIIBhwYGKwYBBQUCoIIBezCCAXegDTALBgkqhkiG9xIBAgI=", false)]
    [InlineData("Negotiate TlRMTVNT", false)]
    [InlineData("Negotiate YWJj", false)]
    [InlineData("Basic TlRMTVNTUAABAAAAB4IIog==", false)]
    [InlineData("", false)]
    public void Recognizes_bare_ntlm_messages(string header, bool ntlm)
    {
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        http.Request.Headers.Authorization = header;

        Assert.Equal(ntlm, WindowsAuthentication.IsRawNtlm(http.Request));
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
    [InlineData("Realms:0", @"CORP\x", "is neither a Kerberos realm")]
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

    [Fact]
    public void Realms_default_to_the_directorys_and_the_servers_domain()
    {
        var off = new MachineIdentity(null, null);
        var joined = new MachineIdentity("CORP", "SRV01");

        // With a directory: its realm (from Auth:Ldap:SearchBase) and the server's domain, never its local accounts.
        Assert.Equal(["CORP.EXAMPLE.COM"], ValidateOn(off, ldapEnabled: true, ("LdapGroups", "true")).AcceptedRealms);
        Assert.Equal(["CORP.EXAMPLE.COM", "CORP"], ValidateOn(joined, ldapEnabled: true, ("LdapGroups", "true")).AcceptedRealms);

        // Without: a server on Windows accepts its domain's accounts and its own.
        Assert.Equal(["CORP", "SRV01"], ValidateOn(joined, ldapEnabled: false).AcceptedRealms);
        Assert.Equal(["SRV01"], ValidateOn(new MachineIdentity(null, "SRV01"), ldapEnabled: false).AcceptedRealms);

        // Set: only those.
        Assert.Equal(["EU.CORP.EXAMPLE.COM"], ValidateOn(joined, ldapEnabled: true, ("LdapGroups", "true"), ("Realms:0", " EU.CORP.EXAMPLE.COM ")).AcceptedRealms);

        // Nothing to go by (Linux without a directory): startup asks for them.
        var error = Assert.Throws<InvalidOperationException>(() => ValidateOn(off, ldapEnabled: false));
        Assert.Contains("Auth:Windows:Realms must be set", error.Message, StringComparison.Ordinal);
        // Nor does a search base without DC= parts.
        Assert.Contains("Auth:Windows:Realms must be set", ValidateFails(off, searchBase: "o=example"), StringComparison.Ordinal);
    }

    private static WindowsSignInOptions Validate(bool ldapEnabled, params (string Key, string Value)[] settings) =>
        ValidateOn(new MachineIdentity(null, "SRV01"), ldapEnabled, settings);

    private static WindowsSignInOptions ValidateOn(
        MachineIdentity machine, bool ldapEnabled, params (string Key, string Value)[] settings) =>
        ValidateOn(machine, ldapEnabled ? "DC=corp,DC=example,DC=com" : null, settings);

    private static WindowsSignInOptions ValidateOn(MachineIdentity machine, string? searchBase, params (string Key, string Value)[] settings)
    {
        var options = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => KeyValuePair.Create(s.Key, (string?)s.Value)))
            .Build()
            .Get<WindowsSignInOptions>() ?? new WindowsSignInOptions();
        var ldap = searchBase is null ? new LdapOptions() : new LdapOptions { Url = "ldaps://ldap.example.org", SearchBase = searchBase };
        WindowsAuthentication.Validate(options, ldap, machine);
        return options;
    }

    private static string ValidateFails(MachineIdentity machine, string searchBase) =>
        Assert.Throws<InvalidOperationException>(() => ValidateOn(machine, searchBase, ("LdapGroups", "true"))).Message;

    /// <summary>The real Negotiate handler (no fake), accepting the CORP realm.</summary>
    private TellTailFactory RealHandlerServer(params (string Key, string Value)[] extra)
    {
        var settings = new Dictionary<string, string> { ["Auth:Windows:Enabled"] = "true", ["Auth:Windows:Realms:0"] = "CORP" };
        foreach (var (key, value) in extra)
        {
            settings[key] = value;
        }

        return Track(TellTailFactory.With(settings));
    }

    private TellTailFactory Server(params (string Key, string Value)[] windows) => Server(windows, ldap: false);

    /// <summary>
    /// Windows sign-in with the fake handshake. Realms CORP and CORP.EXAMPLE.COM, unless <paramref name="defaultRealms"/>
    /// is false (the default from the settings then), or the test sets them; with <paramref name="ldap"/>, a directory
    /// whose search base is DC=corp,DC=example,DC=com.
    /// </summary>
    private TellTailFactory Server(
        (string Key, string Value)[] windows, bool ldap = false, (string Key, string Value)[]? extra = null, bool defaultRealms = true)
    {
        var settings = new Dictionary<string, string> { ["Auth:Windows:Enabled"] = "true" };
        if (defaultRealms && !windows.Any(s => s.Key.StartsWith("Realms", StringComparison.Ordinal)))
        {
            settings["Auth:Windows:Realms:0"] = "CORP";
            settings["Auth:Windows:Realms:1"] = "CORP.EXAMPLE.COM";
        }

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
            services.AddSingleton<IWindowsGroupLookup>(_groupLookup);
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

    private static async Task<HttpStatusCode> PasswordLoginAsync(TellTailFactory server, string userName, string password = TellTailFactory.AdminPassword)
    {
        var client = server.CreateClient();
        client.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
        return (await client.PostAsJsonAsync("/api/auth/login", new { userName, password }, Ct)).StatusCode;
    }

    private static async Task<List<(string, string, string?, string?)>> Audit(HttpClient admin, string query) =>
        [.. (await admin.GetFromJsonAsync<AuditEndpoints.AuditPage>($"/api/audit?{query}", Ct))!.Entries
            .Select(e => (e.Action, e.Actor.Type, e.Actor.Name, e.Details))];

    private static async Task<List<UserEndpoints.UserSummary>> Users(HttpClient admin) =>
        (await admin.GetFromJsonAsync<List<UserEndpoints.UserSummary>>("/api/users", Ct))!;

    private sealed record AuthStateDto(bool Enabled, bool SetupRequired, UserDto? User, LdapDto? Ldap, WindowsDto? Windows);

    private sealed record LdapDto(string DisplayName);

    private sealed record WindowsDto(string DisplayName, bool AutoSignIn);

    private sealed record UserDto(string UserName, string? Role);
}

internal static class IdentityResultAssertions
{
    public static void AssertSucceeded(this IdentityResult result) =>
        Assert.True(result.Succeeded, string.Join("; ", result.Errors.Select(e => e.Description)));
}
