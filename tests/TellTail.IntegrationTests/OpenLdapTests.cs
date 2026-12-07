using System.DirectoryServices.Protocols;
using System.Net;
using System.Net.Http.Json;
using Docker.DotNet.Models;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// LDAP sign-in with the real client (<see cref="LdapDirectory"/>) against an OpenLDAP container: service bind, user
/// search, group search, user bind. Skipped when Docker isn't available.
/// </summary>
public sealed class OpenLdapTests : IAsyncDisposable
{
    private const string BaseDn = "dc=example,dc=org";
    private const string AdminDn = $"cn=admin,{BaseDn}";
    private const string AdminPassword = "ldap-admin-password";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IContainer? _openLdap;

    private TellTailFactory? _server;

    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        if (_openLdap is not null)
        {
            await _openLdap.DisposeAsync();
        }

        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task Signs_in_with_a_directory_account_and_maps_its_group_to_a_role()
    {
        var url = await StartOpenLdapAsync();
        await SeedAsync(url);
        _server = TellTailFactory.With(new Dictionary<string, string>
        {
            ["Auth:Ldap:Url"] = url,
            ["Auth:Ldap:AllowUnencrypted"] = "true",
            ["Auth:Ldap:BindDn"] = AdminDn,
            ["Auth:Ldap:BindPassword"] = AdminPassword,
            ["Auth:Ldap:SearchBase"] = $"ou=people,{BaseDn}",
            ["Auth:Ldap:GroupSearchBase"] = $"ou=groups,{BaseDn}",
            ["Auth:Ldap:GroupFilter"] = "(member={0})",
            ["Auth:Ldap:AutoProvision"] = "true",
            ["Auth:Ldap:Roles:Editor:0"] = "telltail-editors",
        });
        _server.CreateAuthenticatedClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync("dana", "wrong password")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync("*", "dana-password-1")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync("nobody", "dana-password-1")).StatusCode);

        var signedIn = await LoginAsync("dana", "dana-password-1");
        Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
        Assert.Equal(new UserDto("dana", "Editor"), await signedIn.Content.ReadFromJsonAsync<UserDto>(Ct));
    }

    [Fact]
    public async Task StartTls_reaches_the_configured_server_and_checks_its_certificate()
    {
        // The image offers StartTLS with a certificate from its own CA, which this machine doesn't trust.
        var url = await StartOpenLdapAsync();
        await SeedAsync(url);
        var options = new LdapOptions { Url = url, StartTls = true, BindDn = AdminDn, BindPassword = AdminPassword, SearchBase = $"ou=people,{BaseDn}" };
        LdapAuthentication.Validate(options, AppContext.BaseDirectory);
        var logs = new ListLoggerProvider();
        using var loggers = LoggerFactory.Create(b => b.AddProvider(logs));
        var directory = new LdapDirectory(Microsoft.Extensions.Options.Options.Create(options), loggers.CreateLogger<LdapDirectory>());

        Assert.Equal(LdapOutcome.Unavailable, (await directory.AuthenticateAsync("dana", "dana-password-1", (_, _) => Task.FromResult(true), Ct)).Outcome);

        // Given up at StartTLS, which went to this server (slapd logs the request: the StartTLS extended operation's OID),
        // not to libldap's default one.
        Assert.Contains(logs.Messages, m => m.Text.Contains($"failed to start TLS at {options.Server.Authority}", StringComparison.Ordinal));
        const string startTls = "oid=1.3.6.1.4.1.1466.20037";
        Assert.Contains(startTls, await ReadLogAsync(log => log.Contains(startTls, StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_real_client_asks_whether_the_entry_may_sign_in_before_binding_as_it()
    {
        var url = await StartOpenLdapAsync();
        await SeedAsync(url);
        var options = new LdapOptions { Url = url, AllowUnencrypted = true, BindDn = AdminDn, BindPassword = AdminPassword, SearchBase = $"ou=people,{BaseDn}" };
        LdapAuthentication.Validate(options, AppContext.BaseDirectory);
        using var loggers = LoggerFactory.Create(_ => { });
        var directory = new LdapDirectory(Microsoft.Extensions.Options.Options.Create(options), loggers.CreateLogger<LdapDirectory>());

        string? seen = null;
        var refused = await directory.AuthenticateAsync(
            "dana",
            "dana-password-1",
            (id, _) =>
            {
                seen = id;
                return Task.FromResult(false);
            },
            Ct);
        Assert.Equal(LdapOutcome.NotAllowed, refused.Outcome);
        Assert.NotNull(seen);
        Assert.StartsWith("entryUUID:", seen, StringComparison.Ordinal);
        Assert.Equal(seen, refused.Id);

        // slapd logged the search for the user (so the log has caught up with this sign-in), and a moment later still no
        // bind as the user: the password was never sent.
        const string userBind = $"BIND dn=\"uid=dana,ou=people,{BaseDn}\"";
        const string userSearch = "filter=\"(uid=dana)\"";
        Assert.Contains(userSearch, await ReadLogAsync(log => log.Contains(userSearch, StringComparison.Ordinal)), StringComparison.Ordinal);
        await Task.Delay(TimeSpan.FromSeconds(1), Ct);
        Assert.DoesNotContain(userBind, await ReadLogAsync(_ => true), StringComparison.Ordinal);

        var signedIn = await directory.AuthenticateAsync("dana", "dana-password-1", (_, _) => Task.FromResult(true), Ct);
        Assert.Equal(LdapOutcome.Success, signedIn.Outcome);
        Assert.Equal(seen, signedIn.Entry!.Id);
        Assert.Contains(userBind, await ReadLogAsync(log => log.Contains(userBind, StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    /// <summary>
    /// The container's log once <paramref name="done"/> holds for it, or after 5 seconds: Docker copies slapd's output to
    /// the container log asynchronously.
    /// </summary>
    private async Task<string> ReadLogAsync(Func<string, bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            var (stdout, stderr) = await _openLdap!.GetLogsAsync(ct: Ct);
            var log = stdout + stderr;
            if (done(log) || DateTime.UtcNow >= deadline)
            {
                return log;
            }

            await Task.Delay(200, Ct);
        }
    }

    /// <summary>
    /// Starts the OpenLDAP container (skipping the test without Docker) and returns its <c>ldap://</c> URL. The image is
    /// osixia/openldap: unmaintained, but nothing as simple is; its slapd hangs at startup under a very high open-files
    /// limit (as some CI runners' Docker sets), so the limit is lowered. On first start the image runs a setup slapd on
    /// port 389 that writes nothing to the container log (no <c>-d</c>), stops it, then runs the real one with <c>-d</c>:
    /// only that one prints "slapd starting". Waiting for the port alone lets the tests' operations reach the setup slapd,
    /// and then they never show in the log the tests read.
    /// </summary>
    private async Task<string> StartOpenLdapAsync()
    {
        try
        {
            // LDAP_TLS_VERIFY_CLIENT: no client certificate asked for, so a failed StartTLS can only be the server certificate's check.
            _openLdap = new ContainerBuilder("osixia/openldap:1.5.0")
                .WithEnvironment("LDAP_ORGANISATION", "Example")
                .WithEnvironment("LDAP_DOMAIN", "example.org")
                .WithEnvironment("LDAP_ADMIN_PASSWORD", AdminPassword)
                .WithEnvironment("LDAP_TLS_VERIFY_CLIENT", "never")
                .WithEnvironment("LDAP_LOG_LEVEL", "256") // stats: each operation, with extended operations' OIDs
                .WithCreateParameterModifier(p => (p.HostConfig ??= new HostConfig()).Ulimits = [new Ulimit { Name = "nofile", Soft = 1024, Hard = 1024 }])
                .WithPortBinding(389, assignRandomHostPort: true)
                .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("slapd starting").UntilInternalTcpPortIsAvailable(389))
                .Build();
            await _openLdap.StartAsync(Ct);
        }
        catch (DockerUnavailableException)
        {
            Assert.Skip("Docker is not available.");
        }

        return $"ldap://{_openLdap.Hostname}:{_openLdap.GetMappedPublicPort(389)}";
    }

    private async Task<HttpResponseMessage> LoginAsync(string userName, string password)
    {
        var client = _server!.CreateClient();
        client.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
        return await client.PostAsJsonAsync("/api/auth/login", new { userName, password }, Ct);
    }

    /// <summary>Adds a user and a group with them as a member, as the directory's admin (retrying while slapd finishes starting).</summary>
    private static async Task SeedAsync(string url)
    {
        var uri = new Uri(url);
        DirectoryRequest[] requests =
        [
            new AddRequest($"ou=people,{BaseDn}", new DirectoryAttribute("objectClass", "organizationalUnit"), new DirectoryAttribute("ou", "people")),
            new AddRequest($"ou=groups,{BaseDn}", new DirectoryAttribute("objectClass", "organizationalUnit"), new DirectoryAttribute("ou", "groups")),
            new AddRequest(
                $"uid=dana,ou=people,{BaseDn}",
                new DirectoryAttribute("objectClass", "inetOrgPerson"),
                new DirectoryAttribute("uid", "dana"),
                new DirectoryAttribute("cn", "Dana Scully"),
                new DirectoryAttribute("sn", "Scully"),
                new DirectoryAttribute("mail", "dana@example.org"),
                new DirectoryAttribute("userPassword", "dana-password-1")),
            new AddRequest(
                $"cn=telltail-editors,ou=groups,{BaseDn}",
                new DirectoryAttribute("objectClass", "groupOfNames"),
                new DirectoryAttribute("cn", "telltail-editors"),
                new DirectoryAttribute("member", $"uid=dana,ou=people,{BaseDn}")),
        ];

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var connection = new LdapConnection(new LdapDirectoryIdentifier(uri.Host, uri.Port)) { AuthType = AuthType.Basic };
                connection.SessionOptions.ProtocolVersion = 3;
                connection.Bind(new NetworkCredential(AdminDn, AdminPassword));
                foreach (var request in requests)
                {
                    try
                    {
                        connection.SendRequest(request);
                    }
                    catch (DirectoryOperationException e) when (e.Response?.ResultCode == ResultCode.EntryAlreadyExists)
                    {
                        // Added by an earlier attempt.
                    }
                }

                return;
            }
            catch (LdapException) when (attempt < 30)
            {
                // slapd may not take connections yet.
                await Task.Delay(TimeSpan.FromSeconds(1), Ct);
            }
        }
    }

    private sealed record UserDto(string UserName, string? Role);
}
