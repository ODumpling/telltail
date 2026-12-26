using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Data.Audit;
using TellTail.Data.Tenants;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// The super-admins' SAML single sign-on (<c>Tenants:Console:Saml</c>) against <see cref="FakeSamlIdp"/>: who it lets in and
/// makes, what they can't do, and that no tenant's identity provider, assertion or sign-in gets anyone in at the console.
/// </summary>
public sealed class ConsoleSamlTests : IAsyncDisposable
{
    private const string Group = "telltail-super";
    private const string BaseUrl = $"http://{Tenancy.ConsoleHost}";
    private const string AcsUrl = $"{BaseUrl}/api/console/saml/acs";
    private const string EntityId = $"{BaseUrl}/api/console/saml/metadata";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeSamlIdp _idp = new();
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
    public async Task A_group_member_is_made_a_super_admin_of_their_own_and_signed_in()
    {
        var server = Server();
        await server.ConsoleAsync();
        var anonymous = server.At(Tenancy.ConsoleHost);
        var console = (await anonymous.GetFromJsonAsync<JsonElement>("/api/auth/state", Ct)).GetProperty("console");
        Assert.Equal(
            [("Corp SAML", "/api/console/saml/login")],
            console.GetProperty("sso").EnumerateArray().Select(s => (s.GetProperty("displayName").GetString(), s.GetProperty("loginUrl").GetString())));
        Assert.False(console.GetProperty("noSuperAdmins").GetBoolean());

        // A password super-admin of the same name is never linked to: the new one is dana@corp.test-2.
        var registry = server.Services.GetRequiredService<TenantRegistry>();
        await registry.AddSuperAdminAsync("dana@corp.test", "a long enough password", Ct);
        var (browser, done) = await SignInAsync(server, id => Person(id, "n-dana", "dana@corp.test", "other", Group), returnUrl: "/tenants/super-admins?x=1");
        Assert.Equal("/tenants/super-admins?x=1", done.Headers.Location!.OriginalString);
        var cookie = Assert.Single(done.Headers.GetValues("Set-Cookie"), c => c.StartsWith(SuperAdminAuthentication.CookieName + "=", StringComparison.Ordinal));
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/tenants", Ct)).StatusCode);
        var user = (await browser.GetFromJsonAsync<JsonElement>("/api/auth/state", Ct)).GetProperty("console").GetProperty("user");
        Assert.Equal(("dana@corp.test-2", true), (user.GetProperty("userName").GetString(), user.GetProperty("external").GetBoolean()));

        // Again, with another email: the same super-admin, by its identity alone.
        await SignInAsync(server, id => Person(id, "n-dana", "dana.lee@corp.test", Group));
        var dana = Assert.Single(await registry.ListSuperAdminsAsync(Ct), a => a.External);
        Assert.Equal(("dana@corp.test-2", $"saml:{FakeSamlIdp.EntityId}", "n-dana"), (dana.UserName, dana.ExternalIssuer, dana.ExternalSubject));
        Assert.Equal(2, (await registry.ListSuperAdminsAsync(Ct)).Count);

        // No password signs them in.
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("/api/console/session", new { userName = "dana@corp.test-2", password = "" }, Ct)).StatusCode);

        // Places outside the console's pages to go back to end at its home.
        foreach (var offSite in new[] { "//evil.test/x", "https://evil.test", "/events", "/tenants/../events", "/tenants/%2e%2E/api/tenants" })
        {
            Assert.Equal("/tenants", (await SignInAsync(server, id => Person(id, "n-dana", null, Group), returnUrl: offSite)).Response.Headers.Location!.OriginalString);
        }

        var log = await LogAsync(server);
        Assert.Contains((TenantAuditActions.SuperAdminCreate, AuditActorType.System, "SAML single sign-on", AuditOutcome.Success, "SAML single sign-on"), log);
        Assert.Contains((TenantAuditActions.SignIn, AuditActorType.User, "dana@corp.test-2", AuditOutcome.Success, "SAML single sign-on"), log);
        Assert.Single(log, e => e.Action == TenantAuditActions.SuperAdminCreate);
    }

    [Fact]
    public async Task New_super_admins_are_named_from_the_user_name_attribute_or_the_name_id()
    {
        var server = Server(("Saml:UserNameAttribute", "uid"));
        await SignInAsync(server, id => Person(id, "n-1", "erin@corp.test", Group) with { Attributes = new() { ["uid"] = ["erin"], ["email"] = ["erin@corp.test"], ["groups"] = [Group] } });
        await SignInAsync(server, id => Person(id, "frank-id", null, Group));
        Assert.Equal(["erin", "frank-id"], (await server.Services.GetRequiredService<TenantRegistry>().ListSuperAdminsAsync(Ct)).Select(a => a.UserName));
    }

    [Fact]
    public async Task Outside_the_super_admin_groups_it_is_refused_and_a_session_from_before_ends()
    {
        var server = Server();
        var (browser, _) = await SignInAsync(server, id => Person(id, "n-dana", "dana@corp.test", Group));
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/tenants", Ct)).StatusCode);

        // Left the group: refused, and let out.
        var (_, refused) = await SignInAsync(server, id => Person(id, "n-dana", "dana@corp.test", "other"));
        Assert.Equal("/login?error=denied", refused.Headers.Location!.OriginalString);
        Assert.False(refused.Headers.TryGetValues("Set-Cookie", out var cookies) && cookies.Any(c => c.StartsWith(SuperAdminAuthentication.CookieName + "=", StringComparison.Ordinal)));
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/tenants", Ct)).StatusCode);

        // Never in one: nobody is made. Nor for an identity provider that left the groups out for being too many.
        (_, refused) = await SignInAsync(server, id => Person(id, "n-eve", "eve@corp.test"));
        Assert.Equal("/login?error=denied", refused.Headers.Location!.OriginalString);
        var overage = new Dictionary<string, string[]> { ["email"] = ["fay@corp.test"], ["http://schemas.microsoft.com/claims/groups.link"] = ["https://graph.test/x"] };
        (_, refused) = await SignInAsync(server, id => Person(id, "n-fay", null) with { Attributes = overage });
        Assert.Equal("/login?error=denied", refused.Headers.Location!.OriginalString);
        Assert.Equal(["dana@corp.test"], (await server.Services.GetRequiredService<TenantRegistry>().ListSuperAdminsAsync(Ct)).Select(a => a.UserName));

        var log = await LogAsync(server);
        Assert.Contains((TenantAuditActions.SignIn, AuditActorType.User, "dana@corp.test", AuditOutcome.Failure, "SAML single sign-on refused: not in a super-admin group"), log);
        Assert.Contains((TenantAuditActions.SignIn, AuditActorType.Anonymous, "eve@corp.test", AuditOutcome.Failure, "SAML single sign-on refused: not in a super-admin group"), log);
        Assert.Contains(log, e => e.Name == "fay@corp.test" && e.Details!.StartsWith("SAML single sign-on refused: the identity provider left the groups out", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Its_super_admins_have_no_password_access_tokens_or_two_factor_sign_in_even_where_that_is_required()
    {
        var server = Server(("RequireTwoFactor", "true"));
        var root = await server.SuperAdminAsync();
        var (browser, done) = await SignInAsync(server, id => Person(id, "n-dana", "dana@corp.test", Group));
        Assert.Equal("/tenants", done.Headers.Location!.OriginalString);
        var dana = (await server.Services.GetRequiredService<TenantRegistry>().ListSuperAdminsAsync(Ct)).Single(a => a.External);

        // Two-factor sign-in isn't theirs to set up: their identity provider asks for its own. Nothing waits on it.
        var user = (await browser.GetFromJsonAsync<JsonElement>("/api/auth/state", Ct)).GetProperty("console").GetProperty("user");
        Assert.Equal((false, false), (user.GetProperty("twoFactor").GetBoolean(), user.GetProperty("twoFactorSetupRequired").GetBoolean()));
        var rootUser = (await root.GetFromJsonAsync<JsonElement>("/api/auth/state", Ct)).GetProperty("console").GetProperty("user");
        Assert.True(rootUser.GetProperty("twoFactorSetupRequired").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/tenants", Ct)).StatusCode);
        var setup = await browser.GetAsync("/api/console/two-factor/setup", Ct);
        Assert.Equal(HttpStatusCode.Forbidden, setup.StatusCode);
        Assert.Equal("You sign in with single sign-on", (await setup.JsonAsync()).GetProperty("title").GetString());

        browser.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.PostAsJsonAsync("/api/console/tokens", new { name = "ci" }, Ct)).StatusCode);

        // Nor can anyone give them a password (a super-admin, or the server's command).
        var (_, external, _) = await server.Services.GetRequiredService<TenantRegistry>().SetPasswordAsync(dana.Id, "a long enough password", Ct);
        Assert.True(external);
    }

    [Fact]
    public async Task No_tenants_identity_provider_assertion_or_sign_in_gets_anyone_in_at_the_console()
    {
        // The default tenant signs its users in with an identity provider of its own; the console with the console's.
        var tenantIdp = new FakeSamlIdp();
        var server = Server(
            [
                ("Auth:Saml:IdpSsoUrl", FakeSamlIdp.SsoUrl),
                ("Auth:Saml:IdpEntityId", FakeSamlIdp.EntityId),
                ("Auth:Saml:IdpCertificate", tenantIdp.CertificatePem),
                ("Auth:Saml:BaseUrl", FakeSamlIdp.BaseUrl),
                ("Auth:Saml:AutoProvision", "true"),
            ],
            console: []);
        var admin = server.CreateAuthenticatedClient();
        await server.ConsoleAsync();
        var registry = server.Services.GetRequiredService<TenantRegistry>();

        // Each has its own routes alone.
        var console = server.At(Tenancy.ConsoleHost);
        var tenant = server.At("localhost");
        foreach (var (client, path) in new[] { (console, "/api/auth/saml/login"), (console, "/api/auth/saml/metadata"), (tenant, "/api/console/saml/login"), (tenant, "/api/console/saml/metadata") })
        {
            Assert.True((await client.GetAsync(path, Ct)).StatusCode == HttpStatusCode.NotFound, path);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await tenant.PostAsync("/api/console/saml/acs", Form("x"), Ct)).StatusCode);

        // The tenant's identity provider's assertion, for the console: its signature isn't the console's identity provider's.
        await AssertRefusedAsync(server, id => tenantIdp.Respond(Person(id, "n-dana", null, Group)), "invalid or missing signature");

        // The console's identity provider's assertion, meant for the tenant: not for the console.
        await AssertRefusedAsync(
            server,
            id => _idp.Respond(Person(id, "n-dana", null, Group) with { Audience = FakeSamlIdp.SpEntityId, Recipient = FakeSamlIdp.AcsUrl, Destination = FakeSamlIdp.AcsUrl }),
            "wrong audience");
        await AssertRefusedAsync(
            server, id => _idp.Respond(Person(id, "n-dana", null, Group) with { Recipient = FakeSamlIdp.AcsUrl, Destination = FakeSamlIdp.AcsUrl }), "wrong destination");
        // Without a destination (the identity provider leaves it out of an unsigned response), the recipient alone refuses it.
        await AssertRefusedAsync(
            server, id => _idp.Respond(Person(id, "n-dana", null, Group) with { Recipient = FakeSamlIdp.AcsUrl, Destination = null }), "no valid subject confirmation (wrong recipient, request or time)");

        // A sign-in the tenant validated, finished at the console: its ticket can't be read there (another key ring and
        // purpose). A ticket read but in a browser without its state cookie would be audited as such: none is.
        const string NotStarted = "this browser didn't start the sign-in";
        var tenantBrowser = Browser(server, "localhost");
        var start = await tenantBrowser.GetAsync("/api/auth/saml/login?redirect=/events", Ct);
        var requestId = FakeSamlIdp.ReadRequest(start.Headers.Location!).Id;
        var tenantAcs = await tenantBrowser.PostAsync(
            "/api/auth/saml/acs", Form(FakeSamlIdp.Encode(tenantIdp.Respond(new FakeSamlIdp.Assertion { RequestId = requestId, NameId = "n-dana", Attributes = new() { ["groups"] = [Group] } }))), Ct);
        Assert.Equal(HttpStatusCode.SeeOther, tenantAcs.StatusCode);
        var ticket = Query(tenantAcs);
        var (consoleBrowser, _, _) = await StartAsync(server);
        Assert.Equal("/login?error=failed", (await consoleBrowser.GetAsync($"/api/console/saml/complete{ticket}", Ct)).Headers.Location!.OriginalString);
        Assert.Empty(await registry.ListSuperAdminsAsync(Ct));
        Assert.DoesNotContain(await LogAsync(server), e => e.Details?.Contains(NotStarted, StringComparison.Ordinal) == true);

        // And the other way round: the console's ticket at the tenant's.
        var (browser, consoleRequest, _) = await StartAsync(server);
        var consoleAcs = await browser.PostAsync("/api/console/saml/acs", Form(FakeSamlIdp.Encode(_idp.Respond(Person(consoleRequest, "n-dana", null, Group)))), Ct);
        Assert.Equal(HttpStatusCode.SeeOther, consoleAcs.StatusCode);
        var tenantStart = await tenantBrowser.GetAsync("/api/auth/saml/login?redirect=/events", Ct);
        Assert.Equal(HttpStatusCode.Redirect, tenantStart.StatusCode);
        Assert.Equal("/login?error=failed", (await tenantBrowser.GetAsync($"/api/auth/saml/complete{Query(consoleAcs)}", Ct)).Headers.Location!.OriginalString);
        var users = await admin.GetFromJsonAsync<JsonElement>("/api/users", Ct);
        Assert.Equal([TellTailFactory.AdminUserName], users.EnumerateArray().Select(u => u.GetProperty("userName").GetString()));
        var tenantLog = (await admin.GetFromJsonAsync<AuditEndpoints.AuditPage>("/api/audit", Ct))!.Entries;
        Assert.DoesNotContain(tenantLog, e => e.Details?.Contains(NotStarted, StringComparison.Ordinal) == true);

        // The tenant still signs its own in, and the console its own.
        Assert.Equal("/tenants", (await CompleteAsync(browser, consoleAcs)).Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Each_response_and_sign_in_is_used_once_and_only_in_the_browser_that_started_it()
    {
        var server = Server();
        var (browser, requestId, state) = await StartAsync(server);
        var response = FakeSamlIdp.Encode(_idp.Respond(Person(requestId, "n-dana", null, Group)));
        var acs = await browser.PostAsync("/api/console/saml/acs", Form(response), Ct);
        Assert.Equal(HttpStatusCode.SeeOther, acs.StatusCode);

        // Posted again: replayed.
        var replayed = await browser.PostAsync("/api/console/saml/acs", Form(response), Ct);
        Assert.Equal("/login?error=failed", replayed.Headers.Location!.OriginalString);

        // Its ticket in another browser, which didn't start the sign-in: refused.
        var other = Browser(server);
        Assert.Equal("/login?error=failed", (await other.GetAsync(acs.Headers.Location, Ct)).Headers.Location!.OriginalString);

        // In this one, with its state cookie, once; that cookie again, with the same ticket: refused.
        Assert.Equal("/tenants", (await browser.GetAsync(acs.Headers.Location, Ct)).Headers.Location!.OriginalString);
        var again = Browser(server, cookies: false);
        again.DefaultRequestHeaders.Add("Cookie", state);
        Assert.Equal("/login?error=failed", (await again.GetAsync(acs.Headers.Location, Ct)).Headers.Location!.OriginalString);

        var log = await LogAsync(server);
        Assert.Contains(log, e => e.Details == "SAML single sign-on refused: the assertion was used before (replayed)");
        Assert.Contains(log, e => e.Details == "SAML single sign-on refused: this browser didn't start the sign-in (no matching state cookie)");
        Assert.Contains(log, e => e.Details == "SAML single sign-on refused: the sign-in request was used before");
        Assert.Single(await server.Services.GetRequiredService<TenantRegistry>().ListSuperAdminsAsync(Ct));
    }

    [Fact]
    public async Task The_assertion_consumer_alone_takes_a_post_without_the_csrf_header_and_every_endpoint_is_anonymous()
    {
        var server = Server();
        var root = await server.SuperAdminAsync();
        var cookie = string.Join("; ", (await server.At(Tenancy.ConsoleHost, cookies: false).PostAsJsonAsync(
            "/api/console/session", new { userName = Tenancy.SuperAdmin, password = Tenancy.SuperAdminPassword }, Ct)).Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]));

        // The identity provider's page posts it, with the console's cookies but no header: refused as a response, not as a forgery.
        var post = Browser(server, cookies: false);
        post.DefaultRequestHeaders.Add("Cookie", cookie);
        var acs = await post.PostAsync("/api/console/saml/acs", Form("not a response"), Ct);
        Assert.Equal("/login?error=failed", acs.Headers.Location!.OriginalString);
        Assert.Contains(await LogAsync(server), e => e.Details == "SAML single sign-on refused: invalid response" || e.Details == "SAML single sign-on refused: malformed response");

        // Any other change still needs the header.
        var forged = await post.DeleteAsync("/api/console/session", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);

        var endpoints = server.Services.GetRequiredService<TenantSupervisor>().Console!.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText!.StartsWith("/api/console/saml", StringComparison.Ordinal)).ToList();
        Assert.Equal(4, endpoints.Count);
        Assert.All(endpoints, e => Assert.NotNull(e.Metadata.GetMetadata<IAllowAnonymous>()));

        var metadata = await root.GetStringAsync("/api/console/saml/metadata", Ct);
        Assert.Contains($"entityID=\"{EntityId}\"", metadata, StringComparison.Ordinal);
        Assert.Contains($"Location=\"{AcsUrl}\"", metadata, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reads_the_identity_providers_metadata_with_the_consoles_own_client()
    {
        var server = Track(TellTailFactory.With(
            Tenancy.Settings(
            [
                ("Tenants:Console:Saml:IdpMetadataUrl", FakeSamlIdp.MetadataUrl),
                ("Tenants:Console:Saml:BaseUrl", BaseUrl),
                ("Tenants:Console:Saml:SuperAdminGroups:0", Group),
            ]),
            services => services.UseConsoleServices(console => console.AddHttpClient(SamlIdentityProvider.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => _idp))));

        Assert.Equal("/tenants", (await SignInAsync(server, id => Person(id, "n-dana", null, Group))).Response.Headers.Location!.OriginalString);
        Assert.Equal(1, _idp.MetadataFetches);
    }

    [Fact]
    public async Task A_sign_in_that_cant_be_finished_goes_back_to_the_sign_in_page()
    {
        // A registry the console's sign-in can't use (no tables): recording the assertion throws.
        var broken = Directory.CreateTempSubdirectory("telltail-broken-registry-").FullName;
        try
        {
            await using var server = TellTailFactory.With(
                Tenancy.Settings([.. ConsoleSettings()]),
                services => services.UseConsoleServices(console => console.AddSingleton(
                    new TenantRegistry(new TenantStorage(new ConfigurationBuilder().Build(), broken), TimeProvider.System))));
            var (browser, requestId, _) = await StartAsync(server);
            var acs = await browser.PostAsync("/api/console/saml/acs", Form(FakeSamlIdp.Encode(_idp.Respond(Person(requestId, "n-dana", null, Group)))), Ct);
            Assert.Equal("/login?error=failed", acs.Headers.Location!.OriginalString);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(broken, recursive: true);
        }
    }

    [Fact]
    public async Task A_response_the_replay_store_cant_record_fails_and_isnt_taken_for_a_replay()
    {
        // The registry turns the insert down for a reason other than a key already there.
        var data = Directory.CreateTempSubdirectory("telltail-console-saml-").FullName;
        try
        {
            await using (var server = TellTailFactory.WithDataPath(data, Tenancy.Settings([.. ConsoleSettings()])))
            {
                await server.ConsoleAsync();
                await using (var connection = new SqliteConnection($"Data Source={Path.Combine(data, "tenants", SqliteTenantRegistryDbContext.FileName)}"))
                {
                    await connection.OpenAsync(Ct);
                    await using var trigger = connection.CreateCommand();
                    trigger.CommandText = """CREATE TRIGGER refuse BEFORE INSERT ON "ConsoleSamlMessages" BEGIN SELECT RAISE(ABORT, 'disk on fire'); END""";
                    await trigger.ExecuteNonQueryAsync(Ct);
                }

                var (browser, requestId, _) = await StartAsync(server);
                var acs = await browser.PostAsync("/api/console/saml/acs", Form(FakeSamlIdp.Encode(_idp.Respond(Person(requestId, "n-dana", null, Group)))), Ct);
                Assert.Equal("/login?error=failed", acs.Headers.Location!.OriginalString);
                Assert.DoesNotContain(await LogAsync(server), e => e.Details?.Contains("used before", StringComparison.Ordinal) == true);
                Assert.Empty(await server.Services.GetRequiredService<TenantRegistry>().ListSuperAdminsAsync(Ct));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(data, recursive: true);
        }
    }

    [Fact]
    public async Task Too_many_sign_ins_go_back_to_the_sign_in_page_to_say_so()
    {
        var server = Server([("Auth:LoginAttemptsPerMinute", "1")], console: []);
        await server.ConsoleAsync();
        var browser = Browser(server);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync("/api/console/saml/login", Ct)).StatusCode);
        }

        var busy = await browser.PostAsync("/api/console/saml/acs", Form("x"), Ct);
        Assert.Equal((HttpStatusCode.SeeOther, "/login?error=busy"), (busy.StatusCode, busy.Headers.Location!.OriginalString));
    }

    [Theory]
    [InlineData("Tenants:Console:Saml:SuperAdminGroups:1", "", "SuperAdminGroups must name at least one group")]
    [InlineData("Tenants:Console:Saml:GroupAttribute", " ", "GroupAttribute must name the attribute")]
    [InlineData("Tenants:Console:Saml:BaseUrl", "https://acme.logs.test", "BaseUrl must be the console's own address, at admin.logs.test")]
    public void Settings_without_a_group_or_off_the_consoles_host_dont_start(string key, string value, string problem)
    {
        var options = TenantOptions.From(Configuration((key, value)));
        Assert.Contains(options.Problems(), p => p.Contains(problem, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Auth:Saml:EntityId", "urn:telltail:console", "Tenants:Console:Saml:EntityId urn:telltail:console is a tenant's own")]
    [InlineData("Tenants:Settings:acme:Auth:Saml:EntityId", "urn:telltail:console", "Tenants:Console:Saml:EntityId urn:telltail:console is a tenant's own")]
    [InlineData("Tenants:Settings:console:Auth:Saml:EntityId", "urn:telltail:{tenant}", "Tenants:Console:Saml:EntityId urn:telltail:console is a tenant's own")]
    [InlineData("Tenants:Console:Saml:IdpCertificate", "", "Tenants:Console:Saml:IdpCertificate or Tenants:Console:Saml:IdpCertificateFile is required")]
    public void An_entity_id_of_a_tenants_or_settings_the_protocol_refuses_dont_start(string key, string value, string problem)
    {
        var configuration = Configuration(("Tenants:Console:Saml:EntityId", "urn:telltail:console"), (key, value));
        var options = TenantOptions.From(configuration);
        Assert.Empty(options.Problems());
        var error = Assert.Throws<InvalidOperationException>(() => options.Console.Saml.Resolve(Tenancy.Domain, Path.GetTempPath(), configuration));
        Assert.Contains(problem, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("acme", "https://acme.example.com/", "https://acme.example.com/api/auth/saml/metadata")]
    [InlineData("my_team", "https://{tenant}.example.com/", "https://my-team.example.com/api/auth/saml/metadata")] // as the tenant gets it
    [InlineData("MY_TEAM", "https://logs.example.com/{tenant}/", "https://logs.example.com/my-team/api/auth/saml/metadata")] // an environment variable's key
    public void An_entity_id_a_tenant_has_by_default_doesnt_start_either(string tenant, string baseUrl, string entityId)
    {
        // The tenant sets no entity ID: its BaseUrl gives it one, which the console can't take.
        var configuration = Configuration(($"Tenants:Settings:{tenant}:Auth:Saml:BaseUrl", baseUrl), ("Tenants:Console:Saml:EntityId", entityId));
        var error = Assert.Throws<InvalidOperationException>(() => TenantOptions.From(configuration).Console.Saml.Resolve(Tenancy.Domain, Path.GetTempPath(), configuration));
        Assert.Contains($"Tenants:Console:Saml:EntityId {entityId} is a tenant's own", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Its_endpoints_are_the_consoles_at_its_host_by_default()
    {
        var configuration = Configuration();
        var options = TenantOptions.From(configuration);
        options.Console.Saml.Resolve(Tenancy.Domain, Path.GetTempPath(), configuration);
        var protocol = options.Console.Saml.Protocol!;
        Assert.Equal(
            ("https://admin.logs.test/api/console/saml/acs", "https://admin.logs.test/api/console/saml/metadata", "groups", "Tenants:Console:Saml"),
            (protocol.AcsUrl, protocol.EntityId, protocol.RoleAttribute, protocol.Section));
        Assert.Null(TenantOptions.From(new ConfigurationBuilder().Build()).Console.Saml.Protocol);
    }

    // Helpers

    private IEnumerable<(string Key, string Value)> ConsoleSettings() =>
    [
        ("Tenants:Console:Saml:IdpSsoUrl", FakeSamlIdp.SsoUrl),
        ("Tenants:Console:Saml:IdpEntityId", FakeSamlIdp.EntityId),
        ("Tenants:Console:Saml:IdpCertificate", _idp.CertificatePem),
        ("Tenants:Console:Saml:BaseUrl", BaseUrl),
        ("Tenants:Console:Saml:DisplayName", "Corp SAML"),
        ("Tenants:Console:Saml:SuperAdminGroups:0", "someone-else"),
        ("Tenants:Console:Saml:SuperAdminGroups:1", Group),
    ];

    /// <summary>A server whose console signs in with <see cref="FakeSamlIdp"/> members of <see cref="Group"/>; <paramref name="console"/> are more <c>Tenants:Console:*</c> settings.</summary>
    private TellTailFactory Server(params (string Key, string Value)[] console) => Server([], console);

    private TellTailFactory Server((string Key, string Value)[] server, (string Key, string Value)[] console) =>
        Track(TellTailFactory.With(Tenancy.Settings([.. ConsoleSettings(), .. console.Select(c => ($"Tenants:Console:{c.Key}", c.Value)), .. server])));

    private TellTailFactory Track(TellTailFactory server)
    {
        _servers.Add(server);
        return server;
    }

    private IConfiguration Configuration(params (string Key, string Value)[] more)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Tenants:BaseDomain"] = Tenancy.Domain,
            ["Tenants:Console:Saml:IdpSsoUrl"] = FakeSamlIdp.SsoUrl,
            ["Tenants:Console:Saml:IdpEntityId"] = FakeSamlIdp.EntityId,
            ["Tenants:Console:Saml:IdpCertificate"] = _idp.CertificatePem,
            ["Tenants:Console:Saml:SuperAdminGroups:1"] = Group,
        };
        foreach (var (key, value) in more)
        {
            settings[key] = value;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }

    /// <summary>An assertion for the console of the person <paramref name="nameId"/>, in <paramref name="groups"/>.</summary>
    private static FakeSamlIdp.Assertion Person(string? requestId, string nameId, string? email, params string[] groups) => new()
    {
        RequestId = requestId,
        NameId = nameId,
        Audience = EntityId,
        Recipient = AcsUrl,
        Destination = AcsUrl,
        Attributes = email is null ? new() { ["groups"] = groups } : new() { ["email"] = [email], ["groups"] = groups },
    };

    /// <summary>A browser at <paramref name="host"/>: keeps cookies, follows no redirect, and sends no CSRF header (the identity provider's form post can't).</summary>
    private static HttpClient Browser(TellTailFactory server, string host = Tenancy.ConsoleHost, bool cookies = true) =>
        server.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri($"http://{host}/"), HandleCookies = cookies, AllowAutoRedirect = false });

    /// <summary>The query of a redirect's (relative) location, from its <c>?</c>.</summary>
    private static string Query(HttpResponseMessage redirect) => redirect.Headers.Location!.OriginalString[redirect.Headers.Location.OriginalString.IndexOf('?', StringComparison.Ordinal)..];

    private static FormUrlEncodedContent Form(string samlResponse) => new([new("SAMLResponse", samlResponse), new("RelayState", "ignored")]);

    /// <summary>Starts a sign-in at the console in <paramref name="browser"/> (a new one by default); returns it and the request's ID.</summary>
    private static async Task<(HttpClient Browser, string RequestId, string State)> StartAsync(TellTailFactory server, HttpClient? browser = null, string returnUrl = "/tenants")
    {
        await server.ConsoleAsync();
        browser ??= Browser(server);
        var start = await browser.GetAsync($"/api/console/saml/login?returnUrl={Uri.EscapeDataString(returnUrl)}", Ct);
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        var state = Assert.Single(start.Headers.GetValues("Set-Cookie"), c => c.StartsWith("TellTail.Saml.", StringComparison.Ordinal));
        Assert.Contains("path=/api/console/saml", state, StringComparison.OrdinalIgnoreCase);
        return (browser, FakeSamlIdp.ReadRequest(start.Headers.Location!).Id, state.Split(";")[0]);
    }

    /// <summary>Runs the browser's side of a sign-in with <paramref name="respond"/>'s answer; returns the browser and the last response.</summary>
    private Task<(HttpClient Browser, HttpResponseMessage Response)> SignInAsync(TellTailFactory server, Func<string, FakeSamlIdp.Assertion> respond, string returnUrl = "/tenants") =>
        SignInAsync(server, id => _idp.Respond(respond(id)), returnUrl);

    private static async Task<(HttpClient Browser, HttpResponseMessage Response)> SignInAsync(TellTailFactory server, Func<string, string> respond, string returnUrl = "/tenants")
    {
        var (browser, requestId, _) = await StartAsync(server, returnUrl: returnUrl);
        var acs = await browser.PostAsync("/api/console/saml/acs", Form(FakeSamlIdp.Encode(respond(requestId))), Ct);
        return acs.StatusCode == HttpStatusCode.SeeOther ? (browser, await CompleteAsync(browser, acs)) : (browser, acs);
    }

    private static async Task<HttpResponseMessage> CompleteAsync(HttpClient browser, HttpResponseMessage acs)
    {
        Assert.StartsWith("/api/console/saml/complete?ticket=", acs.Headers.Location!.OriginalString, StringComparison.Ordinal);
        var complete = await browser.GetAsync(acs.Headers.Location, Ct);
        Assert.Equal(HttpStatusCode.Redirect, complete.StatusCode);
        return complete;
    }

    /// <summary>The response is refused at the assertion consumer, recorded with <paramref name="reason"/>, and nobody is signed in.</summary>
    private static async Task AssertRefusedAsync(TellTailFactory server, Func<string, string> respond, string reason)
    {
        var (browser, requestId, _) = await StartAsync(server);
        var acs = await browser.PostAsync("/api/console/saml/acs", Form(FakeSamlIdp.Encode(respond(requestId))), Ct);
        Assert.Equal((HttpStatusCode.Redirect, "/login?error=failed"), (acs.StatusCode, acs.Headers.Location!.OriginalString));
        Assert.Equal(JsonValueKind.Null, (await browser.GetFromJsonAsync<JsonElement>("/api/auth/state", Ct)).GetProperty("console").GetProperty("user").ValueKind);
        Assert.Equal($"SAML single sign-on refused: {reason}", (await LogAsync(server))[0].Details);
    }

    private static async Task<List<(string Action, AuditActorType Actor, string? Name, AuditOutcome Outcome, string? Details)>> LogAsync(TellTailFactory server) =>
        [.. (await server.Services.GetRequiredService<TenantRegistry>().AuditAsync(null, 100, Ct)).Select(e => (e.Action, e.ActorType, e.ActorName, e.Outcome, e.Details))];
}
