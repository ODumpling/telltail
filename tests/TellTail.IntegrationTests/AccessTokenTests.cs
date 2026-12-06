using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.Users;
using TellTail.Server;
using static TellTail.Server.AccessTokenEndpoints;

namespace TellTail.IntegrationTests;

/// <summary>
/// Personal access tokens: a <c>ttu_</c> bearer token signs a request in as its user with their current role; created
/// only from a cookie sign-in, listed and revoked by their owner (and Admins), ended by expiry, disabling the user,
/// resetting their password or deleting them; no CSRF header needed without the cookie; accepted by the live tail hub.
/// </summary>
public sealed class AccessTokenTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TellTailFactory _server = new();

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task Owner_creates_lists_uses_and_revokes_a_token()
    {
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);

        var response = await viewer.PostAsJsonAsync("/api/auth/tokens", new { name = " laptop ", expiresInDays = 30 }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = (await response.Content.ReadFromJsonAsync<CreatedToken>(Ct))!;
        Assert.StartsWith(UserAccessTokenService.Prefix, created.Token, StringComparison.Ordinal);
        Assert.Equal("laptop", created.AccessToken.Name);
        Assert.StartsWith(created.AccessToken.Prefix, created.Token, StringComparison.Ordinal);
        Assert.InRange(created.AccessToken.ExpiresAt - created.AccessToken.CreatedAt, TimeSpan.FromDays(30), TimeSpan.FromDays(30.001));
        Assert.Null(created.AccessToken.LastUsedAt);

        var token = Bearer(created.Token);
        var state = await token.GetFromJsonAsync<JsonElement>("/api/auth/state", Ct);
        Assert.Equal(("viewer", "Viewer"), (state.GetProperty("user").GetProperty("userName").GetString(), state.GetProperty("user").GetProperty("role").GetString()));
        Assert.Equal(HttpStatusCode.OK, (await token.GetAsync("/api/events", Ct)).StatusCode);

        // The secret is never listed; the use is.
        var listed = await viewer.GetStringAsync("/api/auth/tokens", Ct);
        Assert.DoesNotContain(created.Token, listed, StringComparison.Ordinal);
        var tokens = JsonSerializer.Deserialize<List<TokenDto>>(listed, JsonSerializerOptions.Web)!;
        Assert.Equal([created.AccessToken.Id], tokens.Select(t => t.Id));
        Assert.NotNull(tokens[0].LastUsedAt);

        // Tokens list only their own user's tokens.
        var admin = _server.CreateAuthenticatedClient();
        Assert.Empty((await admin.GetFromJsonAsync<List<TokenDto>>("/api/auth/tokens", Ct))!);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync($"/api/auth/tokens/{created.AccessToken.Id}", Ct)).StatusCode);

        // Revoking with the token itself (logout from a script) works without the CSRF header.
        Assert.Equal(HttpStatusCode.NoContent, (await token.DeleteAsync($"/api/auth/tokens/{created.AccessToken.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await token.GetAsync("/api/events", Ct)).StatusCode);
        Assert.Empty((await viewer.GetFromJsonAsync<List<TokenDto>>("/api/auth/tokens", Ct))!);
    }

    [Fact]
    public async Task Create_validates_the_name_and_lifetime()
    {
        var admin = _server.CreateAuthenticatedClient();

        await AssertProblem(admin.PostAsJsonAsync("/api/auth/tokens", new { name = "" }, Ct), HttpStatusCode.BadRequest, "name");
        await AssertProblem(admin.PostAsJsonAsync("/api/auth/tokens", new { name = new string('n', 201) }, Ct), HttpStatusCode.BadRequest, "name");
        await AssertProblem(admin.PostAsJsonAsync("/api/auth/tokens", new { name = "t", expiresInDays = 0 }, Ct), HttpStatusCode.BadRequest, "expiresInDays");
        await AssertProblem(admin.PostAsJsonAsync("/api/auth/tokens", new { name = "t", expiresInDays = 366 }, Ct), HttpStatusCode.BadRequest, "expiresInDays");

        var created = await CreateAsync(admin, "default lifetime", expiresInDays: null);
        Assert.InRange(created.AccessToken.ExpiresAt - created.AccessToken.CreatedAt, TimeSpan.FromDays(90), TimeSpan.FromDays(90.001));
    }

    [Fact]
    public async Task A_token_cannot_create_tokens_and_anonymous_requests_are_rejected()
    {
        var admin = _server.CreateAuthenticatedClient();
        var token = Bearer((await CreateAsync(admin, "cli")).Token);

        var refused = await token.PostAsJsonAsync("/api/auth/tokens", new { name = "longer lived", expiresInDays = 365 }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("Access tokens can't create access tokens", (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("title").GetString());

        var anonymous = _server.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/auth/tokens", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Bearer("ttu_not-a-real-token").GetAsync("/api/auth/tokens", Ct)).StatusCode);
        Assert.Single((await admin.GetFromJsonAsync<List<TokenDto>>("/api/auth/tokens", Ct))!);
    }

    [Fact]
    public async Task Token_has_its_users_role_at_each_request()
    {
        var admin = _server.CreateAuthenticatedClient();
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        var token = Bearer((await CreateAsync(viewer, "script")).Token);
        var signal = new { title = "Errors", filter = "@Level = 'Error'" };

        Assert.Equal(HttpStatusCode.OK, (await token.GetAsync("/api/signals", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await token.PostAsJsonAsync("/api/signals", signal, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await token.GetAsync("/api/apikeys", Ct)).StatusCode);

        var id = await UserIdAsync(admin, "viewer");
        (await admin.PatchAsJsonAsync($"/api/users/{id}", new { role = "Editor" }, Ct)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Created, (await token.PostAsJsonAsync("/api/signals", signal, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await token.GetAsync("/api/apikeys", Ct)).StatusCode);

        (await admin.PatchAsJsonAsync($"/api/users/{id}", new { role = "Admin" }, Ct)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await token.GetAsync("/api/apikeys", Ct)).StatusCode);

        // Admin-only user changes made with a token are attributed to the token's user, naming the token.
        (await admin.PostAsJsonAsync("/api/users", new { userName = "dave", password = TellTailFactory.AdminPassword, role = "Editor" }, Ct)).EnsureSuccessStatusCode();
        var dave = await UserIdAsync(admin, "dave");
        Assert.Equal(HttpStatusCode.OK, (await token.PatchAsJsonAsync($"/api/users/{dave}", new { role = "Viewer" }, Ct)).StatusCode);
        var tokenId = Assert.Single((await viewer.GetFromJsonAsync<List<TokenDto>>("/api/auth/tokens", Ct))!).Id;
        await using var scope = _server.Services.CreateAsyncScope();
        var entry = await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().AuditEntries.AsNoTracking()
            .SingleAsync(e => e.Action == AuditActions.UserRoleChange && e.TargetName == "dave", Ct);
        Assert.Equal((AuditActorType.User, id, "viewer"), (entry.ActorType, entry.ActorId, entry.ActorName));
        Assert.Equal($"Role: Editor → Viewer; via access token 'script' (#{tokenId})", entry.Details);
    }

    [Fact]
    public async Task A_token_cannot_set_passwords_create_users_or_get_a_cookie()
    {
        var admin = _server.CreateAuthenticatedClient();
        var created = await CreateAsync(admin, "leaked");
        var token = Bearer(created.Token);
        var adminId = await UserIdAsync(admin, TellTailFactory.AdminUserName);
        (await admin.PostAsJsonAsync("/api/users", new { userName = "erin", password = TellTailFactory.AdminPassword, role = "Admin" }, Ct)).EnsureSuccessStatusCode();
        var erin = await UserIdAsync(admin, "erin");

        // Its own password, another user's, and a new user with a password: each would sign in with a cookie.
        foreach (var (path, body, title) in new (string, object, string)[]
        {
            ($"/api/users/{adminId}/password", new { password = "a password the thief knows" }, "Access tokens can't set passwords"),
            ($"/api/users/{erin}/password", new { password = "a password the thief knows" }, "Access tokens can't set passwords"),
            ("/api/users", new { userName = "mallory", password = "a password the thief knows", role = "Admin" }, "Access tokens can't create users"),
        })
        {
            var refused = await token.PostAsJsonAsync(path, body, Ct);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.False(refused.Headers.Contains("Set-Cookie"), path);
            Assert.Equal(title, (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("title").GetString());
        }

        Assert.DoesNotContain("mallory", await admin.GetStringAsync("/api/users", Ct), StringComparison.Ordinal);
        var browser = _server.CreateClient();
        browser.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.PostAsJsonAsync("/api/auth/login", new { userName = "erin", password = "a password the thief knows" }, Ct)).StatusCode);

        // The token (and the Admin's cookie) still work; API keys (send or read events only) can still be created with it.
        Assert.Equal(HttpStatusCode.OK, (await token.GetAsync("/api/users", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await token.PostAsJsonAsync("/api/apikeys", new { title = "ci", permissions = new[] { "ingest" } }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync($"/api/users/{erin}/password", new { password = "a fresh admin-set password" }, Ct)).StatusCode);
    }

    [Fact]
    public async Task A_token_cannot_enable_users_or_raise_roles_but_can_demote_and_disable()
    {
        var admin = _server.CreateAuthenticatedClient();
        var token = Bearer((await CreateAsync(admin, "leaked")).Token);
        foreach (var (name, role) in new[] { ("frank", "Viewer"), ("grace", "Admin"), ("heidi", "Editor") })
        {
            (await admin.PostAsJsonAsync("/api/users", new { userName = name, password = TellTailFactory.AdminPassword, role }, Ct)).EnsureSuccessStatusCode();
        }

        var frank = await UserIdAsync(admin, "frank");
        var grace = await UserIdAsync(admin, "grace");
        var heidi = await UserIdAsync(admin, "heidi");
        (await admin.PatchAsJsonAsync($"/api/users/{frank}", new { disabled = true }, Ct)).EnsureSuccessStatusCode();

        // Each would let an account's password (which the thief may know) sign in, or sign in with more access.
        foreach (var (id, body) in new (string, object)[]
        {
            (frank, new { disabled = false }),
            (frank, new { disabled = false, role = "Viewer" }),
            (heidi, new { role = "Admin" }),
            (frank, new { role = "Editor" }),
        })
        {
            var refused = await token.PatchAsJsonAsync($"/api/users/{id}", body, Ct);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("Access tokens can't enable users or raise roles", (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("title").GetString());
        }

        var users = (await admin.GetFromJsonAsync<List<UserEndpoints.UserSummary>>("/api/users", Ct))!;
        Assert.True(users.Single(u => u.Id == frank).Disabled);
        Assert.Equal(Role.Viewer, users.Single(u => u.Id == frank).Role);
        Assert.Equal(Role.Editor, users.Single(u => u.Id == heidi).Role);

        // Demoting and disabling (to contain an incident) still work with a token, and a no-op change is fine.
        Assert.Equal(HttpStatusCode.OK, (await token.PatchAsJsonAsync($"/api/users/{grace}", new { role = "Viewer" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await token.PatchAsJsonAsync($"/api/users/{heidi}", new { disabled = true, role = "Viewer" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await token.PatchAsJsonAsync($"/api/users/{frank}", new { disabled = true, role = "Viewer" }, Ct)).StatusCode);
        users = (await admin.GetFromJsonAsync<List<UserEndpoints.UserSummary>>("/api/users", Ct))!;
        Assert.Equal(Role.Viewer, users.Single(u => u.Id == grace).Role);
        Assert.Equal((Role.Viewer, true), (users.Single(u => u.Id == heidi).Role, users.Single(u => u.Id == heidi).Disabled));

        // With the cookie, an Admin still enables and promotes.
        Assert.Equal(HttpStatusCode.OK, (await admin.PatchAsJsonAsync($"/api/users/{frank}", new { disabled = false, role = "Admin" }, Ct)).StatusCode);
    }

    [Fact]
    public async Task Logout_with_a_token_signs_nothing_out_and_records_nothing()
    {
        var admin = _server.CreateAuthenticatedClient();
        var token = Bearer((await CreateAsync(admin, "cli")).Token);

        var logout = await token.PostAsync("/api/auth/logout", null, Ct);
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        Assert.False(logout.Headers.Contains("Set-Cookie"));
        Assert.Equal(HttpStatusCode.OK, (await token.GetAsync("/api/events", Ct)).StatusCode);
        await using var scope = _server.Services.CreateAsyncScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().AuditEntries.AnyAsync(e => e.Action == AuditActions.Logout, Ct));
    }

    [Fact]
    public async Task Expired_tokens_and_disabled_users_are_rejected()
    {
        var admin = _server.CreateAuthenticatedClient();
        var editor = _server.CreateAuthenticatedClient(Role.Editor);
        var expiring = await CreateAsync(editor, "expiring");
        var kept = Bearer((await CreateAsync(editor, "kept")).Token);

        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            var row = await db.UserAccessTokens.SingleAsync(t => t.Id == expiring.AccessToken.Id, Ct);
            row.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1);
            await db.SaveChangesAsync(Ct);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await Bearer(expiring.Token).GetAsync("/api/events", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await kept.GetAsync("/api/events", Ct)).StatusCode);

        // Disabling deletes the user's tokens; re-enabling doesn't bring them back.
        var id = await UserIdAsync(admin, "editor");
        (await admin.PatchAsJsonAsync($"/api/users/{id}", new { disabled = true }, Ct)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await kept.GetAsync("/api/events", Ct)).StatusCode);
        (await admin.PatchAsJsonAsync($"/api/users/{id}", new { disabled = false }, Ct)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await kept.GetAsync("/api/events", Ct)).StatusCode);
        Assert.Empty((await admin.GetFromJsonAsync<List<TokenDto>>($"/api/users/{id}/tokens", Ct))!);

        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var entries = scope.ServiceProvider.GetRequiredService<MetadataDbContext>().AuditEntries.AsNoTracking();
            Assert.Equal("2 access tokens revoked", (await entries.SingleAsync(e => e.Action == AuditActions.UserDisable, Ct)).Details);
        }
    }

    [Fact]
    public async Task A_disabled_users_token_is_rejected_even_if_it_still_exists()
    {
        _server.CreateAuthenticatedClient();
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        var token = Bearer((await CreateAsync(viewer, "t")).Token);

        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            await db.Users.Where(u => u.UserName == "viewer").ExecuteUpdateAsync(s => s.SetProperty(u => u.Disabled, true), Ct);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await token.GetAsync("/api/events", Ct)).StatusCode);
    }

    [Fact]
    public async Task Password_reset_and_user_deletion_end_the_users_tokens()
    {
        var admin = _server.CreateAuthenticatedClient();
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        var first = Bearer((await CreateAsync(viewer, "one")).Token);
        var id = await UserIdAsync(admin, "viewer");

        (await admin.PostAsJsonAsync($"/api/users/{id}/password", new { password = "a brand new password" }, Ct)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await first.GetAsync("/api/events", Ct)).StatusCode);

        var browser = _server.CreateClient();
        browser.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
        (await browser.PostAsJsonAsync("/api/auth/login", new { userName = "viewer", password = "a brand new password" }, Ct)).EnsureSuccessStatusCode();
        var second = Bearer((await CreateAsync(browser, "two")).Token);
        Assert.Equal(HttpStatusCode.OK, (await second.GetAsync("/api/events", Ct)).StatusCode);

        (await admin.DeleteAsync($"/api/users/{id}", Ct)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await second.GetAsync("/api/events", Ct)).StatusCode);
        await using var scope = _server.Services.CreateAsyncScope();
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().UserAccessTokens.ToListAsync(Ct));
    }

    [Fact]
    public async Task Admins_list_and_revoke_other_users_tokens()
    {
        var admin = _server.CreateAuthenticatedClient();
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        var created = await CreateAsync(viewer, "ci");
        var id = await UserIdAsync(admin, "viewer");

        Assert.Equal(["ci"], (await admin.GetFromJsonAsync<List<TokenDto>>($"/api/users/{id}/tokens", Ct))!.Select(t => t.Name));
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync($"/api/users/{id}/tokens", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/api/users/missing/tokens", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync($"/api/users/missing/tokens/{created.AccessToken.Id}", Ct)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/users/{id}/tokens/{created.AccessToken.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Bearer(created.Token).GetAsync("/api/events", Ct)).StatusCode);

        await using var scope = _server.Services.CreateAsyncScope();
        var entry = await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().AuditEntries.AsNoTracking()
            .SingleAsync(e => e.Action == AuditActions.AccessTokenRevoke, Ct);
        Assert.Equal((AuditTargets.AccessToken, "ci", "Owner: viewer", "admin"), (entry.TargetType, entry.TargetName, entry.Details, entry.ActorName));
    }

    [Fact]
    public async Task Csrf_header_is_needed_with_the_cookie_not_with_a_token()
    {
        var admin = _server.CreateAuthenticatedClient();
        var created = await CreateAsync(admin, "csrf");
        var signal = new { title = "Errors", filter = "@Level = 'Error'" };

        // Token alone: no header needed, also under /api/auth.
        var token = Bearer(created.Token);
        Assert.Equal(HttpStatusCode.Created, (await token.PostAsJsonAsync("/api/signals", signal, Ct)).StatusCode);

        // Cookie without the header: refused, with or without a token alongside.
        var cookie = await CookieAsync();
        foreach (var withToken in new[] { false, true })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/signals") { Content = JsonContent.Create(signal) };
            request.Headers.Add("Cookie", cookie);
            if (withToken)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", created.Token);
            }

            var client = _server.CreateClient(new() { HandleCookies = false });
            var response = await client.SendAsync(request, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("Missing CSRF header", (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("title").GetString());
        }

        // Both with the header: the token's user acts (and so can't create a token).
        using var mixed = new HttpRequestMessage(HttpMethod.Post, "/api/auth/tokens") { Content = JsonContent.Create(new { name = "mixed" }) };
        mixed.Headers.Add("Cookie", cookie);
        mixed.Headers.Add(UserAuthentication.CsrfHeader, "1");
        mixed.Headers.Authorization = new AuthenticationHeaderValue("Bearer", created.Token);
        Assert.Equal(HttpStatusCode.Forbidden, (await _server.CreateClient(new() { HandleCookies = false }).SendAsync(mixed, Ct)).StatusCode);
    }

    [Fact]
    public async Task Tokens_are_not_ingest_keys()
    {
        var admin = _server.CreateAuthenticatedClient();
        var token = Bearer((await CreateAsync(admin, "ingest")).Token);

        Assert.Equal(HttpStatusCode.Unauthorized, (await token.PostAsJsonAsync("/api/ingest/json", new[] { new { message = "hi" } }, Ct)).StatusCode);
        using var clef = new StringContent("{\"@t\":\"2026-01-01T00:00:00Z\",\"@m\":\"hi\"}\n");
        Assert.Equal(HttpStatusCode.Unauthorized, (await token.PostAsync("/ingest/clef", clef, Ct)).StatusCode);
    }

    [Fact]
    public async Task Live_tail_hub_takes_a_token_in_the_header_or_query_string()
    {
        var admin = _server.CreateAuthenticatedClient();
        var created = await CreateAsync(admin, "tail");

        // Long polling with the header, as the command-line client uses when WebSockets aren't available.
        await using (var polling = new HubConnectionBuilder()
            .WithUrl(new Uri(_server.Server.BaseAddress, TailHub.Path.TrimStart('/')), options =>
            {
                options.Transports = HttpTransportType.LongPolling;
                options.HttpMessageHandlerFactory = _ => _server.Server.CreateHandler();
                options.AccessTokenProvider = () => Task.FromResult<string?>(created.Token);
            })
            .Build())
        {
            await polling.StartAsync(Ct);
            var batches = await LiveTailTests.TailAsync(polling, Ct);
            (await _server.CreateClient().PostAsJsonAsync("/api/ingest/json", new[] { new { message = "over polling" } }, Ct)).EnsureSuccessStatusCode();
            var batch = await batches.ReadAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);
            Assert.Equal("over polling", Assert.Single(batch.Events).Message);
        }

        // WebSockets with the token in the query string, as browsers must send it.
        await using var socket = Socket(created.Token);
        await socket.StartAsync(Ct);
        await LiveTailTests.TailAsync(socket, Ct);

        // Elsewhere the query string is no credential.
        Assert.Equal(HttpStatusCode.Unauthorized, (await _server.CreateClient().GetAsync($"/api/events?access_token={created.Token}", Ct)).StatusCode);

        // A revoked token can't connect.
        var negotiate = $"{TailHub.Path}/negotiate?negotiateVersion=1&access_token={Uri.EscapeDataString(created.Token)}";
        Assert.Equal(HttpStatusCode.OK, (await _server.CreateClient().PostAsync(negotiate, null, Ct)).StatusCode);
        (await admin.DeleteAsync($"/api/auth/tokens/{created.AccessToken.Id}", Ct)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await _server.CreateClient().PostAsync(negotiate, null, Ct)).StatusCode);
    }

    [Theory]
    [InlineData("token")]
    [InlineData("key")]
    public async Task Live_tail_stops_once_the_token_or_key_is_revoked(string credential)
    {
        await using var factory = TellTailFactory.With(new Dictionary<string, string> { ["LiveTail:RecheckInterval"] = "00:00:00.200" });
        var admin = factory.CreateAuthenticatedClient();
        string secret;
        Func<Task> revoke;
        if (credential == "token")
        {
            var created = await CreateAsync(admin, "tail");
            (secret, revoke) = (created.Token, () => admin.DeleteAsync($"/api/auth/tokens/{created.AccessToken.Id}", Ct));
        }
        else
        {
            var response = await admin.PostAsJsonAsync("/api/apikeys", new { title = "tail", permissions = new[] { "read" } }, Ct);
            var created = (await response.Content.ReadFromJsonAsync<ApiKeyEndpoints.CreatedApiKey>(Ct))!;
            (secret, revoke) = (created.Token, () => admin.DeleteAsync($"/api/apikeys/{created.ApiKey.Id}", Ct));
        }

        await using var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(factory.Server.BaseAddress, TailHub.Path.TrimStart('/')), options =>
            {
                options.Transports = HttpTransportType.LongPolling;
                options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
                options.AccessTokenProvider = () => Task.FromResult<string?>(secret);
            })
            .Build();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.Closed += _ =>
        {
            closed.TrySetResult();
            return Task.CompletedTask;
        };
        await hub.StartAsync(Ct);
        await LiveTailTests.TailAsync(hub, Ct, "@Message = 'never sent'");

        await revoke();
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Fact]
    public async Task Live_tail_hub_takes_a_read_api_key()
    {
        var admin = _server.CreateAuthenticatedClient();
        var read = await ApiKeyAsync(admin, "read");
        var ingestOnly = await ApiKeyAsync(admin, "ingest");

        await using var hub = KeyHub(read);
        await hub.StartAsync(Ct);
        await LiveTailTests.TailAsync(hub, Ct);

        await using var refused = KeyHub(ingestOnly);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => refused.StartAsync(Ct));
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
    }

    [Fact]
    public async Task With_sign_in_off_there_are_no_tokens()
    {
        await using var open = TellTailFactory.With(new Dictionary<string, string> { ["Auth:Enabled"] = "false" });
        var client = open.CreateClient();
        var response = await client.GetAsync("/api/auth/tokens", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Sign-in is off", (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/signals", Ct)).StatusCode);
    }

    private HubConnection Socket(string token) =>
        new HubConnectionBuilder()
            .WithUrl(new Uri(_server.Server.BaseAddress, TailHub.Path.TrimStart('/')), options =>
            {
                options.Transports = HttpTransportType.WebSockets;
                options.SkipNegotiation = true;
                options.WebSocketFactory = (context, cancellationToken) =>
                {
                    var uri = new UriBuilder(context.Uri) { Query = $"access_token={Uri.EscapeDataString(token)}" }.Uri;
                    return new ValueTask<System.Net.WebSockets.WebSocket>(_server.Server.CreateWebSocketClient().ConnectAsync(uri, cancellationToken));
                };
            })
            .Build();

    private HubConnection KeyHub(string key) =>
        new HubConnectionBuilder()
            .WithUrl(new Uri(_server.Server.BaseAddress, TailHub.Path.TrimStart('/')), options =>
            {
                options.Transports = HttpTransportType.LongPolling;
                options.HttpMessageHandlerFactory = _ => _server.Server.CreateHandler();
                options.AccessTokenProvider = () => Task.FromResult<string?>(key);
            })
            .Build();

    private static async Task<string> ApiKeyAsync(HttpClient admin, string permission)
    {
        var response = await admin.PostAsJsonAsync("/api/apikeys", new { title = permission, permissions = new[] { permission } }, Ct);
        return (await response.Content.ReadFromJsonAsync<ApiKeyEndpoints.CreatedApiKey>(Ct))!.Token;
    }

    private async Task<string> CookieAsync()
    {
        var client = _server.CreateClient(new() { HandleCookies = false });
        client.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
        var login = await client.PostAsJsonAsync("/api/auth/login", new { userName = TellTailFactory.AdminUserName, password = TellTailFactory.AdminPassword }, Ct);
        login.EnsureSuccessStatusCode();
        return login.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]).Single(c => c.StartsWith(UserAuthentication.CookieName + "=", StringComparison.Ordinal));
    }

    private HttpClient Bearer(string token)
    {
        var client = _server.CreateClient(new() { HandleCookies = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<CreatedToken> CreateAsync(HttpClient client, string name, int? expiresInDays = 30)
    {
        var response = await client.PostAsJsonAsync("/api/auth/tokens", new { name, expiresInDays }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CreatedToken>(Ct))!;
    }

    private static async Task<string> UserIdAsync(HttpClient admin, string userName) =>
        (await admin.GetFromJsonAsync<List<UserEndpoints.UserSummary>>("/api/users", Ct))!.Single(u => u.UserName == userName).Id;

    private static async Task AssertProblem(Task<HttpResponseMessage> send, HttpStatusCode status, string field)
    {
        var response = await send;
        Assert.Equal(status, response.StatusCode);
        Assert.True((await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").TryGetProperty(field, out _), field);
    }
}
