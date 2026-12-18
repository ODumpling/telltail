using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Data;
using TellTail.Data.Users;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>Roles per endpoint, user management, and what disabling, deleting or resetting a user does to their sessions.</summary>
public sealed class RoleTests : IAsyncDisposable
{
    private const string Password = TellTailFactory.AdminPassword;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TellTailFactory _server = new();

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
    }

    public static TheoryData<string, string, int, int, int, int> Matrix => new()
    {
        // method, path, anonymous, Viewer, Editor, Admin
        { "GET", "/api/events", 401, 200, 200, 200 },
        { "GET", "/api/events/export?format=csv", 401, 200, 200, 200 },
        { "GET", "/api/events/rate-change?from=2026-12-03T10:00:00Z&to=2026-12-03T11:00:00Z", 401, 200, 200, 200 },
        { "GET", "/api/events/0193a5c2-7d1e-7c3a-8f00-123456789abc", 401, 404, 404, 404 },
        { "POST", "/api/query", 401, 200, 200, 200 },
        { "GET", "/api/admin/storage", 401, 200, 200, 200 },
        { "GET", "/api/admin/storage/usage?by=service", 401, 403, 403, 200 },
        { "GET", "/api/apikeys", 401, 403, 403, 200 },
        { "POST", "/api/apikeys", 401, 403, 403, 201 },
        { "DELETE", "/api/apikeys/999", 401, 403, 403, 404 },
        { "GET", "/api/users", 401, 403, 403, 200 },
        { "POST", "/api/users", 401, 403, 403, 201 },
        { "PATCH", "/api/users/missing", 401, 403, 403, 404 },
        { "POST", "/api/users/missing/password", 401, 403, 403, 404 },
        { "DELETE", "/api/users/missing", 401, 403, 403, 404 },
        { "GET", "/api/access-policies", 401, 403, 403, 200 },
        { "GET", "/api/access-policies/999", 401, 403, 403, 404 },
        { "POST", "/api/access-policies", 401, 403, 403, 201 },
        { "PUT", "/api/access-policies/999", 401, 403, 403, 404 },
        { "DELETE", "/api/access-policies/999", 401, 403, 403, 404 },
        { "GET", "/api/retention", 401, 403, 403, 200 },
        { "PUT", "/api/retention", 401, 403, 403, 200 },
        { "POST", "/api/retention/run", 401, 403, 403, 200 },
        { "GET", "/api/alerts", 401, 200, 200, 200 },
        { "GET", "/api/alerts/999", 401, 404, 404, 404 },
        { "GET", "/api/alerts/999/history", 401, 404, 404, 404 },
        { "GET", "/api/alerts/999/groups", 401, 404, 404, 404 },
        { "POST", "/api/alerts", 401, 403, 201, 201 },
        { "PUT", "/api/alerts/999", 401, 403, 404, 404 },
        { "PUT", "/api/alerts/999/muted", 401, 403, 404, 404 },
        { "PUT", "/api/alerts/999/groups/0123456789abcdef0123456789abcdef/muted", 401, 403, 404, 404 },
        { "DELETE", "/api/alerts/999/groups/0123456789abcdef0123456789abcdef", 401, 403, 404, 404 },
        { "POST", "/api/alerts/999/test", 401, 403, 404, 404 },
        { "POST", "/api/alerts/preview", 401, 403, 200, 200 },
        { "DELETE", "/api/alerts/999", 401, 403, 404, 404 },
        { "GET", "/api/audit", 401, 403, 403, 200 },
        { "GET", "/api/dashboards", 401, 200, 200, 200 },
        { "GET", "/api/dashboards/999", 401, 404, 404, 404 },
        { "POST", "/api/dashboards", 401, 403, 201, 201 },
        { "PUT", "/api/dashboards/999", 401, 403, 404, 404 },
        { "DELETE", "/api/dashboards/999", 401, 403, 404, 404 },
        { "GET", "/api/query-history", 401, 200, 200, 200 },
        { "POST", "/api/query-history", 401, 200, 200, 200 },
        { "DELETE", "/api/query-history", 401, 204, 204, 204 },
    };

    [Theory]
    [MemberData(nameof(Matrix))]
    public async Task Each_endpoint_needs_its_role(string method, string path, int anonymous, int viewer, int editor, int admin)
    {
        var clients = new (HttpClient Client, int Expected)[]
        {
            (Browser(), anonymous),
            (_server.CreateAuthenticatedClient(Role.Viewer), viewer),
            (_server.CreateAuthenticatedClient(Role.Editor), editor),
            (_server.CreateAuthenticatedClient(), admin),
        };

        foreach (var (client, expected) in clients)
        {
            var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (method is "POST" or "PATCH" or "PUT")
            {
                request.Content = JsonContent.Create(path switch
                {
                    "/api/apikeys" => new { title = "matrix" },
                    "/api/users" => (object)new { userName = $"new{Guid.NewGuid():N}", password = Password, role = "Viewer" },
                    "/api/users/missing/password" => new { password = Password },
                    "/api/access-policies" => new { name = $"p{Guid.NewGuid():N}" },
                    "/api/access-policies/999" => new { name = "p" },
                    "/api/retention" => new { eventsDays = 30 },
                    "/api/retention/run" => new { },
                    "/api/query" => new { query = "select count(*)" },
                    "/api/query-history" => new { kind = "events", query = "'timeout'" },
                    "/api/alerts" or "/api/alerts/999" => new { title = "t", query = "", @operator = ">", threshold = 1, window = "5m", interval = "1m", suppressFor = "0s" },
                    "/api/alerts/999/muted" or "/api/alerts/999/groups/0123456789abcdef0123456789abcdef/muted" => new { muted = true },
                    "/api/dashboards" or "/api/dashboards/999" => new { title = "t", panels = new[] { new { title = "p", query = "select count(*)", visualization = "chart", width = 6, height = 2 } } },
                    "/api/alerts/999/test" => new { },
                    "/api/alerts/preview" => new { query = "", window = "10m" },
                    _ => new { role = "Viewer" },
                });
            }

            Assert.Equal((HttpStatusCode)expected, (await client.SendAsync(request, Ct)).StatusCode);
        }
    }

    [Fact]
    public async Task Policies_are_ranked_Admin_over_Editor_over_Viewer()
    {
        var authorization = _server.Services.GetRequiredService<IAuthorizationService>();
        var expected = new Dictionary<string, string[]>
        {
            [Role.Viewer] = [UserAuthentication.ViewerPolicy],
            [Role.Editor] = [UserAuthentication.ViewerPolicy, UserAuthentication.EditorPolicy],
            [Role.Admin] = [UserAuthentication.ViewerPolicy, UserAuthentication.EditorPolicy, UserAuthentication.AdminPolicy],
            ["Unknown"] = [],
        };

        foreach (var (role, allowed) in expected)
        {
            var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "u"), new Claim(ClaimTypes.Role, role)], IdentityConstants.ApplicationScheme));
            foreach (var policy in new[] { UserAuthentication.ViewerPolicy, UserAuthentication.EditorPolicy, UserAuthentication.AdminPolicy })
            {
                Assert.Equal(allowed.Contains(policy), (await authorization.AuthorizeAsync(user, policy)).Succeeded);
            }
        }
    }

    [Fact]
    public async Task Auth_state_and_login_report_the_role()
    {
        _server.CreateAuthenticatedClient(Role.Editor, "ed");

        var client = Browser();
        var login = await client.PostAsJsonAsync("/api/auth/login", new { userName = "ed", password = Password }, Ct);
        Assert.Equal("Editor", (await login.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("role").GetString());
        var state = await client.GetFromJsonAsync<JsonElement>("/api/auth/state", Ct);
        Assert.Equal("Editor", state.GetProperty("user").GetProperty("role").GetString());
    }

    [Fact]
    public async Task A_user_with_a_name_over_the_new_cap_still_signs_in_and_is_managed()
    {
        var admin = _server.CreateAuthenticatedClient();

        // Saved before the cap (SQLite doesn't enforce the column's length).
        var longName = new string('x', TellTailUser.MaxUserNameLength + 1);
        string id;
        using (var scope = _server.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<TellTailUser>>();
            var user = new TellTailUser(longName);
            Assert.True((await users.CreateAsync(user, Password)).Succeeded);
            Assert.True((await users.AddToRoleAsync(user, Role.Viewer)).Succeeded);
            id = user.Id;
        }

        // A failed attempt (saves the failure count), then the right password.
        var browser = _server.CreateClient();
        browser.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.PostAsJsonAsync("/api/auth/login", new { userName = longName, password = "wrong password!!" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsJsonAsync("/api/auth/login", new { userName = longName, password = Password }, Ct)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await admin.PatchAsJsonAsync($"/api/users/{id}", new { disabled = true }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/users/{id}", Ct)).StatusCode);
    }

    [Fact]
    public async Task Admin_creates_lists_and_validates_users()
    {
        var admin = _server.CreateAuthenticatedClient();

        var created = await admin.PostAsJsonAsync("/api/users", new { userName = " bob ", password = Password, role = "editor" }, Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var bob = (await created.Content.ReadFromJsonAsync<UserSummary>(Ct))!;
        Assert.Equal(("bob", "Editor", false), (bob.UserName, bob.Role, bob.Disabled));

        await AssertValidationError(admin.PostAsJsonAsync("/api/users", new { userName = "BOB", password = Password, role = "Viewer" }, Ct), "userName");
        await AssertValidationError(admin.PostAsJsonAsync("/api/users", new { userName = "carol", password = "short", role = "Viewer" }, Ct), "password");
        await AssertValidationError(admin.PostAsJsonAsync("/api/users", new { userName = "carol", password = Password, role = "Owner" }, Ct), "role");
        await AssertValidationError(admin.PostAsJsonAsync("/api/users", new { userName = "", password = Password, role = "Viewer" }, Ct), "userName");
        // The user name column holds 256 characters; PostgreSQL enforces it, SQLite wouldn't.
        await AssertValidationError(admin.PostAsJsonAsync("/api/users", new { userName = new string('c', 257), password = Password, role = "Viewer" }, Ct), "userName");
        Assert.Equal(
            HttpStatusCode.Created,
            (await admin.PostAsJsonAsync("/api/users", new { userName = new string('d', 256), password = Password, role = "Viewer" }, Ct)).StatusCode);
        await AssertValidationError(admin.PatchAsJsonAsync($"/api/users/{bob.Id}", new { role = "Owner" }, Ct), "role");

        var users = (await admin.GetFromJsonAsync<List<UserSummary>>("/api/users", Ct))!;
        Assert.Equal([("admin", "Admin"), ("bob", "Editor"), (new string('d', 256), "Viewer")], users.Select(u => (u.UserName, u.Role)));
    }

    [Fact]
    public async Task Role_changes_apply_to_existing_sessions_at_once()
    {
        var admin = _server.CreateAuthenticatedClient();
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        var id = await IdOf(admin, "viewer");
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/apikeys", Ct)).StatusCode);

        var promoted = await admin.PatchAsJsonAsync($"/api/users/{id}", new { role = "Admin" }, Ct);
        Assert.Equal("Admin", (await promoted.Content.ReadFromJsonAsync<UserSummary>(Ct))!.Role);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/apikeys", Ct)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await admin.PatchAsJsonAsync($"/api/users/{id}", new { role = "Viewer" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/apikeys", Ct)).StatusCode);
        Assert.Equal(1L, await Scalar($"SELECT COUNT(*) FROM AspNetUserRoles WHERE UserId = '{id}'"));
    }

    [Fact]
    public async Task Disabled_user_is_signed_out_and_cannot_sign_in()
    {
        var admin = _server.CreateAuthenticatedClient();
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        var id = await IdOf(admin, "viewer");
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/events", Ct)).StatusCode);

        var disabled = await admin.PatchAsJsonAsync($"/api/users/{id}", new { disabled = true }, Ct);
        Assert.True((await disabled.Content.ReadFromJsonAsync<UserSummary>(Ct))!.Disabled);
        Assert.Equal(HttpStatusCode.Unauthorized, (await viewer.GetAsync("/api/events", Ct)).StatusCode);
        var login = await Browser().PostAsJsonAsync("/api/auth/login", new { userName = "viewer", password = Password }, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
        Assert.Equal("Invalid user name or password.", (await login.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("title").GetString());

        // Re-enabling allows a new sign-in, not the old session.
        Assert.Equal(HttpStatusCode.OK, (await admin.PatchAsJsonAsync($"/api/users/{id}", new { disabled = false }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await viewer.GetAsync("/api/events", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Browser().PostAsJsonAsync("/api/auth/login", new { userName = "viewer", password = Password }, Ct)).StatusCode);
    }

    [Fact]
    public async Task Password_reset_ends_the_users_sessions_and_unlocks()
    {
        var admin = _server.CreateAuthenticatedClient();
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        var id = await IdOf(admin, "viewer");
        for (var i = 0; i < 5; i++)
        {
            await Browser().PostAsJsonAsync("/api/auth/login", new { userName = "viewer", password = $"wrong password {i}" }, Ct);
        }

        await AssertValidationError(admin.PostAsJsonAsync($"/api/users/{id}/password", new { password = "short" }, Ct), "password");
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync($"/api/users/{id}/password", new { password = "a brand new password" }, Ct)).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await viewer.GetAsync("/api/events", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Browser().PostAsJsonAsync("/api/auth/login", new { userName = "viewer", password = Password }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Browser().PostAsJsonAsync("/api/auth/login", new { userName = "viewer", password = "a brand new password" }, Ct)).StatusCode);

        // An admin resetting their own password stays signed in.
        var adminId = await IdOf(admin, "admin");
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync($"/api/users/{adminId}/password", new { password = "admin's new password" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/users", Ct)).StatusCode);
    }

    [Fact]
    public async Task Deleted_user_is_signed_out()
    {
        var admin = _server.CreateAuthenticatedClient();
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        var id = await IdOf(admin, "viewer");

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/users/{id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await viewer.GetAsync("/api/events", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Browser().PostAsJsonAsync("/api/auth/login", new { userName = "viewer", password = Password }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync($"/api/users/{id}", Ct)).StatusCode);
        Assert.Equal(0L, await Scalar($"SELECT COUNT(*) FROM AspNetUserRoles WHERE UserId = '{id}'"));
    }

    [Fact]
    public async Task Admin_cannot_lock_themselves_out()
    {
        var admin = _server.CreateAuthenticatedClient();
        var id = await IdOf(admin, "admin");
        _server.CreateAuthenticatedClient(Role.Admin, "admin2");

        Assert.Equal(HttpStatusCode.Conflict, (await admin.PatchAsJsonAsync($"/api/users/{id}", new { role = "Viewer" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PatchAsJsonAsync($"/api/users/{id}", new { disabled = true }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.DeleteAsync($"/api/users/{id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PatchAsJsonAsync($"/api/users/{id}", new { role = "Admin", disabled = false }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/users", Ct)).StatusCode);
    }

    [Fact]
    public async Task Two_admins_demoting_each_other_leave_one_admin()
    {
        var first = _server.CreateAuthenticatedClient();
        var second = _server.CreateAuthenticatedClient(Role.Admin, "admin2");
        var firstId = await IdOf(first, "admin");
        var secondId = await IdOf(first, "admin2");

        var results = await Task.WhenAll(
            first.PatchAsJsonAsync($"/api/users/{secondId}", new { role = "Viewer" }, Ct),
            second.PatchAsJsonAsync($"/api/users/{firstId}", new { role = "Viewer" }, Ct));

        Assert.Single(results, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Single(results, r => r.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.Forbidden);
        Assert.Equal(1L, await Scalar("SELECT COUNT(*) FROM AspNetUserRoles WHERE RoleId = 'admin'"));
    }

    [Fact]
    public async Task A_change_queued_behind_the_callers_disabling_is_refused()
    {
        var authorized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = TellTailFactory.With(
            new Dictionary<string, string>(),
            services => services.AddSingleton<IAuthorizationMiddlewareResultHandler>(new SignalOnDelete(authorized)));
        var admin = server.CreateAuthenticatedClient();
        var second = server.CreateAuthenticatedClient(Role.Admin, "admin2");
        var victimId = await IdOf(admin, "admin");
        var secondId = await IdOf(admin, "admin2");
        var gate = server.Services.GetRequiredService<UserAuthentication.UserGate>();

        // admin2's delete passes authorization, then waits for the gate while admin2 is disabled.
        await gate.Lock.WaitAsync(Ct);
        Task<HttpResponseMessage> queued;
        try
        {
            queued = second.DeleteAsync($"/api/users/{victimId}", Ct);
            await authorized.Task.WaitAsync(Ct);
            await using var connection = new SqliteConnection(SqliteMetadataDbContext.ConnectionString(server.DataPath));
            await connection.OpenAsync(Ct);
            await using var command = connection.CreateCommand();
            command.CommandText = $"UPDATE AspNetUsers SET Disabled = 1 WHERE Id = '{secondId}'";
            await command.ExecuteNonQueryAsync(Ct);
        }
        finally
        {
            gate.Lock.Release();
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await queued).StatusCode);
        Assert.Equal(2, (await admin.GetFromJsonAsync<List<UserSummary>>("/api/users", Ct))!.Count);
    }

    [Fact]
    public async Task Last_enabled_admin_cannot_be_demoted_disabled_or_deleted()
    {
        // With sign-in off nobody is "self", so only the last-admin rule protects the admin.
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["Auth:Enabled"] = "false" });
        var client = server.CreateClient();
        var admin = await (await client.PostAsJsonAsync("/api/users", new { userName = "root", password = Password, role = "Admin" }, Ct))
            .Content.ReadFromJsonAsync<UserSummary>(Ct);
        var other = await (await client.PostAsJsonAsync("/api/users", new { userName = "other", password = Password, role = "Admin" }, Ct))
            .Content.ReadFromJsonAsync<UserSummary>(Ct);
        Assert.Equal(HttpStatusCode.OK, (await client.PatchAsJsonAsync($"/api/users/{other!.Id}", new { disabled = true }, Ct)).StatusCode);

        var demote = await client.PatchAsJsonAsync($"/api/users/{admin!.Id}", new { role = "Editor" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, demote.StatusCode);
        Assert.Equal("At least one enabled Admin must remain.", (await demote.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await client.PatchAsJsonAsync($"/api/users/{admin.Id}", new { disabled = true }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync($"/api/users/{admin.Id}", Ct)).StatusCode);

        // A disabled admin isn't protected; re-enabling one lifts the restriction.
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/users/{other.Id}", Ct)).StatusCode);
        await client.PostAsJsonAsync("/api/users", new { userName = "spare", password = Password, role = "Admin" }, Ct);
        Assert.Equal(HttpStatusCode.OK, (await client.PatchAsJsonAsync($"/api/users/{admin.Id}", new { role = "Editor" }, Ct)).StatusCode);
    }

    [Fact]
    public async Task Upgrade_makes_the_existing_user_an_admin()
    {
        var dataPath = Directory.CreateTempSubdirectory("telltail-data-").FullName;
        try
        {
            // A database as the previous release left it: Identity tables, one user from setup, no roles.
            var options = new DbContextOptionsBuilder<SqliteMetadataDbContext>().UseSqlite(SqliteMetadataDbContext.ConnectionString(dataPath)).Options;
            await using (var db = new SqliteMetadataDbContext(options))
            {
                await db.GetService<IMigrator>().MigrateAsync("20261203020220_Identity", Ct);
                var hash = new PasswordHasher<TellTailUser>().HashPassword(new TellTailUser("old"), Password);
                await db.Database.ExecuteSqlAsync(
                    $"""
                    INSERT INTO AspNetUsers (Id, UserName, NormalizedUserName, PasswordHash, SecurityStamp, EmailConfirmed, PhoneNumberConfirmed, TwoFactorEnabled, LockoutEnabled, AccessFailedCount)
                    VALUES ('u1', 'old', 'OLD', {hash}, 'stamp', 0, 0, 0, 1, 0)
                    """,
                    Ct);
            }

            SqliteConnection.ClearAllPools();
            await using var server = TellTailFactory.WithDataPath(dataPath);
            var client = server.CreateClient();
            client.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");

            var login = await client.PostAsJsonAsync("/api/auth/login", new { userName = "old", password = Password }, Ct);
            Assert.Equal("Admin", (await login.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("role").GetString());
            var users = (await client.GetFromJsonAsync<List<UserSummary>>("/api/users", Ct))!;
            Assert.Equal(("old", "Admin", false), (users.Single().UserName, users.Single().Role, users.Single().Disabled));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dataPath, recursive: true);
        }
    }

    private HttpClient Browser()
    {
        var client = _server.CreateClient();
        client.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
        return client;
    }

    private static async Task<string> IdOf(HttpClient admin, string userName) =>
        (await admin.GetFromJsonAsync<List<UserSummary>>("/api/users", Ct))!.Single(u => u.UserName == userName).Id;

    private static async Task AssertValidationError(Task<HttpResponseMessage> response, string field)
    {
        var result = await response;
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.True((await result.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").TryGetProperty(field, out _), field);
    }

    private async Task<object?> Scalar(string sql)
    {
        await using var connection = new SqliteConnection(SqliteMetadataDbContext.ConnectionString(_server.DataPath));
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(Ct);
    }

    private sealed record UserSummary(string Id, string UserName, string? Role, bool Disabled);

    /// <summary>Signals once a user DELETE has passed authorization (it then runs the endpoint).</summary>
    private sealed class SignalOnDelete(TaskCompletionSource authorized) : IAuthorizationMiddlewareResultHandler
    {
        private readonly AuthorizationMiddlewareResultHandler _default = new();

        public Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult)
        {
            if (authorizeResult.Succeeded && HttpMethods.IsDelete(context.Request.Method))
            {
                authorized.TrySetResult();
            }

            return _default.HandleAsync(next, context, policy, authorizeResult);
        }
    }
}
