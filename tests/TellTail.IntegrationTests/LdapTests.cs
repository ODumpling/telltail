using System.DirectoryServices.Protocols;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TellTail.Data.Users;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// LDAP sign-in against <see cref="FakeLdapDirectory"/>: provisioning, linking, role mapping, lockout, refusals, and how
/// it sits beside local passwords. <see cref="OpenLdapTests"/> runs the real client against a directory server.
/// </summary>
public sealed class LdapTests : IAsyncDisposable
{
    private const string Password = "directory password 1";

    /// <summary>A <c>mayBind</c> that lets every entry's password be checked.</summary>
    private static readonly Func<string, CancellationToken, Task<bool>> AnyEntry = (_, _) => Task.FromResult(true);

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
    public async Task Group_dns_are_stored_at_every_sign_in_and_kept_through_a_refused_one()
    {
        var server = Server(("AutoProvision", "true"), ("DefaultRole", "none"), ("Roles:Editor:0", "editors"));
        var admin = server.CreateAuthenticatedClient();
        _directory.Add("ines", Password, groups: ["cn=editors,ou=groups,dc=example,dc=org", "cn=ops,ou=groups,dc=example,dc=org"]);

        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(server, "ines", Password)).Status);
        var user = await Summary(admin, "ines");
        Assert.Equal(["cn=editors,ou=groups,dc=example,dc=org", "cn=ops,ou=groups,dc=example,dc=org"], user.Groups);
        Assert.Equal("LDAP", user.GroupsProvider);

        // Refused (no group grants a role): nothing it found is stored.
        _directory.SetGroups("ines", "cn=ops,ou=groups,dc=example,dc=org");
        Assert.Equal(HttpStatusCode.Forbidden, (await LoginAsync(server, "ines", Password)).Status);
        Assert.Equal(user.Groups, (await Summary(admin, "ines")).Groups);
    }

    [Fact]
    public async Task Over_a_thousand_groups_those_the_role_mapping_or_a_policy_lists_are_kept_first()
    {
        var server = Server(("AutoProvision", "true"), ("Roles:Editor:0", "cn=editors,ou=groups,dc=example,dc=org"));
        var admin = server.CreateAuthenticatedClient();
        (await admin.PostAsJsonAsync("/api/access-policies", new { name = "Contractors", groups = new[] { "contractors" } }, Ct)).EnsureSuccessStatusCode();
        var many = Enumerable.Range(0, 1200).Select(i => $"cn=g{i},ou=groups,dc=example,dc=org").ToList();
        _directory.Add(
            "jan",
            Password,
            groups: [.. many, "cn=editors,ou=groups,dc=example,dc=org", "cn=Contractors,ou=teams,dc=example,dc=org", "cn=" + new string('x', 600)]);

        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(server, "jan", Password)).Status);

        var groups = (await Summary(admin, "jan")).Groups;
        Assert.Equal(1000, groups.Count);
        Assert.Contains("cn=editors,ou=groups,dc=example,dc=org", groups);
        Assert.Contains("cn=Contractors,ou=teams,dc=example,dc=org", groups);
        Assert.Equal(many[..998], groups.Where(g => g.StartsWith("cn=g", StringComparison.Ordinal)));
        Assert.Equal("Editor", (await Summary(admin, "jan")).Role);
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

        var result = await directory.AuthenticateAsync("dana", Password, AnyEntry, Ct);

        Assert.Equal(LdapOutcome.Unavailable, result.Outcome);
    }

    [Fact]
    public async Task A_directory_that_never_answers_is_a_503_within_the_bound_and_caps_the_sign_ins_waiting_for_it()
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var accepted = new List<TcpClient>();
        var logs = new ListLoggerProvider();
        try
        {
            var server = Track(TellTailFactory.With(new Dictionary<string, string>
            {
                ["Auth:Ldap:Url"] = $"ldap://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}",
                ["Auth:Ldap:AllowUnencrypted"] = "true",
                ["Auth:Ldap:SearchBase"] = "dc=example,dc=org",
                ["Auth:Ldap:AutoProvision"] = "true",
                ["Auth:Ldap:Timeout"] = "00:00:01",
                ["Auth:Ldap:MaxConcurrentSignIns"] = "1",
            }, services => services.AddSingleton<ILoggerProvider>(logs)));
            var admin = server.CreateAuthenticatedClient();

            // The connection is accepted but no answer ever comes to the bind.
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var first = LoginAsync(server, "dana", Password);
            accepted.Add(await silent.AcceptTcpClientAsync(Ct));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await first).Status);
            var elapsed = clock.Elapsed;
            Assert.Equal(("auth.login", "anonymous", "dana", "LDAP: the directory is unavailable"), (await Audit(admin, "outcome=failure"))[0]);
            if (OperatingSystem.IsLinux())
            {
                // libldap's own timeouts, set from Timeout at startup, end the bind after Timeout and free its slot: the
                // next sign-in asks the directory again.
                Assert.InRange(elapsed, TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(2.5));
                var second = LoginAsync(server, "erin", Password);
                accepted.Add(await silent.AcceptTcpClientAsync(Ct));
                Assert.Equal(HttpStatusCode.ServiceUnavailable, (await second).Status);
                return;
            }

            // Elsewhere a bind isn't bounded by Timeout: the sign-in is given up after 3 × Timeout.
            Assert.InRange(elapsed, TimeSpan.FromSeconds(2.5), TimeSpan.FromSeconds(10));

            // Its thread still waits for the directory, so the one sign-in allowed to is taken: the next is a 503 at once.
            clock.Restart();
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await LoginAsync(server, "erin", Password)).Status);
            Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(2));
            Assert.False(silent.Pending());

            // Still waiting after twice the sign-in timeout: logged as an error.
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!logs.Messages.Any(m => m.Level == LogLevel.Error && m.Text.Contains("is still running after", StringComparison.Ordinal)))
            {
                Assert.True(DateTime.UtcNow < deadline, "The overrun wasn't logged.");
                await Task.Delay(100, Ct);
            }
        }
        finally
        {
            // Closing the connection ends the waiting bind.
            foreach (var client in accepted)
            {
                client.Dispose();
            }
        }
    }

    [Fact]
    public async Task StartTls_goes_to_the_configured_server()
    {
        // On Linux the client would send StartTLS to libldap's default server (ldap://localhost) unless connected first.
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var options = Options(("Url", $"ldap://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}"), ("StartTls", "true"), ("Timeout", "00:00:01"));
        var directory = new LdapDirectory(Microsoft.Extensions.Options.Options.Create(options), NullLogger<LdapDirectory>.Instance);

        var signIn = directory.AuthenticateAsync("dana", Password, AnyEntry, Ct);

        using var client = await silent.AcceptTcpClientAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(LdapOutcome.Unavailable, (await signIn).Outcome);
    }

    [Theory]
    [InlineData(49, LdapOutcome.WrongPassword)]
    [InlineData(-1, LdapOutcome.Unavailable)] // libldap: server down
    [InlineData(-5, LdapOutcome.Unavailable)] // libldap: timeout
    [InlineData(-11, LdapOutcome.Unavailable)] // libldap: connect error
    [InlineData(81, LdapOutcome.Unavailable)] // Windows: server down
    [InlineData(85, LdapOutcome.Unavailable)] // Windows: timeout
    [InlineData(91, LdapOutcome.Unavailable)] // Windows: connect error
    public void A_failed_user_bind_is_a_wrong_password_only_when_the_directory_says_invalid_credentials(int code, LdapOutcome outcome)
    {
        Assert.Equal(outcome, LdapDirectory.UserBindFailure(new LdapException(code)));

        // The directory's other answers (busy, unavailable, unwilling to perform, ...) come as this, without a code:
        // refused, without counting toward the lockout.
        Assert.Equal(LdapOutcome.Refused, LdapDirectory.UserBindFailure(new DirectoryOperationException("busy")));
    }

    [Fact]
    public async Task A_bind_the_directory_turns_down_without_judging_the_password_answers_as_wrong_but_never_locks_out()
    {
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();
        _directory.Add("tess", Password, alias: "tess@example.org");
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(server, "tess", Password)).Status);
        var wrong = await (await LoginRawAsync(server, "tess", "wrong password")).Content.ReadAsStringAsync(Ct);

        // The directory is busy: more refusals than the lockout allows wrong passwords, by either name.
        _directory.RefuseBinds = true;
        var binds = _directory.Binds;
        for (var attempt = 1; attempt <= 6; attempt++)
        {
            var refused = await LoginRawAsync(server, attempt % 2 == 0 ? "tess" : "tess@example.org", Password);
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
            Assert.Equal(wrong, await refused.Content.ReadAsStringAsync(Ct));
        }

        // Every attempt reached the bind (the directory refused it), none was stopped before it.
        Assert.Equal(binds + 6, _directory.Binds);

        Assert.Equal(("auth.login", "user", "tess", "LDAP: the directory refused the bind"), (await Audit(admin, "outcome=failure"))[0]);
        using (var scope = server.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<TellTailUser>>();
            Assert.Equal(1, (await users.FindByNameAsync("tess"))!.AccessFailedCount);
        }

        // Back to normal: not locked out.
        _directory.RefuseBinds = false;
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(server, "tess", Password)).Status);
    }

    [Fact]
    public async Task A_failing_check_before_the_bind_is_a_503_and_never_sends_the_password()
    {
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();
        _directory.Add("uma", Password);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(server, "uma", Password)).Status);

        // The check of the user (the metadata store) fails while the directory signs in.
        _directory.DuringMayBind = () => throw new InvalidOperationException("The metadata store is down.");
        var binds = _directory.Binds;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await LoginAsync(server, "uma", Password)).Status);
        Assert.Equal(binds, _directory.Binds);
        Assert.Equal(("auth.login", "user", "uma", "LDAP: the directory is unavailable"), (await Audit(admin, "outcome=failure"))[0]);

        _directory.DuringMayBind = null;
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(server, "uma", Password)).Status);
    }

    [Fact]
    public async Task A_user_disabled_while_the_directory_searches_is_refused_before_the_bind()
    {
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();
        _directory.Add("val", Password);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(server, "val", Password)).Status);
        var id = (await Users(admin)).Single(u => u.UserName == "val").Id;

        // Enabled when the sign-in starts, disabled by the time the entry is found.
        _directory.DuringMayBind = async () =>
            (await admin.PatchAsJsonAsync($"/api/users/{id}", new { disabled = true }, Ct)).EnsureSuccessStatusCode();
        var binds = _directory.Binds;
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(server, "val", Password)).Status);
        Assert.Equal(binds, _directory.Binds);
        Assert.Equal(
            ("auth.login", "user", "val", "LDAP: the user may not sign in (checked before the bind)"),
            (await Audit(admin, "outcome=failure"))[0]);
    }

    [Fact]
    public async Task The_real_client_refuses_a_password_holding_a_nul_and_an_empty_service_password()
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "\n");
            var options = Options(
                ("Url", $"ldap://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}"),
                ("AllowUnencrypted", "true"),
                ("BindDn", "cn=reader,dc=example,dc=org"),
                ("BindPasswordFile", file));
            var directory = new LdapDirectory(Microsoft.Extensions.Options.Options.Create(options), NullLogger<LdapDirectory>.Instance);

            await Assert.ThrowsAsync<ArgumentException>(() => directory.AuthenticateAsync("dana", "\0x", AnyEntry, Ct));

            // An emptied password file would be an anonymous bind: unavailable, without connecting.
            Assert.Equal(LdapOutcome.Unavailable, (await directory.AuthenticateAsync("dana", Password, AnyEntry, Ct)).Outcome);
            Assert.False(silent.Pending());
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task A_password_holding_a_nul_is_wrong_and_never_reaches_the_directory()
    {
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();
        _directory.Add("pat", Password);

        // The client library would send an empty password: an anonymous bind the directory accepts.
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(server, "pat", "\0x")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(server, "pat", "\0")).Status);

        Assert.Equal(0, _directory.Calls);
        Assert.Single(await Users(admin));
        Assert.Equal(("auth.login", "anonymous", "pat", "LDAP: password holds a NUL character"), (await Audit(admin, "outcome=failure"))[0]);
    }

    [Fact]
    public async Task Wrong_passwords_lock_the_user_out_whichever_of_its_names_is_typed()
    {
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();
        _directory.Add("quinn", Password, alias: "quinn@example.org");
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(server, "quinn", Password)).Status);

        for (var attempt = 1; attempt <= 5; attempt++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(server, attempt % 2 == 0 ? "quinn" : "quinn@example.org", "wrong password")).Status);
        }

        var calls = _directory.Calls;
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(server, "quinn", Password)).Status);
        Assert.Equal(calls, _directory.Calls);
        var failures = await Audit(admin, "outcome=failure");
        Assert.Equal(("auth.login", "user", "quinn", "LDAP: locked out after too many failed attempts"), failures[0]);
        Assert.Equal(("auth.login", "user", "quinn", "LDAP: wrong password; locked out after too many failed attempts"), failures[1]);
        Assert.Equal(("auth.login", "user", "quinn", "LDAP: wrong password"), failures[2]);

        // The other name is refused too, once the directory's search has said whose it is, with the same answer whether
        // the password is right or wrong, and the password is never sent to the directory.
        var binds = _directory.Binds;
        var right = await LoginRawAsync(server, "quinn@example.org", Password);
        var wrong = await LoginRawAsync(server, "quinn@example.org", "wrong password");
        Assert.Equal(binds, _directory.Binds);
        Assert.Equal(HttpStatusCode.Unauthorized, right.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        var body = await right.Content.ReadAsStringAsync(Ct);
        Assert.Contains("Too many failed sign-in attempts", body);
        Assert.Equal(body, await wrong.Content.ReadAsStringAsync(Ct));
        Assert.All(
            (await Audit(admin, "outcome=failure")).Take(2),
            entry => Assert.Equal(("auth.login", "user", "quinn", "LDAP: locked out after too many failed attempts"), entry));
    }

    [Fact]
    public async Task A_disabled_user_reached_by_another_name_answers_the_same_for_any_password()
    {
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();
        _directory.Add("rae", Password, alias: "rae@example.org");
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(server, "rae", Password)).Status);
        var id = (await Users(admin)).Single(u => u.UserName == "rae").Id;
        (await admin.PatchAsJsonAsync($"/api/users/{id}", new { disabled = true }, Ct)).EnsureSuccessStatusCode();

        var binds = _directory.Binds;
        var right = await LoginRawAsync(server, "rae@example.org", Password);
        var wrong = await LoginRawAsync(server, "rae@example.org", "wrong password");

        // The password never reached the directory.
        Assert.Equal(binds, _directory.Binds);
        Assert.Equal(HttpStatusCode.Unauthorized, right.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        var body = await right.Content.ReadAsStringAsync(Ct);
        Assert.Contains("Invalid user name or password", body);
        Assert.Equal(body, await wrong.Content.ReadAsStringAsync(Ct));
        Assert.All(
            (await Audit(admin, "outcome=failure")).Take(2),
            entry => Assert.Equal(("auth.login", "user", "rae", "LDAP: the user is disabled"), entry));

        // A disabled user's wrong passwords don't count toward a lockout.
        using var scope = server.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<TellTailUser>>();
        Assert.Equal(0, (await users.FindByNameAsync("rae"))!.AccessFailedCount);
    }

    [Fact]
    public async Task Linking_needs_the_directory_user_name_as_its_only_value()
    {
        var server = Server(("LinkLocalUsers", "true"));
        var admin = server.CreateAuthenticatedClient();
        (await admin.PostAsJsonAsync("/api/users", new { userName = "sam", password = TellTailFactory.AdminPassword, role = "Editor" }, Ct))
            .EnsureSuccessStatusCode();

        // uid: sam and uid: mallory: not sam's account for certain.
        _directory.Add("sam", Password, userNames: ["sam", "mallory"]);
        Assert.Equal(HttpStatusCode.Forbidden, (await LoginAsync(server, "sam", Password)).Status);

        // Nor one whose only value is sam with a space, or sam only once case is ignored beyond ASCII (ı upper-cases to I).
        _directory.Add("sam", Password, userNames: [" sam"]);
        Assert.Equal(HttpStatusCode.Forbidden, (await LoginAsync(server, "sam", Password)).Status);
        _directory.Add("sam", Password, userNames: ["SAM"]);
        (await admin.PostAsJsonAsync("/api/users", new { userName = "kit", password = TellTailFactory.AdminPassword, role = "Editor" }, Ct))
            .EnsureSuccessStatusCode();
        _directory.Add("kit", Password, userNames: ["kıt"]);
        Assert.Equal(HttpStatusCode.Forbidden, (await LoginAsync(server, "kit", Password)).Status);
        Assert.DoesNotContain(await Users(admin), u => u.Ldap);

        // Its only value, ignoring ASCII case: linked.
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(server, "sam", Password)).Status);
        Assert.True(Assert.Single(await Users(admin), u => u.UserName == "sam").Ldap);
    }

    [Fact]
    public async Task Linking_needs_the_directory_user_name_as_is_and_never_takes_an_admin()
    {
        var server = Server(("LinkLocalUsers", "true"), ("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();
        (await admin.PostAsJsonAsync("/api/users", new { userName = "svc", password = TellTailFactory.AdminPassword, role = "Editor" }, Ct))
            .EnsureSuccessStatusCode();

        // A computer account's name, SVC$, would be svc once cleaned up for a new user name: it doesn't link to svc.
        _directory.Add("SVC$", Password);
        Assert.Equal(HttpStatusCode.Forbidden, (await LoginAsync(server, "SVC$", Password)).Status);
        _directory.Add("ADMIN$", Password);
        Assert.Equal(HttpStatusCode.Forbidden, (await LoginAsync(server, "ADMIN$", Password)).Status);
        Assert.Equal(
            ("auth.login", "user", "admin", "LDAP: a user with that name exists and isn't linked to this directory account"),
            (await Audit(admin, "outcome=failure"))[0]);

        // A directory account named admin: the local Admin keeps their password, which never goes to the directory.
        _directory.Add("admin", Password);
        var calls = _directory.Calls;
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(server, "ADMIN", Password)).Status);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(server, TellTailFactory.AdminUserName, TellTailFactory.AdminPassword)).Status);
        Assert.Equal(calls, _directory.Calls);

        // Reached by another name, that account is still refused rather than linked to the Admin.
        _directory.Add("admin", Password, alias: "admin@example.org");
        Assert.Equal(HttpStatusCode.Forbidden, (await LoginAsync(server, "admin@example.org", Password)).Status);

        var users = await Users(admin);
        Assert.DoesNotContain(users, u => u.Ldap);
        Assert.Equal(2, users.Count);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(server, "svc", TellTailFactory.AdminPassword)).Status);
    }

    [Fact]
    public void Roles_mapped_by_group_name_are_reported()
    {
        var options = Options(
            ("Url", "ldaps://ldap.example.org"),
            ("Roles:Admin:0", "TellTail Admins"),
            ("Roles:Editor:0", "cn=editors,ou=groups,dc=example,dc=org"),
            ("Roles:Viewer:0", "cn=viewers,ou=groups,dc=example,dc=org"),
            ("Roles:Viewer:1", "everyone"));

        Assert.Equal(["Admin", "Viewer"], LdapAuthentication.RolesMappedByName(options));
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
    [InlineData("Timeout", "00:00:00", "must be at least 1 millisecond")]
    [InlineData("Timeout", "00:00:00.0000001", "must be at least 1 millisecond")]
    [InlineData("MaxConcurrentSignIns", "0", "must be at least 1")]
    [InlineData("UserFilter", "(&(objectClass=user)(sAMAccountName={0})", "has a '(' without its ')'")]
    [InlineData("UserFilter", "sAMAccountName={0}", "must be wrapped in parentheses")]
    [InlineData("UserFilter", "(uid={0}))(cn=*)", "more than one top-level filter")]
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
            var options = Options(
                ("Url", "ldap://[::1]"),
                ("StartTls", "true"),
                ("BindDn", "cn=reader"),
                ("BindPasswordFile", file),
                ("DefaultRole", " editor "),
                ("UserFilter", " (uid={0}) "),
                ("GroupFilter", "\t(member={0})\n"));

            Assert.Equal("s3cret", options.ReadBindPassword());
            Assert.Equal("(uid={0})", options.UserFilter);
            Assert.Equal("(member={0})", options.GroupFilter);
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
    [InlineData("Smith, Ops", @"cn=Smith\2C Ops,dc=example,dc=org", true)]
    [InlineData(@"cn=Smith\, Ops,dc=example,dc=org", @"CN=smith\2c ops, DC=example, DC=org", true)]
    [InlineData(@"cn=J\C3\B6rg,dc=example,dc=org", "cn=jörg,dc=example,dc=org", true)]
    [InlineData(@"cn=a\,dc=example", "cn=a,dc=example", false)]
    [InlineData("", "cn=ops,dc=example,dc=org", false)]
    [InlineData(@"cn=a\\ ,dc=example", @"cn=a\\,dc=example", true)] // an escaped backslash, then a space to trim
    [InlineData(@"cn=a\ ,dc=example", "cn=a,dc=example", false)] // an escaped space, kept
    [InlineData(@"cn=a\\\ ,dc=example", @"cn=a\\,dc=example", false)]
    [InlineData(@"cn=\C3\28,dc=example", @"cn=\FF\28,dc=example", false)] // invalid UTF-8 doesn't decode to the same U+FFFD
    [InlineData(@"cn=\C3\28,dc=example", @"CN=\c3\28, DC=example", true)]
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

    private static async Task<UserEndpoints.UserSummary> Summary(HttpClient admin, string userName) =>
        (await admin.GetFromJsonAsync<List<UserEndpoints.UserSummary>>("/api/users", Ct))!.Single(u => u.UserName == userName);

    private static async Task<List<UserRow>> Users(HttpClient admin) => (await admin.GetFromJsonAsync<List<UserRow>>("/api/users", Ct))!;

    private sealed record AuthStateDto(bool Enabled, bool SetupRequired, UserDto? User, LdapDto? Ldap);

    private sealed record LdapDto(string DisplayName);

    private sealed record UserDto(string UserName, string? Role);

    private sealed record UserRow(string Id, string UserName, string? Role, bool Disabled, bool Sso, bool Ldap);
}
