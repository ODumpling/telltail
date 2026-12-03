using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TellTail.Data;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>First-run setup, cookie sign-in, CSRF and which endpoints need what. Each test gets a fresh server.</summary>
public sealed class AuthTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly object Admin = new { userName = TellTailFactory.AdminUserName, password = TellTailFactory.AdminPassword };

    private static readonly object AdminSetup = new
    {
        userName = TellTailFactory.AdminUserName,
        password = TellTailFactory.AdminPassword,
        setupToken = TellTailFactory.SetupToken,
    };

    private readonly TellTailFactory _server = TellTailFactory.With(new Dictionary<string, string> { ["Ingest:RequireApiKey"] = "true" });

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task Fresh_install_requires_setup_and_protects_every_non_public_endpoint()
    {
        var client = _server.CreateClient();

        var state = await client.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct);
        Assert.Equal(new AuthStateDto(true, true, null), state);

        foreach (var path in new[] { "/api/events", "/api/apikeys", "/api/admin/storage" })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(path, Ct)).StatusCode);
        }

        var create = await client.PostAsJsonAsync("/api/apikeys", new { title = "x" }, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, create.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.DeleteAsync("/api/apikeys/1", Ct)).StatusCode);

        foreach (var path in new[] { "/health/live", "/health/ready", "/api/version", "/", "/events", "/login", "/setup" })
        {
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(path, Ct)).StatusCode);
        }
    }

    [Fact]
    public async Task Setup_creates_the_admin_signs_in_and_can_only_run_once()
    {
        var client = Browser();

        var setup = await client.PostAsJsonAsync("/api/auth/setup", AdminSetup, Ct);
        Assert.Equal(HttpStatusCode.OK, setup.StatusCode);
        Assert.Equal(TellTailFactory.AdminUserName, (await setup.Content.ReadFromJsonAsync<UserDto>(Ct))!.UserName);
        AssertAuthCookie(setup);

        Assert.Equal(new AuthStateDto(true, false, new UserDto("admin", "Admin")), await client.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/apikeys", Ct)).StatusCode);

        var again = await client.PostAsJsonAsync("/api/auth/setup", new { userName = "intruder", password = "another long password", setupToken = TellTailFactory.SetupToken }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        var stranger = Browser();
        Assert.Equal(HttpStatusCode.Conflict, (await stranger.PostAsJsonAsync("/api/auth/setup", new { userName = "intruder", password = "another long password", setupToken = TellTailFactory.SetupToken }, Ct)).StatusCode);
        Assert.Equal(new AuthStateDto(true, false, null), await stranger.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct));
        Assert.Equal(HttpStatusCode.Unauthorized, (await stranger.PostAsJsonAsync("/api/auth/login", new { userName = "intruder", password = "another long password", setupToken = TellTailFactory.SetupToken }, Ct)).StatusCode);
    }

    [Fact]
    public async Task Concurrent_setups_create_exactly_one_user()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(i =>
            Browser().PostAsJsonAsync("/api/auth/setup", new { userName = $"admin{i}", password = TellTailFactory.AdminPassword, setupToken = TellTailFactory.SetupToken }, Ct)));

        Assert.Single(results, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Equal(4, results.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        Assert.Equal(1L, await Scalar("SELECT COUNT(*) FROM AspNetUsers"));
    }

    [Theory]
    [InlineData("", "correct horse battery", "userName")]
    [InlineData("admin", "short", "password")]
    public async Task Setup_rejects_invalid_credentials(string userName, string password, string field)
    {
        var response = await Browser().PostAsJsonAsync("/api/auth/setup", new { userName, password, setupToken = TellTailFactory.SetupToken }, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").TryGetProperty(field, out _));
        Assert.True((await Browser().GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.SetupRequired);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-the-token")]
    public async Task Setup_needs_the_setup_token(string? setupToken)
    {
        var response = await Browser().PostAsJsonAsync(
            "/api/auth/setup", new { userName = "admin", password = TellTailFactory.AdminPassword, setupToken }, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").TryGetProperty("setupToken", out _));
        Assert.Equal(0L, await Scalar("SELECT COUNT(*) FROM AspNetUsers"));
        Assert.Equal(1L, await Scalar("SELECT COUNT(*) FROM AuditEntries WHERE Action = 'auth.setup' AND Outcome = 'Failure' AND ActorName = 'admin'"));

        // Surrounding spaces and letter case don't matter.
        var setup = await Browser().PostAsJsonAsync(
            "/api/auth/setup", new { userName = "admin", password = TellTailFactory.AdminPassword, setupToken = $" {TellTailFactory.SetupToken.ToUpperInvariant()} " }, Ct);
        Assert.Equal(HttpStatusCode.OK, setup.StatusCode);
    }

    [Fact]
    public async Task Without_a_configured_token_one_is_generated_logged_and_used_once()
    {
        var log = new LogCapture();
        var dataPath = Directory.CreateTempSubdirectory("telltail-data-").FullName;
        try
        {
            var settings = new Dictionary<string, string> { ["Auth:SetupToken"] = "" };
            string token;
            await using (var server = TellTailFactory.WithDataPath(dataPath, settings, services: s => s.AddSingleton<ILoggerProvider>(log)))
            {
                var client = server.CreateClient();
                client.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
                token = Assert.Single(log.Messages.Select(m => Regex.Match(m, "Setup token: ([A-Z0-9]{24})$")), m => m.Success).Groups[1].Value;

                var wrong = await client.PostAsJsonAsync("/api/auth/setup", new { userName = "admin", password = TellTailFactory.AdminPassword, setupToken = TellTailFactory.SetupToken }, Ct);
                Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
                var setup = await client.PostAsJsonAsync("/api/auth/setup", new { userName = "admin", password = TellTailFactory.AdminPassword, setupToken = token }, Ct);
                Assert.Equal(HttpStatusCode.OK, setup.StatusCode);
            }

            SqliteConnection.ClearAllPools();
            log.Messages.Clear();
            await using (var server = TellTailFactory.WithDataPath(dataPath, settings, services: s => s.AddSingleton<ILoggerProvider>(log)))
            {
                server.CreateClient();
                Assert.DoesNotContain(log.Messages, m => m.Contains("Setup token", StringComparison.Ordinal) || m.Contains(token, StringComparison.Ordinal));
                await using var scope = server.Services.CreateAsyncScope();
                Assert.False(await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().SetupTokens.AnyAsync(Ct));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dataPath, recursive: true);
        }
    }

    [Fact]
    public async Task Sign_in_cookie_is_secure_behind_a_tls_proxy()
    {
        // ASPNETCORE_FORWARDEDHEADERS_ENABLED=true: the proxy's X-Forwarded-Proto says the browser used HTTPS.
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["FORWARDEDHEADERS_ENABLED"] = "true" });
        server.CreateAuthenticatedClient();

        async Task<string> LoginCookie(string? forwardedProto)
        {
            var client = server.CreateClient();
            client.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
            if (forwardedProto is not null)
            {
                client.DefaultRequestHeaders.Add("X-Forwarded-Proto", forwardedProto);
            }

            var login = await client.PostAsJsonAsync("/api/auth/login", Admin, Ct);
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            return Assert.Single(login.Headers.GetValues("Set-Cookie"), c => c.StartsWith(UserAuthentication.CookieName + "=", StringComparison.Ordinal));
        }

        Assert.Contains("secure", await LoginCookie("https"), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secure", await LoginCookie(null), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Password_is_stored_only_as_a_hash()
    {
        _server.CreateAuthenticatedClient();

        var hash = (string)(await Scalar("SELECT PasswordHash FROM AspNetUsers"))!;
        Assert.DoesNotContain(TellTailFactory.AdminPassword, hash, StringComparison.Ordinal);
        Assert.True(hash.Length > 40);
    }

    [Fact]
    public async Task Login_and_logout()
    {
        _server.CreateAuthenticatedClient();
        var client = Browser();

        var wrong = await client.PostAsJsonAsync("/api/auth/login", new { userName = "admin", password = "wrong password!" }, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/events", Ct)).StatusCode);

        var login = await client.PostAsJsonAsync("/api/auth/login", new { userName = "ADMIN", password = TellTailFactory.AdminPassword }, Ct);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.Equal("admin", (await login.Content.ReadFromJsonAsync<UserDto>(Ct))!.UserName);
        AssertAuthCookie(login);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/events", Ct)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync("/api/auth/logout", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/events", Ct)).StatusCode);
        Assert.Null((await client.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct))!.User);
    }

    [Fact]
    public async Task Repeated_wrong_passwords_lock_the_account()
    {
        _server.CreateAuthenticatedClient();
        var client = Browser();

        for (var i = 0; i < 5; i++)
        {
            await client.PostAsJsonAsync("/api/auth/login", new { userName = "admin", password = $"wrong password {i}" }, Ct);
        }

        var locked = await client.PostAsJsonAsync("/api/auth/login", Admin, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, locked.StatusCode);
        Assert.Contains("Too many", (await locked.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("title").GetString(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/events", Ct)).StatusCode);
    }

    [Fact]
    public async Task Login_attempts_are_rate_limited_per_client()
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["Auth:LoginAttemptsPerMinute"] = "2" });
        var client = server.CreateClient();
        client.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 3; i++)
        {
            statuses.Add((await client.PostAsJsonAsync("/api/auth/login", new { userName = "admin", password = "nope nope nope" }, Ct)).StatusCode);
        }

        Assert.Equal([HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.TooManyRequests], statuses);
    }

    [Fact]
    public async Task Cookie_requests_that_change_state_need_the_csrf_header()
    {
        var signedIn = _server.CreateAuthenticatedClient();
        signedIn.DefaultRequestHeaders.Remove(UserAuthentication.CsrfHeader);

        var forged = await signedIn.PostAsJsonAsync("/api/apikeys", new { title = "forged" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await signedIn.PostAsync("/api/auth/logout", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await signedIn.GetAsync("/api/apikeys", Ct)).StatusCode);
        Assert.Empty((await signedIn.GetFromJsonAsync<List<ApiKeyDto>>("/api/apikeys", Ct))!);

        var noHeader = _server.CreateClient();
        Assert.Equal(HttpStatusCode.BadRequest, (await noHeader.PostAsJsonAsync("/api/auth/login", Admin, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await noHeader.PostAsJsonAsync("/api/auth/setup", AdminSetup, Ct)).StatusCode);
    }

    [Fact]
    public async Task Ingest_needs_an_api_key_not_a_cookie_and_read_keys_can_search()
    {
        var admin = _server.CreateAuthenticatedClient();
        var ingestKey = await CreateKey(admin, "ingest");
        var readKey = await CreateKey(admin, "read");
        var anonymous = _server.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync("/api/ingest/json", Json("""[{"message":"no key"}]"""), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.SendAsync(WithKey(HttpMethod.Post, "/api/ingest/json", ingestKey, Json("""[{"message":"keyed"}]""")), Ct)).StatusCode);
        var clef = WithKey(HttpMethod.Post, "/ingest/clef", ingestKey, new StringContent("""{"@t":"2026-12-03T10:00:00Z","@m":"clef keyed"}""", Encoding.UTF8));
        Assert.Equal(HttpStatusCode.Created, (await anonymous.SendAsync(clef, Ct)).StatusCode);

        var search = await anonymous.SendAsync(WithKey(HttpMethod.Get, "/api/events", readKey), Ct);
        Assert.Equal(HttpStatusCode.OK, search.StatusCode);
        Assert.Contains("keyed", await search.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await anonymous.SendAsync(WithKey(HttpMethod.Get, "/api/events", ingestKey), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.SendAsync(WithKey(HttpMethod.Get, "/api/apikeys", readKey), Ct)).StatusCode);

        // A keyed ingest that also happens to carry the session cookie needs no CSRF header.
        admin.DefaultRequestHeaders.Remove(UserAuthentication.CsrfHeader);
        Assert.Equal(HttpStatusCode.OK, (await admin.SendAsync(WithKey(HttpMethod.Post, "/api/ingest/json", ingestKey, Json("""[{"message":"keyed with cookie"}]""")), Ct)).StatusCode);
        // ...but a key header doesn't excuse a cookie-authenticated admin write.
        var keyedAdminWrite = WithKey(HttpMethod.Post, "/api/apikeys", ingestKey, Json("""{"title":"forged"}"""));
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.SendAsync(keyedAdminWrite, Ct)).StatusCode);
    }

    [Fact]
    public async Task Auth_can_be_disabled_for_local_dev()
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["Auth:Enabled"] = "false" });
        var client = server.CreateClient();

        Assert.Equal(new AuthStateDto(false, false, null), await client.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/events", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/apikeys", new { title = "dev" }, Ct)).StatusCode);
    }

    private HttpClient Browser()
    {
        var client = _server.CreateClient();
        client.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
        return client;
    }

    private static void AssertAuthCookie(HttpResponseMessage response)
    {
        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith(UserAuthentication.CookieName + "=", StringComparison.Ordinal));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<object?> Scalar(string sql)
    {
        await using var connection = new SqliteConnection(SqliteMetadataDbContext.ConnectionString(_server.DataPath));
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(Ct);
    }

    private static async Task<string> CreateKey(HttpClient admin, string permission)
    {
        var response = await admin.PostAsJsonAsync("/api/apikeys", new { title = permission, permissions = new[] { permission } }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CreatedApiKeyDto>(Ct))!.Token;
    }

    private static HttpRequestMessage WithKey(HttpMethod method, string path, string token, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private sealed record UserDto(string UserName, string? Role = null);

    private sealed class LogCapture : ILoggerProvider, ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Enqueue(formatter(state, exception));

        public void Dispose()
        {
        }
    }

    private sealed record AuthStateDto(bool Enabled, bool SetupRequired, UserDto? User);
}
