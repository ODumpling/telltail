using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Data.Audit;
using TellTail.Data.Tenants;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>Two-factor sign-in of super-admins with a password: setting it up, signing in with it, and the ways back in.</summary>
public sealed class ConsoleTwoFactorTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly MovableClock _clock = new();
    private readonly TellTailFactory _server;

    public ConsoleTwoFactorTests() => _server = Server();

    public ValueTask DisposeAsync() => _server.DisposeAsync();

    private TellTailFactory Server(params (string Key, string Value)[] settings) =>
        TellTailFactory.With(Tenancy.Settings(settings), services => services.AddSingleton<TimeProvider>(_clock));

    [Theory]
    [InlineData(59, "287082")]
    [InlineData(1111111109, "081804")]
    [InlineData(1234567890, "005924")]
    [InlineData(2000000000, "279037")]
    public void Codes_are_those_of_the_rfc(long seconds, string code)
    {
        // RFC 6238, appendix B (SHA-1), cut to 6 digits as apps show them.
        var key = Encoding.ASCII.GetBytes("12345678901234567890");
        Assert.Equal(code, Totp.Code(key, Totp.StepAt(DateTimeOffset.FromUnixTimeSeconds(seconds))));
        Assert.Equal("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", Totp.ToBase32(key));
        Assert.Equal("MZXW6", Totp.ToBase32("foo"u8));
    }

    [Fact]
    public async Task A_super_admin_sets_it_up_and_then_signs_in_with_a_code_each_once()
    {
        var root = await _server.SuperAdminAsync();
        var setup = await root.GetAsync("/api/console/two-factor/setup", Ct);
        Assert.Equal("no-store", setup.Headers.CacheControl?.ToString());
        var body = await setup.JsonAsync();
        var key = KeyOf(body);
        Assert.StartsWith("otpauth://totp/TellTail%20admin.logs.test:root?secret=", body.GetProperty("uri").GetString(), StringComparison.Ordinal);
        Assert.Contains("<svg", body.GetProperty("qrCode").GetString(), StringComparison.Ordinal);

        // A wrong code sets nothing up.
        var wrong = await root.PutAsJsonAsync("/api/console/two-factor", new { setupToken = body.GetProperty("setupToken").GetString(), code = Other(Code(key)) }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.True((await wrong.JsonAsync()).GetProperty("errors").TryGetProperty("code", out _));
        var codes = await EnableAsync(root, body, Code(key));
        Assert.Equal(10, codes.Count);
        Assert.All(codes, c => Assert.Matches("^[a-z2-7]{4}-[a-z2-7]{4}-[a-z2-7]{4}-[a-z2-7]{4}$", c));
        Assert.True((await root.GetFromJsonAsync<JsonElement>("/api/auth/state", Ct)).GetProperty("console").GetProperty("user").GetProperty("twoFactor").GetBoolean());
        Assert.True((await root.GetFromJsonAsync<JsonElement>("/api/console/super-admins", Ct))[0].GetProperty("twoFactor").GetBoolean());

        // The password alone is no sign-in now: no cookie, a challenge for the code.
        var browser = _server.At(Tenancy.ConsoleHost);
        var challenge = await ChallengeAsync(browser);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/tenants", Ct)).StatusCode);

        // The code that set it up was taken already; so is one of an earlier step.
        Assert.Equal(HttpStatusCode.Unauthorized, (await CodeAsync(browser, challenge, Code(key))).StatusCode);
        _clock.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
        Assert.Equal(HttpStatusCode.Unauthorized, (await CodeAsync(browser, challenge, Code(key, -1))).StatusCode);
        var signedIn = await CodeAsync(browser, challenge, Code(key));
        Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
        Assert.True((await signedIn.JsonAsync()).GetProperty("twoFactor").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/tenants", Ct)).StatusCode);

        // Once only, in another browser too, with another challenge.
        var other = _server.At(Tenancy.ConsoleHost);
        Assert.Equal(HttpStatusCode.Unauthorized, (await CodeAsync(other, await ChallengeAsync(other), Code(key))).StatusCode);

        // A recovery code, typed as it is shown or not: once.
        var recovery = codes[3].ToUpperInvariant().Replace("-", " ", StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await CodeAsync(other, await ChallengeAsync(other), recovery)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await CodeAsync(other, await ChallengeAsync(other), codes[3])).StatusCode);

        var log = await AuditAsync();
        Assert.Contains(("super_admin.login", AuditOutcome.Failure, "A two-factor code that was used already"), log);
        Assert.Contains(("super_admin.login", AuditOutcome.Success, "Password and authenticator code"), log);
        Assert.Contains(("super_admin.login", AuditOutcome.Success, "Password and a recovery code (9 left)"), log);
        Assert.Contains(("super_admin.login", AuditOutcome.Failure, "Wrong two-factor code"), log);
        Assert.Contains(("super_admin.two_factor_enable", AuditOutcome.Success, "Authenticator app"), log);

        // Nothing of the key, the codes or what the browser held is on record.
        var everything = JsonSerializer.Serialize(await _server.Services.GetRequiredService<TenantRegistry>().AuditAsync(null, 500, Ct));
        foreach (var secret in codes.Concat([Totp.ToBase32(key), challenge, body.GetProperty("setupToken").GetString()!]))
        {
            Assert.DoesNotContain(secret, everything, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Wrong_codes_count_toward_the_lockout_and_the_right_password_doesnt_end_the_count()
    {
        var root = await _server.SuperAdminAsync();
        var key = await SetUpAsync(root);
        var browser = _server.At(Tenancy.ConsoleHost);
        for (var i = 0; i < TenantRegistry.MaxFailedSignIns - 1; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await CodeAsync(browser, await ChallengeAsync(browser), "000000")).StatusCode);
        }

        // Another right password, then one more wrong code: locked out, for the code and the password alike.
        var challenge = await ChallengeAsync(browser);
        var locked = await CodeAsync(browser, challenge, "not a code");
        Assert.Equal(HttpStatusCode.Unauthorized, locked.StatusCode);
        Assert.Equal("Invalid code.", (await locked.JsonAsync()).GetProperty("title").GetString());
        _clock.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
        Assert.Equal(HttpStatusCode.Unauthorized, (await CodeAsync(browser, challenge, Code(key))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SignInAsync(browser)).StatusCode);
        Assert.Contains(("super_admin.login", AuditOutcome.Failure, "Locked out after too many failed attempts"), await AuditAsync());

        // Once it is over, the right code gets in.
        _clock.Advance(TenantRegistry.LockoutTime);
        Assert.Equal(HttpStatusCode.OK, (await CodeAsync(browser, await ChallengeAsync(browser), Code(key))).StatusCode);
    }

    [Fact]
    public async Task Wrong_passwords_neither_end_nor_grow_the_run_of_code_lockouts()
    {
        var root = await _server.SuperAdminAsync();
        await SetUpAsync(root);
        var registry = _server.Services.GetRequiredService<TenantRegistry>();
        var browser = _server.At(Tenancy.ConsoleHost);
        var wrongPassword = new { userName = Tenancy.SuperAdmin, password = "not the password" };
        for (var run = 1; run <= 3; run++)
        {
            // A wrong password among wrong codes doesn't end their count (nor lock, by itself): the fifth code does.
            for (var i = 1; i < TenantRegistry.MaxFailedSignIns; i++)
            {
                Assert.Equal(HttpStatusCode.Unauthorized, (await CodeAsync(browser, await ChallengeAsync(browser), "000000")).StatusCode);
            }

            Assert.Equal(HttpStatusCode.Unauthorized, (await browser.PostAsJsonAsync("/api/console/session", wrongPassword, Ct)).StatusCode);
            Assert.False((await registry.FindSuperAdminAsync(1, Ct))!.LockedUntil > _clock.GetUtcNow());
            Assert.Equal(HttpStatusCode.Unauthorized, (await CodeAsync(browser, await ChallengeAsync(browser), "000000")).StatusCode);
            var admin = (await registry.FindSuperAdminAsync(1, Ct))!;
            Assert.Equal(run, admin.TwoFactorLockouts);
            var lockout = TenantRegistry.CodeLockoutTime(run - 1);
            Assert.InRange(admin.LockedUntil!.Value, _clock.GetUtcNow() + lockout - TimeSpan.FromSeconds(30), _clock.GetUtcNow() + lockout);
            _clock.Advance(lockout);
        }

        // Wrong passwords, which anyone who knows the name can make, lock for as long every time, and don't add to the run.
        for (var i = 0; i < 3; i++)
        {
            for (var j = 0; j < TenantRegistry.MaxFailedSignIns; j++)
            {
                Assert.Equal(HttpStatusCode.Unauthorized, (await browser.PostAsJsonAsync("/api/console/session", wrongPassword, Ct)).StatusCode);
            }

            var admin = (await registry.FindSuperAdminAsync(1, Ct))!;
            Assert.Equal(3, admin.TwoFactorLockouts);
            Assert.InRange(admin.LockedUntil!.Value, _clock.GetUtcNow() + TenantRegistry.LockoutTime - TimeSpan.FromSeconds(30), _clock.GetUtcNow() + TenantRegistry.LockoutTime);
            _clock.Advance(TenantRegistry.LockoutTime);
        }

        // Nor does one cut a code lockout short: here the fifth wrong password is counted after the fifth wrong code (checking
        // its hash, it read the row before the code locked it).
        for (var i = 1; i < TenantRegistry.MaxFailedSignIns; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await browser.PostAsJsonAsync("/api/console/session", wrongPassword, Ct)).StatusCode);
        }

        for (var i = 0; i < TenantRegistry.MaxFailedSignIns; i++)
        {
            Assert.True(await registry.AdmitCodeAsync(1, 3, Ct));
        }

        var locked = (await registry.FindSuperAdminAsync(1, Ct))!.LockedUntil;
        Assert.InRange(locked!.Value, _clock.GetUtcNow() + TenantRegistry.CodeLockoutTime(3) - TimeSpan.FromSeconds(30), _clock.GetUtcNow() + TenantRegistry.CodeLockoutTime(3));
        await registry.CountFailedSignInAsync(1, Ct);
        var after = (await registry.FindSuperAdminAsync(1, Ct))!;
        Assert.Equal(0, after.FailedSignIns);
        Assert.Equal(locked, after.LockedUntil);
    }

    [Fact]
    public async Task Codes_tried_at_once_are_counted_before_they_are_checked()
    {
        await _server.SuperAdminAsync();
        var registry = _server.Services.GetRequiredService<TenantRegistry>();
        var admin = (await registry.CheckPasswordAsync(Tenancy.SuperAdmin, Tenancy.SuperAdminPassword, Ct)).Admin!;

        // However many come at once (on any node), no more are let through to be checked than the lockout allows, and the
        // last of them locks the account.
        var admitted = await Task.WhenAll(Enumerable.Range(0, 3 * TenantRegistry.MaxFailedSignIns).Select(_ => registry.AdmitCodeAsync(admin.Id, 0, Ct)));
        Assert.Equal(TenantRegistry.MaxFailedSignIns, admitted.Count(a => a));
        Assert.NotNull((await registry.FindSuperAdminAsync(admin.Id, Ct))!.LockedUntil);
        _clock.Advance(TenantRegistry.LockoutTime);
        Assert.True(await registry.AdmitCodeAsync(admin.Id, 1, Ct));

        // The next lockout lasts twice as long (and so on, up to a day); a right code ends the run.
        admin = (await registry.FindSuperAdminAsync(admin.Id, Ct))!;
        Assert.Equal(1, admin.TwoFactorLockouts);
        for (var i = 1; i < TenantRegistry.MaxFailedSignIns; i++)
        {
            Assert.True(await registry.AdmitCodeAsync(admin.Id, admin.TwoFactorLockouts, Ct));
        }

        _clock.Advance(TenantRegistry.LockoutTime);
        Assert.False(await registry.AdmitCodeAsync(admin.Id, admin.TwoFactorLockouts, Ct));
        _clock.Advance(TenantRegistry.LockoutTime);
        Assert.True(await registry.AdmitCodeAsync(admin.Id, 2, Ct));
        await registry.ResetFailedSignInsAsync(admin.Id, Ct);
        Assert.Equal(0, (await registry.FindSuperAdminAsync(admin.Id, Ct))!.TwoFactorLockouts);
        Assert.Equal(2 * TenantRegistry.LockoutTime, TenantRegistry.CodeLockoutTime(1));
        Assert.Equal(TenantRegistry.MaxCodeLockoutTime, TenantRegistry.CodeLockoutTime(9));
        Assert.Equal(TenantRegistry.MaxCodeLockoutTime, TenantRegistry.CodeLockoutTime(64));
    }

    [Fact]
    public async Task Setting_it_up_ends_the_sessions_of_the_password_alone_and_this_one_goes_on_in_a_new_one()
    {
        var root = await _server.SuperAdminAsync();
        var registry = _server.Services.GetRequiredService<TenantRegistry>();

        // A copy of a session's cookie, and a password checked just before it is set up.
        var copy = _server.At(Tenancy.ConsoleHost, cookies: false);
        var cookie = CookieOf(await SignInAsync(copy));
        copy.DefaultRequestHeaders.Add("Cookie", cookie);
        var checkedBefore = (await registry.CheckPasswordAsync(Tenancy.SuperAdmin, Tenancy.SuperAdminPassword, Ct)).Admin!;

        var setup = await (await copy.GetAsync("/api/console/two-factor/setup", Ct)).JsonAsync();
        var key = KeyOf(setup);
        var enabled = await copy.PutAsJsonAsync("/api/console/two-factor", new { setupToken = setup.GetProperty("setupToken").GetString(), code = Code(key) }, Ct);
        Assert.Equal(HttpStatusCode.OK, enabled.StatusCode);
        var newCookie = CookieOf(enabled);
        Assert.NotEqual(cookie, newCookie);

        // The cookie that set it up, and every other of the password alone, no longer gets in; the new one does.
        Assert.Equal(HttpStatusCode.Unauthorized, (await copy.GetAsync("/api/tenants", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await root.GetAsync("/api/tenants", Ct)).StatusCode);
        var browser = _server.At(Tenancy.ConsoleHost, cookies: false);
        browser.DefaultRequestHeaders.Add("Cookie", newCookie);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/tenants", Ct)).StatusCode);

        // The password checked before makes no session after (it wasn't asked for a code); nor does a node that doesn't know
        // of two-factor sign-in (an older version, during an upgrade): its session gets nowhere.
        Assert.Null(await registry.CreateSessionAsync(checkedBefore, Ct));
        var oldNode = _server.At(Tenancy.ConsoleHost, cookies: false);
        var enrolled = (await registry.FindSuperAdminAsync(checkedBefore.Id, Ct))!;
        oldNode.DefaultRequestHeaders.Add("Cookie", $"{SuperAdminAuthentication.CookieName}={await registry.CreateSessionAsync(enrolled, Ct)}");
        Assert.Equal(HttpStatusCode.Unauthorized, (await oldNode.GetAsync("/api/tenants", Ct)).StatusCode);

        // A code of one app doesn't turn off another, set up meanwhile.
        Assert.False((await registry.RemoveTwoFactorAsync(checkedBefore.Id, Ct, current: "another key")).Had);
        Assert.True((await registry.FindSuperAdminAsync(checkedBefore.Id, Ct))!.TwoFactor);
    }

    [Fact]
    public async Task A_challenge_signs_in_once_but_outlasts_a_wrong_code()
    {
        var root = await _server.SuperAdminAsync();
        var setup = await (await root.GetAsync("/api/console/two-factor/setup", Ct)).JsonAsync();
        var key = KeyOf(setup);
        var codes = await EnableAsync(root, setup, Code(key));
        var browser = _server.At(Tenancy.ConsoleHost);

        var challenge = await ChallengeAsync(browser);
        _clock.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
        Assert.Equal(HttpStatusCode.Unauthorized, (await CodeAsync(browser, challenge, "000000")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await CodeAsync(browser, challenge, Code(key))).StatusCode);
        _clock.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
        Assert.Equal(HttpStatusCode.BadRequest, (await CodeAsync(browser, challenge, Code(key))).StatusCode);

        challenge = await ChallengeAsync(browser);
        Assert.Equal(HttpStatusCode.OK, (await CodeAsync(browser, challenge, codes[0])).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await CodeAsync(browser, challenge, codes[1])).StatusCode);

        // Two recovery codes at once with one challenge: one gets in.
        for (var i = 0; i < 3; i++)
        {
            challenge = await ChallengeAsync(browser);
            var both = await Task.WhenAll(
                CodeAsync(_server.At(Tenancy.ConsoleHost), challenge, codes[2 + (2 * i)]), CodeAsync(_server.At(Tenancy.ConsoleHost), challenge, codes[3 + (2 * i)]));
            Assert.Single(both, r => r.StatusCode == HttpStatusCode.OK);
        }

        // New recovery codes, as many as before, don't bring a used challenge back.
        challenge = await ChallengeAsync(browser);
        _clock.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
        Assert.Equal(HttpStatusCode.OK, (await CodeAsync(browser, challenge, Code(key))).StatusCode);
        _clock.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
        var renewed = await root.PostAsJsonAsync("/api/console/two-factor/recovery-codes", new { code = Code(key) }, Ct);
        Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);
        var newCodes = (await renewed.JsonAsync()).GetProperty("recoveryCodes").EnumerateArray().Select(c => c.GetString()!).ToList();
        Assert.Equal(HttpStatusCode.BadRequest, (await CodeAsync(browser, challenge, newCodes[0])).StatusCode);
    }

    [Fact]
    public async Task A_challenge_runs_out_and_ends_with_a_new_password()
    {
        var root = await _server.SuperAdminAsync();
        var key = await SetUpAsync(root);
        var browser = _server.At(Tenancy.ConsoleHost);
        var challenge = await ChallengeAsync(browser);
        _clock.Advance(ConsoleTwoFactor.ChallengeLifetime + TimeSpan.FromSeconds(1));
        var late = await CodeAsync(browser, challenge, Code(key));
        Assert.Equal(HttpStatusCode.BadRequest, late.StatusCode);
        Assert.True((await late.JsonAsync()).GetProperty("errors").TryGetProperty("challenge", out _));

        challenge = await ChallengeAsync(browser);
        Assert.Equal(HttpStatusCode.NoContent, (await root.PutAsJsonAsync("/api/console/super-admins/1/password", new { password = Tenancy.SuperAdminPassword + "!" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await CodeAsync(browser, challenge, Code(key))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await CodeAsync(browser, "made up", Code(key))).StatusCode);
    }

    [Fact]
    public async Task Where_it_is_required_a_password_alone_can_only_set_it_up()
    {
        await using var server = Server(("Tenants:Console:RequireTwoFactor", "true"));
        var root = await server.SuperAdminAsync();
        var console = (await root.GetFromJsonAsync<JsonElement>("/api/auth/state", Ct)).GetProperty("console");
        Assert.True(console.GetProperty("requireTwoFactor").GetBoolean());
        Assert.True(console.GetProperty("user").GetProperty("twoFactorSetupRequired").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await root.GetAsync("/api/tenants", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await root.PostAsJsonAsync("/api/console/tokens", new { name = "ci" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await root.PostAsJsonAsync("/api/console/super-admins", new { userName = "eve", password = "a long enough password" }, Ct)).StatusCode);

        // An access token made before it was required (by a password, maybe stolen) waits for it too.
        var registry = server.Services.GetRequiredService<TenantRegistry>();
        var signedIn = (await registry.CheckPasswordAsync(Tenancy.SuperAdmin, Tenancy.SuperAdminPassword, Ct)).Admin!;
        var session = (await registry.FindTokenAsync((await registry.CreateSessionAsync(signedIn, Ct))!, SuperAdminTokenKind.Session, Ct))!;
        var script = server.CreateClient(new() { BaseAddress = new Uri($"http://{Tenancy.ConsoleHost}/"), HandleCookies = false });
        script.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", (await registry.CreateTokenAsync(signedIn.Id, session.Id, "old script", TimeSpan.FromDays(1), Ct))!.Value.Secret);
        Assert.Equal(HttpStatusCode.Forbidden, (await script.GetAsync("/api/tenants", Ct)).StatusCode);

        // Set up in this very session, which then does everything; anyone else's sessions, from before, ended.
        var before = server.At(Tenancy.ConsoleHost);
        Assert.Equal(HttpStatusCode.OK, (await SignInAsync(before)).StatusCode);
        var key = await SetUpAsync(root);
        Assert.Equal(HttpStatusCode.OK, (await root.GetAsync("/api/tenants", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await before.GetAsync("/api/tenants", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await script.GetAsync("/api/tenants", Ct)).StatusCode);

        // It can't be turned off here, only replaced.
        _clock.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
        var off = await root.PostAsJsonAsync("/api/console/two-factor/disable", new { code = Code(key) }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, off.StatusCode);
    }

    [Fact]
    public async Task It_is_replaced_turned_off_and_reset_with_a_code_or_by_another_super_admin()
    {
        var root = await _server.SuperAdminAsync();
        var key = await SetUpAsync(root);

        // Replacing the app takes a code of the one it replaces.
        _clock.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
        var setup = await (await root.GetAsync("/api/console/two-factor/setup", Ct)).JsonAsync();
        var newKey = KeyOf(setup);
        var refused = await root.PutAsJsonAsync("/api/console/two-factor", new { setupToken = setup.GetProperty("setupToken").GetString(), code = Code(newKey) }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.True((await refused.JsonAsync()).GetProperty("errors").TryGetProperty("currentCode", out _));
        var codes = await EnableAsync(root, setup, Code(newKey), currentCode: Code(key));
        Assert.Contains(("super_admin.two_factor_enable", AuditOutcome.Failure, "Wrong two-factor code"), await AuditAsync());

        // New recovery codes end the old ones.
        var renewed = await root.PostAsJsonAsync("/api/console/two-factor/recovery-codes", new { code = codes[0] }, Ct);
        Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);
        var newCodes = (await renewed.JsonAsync()).GetProperty("recoveryCodes").EnumerateArray().Select(c => c.GetString()!).ToList();
        Assert.Equal(HttpStatusCode.BadRequest, (await root.PostAsJsonAsync("/api/console/two-factor/disable", new { code = codes[1] }, Ct)).StatusCode);

        // Turned off with a code: the password alone signs in again.
        Assert.Equal(HttpStatusCode.NoContent, (await root.PostAsJsonAsync("/api/console/two-factor/disable", new { code = newCodes[0] }, Ct)).StatusCode);
        Assert.False((await root.GetFromJsonAsync<JsonElement>("/api/auth/state", Ct)).GetProperty("console").GetProperty("user").GetProperty("twoFactor").GetBoolean());
        Assert.False((await (await SignInAsync(_server.At(Tenancy.ConsoleHost))).JsonAsync()).TryGetProperty("challenge", out _));

        // Another super-admin resets ann's, who lost her phone; not their own, and not with an access token.
        Assert.Equal(HttpStatusCode.Created, (await root.PostAsJsonAsync("/api/console/super-admins", new { userName = "ann", password = "ann's long password" }, Ct)).StatusCode);
        var ann = _server.At(Tenancy.ConsoleHost);
        Assert.Equal(HttpStatusCode.OK, (await ann.PostAsJsonAsync("/api/console/session", new { userName = "ann", password = "ann's long password" }, Ct)).StatusCode);
        await SetUpAsync(ann);
        Assert.True((await root.GetFromJsonAsync<JsonElement>("/api/console/super-admins", Ct)).EnumerateArray().Single(a => a.GetProperty("userName").GetString() == "ann").GetProperty("twoFactor").GetBoolean());
        var token = (await (await root.PostAsJsonAsync("/api/console/tokens", new { name = "ci" }, Ct)).JsonAsync()).GetProperty("token").GetString()!;
        var script = _server.CreateClient(new() { BaseAddress = new Uri($"http://{Tenancy.ConsoleHost}/"), HandleCookies = false });
        script.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.Forbidden, (await script.DeleteAsync("/api/console/super-admins/2/two-factor", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await script.GetAsync("/api/console/two-factor/setup", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await root.DeleteAsync("/api/console/super-admins/1/two-factor", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await root.DeleteAsync("/api/console/super-admins/2/two-factor", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await root.DeleteAsync("/api/console/super-admins/2/two-factor", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await root.DeleteAsync("/api/console/super-admins/99/two-factor", Ct)).StatusCode);
        Assert.False((await (await ann.PostAsJsonAsync("/api/console/session", new { userName = "ann", password = "ann's long password" }, Ct)).JsonAsync()).TryGetProperty("challenge", out _));
        Assert.Contains(("super_admin.two_factor_reset", AuditOutcome.Success, "Their recovery codes no longer work"), await AuditAsync());
        Assert.Contains(("super_admin.two_factor_disable", AuditOutcome.Success, null), await AuditAsync());
    }

    /// <summary>The key a setup shows, as typed into an app (in groups of four).</summary>
    private static byte[] KeyOf(JsonElement setup)
    {
        var typed = setup.GetProperty("key").GetString()!;
        Assert.Matches("^[A-Z2-7]{4}(-[A-Z2-7]{1,4})+$", typed);
        var key = FromBase32(typed);
        Assert.Contains($"secret={typed.Replace("-", "", StringComparison.Ordinal)}&", setup.GetProperty("uri").GetString(), StringComparison.Ordinal);
        return key;
    }

    /// <summary>The bytes of a key as typed into an app (Base32, in groups).</summary>
    internal static byte[] FromBase32(string text)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var bytes = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var c in text.Replace("-", "", StringComparison.Ordinal))
        {
            buffer = ((buffer & 0xff) << 5) | alphabet.IndexOf(c, StringComparison.Ordinal);
            bits += 5;
            if (bits >= 8)
            {
                bytes.Add((byte)(buffer >> (bits - 8)));
                bits -= 8;
            }
        }

        return [.. bytes];
    }

    /// <summary>The code of <paramref name="key"/> now (by the server's clock), or <paramref name="steps"/> from now.</summary>
    private string Code(byte[] key, int steps = 0) => Totp.Code(key, Totp.StepAt(_clock.GetUtcNow()) + steps);

    private static string Other(string code) => code == "123456" ? "654321" : "123456";

    /// <summary>Sets two-factor sign-in up for the client's super-admin; returns their app's key.</summary>
    private async Task<byte[]> SetUpAsync(HttpClient client)
    {
        var setup = await (await client.GetAsync("/api/console/two-factor/setup", Ct)).JsonAsync();
        var key = KeyOf(setup);
        await EnableAsync(client, setup, Code(key));
        return key;
    }

    private static async Task<List<string>> EnableAsync(HttpClient client, JsonElement setup, string code, string? currentCode = null)
    {
        var response = await client.PutAsJsonAsync("/api/console/two-factor", new { setupToken = setup.GetProperty("setupToken").GetString(), code, currentCode }, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return [.. (await response.JsonAsync()).GetProperty("recoveryCodes").EnumerateArray().Select(c => c.GetString()!)];
    }

    private static Task<HttpResponseMessage> SignInAsync(HttpClient client) =>
        client.PostAsJsonAsync("/api/console/session", new { userName = Tenancy.SuperAdmin, password = Tenancy.SuperAdminPassword }, Ct);

    /// <summary>Signs in with the password, which asks for the code; returns the challenge to send it with.</summary>
    private static async Task<string> ChallengeAsync(HttpClient client)
    {
        var response = await SignInAsync(client);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.Contains("Set-Cookie"));
        return (await response.JsonAsync()).GetProperty("challenge").GetString()!;
    }

    /// <summary>The session cookie a response sets, as a request sends it back.</summary>
    private static string CookieOf(HttpResponseMessage response) =>
        response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(SuperAdminAuthentication.CookieName + "=", StringComparison.Ordinal)).Split(';')[0];

    private static Task<HttpResponseMessage> CodeAsync(HttpClient client, string challenge, string code) =>
        client.PostAsJsonAsync("/api/console/session/two-factor", new { challenge, code }, Ct);

    private async Task<List<(string Action, AuditOutcome Outcome, string? Details)>> AuditAsync() =>
        [.. (await _server.Services.GetRequiredService<TenantRegistry>().AuditAsync(null, 500, Ct)).Select(e => (e.Action, e.Outcome, e.Details))];
}
