using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography.X509Certificates;
using System.Xml;
using ITfoxtec.Identity.Saml2;
using ITfoxtec.Identity.Saml2.Schemas;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens.Saml2;
using TellTail.Data;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// SAML sign-in against <see cref="FakeSamlIdp"/>: provisioning, linking, role mapping, and every response that must be
/// refused (unsigned, tampered, wrapped, wrong audience or recipient, expired, replayed, for another request or browser).
/// </summary>
public sealed class SamlTests : IAsyncDisposable
{
    private const string Groups = "groups";

    private const string Unspecified = "urn:oasis:names:tc:SAML:1.1:nameid-format:unspecified";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeSamlIdp _idp = new();
    private readonly List<TellTailFactory> _servers = [];
    private readonly List<string> _files = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var server in _servers)
        {
            await server.DisposeAsync();
        }

        foreach (var file in _files)
        {
            File.Delete(file);
        }

        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task Without_configuration_there_is_no_saml_sign_in()
    {
        var server = Track(new TellTailFactory());
        var client = server.CreateClient();

        Assert.Null((await client.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.Saml);
        foreach (var path in new[] { "/api/auth/saml/login", "/api/auth/saml/metadata", "/api/auth/saml/complete" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(path, Ct)).StatusCode);
        }

        // Not exempt from the CSRF header either while SAML is off.
        var acs = await client.PostAsync("/api/auth/saml/acs", Form("x"), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, acs.StatusCode);
    }

    [Fact]
    public async Task Auto_provisions_a_new_user_with_the_default_role_and_reuses_it_next_time()
    {
        var server = Server(("AutoProvision", "true"), ("DisplayName", "Acme SAML"));
        var admin = server.CreateAuthenticatedClient();
        Assert.Equal("Acme SAML", (await admin.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.Saml!.DisplayName);

        var attributes = new Dictionary<string, string[]> { ["email"] = ["dana@corp.test"] };
        var (browser, response) = await SignInAsync(server, id => Valid(id) with { NameId = "dana-id", Attributes = attributes }, redirect: "/traces?x=1");

        Assert.Equal("/traces?x=1", response.Headers.Location!.OriginalString);
        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith(UserAuthentication.CookieName + "=", StringComparison.Ordinal));
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(new UserDto("dana@corp.test", "Viewer"), (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/events", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.GetAsync("/api/users", Ct)).StatusCode);

        // The same NameID is the same user, whatever the attributes say now.
        await SignInAsync(server, id => Valid(id) with { NameId = "dana-id", Attributes = new() { ["email"] = ["other@corp.test"] } });
        var users = await Users(admin);
        var dana = Assert.Single(users, u => u.UserName == "dana@corp.test");
        Assert.True(dana.Sso);
        Assert.False(dana.Ldap);
        Assert.Equal(2, users.Count);
        Assert.Equal(
            [
                ("auth.login", "user", "dana@corp.test", "SAML"),
                ("auth.login", "user", "dana@corp.test", "SAML"),
                ("user.create", "system", "SAML", "Role: Viewer; auto-provisioned"),
            ],
            (await Audit(admin, "")).Take(3));

        await using var scope = server.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        var login = await db.UserLogins.SingleAsync(l => l.UserId == dana.Id, Ct);
        Assert.Equal(($"saml:{FakeSamlIdp.EntityId}", "dana-id"), (login.LoginProvider, login.ProviderKey));
    }

    [Fact]
    public async Task Names_new_users_from_the_user_name_attribute_or_the_name_id()
    {
        var server = Server(("AutoProvision", "true"), ("UserNameAttribute", "uid"));
        var admin = server.CreateAuthenticatedClient();

        await SignInAsync(server, id => Valid(id) with { NameId = "n-1", Attributes = new() { ["uid"] = ["erin"], ["email"] = ["e@corp.test"] } });

        // Several values of the user name attribute: none is the name; the email is.
        await SignInAsync(server, id => Valid(id) with { NameId = "n-2", Attributes = new() { ["uid"] = ["a", "b"], ["email"] = ["f@corp.test"] } });

        // Nothing else: the NameID.
        await SignInAsync(server, id => Valid(id) with { NameId = "frank@corp.test" });

        Assert.Equal(["admin", "erin", "f@corp.test", "frank@corp.test"], (await Users(admin)).Select(u => u.UserName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Without_auto_provisioning_unknown_users_are_refused_even_with_a_mapped_role()
    {
        var server = Server(("Roles:Admin:0", "telltail-admins"));
        var admin = server.CreateAuthenticatedClient();

        var (_, refused) = await SignInAsync(server, id => Valid(id) with { NameId = "a@corp.test", Attributes = new() { [Groups] = ["telltail-admins"] } });

        Assert.Equal("/login?error=denied", refused.Headers.Location!.OriginalString);
        Assert.False(refused.Headers.TryGetValues("Set-Cookie", out var cookies) && cookies.Any(c => c.StartsWith(UserAuthentication.CookieName + "=", StringComparison.Ordinal)));
        Assert.Single(await Users(admin));
        Assert.Equal(
            [("auth.login", "anonymous", "a@corp.test", "SAML refused: unknown user and auto-provisioning is off")],
            await Audit(admin, "outcome=failure"));
    }

    [Fact]
    public async Task Role_mapping_is_applied_again_at_every_sign_in()
    {
        var server = Server(("AutoProvision", "true"), ("RoleAttribute", "role"), ("Roles:Editor:0", "editors"), ("Roles:Admin:0", "admins"));
        var admin = server.CreateAuthenticatedClient();

        var (browser, _) = await SignInAsync(server, id => Valid(id) with { NameId = "c", Attributes = new() { ["role"] = ["editors", "unmapped"] } });
        Assert.Equal("Editor", (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User!.Role);

        (browser, _) = await SignInAsync(server, id => Valid(id) with { NameId = "c", Attributes = new() { ["role"] = ["editors", "admins"] } });
        Assert.Equal("Admin", (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User!.Role);

        // Value gone: back to the default role.
        await SignInAsync(server, id => Valid(id) with { NameId = "c" });
        Assert.Equal("Viewer", (await Users(admin)).Single(u => u.UserName == "c").Role);
        Assert.Contains(("user.role_change", "system", "SAML", "Role: Admin → Viewer (role mapping)"), await Audit(admin, ""));
    }

    [Fact]
    public async Task Every_value_of_the_role_attribute_is_stored_as_the_users_groups_mapped_or_not()
    {
        var server = Server(("AutoProvision", "true"), ("RoleAttribute", "role"), ("Roles:Editor:0", "editors"));
        var admin = server.CreateAuthenticatedClient();

        await SignInAsync(server, id => Valid(id) with { NameId = "d", Attributes = new() { ["role"] = ["editors", "contractors"] } });
        var user = (await admin.GetFromJsonAsync<List<UserEndpoints.UserSummary>>("/api/users", Ct))!.Single(u => u.UserName == "d");
        Assert.Equal("Editor", user.Role);
        Assert.Equal(["editors", "contractors"], user.Groups);
        Assert.Equal("SAML", user.GroupsProvider);

        // None sent: none stored.
        await SignInAsync(server, id => Valid(id) with { NameId = "d" });
        user = (await admin.GetFromJsonAsync<List<UserEndpoints.UserSummary>>("/api/users", Ct))!.Single(u => u.UserName == "d");
        Assert.Empty(user.Groups);
        Assert.Contains(("user.groups_change", "system", "SAML", "Groups: +0 −2 (SAML sign-in); removed: editors, contractors"), await Audit(admin, ""));
    }

    [Fact]
    public async Task Hundreds_of_groups_are_all_recorded_though_the_sign_in_url_carries_none_of_them()
    {
        var server = Server(("AutoProvision", "true"), ("RoleAttribute", "role"), ("Roles:Editor:0", "editors"));
        var admin = server.CreateAuthenticatedClient();
        var many = Enumerable.Range(0, 300).Select(i => $"{i:D3}-{new string('g', 40)}").ToList();

        var (browser, _) = await SignInAsync(
            server, id => Valid(id) with { NameId = "m", Attributes = new() { ["role"] = [.. many, "contractors", "editors"] } });

        Assert.Equal("Editor", (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User!.Role);
        var groups = (await admin.GetFromJsonAsync<List<UserEndpoints.UserSummary>>("/api/users", Ct))!.Single(u => u.UserName == "m").Groups;
        Assert.Equal([.. many, "contractors", "editors"], groups);

        // Held only until the sign-in took them.
        using var scope = server.Services.CreateScope();
        Assert.All(await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().UsedSamlMessages.ToListAsync(Ct), m => Assert.Null(m.Groups));
    }

    [Fact]
    public async Task A_sign_in_whose_groups_are_no_longer_recorded_is_refused()
    {
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();
        var (browser, requestId) = await StartAsync(server);
        var acs = await PostAsync(browser, FakeSamlIdp.Encode(_idp.Respond(Valid(requestId) with { NameId = "late", Attributes = new() { [Groups] = ["ops"] } })));
        Assert.Equal(HttpStatusCode.SeeOther, acs.StatusCode);
        using (var scope = server.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().UsedSamlMessages
                .ExecuteUpdateAsync(u => u.SetProperty(m => m.Groups, (List<string>?)null), Ct);
        }

        var complete = await browser.GetAsync(acs.Headers.Location, Ct);

        Assert.Equal("/login?error=failed", complete.Headers.Location!.OriginalString);
        Assert.Null((await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User);
        Assert.Equal("SAML refused: the sign-in took too long (its groups are no longer recorded)", (await Audit(admin, "outcome=failure")).First().Item4);
    }

    [Fact]
    public async Task An_older_nodes_ticket_maps_the_role_from_its_groups_but_keeps_those_recorded()
    {
        var server = Server(("AutoProvision", "true"), ("Roles:Editor:0", "editors"));
        var admin = server.CreateAuthenticatedClient();
        await SignInAsync(server, id => Valid(id) with { NameId = "u", Attributes = new() { [Groups] = ["editors", "ops"] } });
        var before = (await admin.GetFromJsonAsync<List<UserEndpoints.UserSummary>>("/api/users", Ct))!.Single(u => u.UserName == "u");

        // A rolling upgrade: an older node's assertion consumer sent the groups in the ticket, and no assertion to find them by.
        var (browser, requestId) = await StartAsync(server);
        var ticket = server.Services.GetRequiredService<SamlServiceProvider>()
            .ProtectTicket(new SamlIdentity(requestId, FakeSamlIdp.EntityId, "u", null, "u", null, ["editors"]));
        var complete = await browser.GetAsync($"/api/auth/saml/complete?ticket={Uri.EscapeDataString(ticket)}", Ct);

        Assert.Equal(HttpStatusCode.Redirect, complete.StatusCode);
        Assert.Equal("Editor", (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User!.Role);
        var after = (await admin.GetFromJsonAsync<List<UserEndpoints.UserSummary>>("/api/users", Ct))!.Single(u => u.UserName == "u");
        Assert.Equal(["editors", "ops"], after.Groups);
        Assert.Equal(before.GroupsUpdatedAt, after.GroupsUpdatedAt);
    }

    [Fact]
    public async Task A_groups_link_in_place_of_the_groups_keeps_those_recorded_but_says_nothing_of_another_role_attribute()
    {
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();
        await SignInAsync(server, id => Valid(id) with { NameId = "o", Attributes = new() { [Groups] = ["ops"] } });
        var before = (await admin.GetFromJsonAsync<List<UserEndpoints.UserSummary>>("/api/users", Ct))!.Single(u => u.UserName == "o");

        // Too many groups for the assertion (group overage): a link to them instead.
        await SignInAsync(server, id => Valid(id) with { NameId = "o", Attributes = new() { ["groups.link"] = ["https://graph.example/groups"] } });
        var after = (await admin.GetFromJsonAsync<List<UserEndpoints.UserSummary>>("/api/users", Ct))!.Single(u => u.UserName == "o");
        Assert.Equal(["ops"], after.Groups);
        Assert.Equal(before.GroupsUpdatedAt, after.GroupsUpdatedAt);

        // Roles read from another attribute: the link is about the groups, so an empty role attribute is recorded.
        var roles = Server(("AutoProvision", "true"), ("RoleAttribute", "role"));
        var rolesAdmin = roles.CreateAuthenticatedClient();
        await SignInAsync(roles, id => Valid(id) with { NameId = "r", Attributes = new() { ["groups.link"] = ["https://graph.example/groups"] } });
        var user = (await rolesAdmin.GetFromJsonAsync<List<UserEndpoints.UserSummary>>("/api/users", Ct))!.Single(u => u.UserName == "r");
        Assert.Empty(user.Groups);
        Assert.NotNull(user.GroupsUpdatedAt);
    }

    [Fact]
    public async Task Default_role_none_refuses_users_no_value_maps()
    {
        var server = Server(("AutoProvision", "true"), ("DefaultRole", "none"), ("Roles:Editor:0", "editors"));
        var admin = server.CreateAuthenticatedClient();

        var (_, refused) = await SignInAsync(server, id => Valid(id) with { NameId = "n" });
        Assert.Equal("/login?error=denied", refused.Headers.Location!.OriginalString);

        await SignInAsync(server, id => Valid(id) with { NameId = "n", Attributes = new() { [Groups] = ["editors"] } });
        Assert.Equal("Editor", (await Users(admin)).Single(u => u.UserName == "n").Role);

        // Removed from the group: refused, and keeps the role it had.
        (_, refused) = await SignInAsync(server, id => Valid(id) with { NameId = "n" });
        Assert.Equal("/login?error=denied", refused.Headers.Location!.OriginalString);
        Assert.Contains(("auth.login", "user", "n", "SAML refused: no attribute value grants a role"), await Audit(admin, "outcome=failure"));
    }

    [Fact]
    public async Task Role_mapping_never_demotes_the_last_enabled_admin()
    {
        var server = Server(("AutoProvision", "true"), ("Roles:Admin:0", "admins"));
        var local = server.CreateAuthenticatedClient();
        var (sso, _) = await SignInAsync(server, id => Valid(id) with { NameId = "g", Attributes = new() { [Groups] = ["admins"] } });
        var localId = (await Users(local)).Single(u => u.UserName == TellTailFactory.AdminUserName).Id;
        sso.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
        (await sso.PatchAsJsonAsync($"/api/users/{localId}", new { disabled = true }, Ct)).EnsureSuccessStatusCode();

        var (again, _) = await SignInAsync(server, id => Valid(id) with { NameId = "g" });

        Assert.Equal("Admin", (await again.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User!.Role);
    }

    [Fact]
    public async Task Local_users_are_linked_only_when_allowed_by_exact_name_and_never_an_admin()
    {
        var server = Server(("AutoProvision", "true"), ("UserNameAttribute", "uid"));
        var admin = server.CreateAuthenticatedClient();
        await CreateUserAsync(admin, "bob", "Editor");

        // LinkLocalUsers off: a new user, never the local bob.
        var (other, _) = await SignInAsync(server, id => Valid(id) with { NameId = "bob-id", Attributes = new() { ["uid"] = ["bob"] } });
        Assert.Equal(new UserDto("bob-2", "Viewer"), (await other.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User);

        var linking = Server(("AutoProvision", "true"), ("UserNameAttribute", "uid"), ("LinkLocalUsers", "true"));
        admin = linking.CreateAuthenticatedClient();
        await CreateUserAsync(admin, "carol", "Editor");
        await CreateUserAsync(admin, "dave", "Editor");

        // Only the exact name (ASCII case aside): not with spaces, other letters that look alike, or several values.
        foreach (var (nameId, uid) in new[] { ("c-1", new[] { " carol" }), ("c-2", ["cаrol"]), ("c-3", ["carol", "dave"]) })
        {
            var (browser, _) = await SignInAsync(linking, id => Valid(id) with { NameId = nameId, Attributes = new() { ["uid"] = uid } });
            Assert.NotEqual("carol", (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User!.UserName);
        }

        var (carol, _) = await SignInAsync(linking, id => Valid(id) with { NameId = "carol-id", Attributes = new() { ["uid"] = ["CAROL"] } });
        Assert.Equal(new UserDto("carol", "Editor"), (await carol.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User);
        Assert.Contains(("user.link", "system", "SAML", "Linked to a SAML identity by user name; password removed"), await Audit(admin, ""));
        Assert.True((await Users(admin)).Single(u => u.UserName == "carol").Sso);

        // Linking removed carol's TellTail password: the identity provider is the only way in now.
        var password = linking.CreateClient();
        password.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
        var passwordLogin = await password.PostAsJsonAsync("/api/auth/login", new { userName = "carol", password = TellTailFactory.AdminPassword }, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, passwordLogin.StatusCode);

        // A linked user isn't linked again to another identity of the same name, and an Admin never is.
        var (again, _) = await SignInAsync(linking, id => Valid(id) with { NameId = "carol-2", Attributes = new() { ["uid"] = ["carol"] } });
        Assert.StartsWith("carol-", (await again.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User!.UserName);
        var (notAdmin, _) = await SignInAsync(linking, id => Valid(id) with { NameId = "admin-id", Attributes = new() { ["uid"] = ["admin"] } });
        Assert.Equal(new UserDto("admin-2", "Viewer"), (await notAdmin.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User);
    }

    [Fact]
    public async Task A_comment_in_the_name_id_neither_breaks_the_signature_nor_cuts_the_name_short()
    {
        var server = Server(("AutoProvision", "true"), ("LinkLocalUsers", "true"));
        var admin = server.CreateAuthenticatedClient();
        await CreateUserAsync(admin, "alice@corp.test", "Editor");

        var (browser, _) = await SignInAsync(server, id => FakeSamlIdp.Tamper(_idp.Respond(Valid(id) with { NameId = "alice@corp.test.evil.test" }), (xml, ns) =>
        {
            var nameId = (XmlElement)xml.SelectSingleNode("//saml:Assertion/saml:Subject/saml:NameID", ns)!;
            nameId.InnerXml = "alice@corp.test<!---->.evil.test";
        }));

        Assert.Equal(new UserDto("alice@corp.test.evil.test", "Viewer"), (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User);
    }

    [Fact]
    public async Task Disabled_users_cannot_sign_in_and_their_sessions_end()
    {
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();
        var (browser, _) = await SignInAsync(server, id => Valid(id) with { NameId = "d" });
        var id = (await Users(admin)).Single(u => u.UserName == "d").Id;

        (await admin.PatchAsJsonAsync($"/api/users/{id}", new { disabled = true }, Ct)).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/events", Ct)).StatusCode);
        var (_, refused) = await SignInAsync(server, requestId => Valid(requestId) with { NameId = "d" });
        Assert.Equal("/login?error=denied", refused.Headers.Location!.OriginalString);
        Assert.Contains(("auth.login", "user", "d", "SAML refused: the user is disabled or locked out"), await Audit(admin, "outcome=failure"));
    }

    [Fact]
    public async Task Refused_until_setup_is_done()
    {
        var server = Server(("AutoProvision", "true"), ("Roles:Admin:0", "admins"));

        var (_, refused) = await SignInAsync(server, id => Valid(id) with { NameId = "e", Attributes = new() { [Groups] = ["admins"] } });

        Assert.Equal("/login?error=denied", refused.Headers.Location!.OriginalString);
        Assert.True((await server.CreateClient().GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.SetupRequired);
    }

    [Fact]
    public async Task Sends_a_request_for_a_persistent_name_id_with_the_assertion_consumer_and_never_redirects_off_site()
    {
        var server = Server(("AutoProvision", "true"));
        server.CreateAuthenticatedClient();
        var browser = Browser(server);

        var start = await browser.GetAsync("/api/auth/saml/login?redirect=//evil.test/x", Ct);

        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        var (request, requestId, query) = FakeSamlIdp.ReadRequest(start.Headers.Location!);
        Assert.Null(query["Signature"]);
        var root = request.DocumentElement!;
        Assert.Equal(("AuthnRequest", FakeSamlIdp.AcsUrl, FakeSamlIdp.SsoUrl), (root.LocalName, root.GetAttribute("AssertionConsumerServiceURL"), root.GetAttribute("Destination")));
        Assert.Equal("urn:oasis:names:tc:SAML:2.0:bindings:HTTP-POST", root.GetAttribute("ProtocolBinding"));
        Assert.Equal(FakeSamlIdp.SpEntityId, root["Issuer", "urn:oasis:names:tc:SAML:2.0:assertion"]!.InnerText);
        Assert.Equal(FakeSamlIdp.Persistent, root["NameIDPolicy", "urn:oasis:names:tc:SAML:2.0:protocol"]!.GetAttribute("Format"));

        // The state cookie: per request, only for the SAML endpoints, Lax (sent on the redirect after the cross-site POST).
        var state = Assert.Single(start.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith($"TellTail.Saml.{requestId}=", state, StringComparison.Ordinal);
        Assert.Contains("path=/api/auth/saml", state, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", state, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", state, StringComparison.OrdinalIgnoreCase);

        var acs = await PostAsync(browser, FakeSamlIdp.Encode(_idp.Respond(Valid(requestId))));
        Assert.Equal(HttpStatusCode.SeeOther, acs.StatusCode);
        var complete = await browser.GetAsync(acs.Headers.Location, Ct);
        Assert.Equal("/events", complete.Headers.Location!.OriginalString);

        // The state cookie is gone.
        Assert.Contains(complete.Headers.GetValues("Set-Cookie"), c => c.StartsWith($"TellTail.Saml.{requestId}=;", StringComparison.Ordinal));
        foreach (var offSite in new[] { "/\t/evil.test/x", "/\\evil.test", "https://evil.test", "/api/auth/logout" })
        {
            var (_, ok) = await SignInAsync(server, Valid, redirect: offSite);
            Assert.Equal("/events", ok.Headers.Location!.OriginalString);
        }
    }

    [Fact]
    public async Task A_browser_holds_a_few_unfinished_sign_ins_at_most()
    {
        var server = Server(("AutoProvision", "true"));
        server.CreateAuthenticatedClient();
        var browser = Browser(server);

        async Task<HttpResponseMessage> CompleteAsync(string requestId)
        {
            var acs = await PostAsync(browser, FakeSamlIdp.Encode(_idp.Respond(Valid(requestId) with { NameId = $"n-{requestId}" })));
            return await browser.GetAsync(acs.Headers.Location, Ct);
        }

        // Sign-ins started in parallel tabs each complete.
        var started = new List<string>();
        for (var i = 0; i < SamlAuthentication.MaxPendingSignIns; i++)
        {
            started.Add((await StartAsync(server, browser)).RequestId);
        }

        Assert.Equal("/events", (await CompleteAsync(started[0])).Headers.Location!.OriginalString);

        // Starting more than that drops the oldest unfinished one only.
        (_, var another) = await StartAsync(server, browser);
        (_, var last) = await StartAsync(server, browser);
        Assert.Equal("/login?error=failed", (await CompleteAsync(started[1])).Headers.Location!.OriginalString);
        foreach (var requestId in new[] { started[2], another, last })
        {
            Assert.Equal("/events", (await CompleteAsync(requestId)).Headers.Location!.OriginalString);
        }
    }

    [Fact]
    public async Task Unfinished_sign_ins_keep_the_cookie_header_under_4_kb()
    {
        var server = Server(("AutoProvision", "true"));
        server.CreateAuthenticatedClient();

        // A browser whose cookies the test keeps, to see the Cookie header it sends.
        var browser = server.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        var jar = new Dictionary<string, string>(StringComparer.Ordinal);
        string CookieHeader() => string.Join("; ", jar.Select(c => $"{c.Key}={c.Value}"));
        async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
        {
            using (request)
            {
                if (jar.Count > 0)
                {
                    request.Headers.Add("Cookie", CookieHeader());
                }

                var response = await browser.SendAsync(request, Ct);
                foreach (var header in response.Headers.TryGetValues("Set-Cookie", out var values) ? values : [])
                {
                    var pair = header.Split(';')[0].Split('=', 2);
                    if (pair[1].Length == 0)
                    {
                        jar.Remove(pair[0]);
                    }
                    else
                    {
                        jar[pair[0]] = pair[1];
                    }
                }

                return response;
            }
        }

        // The longest page kept, started over and over: the oldest are dropped.
        var longest = "/events?q=" + new string('y', SamlAuthentication.MaxRedirectLength - 10);
        var started = new List<string>();
        for (var i = 0; i < 2 * SamlAuthentication.MaxPendingSignIns; i++)
        {
            var start = await SendAsync(new HttpRequestMessage(HttpMethod.Get, $"/api/auth/saml/login?redirect={Uri.EscapeDataString(longest)}"));
            Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
            started.Add(FakeSamlIdp.ReadRequest(start.Headers.Location!).Id);
            Assert.True(CookieHeader().Length < 4096, $"Cookie header of {CookieHeader().Length} bytes");
        }

        Assert.InRange(jar.Count, 3, SamlAuthentication.MaxPendingSignIns);
        Assert.DoesNotContain($"TellTail.Saml.{started[0]}", jar.Keys);

        // The latest still completes, back to that page.
        var acs = await SendAsync(new HttpRequestMessage(HttpMethod.Post, "/api/auth/saml/acs")
        {
            Content = Form(FakeSamlIdp.Encode(_idp.Respond(Valid(started[^1])))),
        });
        var complete = await SendAsync(new HttpRequestMessage(HttpMethod.Get, acs.Headers.Location));
        Assert.Equal(longest, complete.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task The_assertion_consumer_needs_no_csrf_header_but_the_browser_that_started_the_sign_in()
    {
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();

        // The attacker signs in at the identity provider for a request they started, then makes the victim's browser
        // post their response (login CSRF): it is validated, but the victim's browser has no state for that request.
        var (attacker, requestId) = await StartAsync(server);
        var response = FakeSamlIdp.Encode(_idp.Respond(Valid(requestId) with { NameId = "mallory" }));
        var victim = Browser(server);
        var acs = await PostAsync(victim, response);
        Assert.Equal(HttpStatusCode.SeeOther, acs.StatusCode);
        var refused = await victim.GetAsync(acs.Headers.Location, Ct);
        Assert.Equal("/login?error=failed", refused.Headers.Location!.OriginalString);
        Assert.Null((await victim.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User);

        // The victim's own unrelated sign-in in progress doesn't help: the state is per request.
        await StartAsync(server, victim);
        refused = await victim.GetAsync(acs.Headers.Location, Ct);
        Assert.Equal("/login?error=failed", refused.Headers.Location!.OriginalString);
        Assert.Equal(
            [("auth.login", "anonymous", "mallory", "SAML refused: this browser didn't start the sign-in (no matching state cookie)")],
            (await Audit(admin, "outcome=failure")).Take(1));

        // A forged or changed ticket is refused.
        foreach (var ticket in new[] { "forged", acs.Headers.Location!.OriginalString.Split("ticket=")[1][..^4] })
        {
            var forged = await attacker.GetAsync($"/api/auth/saml/complete?ticket={ticket}", Ct);
            Assert.Equal("/login?error=failed", forged.Headers.Location!.OriginalString);
        }

        // Other auth POSTs still need the header.
        var login = await Browser(server).PostAsJsonAsync("/api/auth/login", new { userName = "admin", password = TellTailFactory.AdminPassword }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, login.StatusCode);
    }

    [Fact]
    public async Task A_response_or_its_sign_in_is_used_once()
    {
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();
        var (browser, requestId) = await StartAsync(server);
        var response = FakeSamlIdp.Encode(_idp.Respond(Valid(requestId)));

        var first = await PostAsync(browser, response);
        Assert.Equal(HttpStatusCode.SeeOther, first.StatusCode);

        // Replayed, in this browser or another: refused at once.
        foreach (var replay in new[] { browser, Browser(server) })
        {
            var again = await PostAsync(replay, response);
            Assert.Equal("/login?error=failed", again.Headers.Location!.OriginalString);
        }

        Assert.Equal("/events", (await browser.GetAsync(first.Headers.Location, Ct)).Headers.Location!.OriginalString);

        // The ticket again (even with the state cookie put back): refused.
        await StartAsync(server, browser);
        Assert.Equal("/login?error=failed", (await browser.GetAsync(first.Headers.Location, Ct)).Headers.Location!.OriginalString);

        Assert.Contains(("auth.login", "anonymous", "u-1", "SAML refused: the assertion was used before (replayed)"), await Audit(admin, "outcome=failure"));
    }

    [Fact]
    public async Task Refuses_responses_that_are_unsigned_tampered_or_signed_by_another_key()
    {
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();

        await AssertRefusedAsync(server, id => _idp.Respond(Valid(id) with { Unsigned = true }), "invalid or missing signature");
        await AssertRefusedAsync(server, id => _idp.Respond(Valid(id) with { SignWith = FakeSamlIdp.CreateCertificate("idp.test") }), "invalid or missing signature");
        await AssertRefusedAsync(
            server,
            id => FakeSamlIdp.Tamper(_idp.Respond(Valid(id) with { NameId = "mallory" }), (xml, ns) => xml.SelectSingleNode("//saml:Assertion/saml:Subject/saml:NameID", ns)!.InnerText = "admin"),
            "invalid or missing signature");

        // A signed response whose (unsigned) assertion was changed.
        await AssertRefusedAsync(
            server,
            id => FakeSamlIdp.Tamper(
                _idp.Respond(Valid(id) with { Sign = Saml2AuthnResponseSignTypes.SignResponse }),
                (xml, ns) => xml.SelectSingleNode("//saml:Assertion/saml:Subject/saml:NameID", ns)!.InnerText = "admin"),
            "invalid or missing signature");

        // An unsigned response around a signed assertion whose signature was removed.
        await AssertRefusedAsync(
            server,
            id => FakeSamlIdp.Tamper(_idp.Respond(Valid(id)), (xml, ns) =>
            {
                var signature = xml.SelectSingleNode("//saml:Assertion/ds:Signature", ns)!;
                signature.ParentNode!.RemoveChild(signature);
            }),
            "invalid or missing signature");

        Assert.Single(await Users(admin));
    }

    [Fact]
    public async Task Accepts_a_signed_response_a_signed_assertion_or_both()
    {
        var server = Server(("AutoProvision", "true"));
        server.CreateAuthenticatedClient();

        foreach (var sign in new[] { Saml2AuthnResponseSignTypes.SignResponse, Saml2AuthnResponseSignTypes.SignAssertion, Saml2AuthnResponseSignTypes.SignAssertionAndResponse })
        {
            var (browser, response) = await SignInAsync(server, id => Valid(id) with { NameId = $"n-{sign}", Sign = sign });
            Assert.Equal("/events", response.Headers.Location!.OriginalString);
            Assert.Equal($"n-{sign}", (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User!.UserName);
        }
    }

    [Fact]
    public async Task Refuses_signature_wrapping()
    {
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();

        // An attacker's own signed assertion, rewrapped so that an unsigned one naming someone else is the one read.
        string Wrap(string requestId, Action<XmlDocument, XmlNamespaceManager, XmlElement, XmlElement> arrange) =>
            FakeSamlIdp.Tamper(_idp.Respond(Valid(requestId) with { NameId = "mallory" }), (xml, ns) =>
            {
                var original = (XmlElement)xml.SelectSingleNode("/samlp:Response/saml:Assertion", ns)!;
                var evil = (XmlElement)original.CloneNode(deep: true);
                evil.SelectSingleNode("saml:Subject/saml:NameID", ns)!.InnerText = "victim";
                arrange(xml, ns, original, evil);
            });

        // The evil assertion (new ID, the original's signature) in the original's place, which moves inside it.
        await AssertRefusedAsync(server, id => Wrap(id, (xml, ns, original, evil) =>
        {
            evil.SetAttribute("ID", "_evil");
            original.ParentNode!.ReplaceChild(evil, original);
            evil.SelectSingleNode("ds:Signature", ns)!.AppendChild(original);
        }), "invalid or missing signature");

        // The same with the original's ID: two elements with one ID.
        await AssertRefusedAsync(server, id => Wrap(id, (xml, ns, original, evil) =>
        {
            original.ParentNode!.ReplaceChild(evil, original);
            evil.SelectSingleNode("ds:Signature", ns)!.AppendChild(original);
        }), "invalid or missing signature");

        // Both assertions in the response.
        await AssertRefusedAsync(server, id => Wrap(id, (xml, ns, original, evil) =>
        {
            evil.SetAttribute("ID", "_evil");
            original.ParentNode!.InsertBefore(evil, original);
        }), "invalid response");

        // The original moved into the response's Extensions, the evil one (unsigned) in its place.
        await AssertRefusedAsync(server, id => Wrap(id, (xml, ns, original, evil) =>
        {
            evil.SetAttribute("ID", "_evil");
            evil.RemoveChild(evil.SelectSingleNode("ds:Signature", ns)!);
            var extensions = xml.CreateElement("samlp", "Extensions", "urn:oasis:names:tc:SAML:2.0:protocol");
            original.ParentNode!.ReplaceChild(evil, original);
            xml.DocumentElement!.InsertAfter(extensions, xml.DocumentElement.SelectSingleNode("saml:Issuer", ns));
            extensions.AppendChild(original);
        }), "invalid or missing signature");

        Assert.Single(await Users(admin));
    }

    [Fact]
    public async Task Refuses_a_wrong_audience_recipient_destination_or_issuer()
    {
        var server = Server(("AutoProvision", "true"));
        server.CreateAuthenticatedClient();

        await AssertRefusedAsync(server, id => _idp.Respond(Valid(id) with { Audience = "https://other-sp.test" }), "wrong audience");
        await AssertRefusedAsync(server, id => _idp.Respond(Valid(id) with { Recipient = "https://other-sp.test/acs" }), "no valid subject confirmation (wrong recipient, request or time)");
        await AssertRefusedAsync(server, id => _idp.Respond(Valid(id) with { Destination = "https://other-sp.test/acs" }), "wrong destination");
        await AssertRefusedAsync(server, id => _idp.Respond(Valid(id) with { Issuer = "https://other-idp.test", ResponseIssuer = FakeSamlIdp.EntityId }), "wrong issuer");
        await AssertRefusedAsync(server, id => _idp.Respond(Valid(id) with { Issuer = "https://other-idp.test" }), "wrong issuer");

        // The reason never depends on what the response says (an issuer reading like another refusal).
        await AssertRefusedAsync(server, id => _idp.Respond(Valid(id) with { Issuer = "https://evil.test/Assertion has expired" }), "wrong issuer");
        await AssertRefusedAsync(
            server, id => _idp.Respond(Valid(id) with { Issuer = "https://evil.test/Assertion has expired", Sign = Saml2AuthnResponseSignTypes.SignResponse }), "wrong issuer");
    }

    [Fact]
    public async Task Refuses_expired_not_yet_valid_unsolicited_and_mismatched_responses()
    {
        var server = Server(("AutoProvision", "true"), ("ClockSkew", "00:01:00"));
        server.CreateAuthenticatedClient();

        await AssertRefusedAsync(server, id => _idp.Respond(Valid(id) with { ValidFrom = TimeSpan.FromMinutes(-10), ValidFor = TimeSpan.FromMinutes(5) }), "expired or not yet valid");
        await AssertRefusedAsync(server, id => _idp.Respond(Valid(id) with { ValidFrom = TimeSpan.FromMinutes(5) }), "expired or not yet valid");

        // Within the clock skew: accepted.
        var (_, ok) = await SignInAsync(server, id => Valid(id) with { ValidFrom = TimeSpan.FromSeconds(30) });
        Assert.Equal("/events", ok.Headers.Location!.OriginalString);

        await AssertRefusedAsync(server, _ => _idp.Respond(Valid(null)), "unsolicited response (IdP-initiated sign-in isn't supported)");
        await AssertRefusedAsync(
            server, id => _idp.Respond(Valid(id) with { ConfirmationInResponseTo = "_another-request" }), "no valid subject confirmation (wrong recipient, request or time)");

        // A response to another request than the one this browser started: validated, then refused at the sign-in.
        var (browser, _) = await StartAsync(server);
        var (_, otherRequest) = await StartAsync(server);
        var acs = await PostAsync(browser, FakeSamlIdp.Encode(_idp.Respond(Valid(otherRequest))));
        Assert.Equal("/login?error=failed", (await browser.GetAsync(acs.Headers.Location, Ct)).Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Refuses_sha1_unless_allowed_transient_name_ids_and_error_statuses()
    {
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();

        await AssertRefusedAsync(server, id => _idp.Respond(Valid(id) with { Sha1 = true }), "invalid or missing signature");
        await AssertRefusedAsync(server, id => _idp.Respond(Valid(id) with { NameIdFormat = FakeSamlIdp.Transient }), "transient NameID");
        await AssertRefusedAsync(server, id => _idp.Respond(Valid(id) with { Status = Saml2StatusCodes.Responder }), "the identity provider answered Responder");

        var sha1 = Server(("AutoProvision", "true"), ("AllowSha1", "true"));
        sha1.CreateAuthenticatedClient();
        var (_, ok) = await SignInAsync(sha1, id => Valid(id) with { Sha1 = true });
        Assert.Equal("/events", ok.Headers.Location!.OriginalString);
        Assert.Single(await Users(admin));
    }

    [Fact]
    public async Task Accepts_only_the_name_id_format_asked_for()
    {
        const string email = "urn:oasis:names:tc:SAML:1.1:nameid-format:emailAddress";
        var server = Server(("AutoProvision", "true"));
        var admin = server.CreateAuthenticatedClient();

        await AssertRefusedAsync(server, id => _idp.Respond(Valid(id) with { NameId = "a@corp.test", NameIdFormat = email }), "wrong NameID format");
        await AssertRefusedAsync(server, id => _idp.Respond(Valid(id) with { NameIdFormat = null }), "wrong NameID format");
        await AssertRefusedAsync(server, id => _idp.Respond(Valid(id) with { NameIdFormat = Unspecified }), "wrong NameID format");
        Assert.Single(await Users(admin));

        // With AllowUnspecifiedNameIdFormat: no format or the unspecified one too, never another.
        var lenient = Server(("AutoProvision", "true"), ("AllowUnspecifiedNameIdFormat", "true"));
        lenient.CreateAuthenticatedClient();
        foreach (var format in new[] { null, Unspecified, FakeSamlIdp.Persistent })
        {
            var (_, ok) = await SignInAsync(lenient, id => Valid(id) with { NameId = $"n-{format}", NameIdFormat = format });
            Assert.Equal("/events", ok.Headers.Location!.OriginalString);
        }

        await AssertRefusedAsync(lenient, id => _idp.Respond(Valid(id) with { NameIdFormat = email }), "wrong NameID format");

        // NameIdFormat empty: whichever the identity provider sends, but transient.
        var any = Server(("AutoProvision", "true"), ("NameIdFormat", ""));
        any.CreateAuthenticatedClient();
        var (_, emailOk) = await SignInAsync(any, id => Valid(id) with { NameId = "a@corp.test", NameIdFormat = email });
        Assert.Equal("/events", emailOk.Headers.Location!.OriginalString);
        await AssertRefusedAsync(any, id => _idp.Respond(Valid(id) with { NameIdFormat = FakeSamlIdp.Transient }), "transient NameID");
    }

    [Fact]
    public async Task A_signed_response_must_say_where_it_was_sent()
    {
        var server = Server(("AutoProvision", "true"));
        server.CreateAuthenticatedClient();

        foreach (var sign in new[] { Saml2AuthnResponseSignTypes.SignResponse, Saml2AuthnResponseSignTypes.SignAssertionAndResponse })
        {
            await AssertRefusedAsync(server, id => _idp.Respond(Valid(id) with { Destination = null, Sign = sign }), "signed response without a destination");
        }

        // An unsigned response around a signed assertion may leave it out.
        var (_, ok) = await SignInAsync(server, id => Valid(id) with { Destination = null });
        Assert.Equal("/events", ok.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task A_long_redirect_keeps_the_state_cookie_small_and_goes_to_the_default_page()
    {
        var server = Server(("AutoProvision", "true"));
        server.CreateAuthenticatedClient();

        // The SPA passes the page it was on, query and all.
        var browser = Browser(server);
        var start = await browser.GetAsync($"/api/auth/saml/login?redirect={Uri.EscapeDataString("/events?q=" + new string('x', 3000))}", Ct);
        var state = Assert.Single(start.Headers.GetValues("Set-Cookie"));
        Assert.True(state.Length < 1024, $"State cookie of {state.Length} bytes");
        var acs = await PostAsync(browser, FakeSamlIdp.Encode(_idp.Respond(Valid(FakeSamlIdp.ReadRequest(start.Headers.Location!).Id))));
        Assert.Equal("/events", (await browser.GetAsync(acs.Headers.Location, Ct)).Headers.Location!.OriginalString);

        // Escaped as the cookie holds it: 200 characters that JSON escapes 6 times over are too long too.
        var (_, escaped) = await SignInAsync(server, Valid, redirect: "/events?q=" + new string('<', 200));
        Assert.Equal("/events", escaped.Headers.Location!.OriginalString);

        // Up to the limit, kept.
        var kept = "/events?q=" + new string('y', SamlAuthentication.MaxRedirectLength - 10);
        var (_, ok) = await SignInAsync(server, Valid, redirect: kept);
        Assert.Equal(kept, ok.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Refuses_malformed_oversized_and_dtd_responses()
    {
        var server = Server(("AutoProvision", "true"));
        server.CreateAuthenticatedClient();

        await AssertRefusedAsync(server, _ => "<not-saml/>", "invalid response");
        await AssertRefusedAsync(
            server,
            id => "<!DOCTYPE r [<!ENTITY x SYSTEM \"file:///etc/passwd\">]>" + _idp.Respond(Valid(id)).Replace("u-1", "&x;", StringComparison.Ordinal),
            "malformed response");

        var browser = Browser(server);
        var notBase64 = await PostAsync(browser, "%%%");
        Assert.Equal("/login?error=failed", notBase64.Headers.Location!.OriginalString);
        var oversized = await PostAsync(browser, new string('A', SamlServiceProvider.MaxResponseLength + 4));
        Assert.Equal("/login?error=failed", oversized.Headers.Location!.OriginalString);
        var empty = await browser.PostAsync("/api/auth/saml/acs", new FormUrlEncodedContent([new("RelayState", "x")]), Ct);
        Assert.Equal("/login?error=failed", empty.Headers.Location!.OriginalString);

        var admin = server.CreateAuthenticatedClient();
        Assert.Contains(("auth.login", "anonymous", null, "SAML refused: no SAMLResponse, or too large"), await Audit(admin, "outcome=failure"));
        Assert.Contains(("auth.login", "anonymous", null, "SAML refused: malformed response"), await Audit(admin, "outcome=failure"));
    }

    [Fact]
    public async Task Decrypts_encrypted_assertions_and_signs_requests_with_its_own_certificate()
    {
        var certificate = FakeSamlIdp.CreateCertificate("telltail.test");
        var pfx = Path.GetTempFileName();
        _files.Add(pfx);
        await File.WriteAllBytesAsync(pfx, certificate.Export(X509ContentType.Pkcs12, "pfx-password"), Ct);
        var server = Server(("AutoProvision", "true"), ("CertificateFile", pfx), ("CertificatePassword", "pfx-password"), ("SignAuthnRequests", "true"));
        server.CreateAuthenticatedClient();
        var publicOnly = X509CertificateLoader.LoadCertificate(certificate.Export(X509ContentType.Cert));

        var (browser, response) = await SignInAsync(server, id => Valid(id) with { NameId = "secret", EncryptFor = publicOnly });
        Assert.Equal("/events", response.Headers.Location!.OriginalString);
        Assert.Equal("secret", (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User!.UserName);

        // Encrypted for another key: can't be read.
        await AssertRefusedAsync(server, id => _idp.Respond(Valid(id) with { EncryptFor = FakeSamlIdp.CreateCertificate("other.test") }), "invalid response");

        // AES-GCM with RSA-OAEP (SHA-256) too; never RSA PKCS#1 v1.5 key transport, or content encryption other than AES.
        var (_, gcm) = await SignInAsync(server, id => Valid(id) with
        {
            NameId = "gcm",
            EncryptFor = publicOnly,
            DataEncryption = "http://www.w3.org/2009/xmlenc11#aes256-gcm",
            KeyEncryption = "http://www.w3.org/2009/xmlenc11#rsa-oaep",
        });
        Assert.Equal("/events", gcm.Headers.Location!.OriginalString);
        const string refused = "encrypted with an algorithm TellTail doesn't accept";
        await AssertRefusedAsync(server, id => _idp.Respond(Valid(id) with { EncryptFor = publicOnly, KeyEncryption = "http://www.w3.org/2001/04/xmlenc#rsa-1_5" }), refused);
        await AssertRefusedAsync(
            server,
            id => FakeSamlIdp.Tamper(_idp.Respond(Valid(id) with { EncryptFor = publicOnly }), (xml, ns) =>
            {
                ns.AddNamespace("xenc", "http://www.w3.org/2001/04/xmlenc#");
                ((XmlElement)xml.SelectSingleNode("//xenc:EncryptedData/xenc:EncryptionMethod", ns)!).SetAttribute("Algorithm", "http://www.w3.org/2001/04/xmlenc#tripledes-cbc");
            }),
            refused);

        // The request is signed (HTTP-Redirect binding) with TellTail's key.
        var start = await Browser(server).GetAsync("/api/auth/saml/login", Ct);
        var (_, _, query) = FakeSamlIdp.ReadRequest(start.Headers.Location!);
        Assert.Equal("http://www.w3.org/2001/04/xmldsig-more#rsa-sha256", query["SigAlg"]);
        var config = new Saml2Configuration
        {
            SignAuthnRequest = true,
            CertificateValidationMode = System.ServiceModel.Security.X509CertificateValidationMode.None,
            RevocationMode = X509RevocationMode.NoCheck,
        };
        config.SignatureValidationCertificates.Add(publicOnly);
        var request = new ITfoxtec.Identity.Saml2.Http.HttpRequest
        {
            Method = "GET",
            QueryString = start.Headers.Location!.Query,
            Query = query,
        };
        new Saml2RedirectBinding().Unbind(request, new Saml2AuthnRequest(config));

        // Its metadata publishes the certificate (public part only) and the assertion consumer.
        var metadata = await Browser(server).GetAsync("/api/auth/saml/metadata", Ct);
        Assert.Equal("application/samlmetadata+xml", metadata.Content.Headers.ContentType!.MediaType);
        var xml = new XmlDocument { XmlResolver = null };
        xml.LoadXml(await metadata.Content.ReadAsStringAsync(Ct));
        var ns = new XmlNamespaceManager(xml.NameTable);
        ns.AddNamespace("md", "urn:oasis:names:tc:SAML:2.0:metadata");
        ns.AddNamespace("ds", "http://www.w3.org/2000/09/xmldsig#");
        Assert.Equal(FakeSamlIdp.SpEntityId, xml.DocumentElement!.GetAttribute("entityID"));
        var sp = (XmlElement)xml.SelectSingleNode("/md:EntityDescriptor/md:SPSSODescriptor", ns)!;
        Assert.Equal(("true", "true"), (sp.GetAttribute("AuthnRequestsSigned"), sp.GetAttribute("WantAssertionsSigned")));
        var acs = (XmlElement)sp.SelectSingleNode("md:AssertionConsumerService", ns)!;
        Assert.Equal(("urn:oasis:names:tc:SAML:2.0:bindings:HTTP-POST", FakeSamlIdp.AcsUrl), (acs.GetAttribute("Binding"), acs.GetAttribute("Location")));
        Assert.Equal(["signing", "encryption"], sp.SelectNodes("md:KeyDescriptor", ns)!.Cast<XmlElement>().Select(k => k.GetAttribute("use")).Order().Reverse());
        foreach (XmlNode published in sp.SelectNodes("md:KeyDescriptor/ds:KeyInfo/ds:X509Data/ds:X509Certificate", ns)!)
        {
            var parsed = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(published.InnerText));
            Assert.Equal(certificate.Thumbprint, parsed.Thumbprint);
            Assert.False(parsed.HasPrivateKey);
        }

        Assert.DoesNotContain("PRIVATE", await metadata.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Metadata_without_a_certificate_asks_for_signed_assertions_only()
    {
        var server = Server();

        var metadata = await server.CreateClient().GetStringAsync("/api/auth/saml/metadata", Ct);

        Assert.Contains("WantAssertionsSigned=\"true\"", metadata, StringComparison.Ordinal);
        Assert.Contains("AuthnRequestsSigned=\"false\"", metadata, StringComparison.Ordinal);
        Assert.DoesNotContain("KeyDescriptor", metadata, StringComparison.Ordinal);
        Assert.Contains($"Location=\"{FakeSamlIdp.AcsUrl}\"", metadata, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reads_the_identity_provider_from_its_metadata_once_per_refresh_interval()
    {
        var server = MetadataServer();
        server.CreateAuthenticatedClient();

        for (var i = 0; i < 2; i++)
        {
            var (browser, response) = await SignInAsync(server, id => Valid(id) with { NameId = $"m-{i}" });
            Assert.Equal("/events", response.Headers.Location!.OriginalString);
        }

        Assert.Equal(1, _idp.MetadataFetches);
        await AssertRefusedAsync(server, id => _idp.Respond(Valid(id) with { SignWith = FakeSamlIdp.CreateCertificate("idp.test") }), "invalid or missing signature");
    }

    [Fact]
    public async Task A_metadata_outage_is_retried_after_a_minute_not_at_every_sign_in()
    {
        var clock = new ShiftedClock();
        _idp.MetadataDown = true;
        var server = MetadataServer(services => services.AddSingleton<TimeProvider>(clock));
        var admin = server.CreateAuthenticatedClient();

        for (var i = 0; i < 5; i++)
        {
            var start = await Browser(server).GetAsync("/api/auth/saml/login", Ct);
            Assert.Equal("/login?error=failed", start.Headers.Location!.OriginalString);
        }

        var acs = await PostAsync(Browser(server), FakeSamlIdp.Encode(_idp.Respond(Valid("_request"))));
        Assert.Equal("/login?error=failed", acs.Headers.Location!.OriginalString);

        // One request for all of them: no retries, and none until a minute has passed.
        Assert.Equal(1, _idp.MetadataFetches);
        Assert.Contains(("auth.login", "anonymous", null, "SAML refused: the identity provider's metadata can't be fetched"), await Audit(admin, "outcome=failure"));

        _idp.MetadataDown = false;
        clock.Offset = SamlIdentityProvider.RetryAfterFailure + TimeSpan.FromSeconds(1);
        var (_, ok) = await SignInAsync(server, Valid);
        Assert.Equal("/events", ok.Headers.Location!.OriginalString);
        Assert.Equal(2, _idp.MetadataFetches);
    }

    [Fact]
    public async Task A_rotated_metadata_certificate_is_fetched_early_at_most_once_a_minute()
    {
        var server = MetadataServer();
        server.CreateAuthenticatedClient();
        Assert.Equal("/events", (await SignInAsync(server, Valid)).Response.Headers.Location!.OriginalString);

        // The identity provider signs with a new certificate its metadata now publishes: fetched at once, not in an hour.
        var next = FakeSamlIdp.CreateCertificate("idp-next.test");
        _idp.PublishedCertificate = next;
        var (_, rotated) = await SignInAsync(server, id => Valid(id) with { NameId = "r-1", SignWith = next });
        Assert.Equal("/events", rotated.Headers.Location!.OriginalString);
        Assert.Equal(2, _idp.MetadataFetches);

        // Signatures of an unknown key don't fetch it again within the minute.
        for (var i = 0; i < 2; i++)
        {
            await AssertRefusedAsync(server, id => _idp.Respond(Valid(id) with { SignWith = FakeSamlIdp.CreateCertificate("idp.test") }), "invalid or missing signature");
        }

        Assert.Equal(2, _idp.MetadataFetches);

        // Configured certificates are pinned: never fetched early.
        var pinned = MetadataServer(saml: ("IdpCertificate", _idp.CertificatePem));
        pinned.CreateAuthenticatedClient();
        await AssertRefusedAsync(pinned, id => _idp.Respond(Valid(id) with { SignWith = next }), "invalid or missing signature");
        Assert.Equal(3, _idp.MetadataFetches);
    }

    [Fact]
    public async Task An_aggregate_of_metadata_needs_the_identity_providers_entity_id()
    {
        var other = new FakeSamlIdp();
        var otherEntity = Root(other.Metadata().Replace(FakeSamlIdp.EntityId, "https://other-idp.test/saml", StringComparison.Ordinal)
            .Replace(FakeSamlIdp.SsoUrl, "https://other-idp.test/sso", StringComparison.Ordinal));
        _idp.ServeMetadata = own => $"<md:EntitiesDescriptor xmlns:md=\"urn:oasis:names:tc:SAML:2.0:metadata\">{otherEntity}{Root(own)}</md:EntitiesDescriptor>";

        // Without the entity ID: refused, rather than trusting whichever entity comes first.
        var unpicked = MetadataServer();
        unpicked.CreateAuthenticatedClient();
        var start = await Browser(unpicked).GetAsync("/api/auth/saml/login", Ct);
        Assert.Equal("/login?error=failed", start.Headers.Location!.OriginalString);

        // With it: that entity's sign-on URL and certificate.
        var server = MetadataServer(saml: ("IdpEntityId", FakeSamlIdp.EntityId));
        server.CreateAuthenticatedClient();
        var (_, ok) = await SignInAsync(server, Valid);
        Assert.Equal("/events", ok.Headers.Location!.OriginalString);
        await AssertRefusedAsync(server, id => other.Respond(Valid(id)), "invalid or missing signature");

        static string Root(string xml)
        {
            var document = new XmlDocument { XmlResolver = null };
            document.LoadXml(xml);
            return document.DocumentElement!.OuterXml;
        }
    }

    [Fact]
    public async Task An_aborted_request_doesnt_cancel_the_early_metadata_fetch()
    {
        var server = MetadataServer();
        server.CreateAuthenticatedClient();
        Assert.Equal("/events", (await SignInAsync(server, Valid)).Response.Headers.Location!.OriginalString);

        // The identity provider rotates its certificate while its metadata is slow to come; the first response signed
        // with the new one fetches the metadata early, and its browser gives up meanwhile.
        var next = FakeSamlIdp.CreateCertificate("idp-next.test");
        _idp.PublishedCertificate = next;
        var fetching = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _idp.BeforeMetadata = async cancellationToken =>
        {
            fetching.TrySetResult();
            await slow.Task.WaitAsync(cancellationToken);
        };

        var (browser, requestId) = await StartAsync(server);
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var posting = browser.PostAsync("/api/auth/saml/acs", Form(FakeSamlIdp.Encode(_idp.Respond(Valid(requestId) with { SignWith = next }))), abort.Token);
        await fetching.Task.WaitAsync(Ct);
        await abort.CancelAsync();

        // Let the metadata come only once the request is gone (a fetch tied to it would be cancelled by now).
        _idp.BeforeMetadata = null;
        slow.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => posting);

        // The fetch went on regardless: the new certificate is trusted within the minute, from that one fetch.
        var signedIn = false;
        for (var attempt = 0; attempt < 50 && !signedIn; attempt++)
        {
            var (_, response) = await SignInAsync(server, id => Valid(id) with { NameId = $"a-{attempt}", SignWith = next });
            signedIn = response.Headers.Location!.OriginalString == "/events";
            if (!signedIn)
            {
                await Task.Delay(100, Ct);
            }
        }

        Assert.True(signedIn);
        Assert.Equal(2, _idp.MetadataFetches);
    }

    [Fact]
    public async Task Any_subject_confirmation_may_be_the_valid_bearer_one()
    {
        var server = Server(("AutoProvision", "true"));
        server.CreateAuthenticatedClient();

        Saml2SubjectConfirmation Expired(string requestId) => new(
            new Uri(FakeSamlIdp.Bearer),
            new Saml2SubjectConfirmationData
            {
                Recipient = new Uri(FakeSamlIdp.AcsUrl),
                InResponseTo = new Saml2Id(requestId),
                NotOnOrAfter = DateTime.UtcNow.AddMinutes(-10),
            });
        Saml2SubjectConfirmation SenderVouches(string _) => new(new Uri("urn:oasis:names:tc:SAML:2.0:cm:sender-vouches"));
        Saml2SubjectConfirmation OtherRecipient(string requestId) => new(
            new Uri(FakeSamlIdp.Bearer),
            new Saml2SubjectConfirmationData
            {
                Recipient = new Uri("https://elsewhere.test/acs"),
                InResponseTo = new Saml2Id(requestId),
                NotOnOrAfter = DateTime.UtcNow.AddMinutes(5),
            });

        var i = 0;
        foreach (var first in new Func<string, Saml2SubjectConfirmation>[] { Expired, SenderVouches, OtherRecipient })
        {
            var (_, ok) = await SignInAsync(server, id => Valid(id) with { NameId = $"c-{i++}", ConfirmationsBefore = [first(id)] });
            Assert.Equal("/events", ok.Headers.Location!.OriginalString);
        }

        // None valid: refused.
        await AssertRefusedAsync(
            server,
            id => _idp.Respond(Valid(id) with { Recipient = "https://elsewhere.test/acs", ConfirmationsBefore = [Expired(id), SenderVouches(id)] }),
            "no valid subject confirmation (wrong recipient, request or time)");
    }

    [Fact]
    public async Task Saml_sign_in_has_its_own_rate_limit_apart_from_password_login()
    {
        var settings = Settings();
        settings["Auth:LoginAttemptsPerMinute"] = "1";
        var server = Track(TellTailFactory.With(settings));
        var browser = Browser(server);
        var password = server.CreateClient();
        password.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
        Task<HttpResponseMessage> PasswordLoginAsync() =>
            password.PostAsJsonAsync("/api/auth/login", new { userName = "admin", password = "nope nope nope" }, Ct);

        // Password login used up: SAML sign-in, with three times the attempts, still works.
        Assert.Equal(HttpStatusCode.Unauthorized, (await PasswordLoginAsync()).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await PasswordLoginAsync()).StatusCode);

        // A sign-in takes two: starting it and the assertion consumer (completing it takes none).
        var (_, requestId) = await StartAsync(server, browser);
        var acs = await PostAsync(browser, FakeSamlIdp.Encode(_idp.Respond(Valid(requestId))));
        Assert.Equal(HttpStatusCode.SeeOther, acs.StatusCode);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync(acs.Headers.Location, Ct)).StatusCode);
        }

        (_, requestId) = await StartAsync(server, browser);

        // Used up: the browser lands on the login page, which says why, rather than on a bare 429.
        var start = await browser.GetAsync("/api/auth/saml/login", Ct);
        Assert.Equal(HttpStatusCode.SeeOther, start.StatusCode);
        Assert.Equal("/login?error=busy", start.Headers.Location!.OriginalString);
        var refused = await PostAsync(browser, FakeSamlIdp.Encode(_idp.Respond(Valid(requestId))));
        Assert.Equal(HttpStatusCode.SeeOther, refused.StatusCode);
        Assert.Equal("/login?error=busy", refused.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Wrong_passwords_never_lock_a_saml_user_without_a_password_out()
    {
        var settings = Settings(("AutoProvision", "true"));
        settings["Auth:LoginAttemptsPerMinute"] = "100";
        var server = Track(TellTailFactory.With(settings));
        server.CreateAuthenticatedClient();
        var dana = (string id) => Valid(id) with { NameId = "dana-id", Attributes = new() { ["email"] = ["dana@corp.test"] } };
        await SignInAsync(server, dana);

        var password = server.CreateClient();
        password.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
        for (var i = 0; i < 6; i++)
        {
            var login = await password.PostAsJsonAsync("/api/auth/login", new { userName = "dana@corp.test", password = "a wrong password" }, Ct);
            Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
            Assert.Contains("Invalid user name or password.", await login.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        var (browser, response) = await SignInAsync(server, dana);
        Assert.Equal("/events", response.Headers.Location!.OriginalString);
        Assert.Equal("dana@corp.test", (await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User!.UserName);
    }

    [Fact]
    public async Task Password_login_used_up_by_saml_sign_ins_isnt()
    {
        var settings = Settings();
        settings["Auth:LoginAttemptsPerMinute"] = "1";
        var server = Track(TellTailFactory.With(settings));
        var browser = Browser(server);
        for (var i = 0; i < 3; i++)
        {
            await browser.GetAsync("/api/auth/saml/login", Ct);
        }

        Assert.Equal("/login?error=busy", (await browser.GetAsync("/api/auth/saml/login", Ct)).Headers.Location!.OriginalString);
        var password = server.CreateClient();
        password.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
        var login = await password.PostAsJsonAsync("/api/auth/login", new { userName = "admin", password = "nope nope nope" }, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
    }

    [Fact]
    public async Task Trusts_any_of_several_configured_certificates()
    {
        var next = FakeSamlIdp.CreateCertificate("idp-next.test");
        var server = Server(("AutoProvision", "true"), ("IdpCertificate", _idp.CertificatePem + "\n" + next.ExportCertificatePem()));
        server.CreateAuthenticatedClient();

        var (_, response) = await SignInAsync(server, id => Valid(id) with { SignWith = next });

        Assert.Equal("/events", response.Headers.Location!.OriginalString);
    }

    [Theory]
    [InlineData("BaseUrl", "", "BaseUrl is required")]
    [InlineData("BaseUrl", "telltail.example.com", "BaseUrl is required")]
    [InlineData("IdpMetadataUrl", "http://idp.test/metadata", "must be an https:// URL")]
    [InlineData("IdpEntityId", "", "IdpEntityId is required")]
    [InlineData("IdpCertificate", "", "IdpCertificateFile is required")]
    [InlineData("IdpCertificate", "not a certificate", "isn't a certificate")]
    [InlineData("IdpCertificateFile", "no-such-file", "doesn't exist")]
    [InlineData("NameIdFormat", FakeSamlIdp.Transient, "can't be transient")]
    [InlineData("SignAuthnRequests", "true", "needs Auth:Saml:CertificateFile")]
    [InlineData("CertificateFile", "no-such-file", "doesn't exist")]
    [InlineData("DefaultRole", "none", "set Auth:Saml:Roles too")]
    [InlineData("DefaultRole", "Owner", "must be one of")]
    [InlineData("Roles:Owner:0", "owners", "is not a role")]
    [InlineData("ClockSkew", "00:30:00", "between 0 and 10 minutes")]
    public void Startup_refuses_unsafe_or_incomplete_settings(string key, string value, string message)
    {
        var settings = new Dictionary<string, string?>
        {
            ["IdpSsoUrl"] = FakeSamlIdp.SsoUrl,
            ["IdpEntityId"] = FakeSamlIdp.EntityId,
            ["IdpCertificate"] = _idp.CertificatePem,
            ["BaseUrl"] = FakeSamlIdp.BaseUrl,
        };
        if (key == "IdpMetadataUrl")
        {
            settings.Remove("IdpSsoUrl");
        }

        if (key == "IdpCertificateFile")
        {
            settings.Remove("IdpCertificate");
        }

        settings[key] = value;
        var options = new ConfigurationBuilder().AddInMemoryCollection(settings).Build().Get<SamlOptions>()!;

        var error = Assert.Throws<InvalidOperationException>(() => SamlOptions.Validate(options, Path.GetTempPath()));

        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Startup_fills_in_the_service_provider_urls()
    {
        var options = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["IdpSsoUrl"] = FakeSamlIdp.SsoUrl,
            ["IdpEntityId"] = FakeSamlIdp.EntityId,
            ["IdpCertificate"] = Convert.ToBase64String(_idp.Certificate.Export(X509ContentType.Cert)),
            ["BaseUrl"] = "https://logs.example.com/telltail/",
        }).Build().Get<SamlOptions>()!;

        SamlOptions.Validate(options, Path.GetTempPath());

        Assert.Equal("https://logs.example.com/telltail/api/auth/saml/acs", options.AcsUrl);
        Assert.Equal("https://logs.example.com/telltail/api/auth/saml/metadata", options.EntityId);
        Assert.Single(options.IdpCertificates);
    }

    private TellTailFactory Server(params (string Key, string Value)[] saml) => Track(TellTailFactory.With(Settings(saml)));

    /// <summary>A server reading the identity provider from <see cref="FakeSamlIdp.MetadataUrl"/>, with auto-provisioning.</summary>
    private TellTailFactory MetadataServer(Action<IServiceCollection>? services = null, params (string Key, string Value)[] saml)
    {
        var settings = new Dictionary<string, string>
        {
            ["Auth:Saml:IdpMetadataUrl"] = FakeSamlIdp.MetadataUrl,
            ["Auth:Saml:BaseUrl"] = FakeSamlIdp.BaseUrl,
            ["Auth:Saml:AutoProvision"] = "true",
        };
        foreach (var (key, value) in saml)
        {
            settings[$"Auth:Saml:{key}"] = value;
        }

        return Track(TellTailFactory.With(settings, s =>
        {
            s.AddHttpClient(SamlIdentityProvider.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => _idp);
            services?.Invoke(s);
        }));
    }

    /// <summary>Settings of a server trusting <see cref="FakeSamlIdp"/> without metadata, plus <paramref name="saml"/>.</summary>
    private Dictionary<string, string> Settings(params (string Key, string Value)[] saml)
    {
        var settings = new Dictionary<string, string>
        {
            ["Auth:Saml:IdpSsoUrl"] = FakeSamlIdp.SsoUrl,
            ["Auth:Saml:IdpEntityId"] = FakeSamlIdp.EntityId,
            ["Auth:Saml:IdpCertificate"] = _idp.CertificatePem,
            ["Auth:Saml:BaseUrl"] = FakeSamlIdp.BaseUrl,
        };
        foreach (var (key, value) in saml)
        {
            settings[$"Auth:Saml:{key}"] = value;
        }

        return settings;
    }

    private TellTailFactory Track(TellTailFactory server)
    {
        _servers.Add(server);
        return server;
    }

    private static FakeSamlIdp.Assertion Valid(string? requestId) => new() { RequestId = requestId };

    /// <summary>A browser: keeps cookies, follows no redirect, and sends no CSRF header (the identity provider's form post can't).</summary>
    private static HttpClient Browser(TellTailFactory server) =>
        server.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    private static FormUrlEncodedContent Form(string samlResponse) => new([new("SAMLResponse", samlResponse), new("RelayState", "ignored")]);

    private static Task<HttpResponseMessage> PostAsync(HttpClient browser, string samlResponse) => browser.PostAsync("/api/auth/saml/acs", Form(samlResponse), Ct);

    /// <summary>Starts a sign-in in <paramref name="browser"/> (a new one by default); returns it and the request's ID.</summary>
    private static async Task<(HttpClient Browser, string RequestId)> StartAsync(TellTailFactory server, HttpClient? browser = null, string redirect = "/events")
    {
        browser ??= Browser(server);
        var start = await browser.GetAsync($"/api/auth/saml/login?redirect={Uri.EscapeDataString(redirect)}", Ct);
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        return (browser, FakeSamlIdp.ReadRequest(start.Headers.Location!).Id);
    }

    /// <summary>Runs the browser side of a sign-in with <paramref name="respond"/>'s answer; returns the browser and the last response.</summary>
    private Task<(HttpClient Browser, HttpResponseMessage Response)> SignInAsync(
        TellTailFactory server, Func<string, FakeSamlIdp.Assertion> respond, string redirect = "/events") =>
        SignInAsync(server, id => _idp.Respond(respond(id)), redirect);

    private static async Task<(HttpClient Browser, HttpResponseMessage Response)> SignInAsync(TellTailFactory server, Func<string, string> respond, string redirect = "/events")
    {
        var (browser, requestId) = await StartAsync(server, redirect: redirect);
        var acs = await PostAsync(browser, FakeSamlIdp.Encode(respond(requestId)));
        if (acs.StatusCode != HttpStatusCode.SeeOther)
        {
            return (browser, acs);
        }

        Assert.StartsWith("/api/auth/saml/complete?ticket=", acs.Headers.Location!.OriginalString, StringComparison.Ordinal);

        // However many groups the assertion has: the ticket carries those the role mapping lists only.
        Assert.InRange(acs.Headers.Location!.OriginalString.Length, 1, 2048);
        var complete = await browser.GetAsync(acs.Headers.Location, Ct);
        Assert.Equal(HttpStatusCode.Redirect, complete.StatusCode);
        return (browser, complete);
    }

    /// <summary>The response is refused at the assertion consumer, audited with <paramref name="reason"/>, and nobody is signed in.</summary>
    private static async Task AssertRefusedAsync(TellTailFactory server, Func<string, string> respond, string reason)
    {
        var (browser, requestId) = await StartAsync(server);
        var acs = await PostAsync(browser, FakeSamlIdp.Encode(respond(requestId)));
        Assert.Equal(HttpStatusCode.Redirect, acs.StatusCode);
        Assert.Equal("/login?error=failed", acs.Headers.Location!.OriginalString);
        Assert.Null((await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User);

        var admin = server.CreateAuthenticatedClient();
        var (_, _, _, details) = (await Audit(admin, "outcome=failure")).First();
        Assert.Equal($"SAML refused: {reason}", details);
    }

    private static async Task CreateUserAsync(HttpClient admin, string userName, string role) =>
        (await admin.PostAsJsonAsync("/api/users", new { userName, password = TellTailFactory.AdminPassword, role }, Ct)).EnsureSuccessStatusCode();

    /// <summary>Audit entries, newest first, as (action, actor type, actor name, details).</summary>
    private static async Task<List<(string, string, string?, string?)>> Audit(HttpClient admin, string query) =>
        [.. (await admin.GetFromJsonAsync<AuditEndpoints.AuditPage>($"/api/audit?{query}", Ct))!.Entries
            .Select(e => (e.Action, e.Actor.Type, e.Actor.Name, e.Details))];

    private static async Task<List<UserRow>> Users(HttpClient admin) => (await admin.GetFromJsonAsync<List<UserRow>>("/api/users", Ct))!;

    /// <summary>The system clock moved by <see cref="Offset"/>.</summary>
    private sealed class ShiftedClock : TimeProvider
    {
        public TimeSpan Offset { get; set; }

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Offset;
    }

    private sealed record AuthStateDto(bool Enabled, bool SetupRequired, UserDto? User, SamlDto? Saml);

    private sealed record SamlDto(string DisplayName);

    private sealed record UserDto(string UserName, string? Role);

    private sealed record UserRow(string Id, string UserName, string? Role, bool Disabled, bool Sso, bool Ldap);
}
