using System.Net;
using System.Net.Http.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// LDAP sign-in against <see cref="FakeLdapDirectory"/>: provisioning, linking, role mapping, lockout, refusals, and how
/// it sits beside local passwords. <see cref="OpenLdapTests"/> runs the real client against a directory server.
/// </summary>
public sealed class LdapTests : IAsyncDisposable
{
    private const string Password = "directory password 1";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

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
    public async Task Without_configuration_there_is_no_ldap_sign_in()
    {
        var server = Track(new TellTailFactory());
        server.CreateAuthenticatedClient();

        Assert.Null((await server.CreateClient().GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.Ldap);
        var (status, _) = await LoginAsync(server, "dana", Password);
        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }

    [Fact]
    public async Task Auto_provisions_a_new_user_with_the_default_role_and_finds_it_again_by_its_directory_id()
    {
        var server = Server(("AutoProvision", "true"), ("DisplayName", "Acme directory"));
        var admin = server.CreateAuthenticatedClient();
        _directory.Add("dana", Password, alias: "dana@example.org", email: "dana@example.org");
        Assert.Equal("Acme directory", (await admin.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.Ldap!.DisplayName);

        var (status, browser) = await LoginAsync(server, "dana", Password);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(new UserDto("dana", "Viewer"), (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/events", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.GetAsync("/api/users", Ct)).StatusCode);

        // Another name the directory knows the account by signs in as the same user.
        (status, browser) = await LoginAsync(server, "dana@example.org", Password);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("dana", (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User!.UserName);

        var users = await Users(admin);
        var dana = Assert.Single(users, u => u.UserName == "dana");
        Assert.True(dana.Ldap);
        Assert.False(dana.Sso);
        Assert.Equal(2, users.Count);
        Assert.Equal(
            [
                ("auth.login", "user", "dana", "LDAP"),
                ("auth.login", "user", "dana", "LDAP"),
                ("user.create", "system", "LDAP", "Role: Viewer; auto-provisioned"),
            ],
            (await Audit(admin, "")).Take(3));
    }

    [Fact]
    public async Task Without_auto_provisioning_unknown_users_are_refused()
    {
        var server = Server();
        var admin = server.CreateAuthenticatedClient();
        _directory.Add("erin", Password);

        var (status, _) = await LoginAsync(server, "erin", Password);

        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Single(await Users(admin));
        Assert.Equal(
            [("auth.login", "anonymous", "erin", "LDAP: unknown user and auto-provisioning is off")],
            await Audit(admin, "outcome=failure"));
    }

    [Fact]
    public async Task Wrong_passwords_lock_a_directory_user_out_without_asking_the_directory_again()
    {
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();
        _directory.Add("frank", Password);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(server, "frank", Password)).Status);

        // Unknown to the directory and TellTail: just refused.
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(server, "nobody", Password)).Status);

        for (var attempt = 1; attempt <= 4; attempt++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(server, "frank", "wrong password")).Status);
        }

