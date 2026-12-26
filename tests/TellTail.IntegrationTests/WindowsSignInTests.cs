using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TellTail.Data;
using TellTail.Data.Access;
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
    private readonly ShiftedTime _clock = new();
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

        // A Kerberos principal (a server off Windows) is matched ignoring the name's case (its realm is exact).
        var (_, browser) = await SignInAsync(server, new FakeWindowsAccount("Carol@CORP.EXAMPLE.COM"));
        Assert.Equal("carol@CORP.EXAMPLE.COM", (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User!.UserName);

        Assert.Equal(["admin", "bob@CORP", "carol@CORP.EXAMPLE.COM"], (await Users(admin)).Select(u => u.UserName));
    }

    [Theory]
    [InlineData(@"CORP.EXAMPLE.COM\\alice@EVIL.EXAMPLE.ORG")]
    [InlineData(@"alice\@CORP.EXAMPLE.COM@EVIL.EXAMPLE.ORG")]
    [InlineData(@"alice@CORP.EXAMPLE.COM@EVIL.EXAMPLE.ORG")]
    [InlineData(@"CORP\alice")]
    [InlineData(@"alice@CORP.EXAMPLE.COM\@EVIL")]
    public async Task A_kerberos_principal_naming_a_realm_inside_its_name_is_refused(string principal)
    {
        var server = Server(("AutoProvision", "true"), ("UserNameFormat", "Qualified"));
        var admin = server.CreateAuthenticatedClient();

        var (response, _) = await SignInAsync(server, new FakeWindowsAccount(principal));

        Assert.Equal("/login?error=denied", response.Headers.Location?.OriginalString);
        Assert.Single(await Users(admin));
        Assert.Equal(
            ("auth.login", "anonymous", principal, "Windows: the principal name holds an escaped character or '@'"),
            (await Audit(admin, "outcome=failure"))[0]);
    }

    [Fact]
    public async Task Kerberos_realms_are_compared_exactly_and_netbios_domains_ignoring_case()
    {
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();

        var (response, _) = await SignInAsync(server, new FakeWindowsAccount("alice@corp.example.com"));
        Assert.Equal("/login?error=denied", response.Headers.Location?.OriginalString);
        Assert.Equal("Windows: realm corp.example.com isn't accepted", (await Audit(admin, "outcome=failure"))[0].Item4);

        (response, _) = await SignInAsync(server, new FakeWindowsAccount("alice@CORP.EXAMPLE.COM"));
        Assert.Equal("/events", response.Headers.Location?.OriginalString);
        (response, _) = await SignInAsync(server, new FakeWindowsAccount(@"corp\bob", $"{Domain}-1105"));
        Assert.Equal("/events", response.Headers.Location?.OriginalString);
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
    [InlineData(@"CORP\contractor", $"{Domain}-1121", "a guest account", $"{Domain}-514")]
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
    public async Task Stores_the_tokens_sids_as_groups_and_with_a_directory_its_group_dns_too()
    {
        // No role mapping: groups are recorded for access policies all the same.
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();

        await SignInAsync(server, new FakeWindowsAccount(
            @"CORP\jill", $"{Domain}-1111", [EditorsGroup, "S-1-5-64-10", "S-1-18-1", "S-1-5-2", "S-1-16-8192", "S-1-5-21-0-0-0-497", $"{Domain}-513", "S-1-5-11"]));
        var jill = (await Users(admin)).Single(u => u.UserName == "jill");

        // Not those that say how they logged on (NTLM, asserted identity, network, integrity): who they are only.
        Assert.Equal([EditorsGroup, $"{Domain}-513", "S-1-5-11"], jill.Groups);
        Assert.Equal("Windows", jill.GroupsProvider);

        _directory.Add("alice", "unused", groups: [DirectoryAdmins], dn: AliceDn);
        var directory = Server([("AutoProvision", "true"), ("LdapGroups", "true")], ldap: true);
        var directoryAdmin = directory.CreateAuthenticatedClient();
        await SignInAsync(directory, new FakeWindowsAccount("alice@CORP.EXAMPLE.COM"));
        Assert.Equal([DirectoryAdmins], (await Users(directoryAdmin)).Single(u => u.UserName == "alice").Groups);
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
        Assert.Equal(1, _groupLookup.Calls);

        // For 30 seconds, sign-ins are refused without asking again.
        _groupLookup.Sids[@"corp\telltail admins"] = AdminsGroup;
        (response, _) = await SignInAsync(byName, new FakeWindowsAccount(@"CORP\alice", AliceSid, [AdminsGroup]));
        Assert.Equal("/login?error=failed", response.Headers.Location?.OriginalString);
        Assert.Equal(1, _groupLookup.Calls);

        // The lookup itself failing: the same.
        _clock.Advance(WindowsGroupSids.FailureBackoff);
        _groupLookup.Fail = true;
        (response, _) = await SignInAsync(byName, new FakeWindowsAccount(@"CORP\alice", AliceSid, [AdminsGroup]));
        Assert.Equal("/login?error=failed", response.Headers.Location?.OriginalString);
        Assert.Equal(2, _groupLookup.Calls);

        Assert.Single(await Users(admin));
        Assert.Equal(
            [
                ("auth.login", "anonymous", @"CORP\alice", @"Windows: couldn't look up group CORP\TellTail Admins"),
                ("auth.login", "anonymous", @"CORP\alice", @"Windows: couldn't look up group CORP\TellTail Admins"),
                ("auth.login", "anonymous", @"CORP\alice", @"Windows: couldn't look up group CORP\TellTail Admins"),
            ],
            await Audit(admin, "outcome=failure"));

        // Found: matched by SID against the token, and kept for later sign-ins (the lookup may ask a domain controller).
        _clock.Advance(WindowsGroupSids.FailureBackoff);
        _groupLookup.Fail = false;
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
    public async Task A_slow_group_lookup_runs_once_for_every_sign_in_waiting_and_is_given_up_after_its_timeout()
    {
        _groupLookup.Sids[@"CORP\TellTail Admins"] = AdminsGroup;
        using var gate = new ManualResetEventSlim();
        _groupLookup.Gate = gate;
        var server = Server(("AutoProvision", "true"), ("Roles:Admin:0", @"CORP\TellTail Admins"), ("GroupLookupTimeout", "00:00:05"));
        server.CreateAuthenticatedClient();

        // Two sign-ins at once share one lookup, off the request threads.
        var first = SignInAsync(server, new FakeWindowsAccount(@"CORP\alice", AliceSid, [AdminsGroup]));
        var second = SignInAsync(server, new FakeWindowsAccount(@"CORP\bob", $"{Domain}-1105", [AdminsGroup]));
        while (_groupLookup.Calls == 0)
        {
            await Task.Delay(10, Ct);
        }

        await Task.Delay(200, Ct);
        Assert.False(first.IsCompleted || second.IsCompleted);
        gate.Set();
        foreach (var signIn in new[] { first, second })
        {
            var (_, browser) = await signIn;
            Assert.Equal("Admin", (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User!.Role);
        }

        Assert.Equal(1, _groupLookup.Calls);

        // A domain controller that doesn't answer: given up after GroupLookupTimeout, refused (not demoted), then not
        // asked again for 30 seconds.
        _groupLookup.Calls = 0;
        _clock.Advance(WindowsGroupSids.Lifetime);
        gate.Reset();
        var slow = Server(("AutoProvision", "true"), ("Roles:Admin:0", @"CORP\TellTail Admins"), ("GroupLookupTimeout", "00:00:00.3"));
        var admin = slow.CreateAuthenticatedClient();
        var started = System.Diagnostics.Stopwatch.StartNew();
        var (response, _) = await SignInAsync(slow, new FakeWindowsAccount(@"CORP\alice", AliceSid, [AdminsGroup]));
        Assert.Equal("/login?error=failed", response.Headers.Location?.OriginalString);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(10), started.Elapsed.ToString());
        (response, _) = await SignInAsync(slow, new FakeWindowsAccount(@"CORP\alice", AliceSid, [AdminsGroup]));
        Assert.Equal("/login?error=failed", response.Headers.Location?.OriginalString);
        Assert.Equal(1, _groupLookup.Calls);
        Assert.All(await Audit(admin, "outcome=failure"), e => Assert.Equal(@"Windows: couldn't look up group CORP\TellTail Admins", e.Item4));

        // Answering again: asked once the 30 seconds are up.
        gate.Set();
        _clock.Advance(WindowsGroupSids.FailureBackoff);
        var (_, signedIn) = await SignInAsync(slow, new FakeWindowsAccount(@"CORP\alice", AliceSid, [AdminsGroup]));
        Assert.Equal("Admin", (await signedIn.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User!.Role);
        Assert.Equal(2, _groupLookup.Calls);
    }

    [Fact]
    public async Task A_policy_lists_a_windows_group_by_name_holding_the_sid_looked_up_when_saved()
    {
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();
        _groupLookup.Sids[@"CORP\Contractors"] = EditorsGroup;

        // Listed by name, by its SID again and by the same name in other case: held once, as the SID, shown as the name.
        var created = await admin.PostAsJsonAsync(
            "/api/access-policies",
            new { name = "Contractors", filter = "Tenant = 'a'", groups = new[] { @"corp\contractors", EditorsGroup, "S-1-5-11", @"CORP\Contractors" } },
            Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var policy = (await created.Content.ReadFromJsonAsync<AccessPolicyEndpoints.AccessPolicyDto>(Ct))!;
        Assert.Equal([@"corp\contractors", "S-1-5-11"], policy.Groups);
        Assert.Equal(new Dictionary<string, string> { [@"corp\contractors"] = EditorsGroup }, policy.GroupSids);
        Assert.Equal(1, _groupLookup.Calls);
        await using (var scope = server.Services.CreateAsyncScope())
        {
            var stored = await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().AccessPolicies.SingleAsync(Ct);
            Assert.Equal([EditorsGroup, "S-1-5-11"], stored.Groups);
        }

        // A sign-in matches the SID and looks nothing up: a domain controller that is down changes nothing.
        _groupLookup.Fail = true;
        var (_, jill) = await SignInAsync(server, new FakeWindowsAccount(@"CORP\jill", $"{Domain}-1111", [EditorsGroup]));
        var (_, bob) = await SignInAsync(server, new FakeWindowsAccount(@"CORP\bob", $"{Domain}-1112", [AdminsGroup]));
        Assert.Equal(["Contractors"], await PoliciesOfAsync(jill));
        Assert.Empty(await PoliciesOfAsync(bob));
        Assert.Equal(1, _groupLookup.Calls);

        // Saved again, the name is kept as it was looked up, without asking.
        var put = await admin.PutAsJsonAsync($"/api/access-policies/{policy.Id}", new { name = "Contractors", filter = "Tenant = 'a'", groups = new[] { @"CORP\CONTRACTORS", "S-1-5-11" } }, Ct);
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.Equal(new Dictionary<string, string> { [@"CORP\CONTRACTORS"] = EditorsGroup }, (await put.Content.ReadFromJsonAsync<AccessPolicyEndpoints.AccessPolicyDto>(Ct))!.GroupSids);
        Assert.Equal(1, _groupLookup.Calls);
        // Only the name's case changed: no change of groups.
        Assert.Equal("No change", (await Audit(admin, "action=access_policy.update"))[0].Item4);

        // The group renamed: its new name is looked up as the same SID, and the audit log says it was renamed.
        _groupLookup.Fail = false;
        _groupLookup.Sids[@"CORP\Temps"] = EditorsGroup;
        (await admin.PutAsJsonAsync($"/api/access-policies/{policy.Id}", new { name = "Contractors", filter = "Tenant = 'a'", groups = new[] { @"CORP\Temps", "S-1-5-11" } }, Ct)).EnsureSuccessStatusCode();
        Assert.Equal(2, _groupLookup.Calls);
        Assert.Equal($@"Renamed groups: CORP\CONTRACTORS to CORP\Temps ({EditorsGroup})", (await Audit(admin, "action=access_policy.update"))[0].Item4);
        Assert.Equal(["Contractors"], await PoliciesOfAsync(jill));

        // A save that fails anyway looks nothing up: a policy that doesn't exist, or one changed since it was read.
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PutAsJsonAsync("/api/access-policies/999", new { name = "x", groups = new[] { @"CORP\Ops" } }, Ct)).StatusCode);
        Assert.Equal(
            HttpStatusCode.Conflict,
            (await admin.PutAsJsonAsync($"/api/access-policies/{policy.Id}", new { name = "Contractors", groups = new[] { @"CORP\Ops" }, version = 1 }, Ct)).StatusCode);
        Assert.Equal(2, _groupLookup.Calls);

        // Asked to look it up again, while it can't be: refused, and the policy is as it was.
        _groupLookup.Fail = true;
        object lookUpAgain = new { name = "Contractors", filter = "Tenant = 'a'", groups = new[] { @"CORP\Contractors" }, lookUpGroupsAgain = true };
        var failed = await admin.PutAsJsonAsync($"/api/access-policies/{policy.Id}", lookUpAgain, Ct);
        Assert.Contains(@"CORP\Contractors: couldn't look up its SID (The trust relationship", await GroupErrorsAsync(failed), StringComparison.Ordinal);
        Assert.Equal(["Contractors"], await PoliciesOfAsync(jill));

        // The group deleted and created again (a new SID): looked up again, the policy follows it, as the audit log says.
        _groupLookup.Fail = false;
        _groupLookup.Sids[@"CORP\Contractors"] = AdminsGroup;
        var again = await admin.PutAsJsonAsync($"/api/access-policies/{policy.Id}", lookUpAgain, Ct);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(new Dictionary<string, string> { [@"CORP\Contractors"] = AdminsGroup }, (await again.Content.ReadFromJsonAsync<AccessPolicyEndpoints.AccessPolicyDto>(Ct))!.GroupSids);
        Assert.Empty(await PoliciesOfAsync(jill));
        Assert.Equal(["Contractors"], await PoliciesOfAsync(bob));
        Assert.Contains(
            (await Audit(admin, "action=access_policy.update")).Select(e => e.Item4),
            d => d == $@"Added groups: CORP\Contractors ({AdminsGroup}); Removed groups: CORP\Temps ({EditorsGroup}), S-1-5-11");
    }

    [Fact]
    public async Task A_policy_save_never_replaces_the_sids_sign_in_keeps_nor_makes_sign_ins_wait_for_or_fail_on_a_lookup()
    {
        var server = Server(("AutoProvision", "true"), ("Roles:Admin:0", @"CORP\TellTail Admins"));
        var admin = server.CreateAuthenticatedClient();
        _groupLookup.Sids[@"CORP\TellTail Admins"] = AdminsGroup;
        await SignInAsync(server, new FakeWindowsAccount(@"CORP\alice", AliceSid, [AdminsGroup]));
        Assert.Equal(1, _groupLookup.Calls);

        // The domain controller fails: a policy listing the role mapping's name is refused, and asked afresh to find out.
        _groupLookup.Fail = true;
        Assert.Contains(
            @"CORP\TellTail Admins: couldn't look up its SID",
            await InvalidGroupsAsync(admin, new { name = "Admins", groups = new[] { @"CORP\TellTail Admins" } }),
            StringComparison.Ordinal);
        Assert.Equal(2, _groupLookup.Calls);

        // Sign-ins go on with the SID they kept: no lookup, no refusal.
        var (response, _) = await SignInAsync(server, new FakeWindowsAccount(@"CORP\alice", AliceSid, [AdminsGroup]));
        Assert.Equal("/events", response.Headers.Location?.OriginalString);
        Assert.Equal(2, _groupLookup.Calls);
        Assert.Equal("Admin", (await Users(admin)).Single(u => u.UserName == "alice").Role);
    }

    [Fact]
    public async Task Policy_lookups_run_four_at_a_time_join_one_running_for_the_same_name_and_give_up_after_the_timeout()
    {
        var server = Server(("AutoProvision", "true"), ("GroupLookupTimeout", "00:00:10"));
        var admin = server.CreateAuthenticatedClient();
        var names = Enumerable.Range(1, 5).Select(i => $@"CORP\Team {i}").ToArray();
        for (var i = 0; i < names.Length; i++)
        {
            _groupLookup.Sids[names[i]] = $"{Domain}-{3001 + i}";
        }

        using var gate = new ManualResetEventSlim(false);
        _groupLookup.Gate = gate;
        var teams = admin.PostAsJsonAsync("/api/access-policies", new { name = "Teams", groups = names }, Ct);
        while (_groupLookup.Calls < 4)
        {
            await Task.Delay(20, Ct);
        }

        // The fifth waits for a slot (its timeout not running yet), and another save of a name being looked up waits for
        // that lookup rather than asking again.
        var first = admin.PostAsJsonAsync("/api/access-policies", new { name = "Team 1", groups = new[] { names[0] } }, Ct);
        await Task.Delay(300, Ct);
        Assert.Equal(4, _groupLookup.Calls);
        gate.Set();
        Assert.Equal(HttpStatusCode.Created, (await teams).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await first).StatusCode);
        Assert.Equal(5, _groupLookup.Calls);

        // A domain controller that doesn't answer in time: the save is refused, saying so.
        var slow = Server(("AutoProvision", "true"), ("GroupLookupTimeout", "00:00:00.3"));
        var slowAdmin = slow.CreateAuthenticatedClient();
        using var held = new ManualResetEventSlim(false);
        _groupLookup.Gate = held;
        Assert.Contains(
            @"CORP\Team 1: couldn't look up its SID (no answer within 0.3 s (Auth:Windows:GroupLookupTimeout))",
            await InvalidGroupsAsync(slowAdmin, new { name = "x", groups = new[] { names[0] } }),
            StringComparison.Ordinal);
        held.Set();
    }

    [Fact]
    public async Task A_policy_lookup_that_waited_for_a_slot_as_long_as_a_save_would_is_never_run()
    {
        // 0.01 s each, so a lookup waits at most 0.25 s for a slot (100 names, 4 at a time).
        var server = Server(("AutoProvision", "true"), ("GroupLookupTimeout", "00:00:00.01"));
        var admin = server.CreateAuthenticatedClient();
        var names = Enumerable.Range(1, 5).Select(i => $@"CORP\Crew {i}").ToArray();
        for (var i = 0; i < names.Length; i++)
        {
            _groupLookup.Sids[names[i]] = $"{Domain}-{3101 + i}";
        }

        // Four lookups a domain controller doesn't answer hold every slot after their saves gave up.
        using var gate = new ManualResetEventSlim(false);
        _groupLookup.Gate = gate;
        await InvalidGroupsAsync(admin, new { name = "Held", groups = names[..4] });
        while (_groupLookup.Calls < 4)
        {
            await Task.Delay(20, Ct);
        }

        Assert.Contains(
            @"CORP\Crew 5: couldn't look up its SID (no lookup could start within 0.25 s",
            await InvalidGroupsAsync(admin, new { name = "Fifth", groups = new[] { names[4] } }),
            StringComparison.Ordinal);

        // Once the slots are free, the fifth isn't asked for nobody; a new save asks it afresh.
        gate.Set();
        await Task.Delay(500, Ct);
        Assert.Equal(4, _groupLookup.Calls);
        var saved = await admin.PostAsJsonAsync("/api/access-policies", new { name = "Fifth", groups = new[] { names[4] } }, Ct);
        Assert.Equal(HttpStatusCode.Created, saved.StatusCode);
        Assert.Equal(5, _groupLookup.Calls);
    }

    [Fact]
    public async Task A_policy_lookup_whose_saves_were_all_cut_off_before_it_started_is_never_run()
    {
        // 10 s each, so only the save going away stops the fifth's wait for a slot (250 s) in time.
        var server = Server(("AutoProvision", "true"), ("GroupLookupTimeout", "00:00:10"));
        var admin = server.CreateAuthenticatedClient();
        var names = Enumerable.Range(1, 5).Select(i => $@"CORP\Shift {i}").ToArray();
        for (var i = 0; i < names.Length; i++)
        {
            _groupLookup.Sids[names[i]] = $"{Domain}-{3201 + i}";
        }

        using var gate = new ManualResetEventSlim(false);
        _groupLookup.Gate = gate;
        var held = admin.PostAsJsonAsync("/api/access-policies", new { name = "Held", groups = names[..4] }, Ct);
        while (_groupLookup.Calls < 4)
        {
            await Task.Delay(20, Ct);
        }

        // A save of a fifth name waits for a slot, and is cut off (a proxy's timeout, a closed tab).
        using (var cutOff = CancellationTokenSource.CreateLinkedTokenSource(Ct))
        {
            var fifth = admin.PostAsJsonAsync("/api/access-policies", new { name = "Fifth", groups = new[] { names[4] } }, cutOff.Token);
            await Task.Delay(300, Ct);
            await cutOff.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fifth);
        }

        // Saved again straight away: a lookup and a wait of its own, never the given-up one's timeout.
        var again = admin.PostAsJsonAsync("/api/access-policies", new { name = "Fifth", groups = new[] { names[4] } }, Ct);
        await Task.Delay(300, Ct);
        Assert.False(again.IsCompleted);
        gate.Set();
        Assert.Equal(HttpStatusCode.Created, (await held).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await again).StatusCode);

        // The cut-off save's lookup never ran: one call for the fifth name, the one saved again.
        await Task.Delay(500, Ct);
        Assert.Equal(5, _groupLookup.Calls);
    }

    [Fact]
    public async Task A_windows_name_a_sign_in_is_never_matched_by_is_refused_on_save()
    {
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();

        // A user's account: its SID is the user's own, never one of their token's groups.
        _groupLookup.Sids[@"CORP\alice"] = AliceSid;
        _groupLookup.NotGroups[@"CORP\alice"] = true;
        Assert.Contains(
            @"CORP\alice: a user's or computer's account, not a group",
            await InvalidGroupsAsync(admin, new { name = "x", groups = new[] { @"CORP\alice" } }),
            StringComparison.Ordinal);

        // A group that says how a user logged on: not recorded as a group.
        _groupLookup.Sids[@"NT AUTHORITY\NETWORK"] = "S-1-5-2";
        Assert.Contains(
            @"NT AUTHORITY\NETWORK: says how a user logged on",
            await InvalidGroupsAsync(admin, new { name = "x", groups = new[] { @"NT AUTHORITY\NETWORK" } }),
            StringComparison.Ordinal);

        // What Windows calls well-known groups but are accounts' own SIDs (or placeholders): never among a token's groups.
        _groupLookup.Sids[@"NT AUTHORITY\SYSTEM"] = "S-1-5-18";
        _groupLookup.Sids[@"NT SERVICE\TellTail"] = "S-1-5-80-1-2-3-4-5";
        var accounts = await InvalidGroupsAsync(admin, new { name = "x", groups = new[] { @"NT AUTHORITY\SYSTEM", @"NT SERVICE\TellTail" } });
        Assert.Contains(@"NT AUTHORITY\SYSTEM: a service's, the system's or an anonymous logon's own SID", accounts, StringComparison.Ordinal);
        Assert.Contains(@"NT SERVICE\TellTail: a service's, the system's or an anonymous logon's own SID", accounts, StringComparison.Ordinal);

        // More groups than a policy may list: that alone is said, and nothing is looked up.
        var calls = _groupLookup.Calls;
        Assert.Equal(
            "List at most 100 groups.",
            await InvalidGroupsAsync(admin, new { name = "x", groups = Enumerable.Range(0, 101).Select(i => $@"CORP\Group {i}").ToArray() }));
        Assert.Equal(calls, _groupLookup.Calls);
    }

    [Fact]
    public async Task A_windows_group_name_that_cant_be_looked_up_is_refused_on_save()
    {
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();

        Assert.Contains(
            @"CORP\Nobody: no Windows group has this name",
            await InvalidGroupsAsync(admin, new { name = "x", groups = new[] { @"CORP\Nobody" } }),
            StringComparison.Ordinal);

        _groupLookup.Fail = true;
        Assert.Contains(
            @"CORP\Ops: couldn't look up its SID (The trust relationship between this workstation and the primary domain failed.): try again, or list the group's SID.",
            await InvalidGroupsAsync(admin, new { name = "x", groups = new[] { @"CORP\Ops" } }),
            StringComparison.Ordinal);

        // As off Windows: nothing to look a name up with.
        _groupLookup.Available = false;
        _groupLookup.Fail = false;
        _groupLookup.Sids[@"CORP\Ops"] = EditorsGroup;
        Assert.Contains(
            @"CORP\Ops: DOMAIN\Group names are looked up only on a server on Windows",
            await InvalidGroupsAsync(admin, new { name = "x", groups = new[] { @"CORP\Ops" } }),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_policys_windows_group_names_are_looked_up_by_the_local_security_authority_on_windows_only()
    {
        var lookup = new WindowsGroupLookup();
        var names = new PolicyWindowsGroups(
            new WindowsGroupSids(lookup, TimeProvider.System, Options.Create(new WindowsSignInOptions())),
            lookup,
            new TellTail.Core.FailureText(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PolicyWindowsGroups>.Instance);
        if (!OperatingSystem.IsWindows())
        {
            Assert.StartsWith(@"DOMAIN\Group names are looked up only on a server on Windows", (await names.LookUpAsync(@"BUILTIN\Users", Ct)).Error);
            return;
        }

        // Built-in groups every Windows has, by their well-known SIDs; names ignore case.
        Assert.Equal(WindowsGroupName.Found("S-1-5-32-545"), await names.LookUpAsync(@"BUILTIN\Users", Ct));
        Assert.Equal(WindowsGroupName.Found("S-1-5-32-544"), await names.LookUpAsync(@"builtin\administrators", Ct));
        Assert.StartsWith("no Windows group has this name", (await names.LookUpAsync(@"BUILTIN\No Such Group 403", Ct)).Error);
        // The account running the tests is a user, and NETWORK says how a user logged on: neither is a group a sign-in has.
        Assert.StartsWith("a user's or computer's account", (await names.LookUpAsync($@"{Environment.UserDomainName}\{Environment.UserName}", Ct)).Error);
        Assert.StartsWith("says how a user logged on", (await names.LookUpAsync(@"NT AUTHORITY\NETWORK", Ct)).Error);
        Assert.StartsWith("a service's, the system's or an anonymous logon's own SID", (await names.LookUpAsync(@"NT AUTHORITY\SYSTEM", Ct)).Error);
    }

    private static async Task<string> InvalidGroupsAsync(HttpClient admin, object policy) =>
        await GroupErrorsAsync(await admin.PostAsJsonAsync("/api/access-policies", policy, Ct));

    /// <summary>The errors of the groups a refused policy save gives, one a line.</summary>
    private static async Task<string> GroupErrorsAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return string.Join("\n", body.GetProperty("errors").GetProperty("groups").EnumerateArray().Select(e => e.GetString()));
    }

    /// <summary>The names of the access policies that restrict the signed-in <paramref name="browser"/>'s user.</summary>
    private static async Task<List<string?>> PoliciesOfAsync(HttpClient browser)
    {
        var state = await browser.GetFromJsonAsync<JsonElement>("/api/auth/state", Ct);
        var access = state.GetProperty("user").GetProperty("access");
        return access.ValueKind == JsonValueKind.Null ? [] : [.. access.GetProperty("policies").EnumerateArray().Select(p => p.GetString())];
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

        // The directory's own realm signs in.
        (response, var browser) = await SignInAsync(server, new FakeWindowsAccount("alice@CORP.EXAMPLE.COM"));
        Assert.Equal("/events", response.Headers.Location?.OriginalString);
        Assert.Equal(new UserDto("alice@CORP.EXAMPLE.COM", "Admin"), (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User);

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

    [Theory]
    [InlineData("uid=alice,ou=people,o=corp")]
    [InlineData(@"uid=alice,ou=people,DC=corp\2Eexample,DC=com")]
    [InlineData(@"uid=alice,ou=people,DC=corp\.example,DC=com")]
    public async Task With_a_directory_whose_dns_dont_name_a_domain_a_kerberos_principal_is_refused(string dn)
    {
        // A search base such as o=corp: nothing to tell the realm's alice from another's by, so nobody signs in. Nor
        // when a DC= part holds a dot, which would spell corp.example.com from other parts than the realm's.
        _directory.Add("alice", "unused", groups: [DirectoryAdmins], dn: dn);
        var server = Server(
            [("AutoProvision", "true"), ("LdapGroups", "true"), ("Roles:Admin:0", DirectoryAdmins), ("Realms:0", "CORP.EXAMPLE.COM")],
            ldap: true);
        var admin = server.CreateAuthenticatedClient();

        var (response, _) = await SignInAsync(server, new FakeWindowsAccount("alice@CORP.EXAMPLE.COM"));

        Assert.Equal("/login?error=denied", response.Headers.Location?.OriginalString);
        Assert.Single(await Users(admin));
        Assert.Equal(
            ("auth.login", "anonymous", "alice@CORP.EXAMPLE.COM", "Windows: the directory entry found has no DC= parts to match the realm against"),
            (await Audit(admin, "outcome=failure"))[0]);
    }

    [Fact]
    public async Task With_a_directory_on_windows_the_entry_found_must_have_the_accounts_sid()
    {
        // CORP's alice, in the directory; PARTNER (a trusted domain, accepted too) has an alice of its own.
        const string partnerAlice = "S-1-5-21-2000000000-2000000001-2000000002-1104";
        _directory.Add("alice", "alice-secret", groups: [DirectoryAdmins], dn: AliceDn, sid: AliceSid);
        var server = Server(
            [("AutoProvision", "true"), ("LdapGroups", "true"), ("Roles:Admin:0", DirectoryAdmins), ("Realms:0", "CORP"), ("Realms:1", "PARTNER")],
            ldap: true,
            extra: [("Auth:Ldap:AutoProvision", "true")]);
        var admin = server.CreateAuthenticatedClient();

        // PARTNER's alice is found by name, but the entry is another account's: refused, never CORP alice's user or groups.
        var (response, _) = await SignInAsync(server, new FakeWindowsAccount(@"PARTNER\alice", partnerAlice));
        Assert.Equal("/login?error=denied", response.Headers.Location?.OriginalString);
        Assert.Single(await Users(admin));
        Assert.Equal(
            ("auth.login", "anonymous", @"PARTNER\alice", "Windows: the directory entry found is another account (its objectSid isn't the account's SID)"),
            (await Audit(admin, "outcome=failure"))[0]);

        // CORP's alice (her SID) signs in, with her directory groups.
        var (_, browser) = await SignInAsync(server, new FakeWindowsAccount(@"CORP\alice", AliceSid));
        Assert.Equal(new UserDto("alice", "Admin"), (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User);

        // An entry without an objectSid (not Active Directory) can't be bound to a Windows account.
        _directory.Add("bob", "unused", dn: BobDn);
        (response, _) = await SignInAsync(server, new FakeWindowsAccount(@"CORP\bob", $"{Domain}-1105"));
        Assert.Equal("/login?error=denied", response.Headers.Location?.OriginalString);
        Assert.Equal("Windows: the directory entry found has no objectSid to match the account's SID against", (await Audit(admin, "outcome=failure"))[0].Item4);
    }

    [Fact]
    public async Task A_directory_password_sign_in_keeps_the_sids_windows_sign_in_recorded_for_the_same_user()
    {
        _directory.Add("alice", "alice-secret", groups: [DirectoryAdmins], dn: AliceDn, sid: AliceSid);
        var server = Server([("AutoProvision", "true"), ("LdapGroups", "true"), ("Realms:0", "CORP")], ldap: true);
        var admin = server.CreateAuthenticatedClient();

        await SignInAsync(server, new FakeWindowsAccount(@"CORP\alice", AliceSid, [EditorsGroup]));
        Assert.Equal([EditorsGroup, DirectoryAdmins], (await Users(admin)).Single(u => u.UserName == "alice").Groups);

        // The directory lists no SIDs: a policy listing a SID still applies after a password sign-in.
        _directory.SetGroups("alice");
        Assert.Equal(HttpStatusCode.OK, await PasswordLoginAsync(server, "alice", "alice-secret"));
        var alice = (await Users(admin)).Single(u => u.UserName == "alice");
        Assert.Equal([EditorsGroup], alice.Groups);
        Assert.Equal("LDAP", alice.GroupsProvider);
    }

    [Fact]
    public async Task With_a_directory_on_windows_another_accounts_user_is_never_linked_to_the_entry()
    {
        // PARTNER's alice signed in before LdapGroups was on: her user is keyed by her SID.
        const string partnerAlice = "S-1-5-21-2000000000-2000000001-2000000002-1104";
        _directory.Add("alice", "alice-secret", dn: AliceDn, sid: AliceSid);
        var server = Server(
            [("LdapGroups", "true"), ("Realms:0", "CORP"), ("Realms:1", "PARTNER")],
            ldap: true,
            extra: [("Auth:Ldap:AutoProvision", "true")]);
        var admin = server.CreateAuthenticatedClient();
        await AddUserAsync(server, "partner-alice", new UserLoginInfo("windows", $"sid:{partnerAlice}", "Windows"));

        var (response, _) = await SignInAsync(server, new FakeWindowsAccount(@"PARTNER\alice", partnerAlice));

        // Refused, and not linked to CORP alice's entry: her directory password signs her in as a user of her own.
        Assert.Equal("/login?error=denied", response.Headers.Location?.OriginalString);
        Assert.False((await Users(admin)).Single(u => u.UserName == "partner-alice").Ldap);
        Assert.Equal(HttpStatusCode.OK, await PasswordLoginAsync(server, "alice", "alice-secret"));
        Assert.Equal(["admin", "alice", "partner-alice"], (await Users(admin)).Select(u => u.UserName));

        // Her own SID, though, links the user signed in before to her entry.
        await AddUserAsync(server, "corp-bob", new UserLoginInfo("windows", $"sid:{Domain}-1105", "Windows"));
        _directory.Add("bob", "unused", dn: BobDn, sid: $"{Domain}-1105");
        (response, _) = await SignInAsync(server, new FakeWindowsAccount(@"CORP\bob", $"{Domain}-1105"));
        Assert.Equal("/events", response.Headers.Location?.OriginalString);
        Assert.True((await Users(admin)).Single(u => u.UserName == "corp-bob").Ldap);
    }

    [Fact]
    public async Task A_user_already_linked_to_a_directory_entry_is_never_relinked_to_another()
    {
        // Signed in with Windows before LdapGroups, then with the directory (the old entry); the account was since deleted
        // and created again (a new entry, the same principal name).
        _directory.Add("alice", "unused", id: "objectGUID:new", dn: AliceDn);
        var server = Server([("LdapGroups", "true")], ldap: true);
        var admin = server.CreateAuthenticatedClient();
        await AddUserAsync(
            server,
            "alice",
            new UserLoginInfo("windows", "name:alice@corp.example.com", "Windows"),
            new UserLoginInfo(LdapAuthentication.LoginProvider, "objectGUID:old", "LDAP"));

        var (response, _) = await SignInAsync(server, new FakeWindowsAccount("alice@CORP.EXAMPLE.COM"));

        Assert.Equal("/login?error=denied", response.Headers.Location?.OriginalString);
        Assert.Equal(("auth.login", "user", "alice", "Windows: couldn't link the user"), (await Audit(admin, "outcome=failure"))[0]);
        Assert.DoesNotContain(await Audit(admin, "action=user.link"), e => e.Item3 == "Windows sign-in");
    }

    [Fact]
    public async Task Without_directory_password_sign_in_an_admin_can_set_a_windows_users_password()
    {
        _directory.Add("alice", "alice-secret", dn: AliceDn);
        var server = Server([("AutoProvision", "true"), ("LdapGroups", "true")], ldap: true, extra: [("Auth:Ldap:PasswordSignIn", "false")]);
        var admin = server.CreateAuthenticatedClient();
        await SignInAsync(server, new FakeWindowsAccount("alice@CORP.EXAMPLE.COM"));
        var alice = (await Users(admin)).Single(u => u.UserName == "alice");
        Assert.True(alice.Ldap);

        // A fallback for when Windows sign-in can't be used: the TellTail password signs in on the form.
        var reset = await admin.PostAsJsonAsync($"/api/users/{alice.Id}/password", new { password = "a fallback password 1" }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, reset.StatusCode);
        Assert.Equal(HttpStatusCode.OK, await PasswordLoginAsync(server, "alice", "a fallback password 1"));

        // With directory passwords on, the directory checks hers: TellTail can't set one.
        var withPasswords = Server([("AutoProvision", "true"), ("LdapGroups", "true")], ldap: true);
        admin = withPasswords.CreateAuthenticatedClient();
        await SignInAsync(withPasswords, new FakeWindowsAccount("alice@CORP.EXAMPLE.COM"));
        alice = (await Users(admin)).Single(u => u.UserName == "alice");
        reset = await admin.PostAsJsonAsync($"/api/users/{alice.Id}/password", new { password = "a fallback password 1" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, reset.StatusCode);
        Assert.Contains("change the password in the directory", await reset.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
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

    /// <summary>A Kerberos-shaped token the real handler can't accept (an AP-REQ holding an empty SEQUENCE).</summary>
    private static readonly string JunkKerberos = $"Negotiate {Convert.ToBase64String(GssTokens.Kerberos([0x30, 0x00]))}";

    [Fact]
    public async Task The_real_negotiate_handler_reads_only_the_login_path()
    {
        // No fake: the Negotiate handler itself. On the login path a Kerberos token that isn't a good one fails, and goes
        // back to the login page; elsewhere it isn't even read.
        var server = RealHandlerServer();
        var admin = server.CreateAuthenticatedClient();
        var browser = Browser(server);
        browser.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", JunkKerberos);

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
        browser.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", JunkKerberos);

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

    /// <summary>
    /// What a browser (or anyone) may send that isn't Kerberos: NTLM bare (also padded with whitespace, which base64
    /// decoding skips), NTLM in SPNEGO (listed first, or behind Kerberos as the optimistic token), and a later leg.
    /// </summary>
    public static TheoryData<string, string> NtlmHeaders => new()
    {
        { "bare NTLM", $"Negotiate {Convert.ToBase64String(GssTokens.NtlmNegotiate)}" },
        { "bare NTLM, padded", "Negotiate " + string.Join(' ', Convert.ToBase64String(GssTokens.NtlmNegotiate).Chunk(4).Select(c => new string(c))) },
        { "NTLM scheme", $"NTLM {Convert.ToBase64String(GssTokens.NtlmNegotiate)}" },
        { "SPNEGO with NTLM", $"Negotiate {Convert.ToBase64String(GssTokens.NegTokenInit([GssTokens.NtlmOid], GssTokens.NtlmNegotiate))}" },
        { "SPNEGO listing NTLM first, no token", $"Negotiate {Convert.ToBase64String(GssTokens.NegTokenInit([GssTokens.NtlmOid, GssTokens.KerberosOid], null))}" },
        { "SPNEGO with Kerberos first and an NTLM token", $"Negotiate {Convert.ToBase64String(GssTokens.NegTokenInit([GssTokens.MsKerberosOid, GssTokens.NtlmOid], GssTokens.NtlmNegotiate))}" },
        { "NegTokenResp with NTLM", $"Negotiate {Convert.ToBase64String(GssTokens.NegTokenResp(GssTokens.NtlmAuthenticate))}" },
        { "NegTokenResp without a token", $"Negotiate {Convert.ToBase64String(GssTokens.NegTokenResp(null))}" },
    };

    [Theory]
    [MemberData(nameof(NtlmHeaders))]
    public async Task Ntlm_bare_or_in_spnego_is_refused_before_the_real_handler_answers_it(string what, string header)
    {
        var server = RealHandlerServer();
        var admin = server.CreateAuthenticatedClient();
        var browser = Browser(server);
        browser.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", header);

        var response = await browser.GetAsync(LoginPath, Ct);

        // No challenge, which would name the server's host, domains and OS to anyone who asks; no handshake, whose last
        // leg would check a password.
        Assert.True(response.StatusCode == HttpStatusCode.Redirect, what);
        Assert.Equal("/login?error=ntlm", response.Headers.Location?.OriginalString);
        Assert.Empty(response.Headers.WwwAuthenticate);
        Assert.True(response.Headers.ConnectionClose, "a handshake the handler began on the connection ends with it");
        Assert.Equal(("auth.login", "anonymous", null, "Windows: NTLM isn't allowed (Auth:Windows:AllowNtlm)"), (await Audit(admin, "outcome=failure"))[0]);
    }

    [Fact]
    public async Task With_ntlm_allowed_the_real_handler_answers_it()
    {
        // What the refusal above prevents: the handler answers NTLM in SPNEGO with its challenge.
        var server = RealHandlerServer(("Auth:Windows:AllowNtlm", "true"));
        server.CreateAuthenticatedClient();
        var browser = Browser(server);
        browser.DefaultRequestHeaders.TryAddWithoutValidation(
            "Authorization", $"Negotiate {Convert.ToBase64String(GssTokens.NegTokenInit([GssTokens.NtlmOid], GssTokens.NtlmNegotiate))}");

        var response = await browser.GetAsync(LoginPath, Ct);

        // Off Windows the handler asks GSSAPI, which answers NTLM only with the gss-ntlmssp mechanism installed; without
        // it the token reaches the handler (it isn't refused as NTLM) and the handshake fails.
        if (!OperatingSystem.IsWindows() && response.StatusCode == HttpStatusCode.Redirect)
        {
            Assert.Equal("/login?error=failed", response.Headers.Location?.OriginalString);
            Assert.Skip("GSSAPI here can't answer NTLM (no gss-ntlmssp).");
        }

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var challenge = Assert.Single(response.Headers.WwwAuthenticate);
        Assert.Equal("Negotiate", challenge.Scheme);
        Assert.True(Convert.FromBase64String(challenge.Parameter!).AsSpan().IndexOf("NTLMSSP\0"u8) >= 0);
    }

    [Fact]
    public async Task A_malformed_token_is_refused_before_the_real_handler_reads_it()
    {
        var server = RealHandlerServer();
        var admin = server.CreateAuthenticatedClient();
        var browser = Browser(server);
        browser.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Negotiate YWJj");

        var response = await browser.GetAsync(LoginPath, Ct);

        Assert.Equal("/login?error=failed", response.Headers.Location?.OriginalString);
        Assert.Empty(response.Headers.WwwAuthenticate);
        Assert.True(response.Headers.ConnectionClose);
        Assert.Equal("Windows: the browser's token is malformed", (await Audit(admin, "outcome=failure"))[0].Item4);
    }

    /// <summary>Tokens and what they offer.</summary>
    public static TheoryData<string, byte[], string> Tokens => new()
    {
        { "Kerberos", GssTokens.Kerberos([0x30, 0x00]), nameof(NegotiateTokenKind.Kerberos) },
        { "Kerberos (Windows OID)", GssTokens.Kerberos([0x30, 0x00], GssTokens.MsKerberosOid), nameof(NegotiateTokenKind.Kerberos) },
        { "SPNEGO, Windows", GssTokens.NegTokenInit([GssTokens.MsKerberosOid, GssTokens.KerberosOid, GssTokens.NtlmOid], GssTokens.Kerberos([0x30, 0x00])), nameof(NegotiateTokenKind.Kerberos) },
        { "SPNEGO, Kerberos only", GssTokens.NegTokenInit([GssTokens.KerberosOid], GssTokens.Kerberos(new byte[300])), nameof(NegotiateTokenKind.Kerberos) },
        { "NegTokenResp with an AP-REQ (skew retry)", GssTokens.NegTokenResp(GssTokens.Kerberos([0x30, 0x00])), nameof(NegotiateTokenKind.Kerberos) },
        { "bare NTLM", GssTokens.NtlmNegotiate, nameof(NegotiateTokenKind.NotKerberos) },
        { "NTLM in a Kerberos frame", GssTokens.Kerberos([.. GssTokens.NtlmNegotiate]), nameof(NegotiateTokenKind.NotKerberos) },
        { "SPNEGO, NTLM only", GssTokens.NegTokenInit([GssTokens.NtlmOid], GssTokens.NtlmNegotiate), nameof(NegotiateTokenKind.NotKerberos) },
        { "SPNEGO, NTLM first", GssTokens.NegTokenInit([GssTokens.NtlmOid, GssTokens.KerberosOid], GssTokens.Kerberos([0x30, 0x00])), nameof(NegotiateTokenKind.NotKerberos) },
        { "SPNEGO, Kerberos first, NTLM token", GssTokens.NegTokenInit([GssTokens.KerberosOid, GssTokens.NtlmOid], GssTokens.NtlmNegotiate), nameof(NegotiateTokenKind.NotKerberos) },
        { "SPNEGO, Kerberos first, no token", GssTokens.NegTokenInit([GssTokens.KerberosOid], null), nameof(NegotiateTokenKind.NotKerberos) },
        { "SPNEGO, Kerberos first, a KRB-ERROR", GssTokens.NegTokenInit([GssTokens.KerberosOid], GssTokens.Der(0x60, [.. GssTokens.Der(0x06, GssTokens.KerberosOid), 0x03, 0x00, .. GssTokens.Der(0x7E, 0x30, 0x00)])), nameof(NegotiateTokenKind.NotKerberos) },
        { "Kerberos, not an AP-REQ", GssTokens.Der(0x60, [.. GssTokens.Der(0x06, GssTokens.KerberosOid), 0x01, 0x00, .. GssTokens.Der(0x7E, 0x30, 0x00)]), nameof(NegotiateTokenKind.NotKerberos) },
        { "NegTokenResp with NTLM", GssTokens.NegTokenResp(GssTokens.NtlmAuthenticate), nameof(NegotiateTokenKind.NotKerberos) },
        { "NegTokenResp without a token", GssTokens.NegTokenResp(null), nameof(NegotiateTokenKind.NotKerberos) },
        { "another mechanism", GssTokens.Der(0x60, [.. GssTokens.Der(0x06, GssTokens.NtlmOid), 0x01, 0x02]), nameof(NegotiateTokenKind.NotKerberos) },
        { "not DER", "abc"u8.ToArray(), nameof(NegotiateTokenKind.Malformed) },
        { "empty", [], nameof(NegotiateTokenKind.Malformed) },
        { "trailing bytes", [.. GssTokens.Kerberos([0x30, 0x00]), 0x00], nameof(NegotiateTokenKind.Malformed) },
        { "truncated", GssTokens.Kerberos([0x30, 0x00])[..^1], nameof(NegotiateTokenKind.Malformed) },
        { "indefinite length", [0x60, 0x80, .. GssTokens.Kerberos([0x30, 0x00])[2..], 0x00, 0x00], nameof(NegotiateTokenKind.Malformed) },
        { "long form for a short length", [0x60, 0x81, .. GssTokens.Kerberos([0x30, 0x00])[1..]], nameof(NegotiateTokenKind.Malformed) },
        { "SPNEGO without mechanisms", GssTokens.NegTokenInit([], GssTokens.Kerberos([0x30, 0x00])), nameof(NegotiateTokenKind.Malformed) },
        { "SPNEGO, fields out of order", GssTokens.Der(0x60, [.. GssTokens.Der(0x06, GssTokens.SpnegoOid), .. GssTokens.Der(0xA0, GssTokens.Der(0x30, [.. GssTokens.Der(0xA2, GssTokens.Der(0x04, GssTokens.Kerberos([0x30, 0x00]))), .. GssTokens.Der(0xA0, GssTokens.Der(0x30, GssTokens.Der(0x06, GssTokens.KerberosOid)))]))]), nameof(NegotiateTokenKind.Malformed) },
        { "SPNEGO, a NegTokenResp as the first token", GssTokens.Der(0x60, [.. GssTokens.Der(0x06, GssTokens.SpnegoOid), .. GssTokens.NegTokenResp(GssTokens.Kerberos([0x30, 0x00]))]), nameof(NegotiateTokenKind.Malformed) },
    };

    [Theory]
    [MemberData(nameof(Tokens))]
    public void Tells_kerberos_from_ntlm_and_malformed_tokens(string what, byte[] token, string kind) =>
        Assert.True(kind == NegotiateToken.Classify(token).ToString(), $"{what}: {NegotiateToken.Classify(token)}");

    [Theory]
    [InlineData("Negotiate YIIBhwYGKwYBBQUCoIIBezCCAXegDTALBgkqhkiG9xIBAgI=", nameof(NegotiateTokenKind.Malformed))]
    [InlineData("negotiate TlRMTVNTUAABAAAAB4IIog==", nameof(NegotiateTokenKind.NotKerberos))]
    [InlineData("Negotiate  TlRM TVNT UAAB AAAA B4II og== ", nameof(NegotiateTokenKind.NotKerberos))]
    [InlineData("NTLM", nameof(NegotiateTokenKind.NotKerberos))]
    [InlineData("Negotiate not-a-token", nameof(NegotiateTokenKind.Malformed))]
    [InlineData("Negotiate ", nameof(NegotiateTokenKind.Malformed))]
    [InlineData("Basic TlRMTVNTUAABAAAAB4IIog==", null)]
    [InlineData("Negotiate", null)]
    [InlineData("", null)]
    public void Reads_the_header_as_the_handler_does(string header, string? kind)
    {
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        http.Request.Headers.Authorization = header;

        Assert.Equal(kind, NegotiateToken.Inspect(http.Request)?.ToString());
    }

    [Theory]
    [InlineData("203.0.113.7", "203.0.113.7", null)]
    [InlineData("::ffff:203.0.113.7", "203.0.113.7", null)]
    [InlineData("2001:db8:1:2:aaaa:bbbb:cccc:dddd", "2001:db8:1:2:aaaa:bbbb:cccc:dddd", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:2::1", "2001:db8:1:2::1", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:3::1", "2001:db8:1:3::1", "2001:db8:1:3::/64")]
    [InlineData(null, "", null)]
    public void Sign_in_rate_limits_count_a_client_by_its_address_and_an_ipv6_one_by_its_64_too(
        string? address, string partition, string? network)
    {
        var ip = address is null ? null : IPAddress.Parse(address);
        Assert.Equal(partition, ExternalSignIn.ClientPartition(ip));
        Assert.Equal(network, ExternalSignIn.ClientNetwork(ip));

        using var services = new ServiceCollection().AddSingleton<ExternalSignIn.NetworkLimits>().BuildServiceProvider();
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = services };
        http.Connection.RemoteIpAddress = ip;
        Assert.Equal(partition, new ExternalSignIn.BrowserRateLimit("Test", 1).GetPartition(http).PartitionKey);
    }

    [Fact]
    public void A_browser_sign_in_limit_has_a_64_tier_of_ten_clients()
    {
        using var services = new ServiceCollection().AddSingleton<ExternalSignIn.NetworkLimits>().BuildServiceProvider();
        var policy = new ExternalSignIn.BrowserRateLimit("Test", 2);
        var limiters = new Dictionary<string, System.Threading.RateLimiting.RateLimiter>();
        bool Acquire(string address)
        {
            var http = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = services };
            http.Connection.RemoteIpAddress = IPAddress.Parse(address);
            var partition = policy.GetPartition(http);
            if (!limiters.TryGetValue(partition.PartitionKey, out var limiter))
            {
                limiters[partition.PartitionKey] = limiter = partition.Factory(partition.PartitionKey);
            }

            using var lease = limiter.AttemptAcquire();
            return lease.IsAcquired;
        }

        // Each address of the /64 has its own two; refusals take nothing from the /64's twenty.
        Assert.Equal([true, true, false, false], [Acquire("2001:db8::1"), Acquire("2001:db8::1"), Acquire("2001:db8::1"), Acquire("2001:db8::1")]);
        Assert.Equal([true, true, false], [Acquire("2001:db8::2"), Acquire("2001:db8::2"), Acquire("2001:db8::2")]);
        for (var i = 3; i <= 10; i++)
        {
            Assert.True(Acquire($"2001:db8::{i}") && Acquire($"2001:db8::{i}"));
        }

        // Twenty taken: a fresh address of the /64 gets nothing, another /64 and IPv4 their own.
        Assert.False(Acquire("2001:db8::11"));
        Assert.True(Acquire("2001:db8:0:1::1"));
        Assert.True(Acquire("203.0.113.7"));
        foreach (var limiter in limiters.Values)
        {
            limiter.Dispose();
        }
    }

    [Fact]
    public async Task Password_sign_in_counts_each_ipv6_address_with_a_64_cap_and_ipv4_by_address()
    {
        // One attempt a minute per address; ten per /64, shared by its addresses.
        var server = Track(TellTailFactory.With(new Dictionary<string, string> { ["Auth:LoginAttemptsPerMinute"] = "1" }, services =>
            services.AddSingleton<IStartupFilter>(new RemoteAddresses())));
        server.CreateAuthenticatedClient();

        async Task<HttpStatusCode> LoginFromAsync(string address)
        {
            var client = server.CreateClient();
            client.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
            client.DefaultRequestHeaders.Add(RemoteAddresses.Header, address);
            return (await client.PostAsJsonAsync("/api/auth/login", new { userName = "nobody", password = "wrong" }, Ct)).StatusCode;
        }

        // Two hosts of one LAN (SLAAC: one /64) each get their own attempt.
        Assert.Equal(HttpStatusCode.Unauthorized, await LoginFromAsync("2001:db8:1:2::1"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await LoginFromAsync("2001:db8:1:2::1"));
        Assert.Equal(HttpStatusCode.Unauthorized, await LoginFromAsync("2001:db8:1:2::2"));

        // A host taking a fresh address per attempt: ten for the whole /64.
        var statuses = new List<HttpStatusCode>();
        for (var i = 3; i <= 11; i++)
        {
            statuses.Add(await LoginFromAsync($"2001:db8:1:2::{i}"));
        }

        Assert.Equal([.. Enumerable.Repeat(HttpStatusCode.Unauthorized, 8), HttpStatusCode.TooManyRequests], statuses);
        Assert.Equal(HttpStatusCode.Unauthorized, await LoginFromAsync("2001:db8:1:3::1"));

        // IPv4, as before: per address.
        Assert.Equal(HttpStatusCode.Unauthorized, await LoginFromAsync("203.0.113.7"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await LoginFromAsync("::ffff:203.0.113.7"));
        Assert.Equal(HttpStatusCode.Unauthorized, await LoginFromAsync("203.0.113.8"));
    }

    [Fact]
    public async Task Wrong_passwords_never_lock_a_user_without_a_password_out_of_windows_sign_in()
    {
        var server = Server([("AutoProvision", "true")], extra: [("Auth:LoginAttemptsPerMinute", "100")]);
        var admin = server.CreateAuthenticatedClient();
        var alice = new FakeWindowsAccount(@"CORP\alice", AliceSid);
        await SignInAsync(server, alice);
        await CreateUserAsync(admin, "carol", "Viewer");
        var wrong = await PasswordAnswerAsync(server, "carol", "a wrong password");

        // Anyone may send wrong passwords for alice, who has no TellTail password: answered as any wrong password (and
        // an unknown user's), counted for nothing.
        for (var i = 0; i < 6; i++)
        {
            Assert.Equal(wrong, await PasswordAnswerAsync(server, "alice", "a wrong password"));
        }

        Assert.Equal(wrong, await PasswordAnswerAsync(server, "nobody", "a wrong password"));
        Assert.Equal(
            ("auth.login", "user", "alice", "The user has no TellTail password"),
            (await Audit(admin, "outcome=failure"))[1]);
        var (response, _) = await SignInAsync(server, alice);
        Assert.Equal("/events", response.Headers.Location?.OriginalString);

        // A user with a password is locked out at the fifth, as before, the right password too.
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(wrong, await PasswordAnswerAsync(server, "carol", "a wrong password"));
        }

        var lockedOut = await PasswordAnswerAsync(server, "carol", "a wrong password");
        Assert.Equal(HttpStatusCode.Unauthorized, lockedOut.Status);
        Assert.Contains("Too many failed sign-in attempts", lockedOut.Body, StringComparison.Ordinal);
        Assert.Equal(lockedOut, await PasswordAnswerAsync(server, "carol", TellTailFactory.AdminPassword));
    }

    [Fact]
    public async Task Wrong_directory_passwords_lock_the_form_but_not_windows_sign_in()
    {
        _directory.Add("alice", "alice-secret", dn: AliceDn);
        var server = Server(
            [("AutoProvision", "true"), ("LdapGroups", "true")], ldap: true, extra: [("Auth:LoginAttemptsPerMinute", "100")]);
        var admin = server.CreateAuthenticatedClient();
        var account = new FakeWindowsAccount("alice@CORP.EXAMPLE.COM");
        await SignInAsync(server, account);
        Assert.True((await Users(admin)).Single(u => u.UserName == "alice").Ldap);

        // Anyone can send five wrong passwords for alice: the form locks her out, her directory password too.
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await PasswordLoginAsync(server, "alice", "a wrong password"));
        }

        var lockedOut = await PasswordAnswerAsync(server, "alice", "a wrong password");
        Assert.Equal(HttpStatusCode.Unauthorized, lockedOut.Status);
        Assert.Contains("Too many failed sign-in attempts", lockedOut.Body, StringComparison.Ordinal);
        Assert.Equal(lockedOut, await PasswordAnswerAsync(server, "alice", "alice-secret"));

        // A Kerberos ticket isn't a password guess: Windows sign-in doesn't honour the lockout.
        var (response, browser) = await SignInAsync(server, account);
        Assert.Equal("/events", response.Headers.Location?.OriginalString);
        Assert.Equal("alice", (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User!.UserName);
        Assert.Equal(lockedOut, await PasswordAnswerAsync(server, "alice", "alice-secret"));

        // A disabled user is still refused.
        var alice = (await Users(admin)).Single(u => u.UserName == "alice");
        (await admin.PatchAsJsonAsync($"/api/users/{alice.Id}", new { disabled = true }, Ct)).EnsureSuccessStatusCode();
        (response, _) = await SignInAsync(server, account);
        Assert.Equal("/login?error=denied", response.Headers.Location?.OriginalString);
        Assert.Equal(("auth.login", "user", "alice", "Windows: the user is disabled"), (await Audit(admin, "outcome=failure"))[0]);
    }

    /// <summary>
    /// Gives each request the connection features the Negotiate handler keeps its handshake in (Kestrel has them; the
    /// test server doesn't), so the real handler runs (Windows' own SSPI here), each request a connection of its own.
    /// </summary>
    private sealed class ConnectionItems : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((http, nextMiddleware) =>
            {
                if (http.Features.Get<Microsoft.AspNetCore.Connections.Features.IConnectionItemsFeature>() is null)
                {
                    var connection = new Connection(http);
                    http.Features.Set<Microsoft.AspNetCore.Connections.Features.IConnectionItemsFeature>(connection);
                    http.Features.Set<Microsoft.AspNetCore.Connections.Features.IConnectionCompleteFeature>(connection);
                }

                return nextMiddleware(http);
            });
            next(app);
        };

        /// <summary>A connection that ends with its one request.</summary>
        private sealed class Connection(Microsoft.AspNetCore.Http.HttpContext http)
            : Microsoft.AspNetCore.Connections.Features.IConnectionItemsFeature, Microsoft.AspNetCore.Connections.Features.IConnectionCompleteFeature
        {
            public IDictionary<object, object?> Items { get; set; } = new LenientItems();

            public void OnCompleted(Func<object, Task> callback, object state) => http.Response.OnCompleted(() => callback(state));
        }

        /// <summary>Like Kestrel's connection items: a key that isn't there reads as null.</summary>
        private sealed class LenientItems : Dictionary<object, object?>, IDictionary<object, object?>
        {
            object? IDictionary<object, object?>.this[object key]
            {
                get => TryGetValue(key, out var value) ? value : null;
                set => this[key] = value;
            }
        }
    }

    /// <summary>Sets each request's client address from a test header (the test server has none).</summary>
    private sealed class RemoteAddresses : IStartupFilter
    {
        public const string Header = "X-Test-Remote-Address";

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((http, nextMiddleware) =>
            {
                if (http.Request.Headers.TryGetValue(Header, out var address))
                {
                    http.Connection.RemoteIpAddress = IPAddress.Parse(address.ToString());
                }

                return nextMiddleware(http);
            });
            next(app);
        };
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
    [InlineData("GroupLookupTimeout", "00:00:00", "GroupLookupTimeout must be positive and at most 1.00:00:00")]
    [InlineData("GroupLookupTimeout", "1.00:00:01", "GroupLookupTimeout must be positive and at most 1.00:00:00")]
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

        // Without: a server on Windows accepts its domain's accounts, or when it isn't joined to one, its own.
        Assert.Equal(["CORP"], ValidateOn(joined, ldapEnabled: false).AcceptedRealms);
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

        // The handler keeps a handshake on the connection, which the test server doesn't have: each request is one here.
        return Track(TellTailFactory.With(settings, services => services.AddSingleton<IStartupFilter>(new ConnectionItems())));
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
            services.AddSingleton(sp => new WindowsGroupSids(_groupLookup, _clock, sp.GetRequiredService<IOptions<WindowsSignInOptions>>()));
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

    /// <summary>A Viewer with these external logins and no password, as an earlier sign-in would have left them.</summary>
    private static async Task AddUserAsync(TellTailFactory server, string userName, params UserLoginInfo[] logins)
    {
        await using var scope = server.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<TellTailUser>>();
        var user = new TellTailUser(userName);
        (await users.CreateAsync(user)).AssertSucceeded();
        (await users.AddToRoleAsync(user, "Viewer")).AssertSucceeded();
        foreach (var login in logins)
        {
            (await users.AddLoginAsync(user, login)).AssertSucceeded();
        }
    }

    private static async Task CreateUserAsync(HttpClient admin, string userName, string role) =>
        (await admin.PostAsJsonAsync("/api/users", new { userName, password = TellTailFactory.AdminPassword, role }, Ct)).EnsureSuccessStatusCode();

    private static async Task<HttpStatusCode> PasswordLoginAsync(TellTailFactory server, string userName, string password = TellTailFactory.AdminPassword)
    {
        var client = server.CreateClient();
        client.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
        return (await client.PostAsJsonAsync("/api/auth/login", new { userName, password }, Ct)).StatusCode;
    }

    /// <summary>A password sign-in's answer: its status and its body without the request's trace id.</summary>
    private static async Task<(HttpStatusCode Status, string Body)> PasswordAnswerAsync(TellTailFactory server, string userName, string password)
    {
        var client = server.CreateClient();
        client.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
        var response = await client.PostAsJsonAsync("/api/auth/login", new { userName, password }, Ct);
        var body = System.Text.Json.Nodes.JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!.AsObject();
        body.Remove("traceId");
        return (response.StatusCode, body.ToJsonString());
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