        // A success resets the count.
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(server, "frank", Password)).Status);
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            await LoginAsync(server, "frank", "wrong password");
        }

        var locked = await LoginRawAsync(server, "frank", "wrong password");
        Assert.Equal(HttpStatusCode.Unauthorized, locked.StatusCode);
        Assert.Contains("Too many failed sign-in attempts", await locked.Content.ReadAsStringAsync(Ct));

        var calls = _directory.Calls;
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(server, "frank", Password)).Status);
        Assert.Equal(calls, _directory.Calls);
        Assert.Equal(
            [
                ("auth.login", "user", "frank", "LDAP: locked out after too many failed attempts"),
                ("auth.login", "user", "frank", "LDAP: wrong password; locked out after too many failed attempts"),
                ("auth.login", "user", "frank", "LDAP: wrong password"),
            ],
            (await Audit(admin, "outcome=failure")).Take(3));
        Assert.Contains(("auth.login", "anonymous", "nobody", "LDAP: unknown user"), await Audit(admin, "outcome=failure"));
    }

    [Fact]
    public async Task An_unreachable_directory_is_a_503_and_empty_passwords_never_reach_it()
    {
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();
        _directory.Add("gina", Password);

        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(server, "gina", "")).Status);
        Assert.Equal(0, _directory.Calls);

        _directory.Unavailable = true;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await LoginAsync(server, "gina", Password)).Status);
        Assert.Equal(("auth.login", "anonymous", "gina", "LDAP: the directory is unavailable"), (await Audit(admin, "outcome=failure"))[0]);
    }

    [Fact]
    public async Task Roles_follow_the_directory_groups_at_every_sign_in()
    {
        var server = Server(
            ("AutoProvision", "true"),
            ("Roles:Editor:0", "telltail-editors"),
            ("Roles:Admin:0", "CN=TellTail Admins, OU=Groups, DC=example, DC=org"));
        var admin = server.CreateAuthenticatedClient();
        _directory.Add("hana", Password, groups: ["cn=telltail-editors,ou=groups,dc=example,dc=org", "cn=telltail admins,ou=groups,dc=example,dc=org"]);

        var (_, browser) = await LoginAsync(server, "hana", Password);
        Assert.Equal("Admin", (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User!.Role);

        _directory.SetGroups("hana", "cn=telltail-editors,ou=groups,dc=example,dc=org");
        (_, browser) = await LoginAsync(server, "hana", Password);
        Assert.Equal("Editor", (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User!.Role);

        // No group matches: the default role.
        _directory.SetGroups("hana", "cn=other,ou=groups,dc=example,dc=org");
        await LoginAsync(server, "hana", Password);
        Assert.Equal("Viewer", (await Users(admin)).Single(u => u.UserName == "hana").Role);
        Assert.Contains(("user.role_change", "system", "LDAP", "Role: Editor → Viewer (role mapping)"), await Audit(admin, ""));
    }

    [Fact]
    public async Task Default_role_none_refuses_users_no_group_maps_and_keeps_their_role()
    {
        var server = Server(("AutoProvision", "true"), ("DefaultRole", "none"), ("Roles:Editor:0", "editors"));
        var admin = server.CreateAuthenticatedClient();
        _directory.Add("ivan", Password);

        Assert.Equal(HttpStatusCode.Forbidden, (await LoginAsync(server, "ivan", Password)).Status);
        Assert.Single(await Users(admin));

        _directory.SetGroups("ivan", "cn=editors,ou=groups,dc=example,dc=org");
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(server, "ivan", Password)).Status);

        _directory.SetGroups("ivan");
        Assert.Equal(HttpStatusCode.Forbidden, (await LoginAsync(server, "ivan", Password)).Status);
        Assert.Equal("Editor", (await Users(admin)).Single(u => u.UserName == "ivan").Role);
        Assert.Equal(("auth.login", "user", "ivan", "LDAP: no group grants a role"), (await Audit(admin, "outcome=failure"))[0]);
    }

    [Fact]
    public async Task Role_mapping_never_demotes_the_last_enabled_admin()
    {
        var server = Server(("AutoProvision", "true"), ("Roles:Admin:0", "admins"));
        var local = server.CreateAuthenticatedClient();
        _directory.Add("jo", Password, groups: ["cn=admins,dc=example,dc=org"]);
        var (_, jo) = await LoginAsync(server, "jo", Password);
        var localId = (await Users(local)).Single(u => u.UserName == TellTailFactory.AdminUserName).Id;
        (await jo.PatchAsJsonAsync($"/api/users/{localId}", new { disabled = true }, Ct)).EnsureSuccessStatusCode();

        _directory.SetGroups("jo");
        var (_, again) = await LoginAsync(server, "jo", Password);

        Assert.Equal("Admin", (await again.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User!.Role);
    }

    [Fact]
    public async Task Local_users_keep_their_password_and_a_directory_account_never_takes_their_name()
    {
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();
        (await admin.PostAsJsonAsync("/api/users", new { userName = "kim", password = TellTailFactory.AdminPassword, role = "Editor" }, Ct))
            .EnsureSuccessStatusCode();
        _directory.Add("kim", Password, alias: "kim@example.org");

        // The TellTail password signs in; the directory isn't asked.
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(server, "kim", TellTailFactory.AdminPassword)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(server, "kim", Password)).Status);
        Assert.Equal(0, _directory.Calls);

        // The directory account named kim, reached by another name, isn't linked to (or created beside) the local kim.
        Assert.Equal(HttpStatusCode.Forbidden, (await LoginAsync(server, "kim@example.org", Password)).Status);
        var kim = Assert.Single(await Users(admin), u => u.UserName == "kim");
        Assert.False(kim.Ldap);
        Assert.Equal(
            ("auth.login", "user", "kim", "LDAP: a user with that name exists and isn't linked to this directory account"),
            (await Audit(admin, "outcome=failure"))[0]);

        // The admin can still reset a local user's password.
        Assert.Equal(
            HttpStatusCode.NoContent,
            (await admin.PostAsJsonAsync($"/api/users/{kim.Id}/password", new { password = "another password 1" }, Ct)).StatusCode);
    }

    [Fact]
    public async Task Linking_local_users_moves_them_to_the_directory_and_removes_their_password()
    {
        var server = Server(("LinkLocalUsers", "true"));
        var admin = server.CreateAuthenticatedClient();
        (await admin.PostAsJsonAsync("/api/users", new { userName = "lee", password = TellTailFactory.AdminPassword, role = "Editor" }, Ct))
            .EnsureSuccessStatusCode();
        _directory.Add("lee", Password);

        // Until linked, the directory turning a password down falls back to the TellTail password.
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(server, "lee", TellTailFactory.AdminPassword)).Status);
        Assert.Equal(1, _directory.Calls);

        var (status, browser) = await LoginAsync(server, "lee", Password);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(new UserDto("lee", "Editor"), (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User);
        var lee = Assert.Single(await Users(admin), u => u.UserName == "lee");
        Assert.True(lee.Ldap);
        Assert.Equal(
            [
                ("auth.login", "user", "lee", "LDAP"),
                ("user.link", "system", "LDAP", "Linked to a directory account by user name; password removed"),
            ],
            (await Audit(admin, "")).Take(2));

        // Linked: the old TellTail password no longer works, and an Admin can't set a new one.
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(server, "lee", TellTailFactory.AdminPassword)).Status);
        var reset = await admin.PostAsJsonAsync($"/api/users/{lee.Id}/password", new { password = "another password 1" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, reset.StatusCode);
        Assert.Contains("signs in with a directory account", await reset.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Disabled_directory_users_are_refused_without_asking_the_directory()
    {
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();
        _directory.Add("max", Password);
        var (_, browser) = await LoginAsync(server, "max", Password);
        var id = (await Users(admin)).Single(u => u.UserName == "max").Id;

        (await admin.PatchAsJsonAsync($"/api/users/{id}", new { disabled = true }, Ct)).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/events", Ct)).StatusCode);
        var calls = _directory.Calls;
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(server, "max", Password)).Status);
        Assert.Equal(calls, _directory.Calls);
    }

    [Fact]
    public async Task A_recreated_directory_account_doesnt_take_over_the_old_one()
    {
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();
        _directory.Add("nia", Password, id: "entryUUID:1");
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(server, "nia", Password)).Status);

        _directory.Add("nia", Password, id: "entryUUID:2");

        Assert.Equal(HttpStatusCode.Forbidden, (await LoginAsync(server, "nia", Password)).Status);
        Assert.Equal(2, (await Users(admin)).Count);
    }

    [Fact]
    public async Task Refused_until_setup_is_done()
    {
        var server = Server(("AutoProvision", "true"));
        _directory.Add("olga", Password);

        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(server, "olga", Password)).Status);

        Assert.Equal(0, _directory.Calls);
        Assert.True((await server.CreateClient().GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.SetupRequired);
    }

    [Fact]
    public async Task The_real_client_reports_an_unreachable_server_as_unavailable()
    {
        var options = Options(("Url", "ldap://127.0.0.1:1"), ("AllowUnencrypted", "true"), ("Timeout", "00:00:05"));
        var directory = new LdapDirectory(Microsoft.Extensions.Options.Options.Create(options), NullLogger<LdapDirectory>.Instance);

        var result = await directory.AuthenticateAsync("dana", Password, Ct);

        Assert.Equal(LdapOutcome.Unavailable, result.Outcome);
    }

    [Theory]
    [InlineData("Url", "https://ldap.example.org", "must be ldaps://")]
    [InlineData("Url", "ldap://ldap.example.org", "clear text")]
    [InlineData("StartTls", "true", "already encrypted")]
    [InlineData("SearchBase", "", "SearchBase is required")]
    [InlineData("UserFilter", "(uid=dana)", "must contain {0}")]
    [InlineData("BindDn", "cn=reader,dc=example,dc=org", "BindDn needs")]
    [InlineData("BindPasswordFile", "no-such-file", "doesn't exist")]
    [InlineData("DefaultRole", "none", "set Auth:Ldap:Roles too")]
    [InlineData("DefaultRole", "Owner", "must be one of")]
    [InlineData("Roles:Owner:0", "owners", "is not a role")]
    [InlineData("Timeout", "00:00:00", "must be positive")]
    public void Startup_refuses_unsafe_or_incomplete_settings(string key, string value, string message)
    {
        var options = new Dictionary<string, string?> { ["Url"] = "ldaps://ldap.example.org", ["SearchBase"] = "dc=example,dc=org", [key] = value };

        var error = Assert.Throws<InvalidOperationException>(() => Options([.. options.Select(o => (o.Key, o.Value!))]));

        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Startup_accepts_starttls_and_reads_the_bind_password_file()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "s3cret\n");
            var options = Options(("Url", "ldap://[::1]"), ("StartTls", "true"), ("BindDn", "cn=reader"), ("BindPasswordFile", file), ("DefaultRole", "editor"));

            Assert.Equal("s3cret", options.ReadBindPassword());
            Assert.Equal(389, LdapOptions.PortOf(options.Server));
            Assert.Equal("Editor", options.DefaultRole);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData("dana", "dana")]
    [InlineData("*", @"\2a")]
    [InlineData("*)(uid=*))(|(uid=*", @"\2a\29\28uid=\2a\29\29\28|\28uid=\2a")]
    [InlineData(@"back\slash", @"back\5cslash")]
    [InlineData("nul\0", @"nul\00")]
    [InlineData("tab\t", @"tab\09")]
    [InlineData("jörg", "jörg")]
    public void Filter_values_are_escaped(string value, string escaped) => Assert.Equal(escaped, LdapFilter.Escape(value));

    [Fact]
    public void Filters_are_filled_in_one_pass()
    {
        Assert.Equal(@"(&(uid=a\2a)(cn=a\2a))", LdapFilter.Format("(&(uid={0})(cn={0}))", "a*"));
        Assert.Equal("(|(member=cn={1})(memberUid=bob))", LdapFilter.Format("(|(member={0})(memberUid={1}))", "cn={1}", "bob"));
        Assert.Equal("(x={2})", LdapFilter.Format("(x={2})", "a"));
    }

    [Theory]
    [InlineData("cn=Ops,ou=Groups,dc=example,dc=org", "CN=ops, OU=groups, DC=example, DC=org", true)]
    [InlineData("ops", "cn=Ops,ou=Groups,dc=example,dc=org", true)]
    [InlineData("ops", "cn=ops-team,ou=Groups,dc=example,dc=org", false)]
    [InlineData("groups", "cn=ops,ou=Groups,dc=example,dc=org", false)]
    [InlineData("cn=ops,dc=example,dc=org", "cn=ops,ou=Groups,dc=example,dc=org", false)]
    [InlineData("Smith, Ops", @"cn=Smith\, Ops,dc=example,dc=org", true)]
    [InlineData("", "cn=ops,dc=example,dc=org", false)]
    public void Groups_match_by_dn_or_name(string configured, string groupDn, bool matches) =>
        Assert.Equal(matches, LdapFilter.GroupMatches(configured, groupDn));

    private TellTailFactory Server(params (string Key, string Value)[] ldap)
    {
        var settings = new Dictionary<string, string>
        {
            ["Auth:Ldap:Url"] = "ldaps://ldap.example.org",
            ["Auth:Ldap:SearchBase"] = "dc=example,dc=org",
        };
        foreach (var (key, value) in ldap)
        {
            settings[$"Auth:Ldap:{key}"] = value;
        }

        return Track(TellTailFactory.With(settings, services => services.AddSingleton<ILdapDirectory>(_directory)));
    }

    /// <summary>Settings as startup binds and checks them.</summary>
    private static LdapOptions Options(params (string Key, string Value)[] settings)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["SearchBase"] = "dc=example,dc=org" }
                .Concat(settings.Select(s => KeyValuePair.Create(s.Key, (string?)s.Value)))
                .GroupBy(s => s.Key)
                .Select(g => g.Last()))
            .Build();
        var options = configuration.Get<LdapOptions>()!;
        LdapAuthentication.Validate(options, AppContext.BaseDirectory);
        return options;
    }

    private TellTailFactory Track(TellTailFactory server)
    {
        _servers.Add(server);
        return server;
    }

    private static async Task<HttpResponseMessage> LoginRawAsync(TellTailFactory server, string userName, string password)
    {
        var client = server.CreateClient();
        client.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
        return await client.PostAsJsonAsync("/api/auth/login", new { userName, password }, Ct);
    }

    /// <summary>Signs in from a new browser; returns the status and the browser (with the cookie on success).</summary>
    private static async Task<(HttpStatusCode Status, HttpClient Browser)> LoginAsync(TellTailFactory server, string userName, string password)
    {
        var client = server.CreateClient();
        client.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
        var response = await client.PostAsJsonAsync("/api/auth/login", new { userName, password }, Ct);
        return (response.StatusCode, client);
    }

    /// <summary>Audit entries, newest first, as (action, actor type, actor name, details).</summary>
    private static async Task<List<(string, string, string?, string?)>> Audit(HttpClient admin, string query) =>
        [.. (await admin.GetFromJsonAsync<AuditEndpoints.AuditPage>($"/api/audit?{query}", Ct))!.Entries
            .Select(e => (e.Action, e.Actor.Type, e.Actor.Name, e.Details))];

    private static async Task<List<UserRow>> Users(HttpClient admin) => (await admin.GetFromJsonAsync<List<UserRow>>("/api/users", Ct))!;

    private sealed record AuthStateDto(bool Enabled, bool SetupRequired, UserDto? User, LdapDto? Ldap);

    private sealed record LdapDto(string DisplayName);

    private sealed record UserDto(string UserName, string? Role);

    private sealed record UserRow(string Id, string UserName, string? Role, bool Disabled, bool Sso, bool Ldap);
}
