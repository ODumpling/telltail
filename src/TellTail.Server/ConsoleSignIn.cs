using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using TellTail.Data.Audit;
using TellTail.Data.Tenants;

namespace TellTail.Server;

/// <summary>
/// How super-admins sign in to their console (<see cref="TenantConsole"/>), and set up their second factor. Every way in
/// ends with <see cref="StartSessionAsync"/>, after what it checks itself:
/// <list type="bullet">
/// <item>a password (<c>POST /api/console/session</c>); for one with two-factor sign-in (<see cref="ConsoleTwoFactor"/>) it
/// answers with a challenge instead, and the code comes next (<c>POST /api/console/session/two-factor</c>);</item>
/// <item>single sign-on (<see cref="ConsoleOidc"/>, <see cref="ConsoleSaml"/>), where the identity provider asks for its own
/// second factor: its super-admins have no password, so none of the console's.</item>
/// </list>
/// Where <see cref="ConsoleOptions.RequireTwoFactor"/> is set, a password alone signs in to a session that can only set two
/// factors up (<see cref="SettingUpPolicy"/>), or sign out.
/// </summary>
internal static class ConsoleSignIn
{
    /// <summary>What a session must have to do anything (the default and fallback policy): not owe its second factor.</summary>
    public const string SettingUpPolicy = "SuperAdminSettingUp";

    private const string RateLimit = TenantConsole.SignInRateLimit;

    /// <summary>Every way in but the password, whose single answer says nothing of who exists or what they set up.</summary>
    private const string InvalidCodeTitle = "Invalid code.";

    public static void Map(RouteGroupBuilder console)
    {
        console.MapPost("/session", SignIn).WithName("SuperAdminSignIn").AllowAnonymous().RequireRateLimiting(RateLimit);
        console.MapPost("/session/two-factor", SignInWithCode).WithName("SuperAdminTwoFactorSignIn").AllowAnonymous().RequireRateLimiting(RateLimit);
        console.MapDelete("/session", SignOut).WithName("SuperAdminSignOut").RequireAuthorization(SettingUpPolicy);

        console.MapGet("/two-factor/setup", GetSetup).WithName("GetTwoFactorSetup").RequireAuthorization(SettingUpPolicy);
        console.MapPut("/two-factor", Enable).WithName("EnableTwoFactor").RequireAuthorization(SettingUpPolicy);
        console.MapPost("/two-factor/disable", Disable).WithName("DisableTwoFactor");
        console.MapPost("/two-factor/recovery-codes", NewRecoveryCodes).WithName("NewRecoveryCodes");
        console.MapDelete("/super-admins/{id:int}/two-factor", Reset).WithName("ResetSuperAdminTwoFactor");
    }

    /// <summary>The policies: a super-admin, and one who must set two factors up first.</summary>
    public static void AddPolicies(AuthorizationBuilder authorization)
    {
        var signedIn = new AuthorizationPolicyBuilder(SuperAdminAuthentication.SchemeName).RequireAuthenticatedUser();
        var superAdmin = new AuthorizationPolicyBuilder(SuperAdminAuthentication.SchemeName)
            .RequireAuthenticatedUser()
            .RequireAssertion(context => !SuperAdminAuthentication.MustSetUpTwoFactor(context.User))
            .Build();
        authorization.SetDefaultPolicy(superAdmin).SetFallbackPolicy(superAdmin).AddPolicy(SettingUpPolicy, signedIn.Build());
    }

    // Signing in

    private static async Task<IResult> SignIn(
        SignInRequest request, HttpContext http, TenantRegistry registry, ConsoleTwoFactor twoFactor, SuperAdminAudit audit, TenantOptions options,
        IOptions<AuthOptions> auth, CancellationToken cancellationToken)
    {
        var name = request.UserName?.Trim() ?? "";
        var (result, admin) = await registry.CheckPasswordAsync(name, request.Password ?? "", cancellationToken);
        if (result == SuperAdminSignIn.Succeeded && ConsoleTwoFactor.AsksForCode(admin!))
        {
            // Nothing recorded yet: the code decides.
            return TypedResults.Ok(new ChallengeDto(twoFactor.Challenge(admin!), ConsoleTwoFactor.ChallengeLifetime.TotalSeconds, RecoveryCodeOnly: !admin!.TwoFactor));
        }

        var secret = result == SuperAdminSignIn.Succeeded ? await registry.CreateSessionAsync(admin!, cancellationToken) : null;
        if (secret is null)
        {
            var reason = admin is null ? "Unknown user name"
                : result == SuperAdminSignIn.LockedOut ? "Locked out after too many failed attempts"
                : admin.External ? "Has no password: signs in with single sign-on"
                : result == SuperAdminSignIn.Succeeded ? "The password was changed meanwhile" : "Wrong password";
            var actor = admin is null ? new AuditActor(AuditActorType.Anonymous, null, name.Length == 0 ? null : name) : ActorOf(admin);
            await audit.RecordAsync(TenantAuditActions.SignIn, null, reason, AuditOutcome.Failure, actor, cancellationToken);

            // One answer for all of them: it doesn't tell who is a super-admin.
            return TypedResults.Problem(
                statusCode: StatusCodes.Status401Unauthorized,
                title: "Invalid user name or password.",
                detail: LockoutDetail);
        }

        var setupRequired = options.Console.RequireTwoFactor;
        await StartSessionAsync(http, admin!, secret, setupRequired ? "Password; must set up two-factor sign-in" : null, auth.Value, audit, cancellationToken);
        return TypedResults.Ok(new SuperAdminName(admin!.UserName, External: false, TwoFactor: false, TwoFactorSetupRequired: setupRequired));
    }

    private static async Task<IResult> SignInWithCode(
        CodeSignInRequest request, HttpContext http, TenantRegistry registry, ConsoleTwoFactor twoFactor, SuperAdminAudit audit, TenantOptions options,
        IOptions<AuthOptions> auth, CancellationToken cancellationToken)
    {
        if (await twoFactor.ReadChallengeAsync(request.Challenge, cancellationToken) is not { } admin)
        {
            // Not counted: there is nobody to count it for. Ran out, or their password or two-factor sign-in changed meanwhile.
            return TypedResults.ValidationProblem(
                new Dictionary<string, string[]> { ["challenge"] = ["Your sign-in ran out. Enter your password again."] },
                title: "Your sign-in ran out");
        }

        var result = await twoFactor.VerifyAsync(admin, request.Code, cancellationToken);
        if (result is not (SecondFactor.App or SecondFactor.RecoveryCode))
        {
            await audit.RecordAsync(TenantAuditActions.SignIn, null, Reason(result), AuditOutcome.Failure, ActorOf(admin), cancellationToken);

            // They gave the right password: why their app's codes can't work here tells nobody else anything.
            return TypedResults.Problem(
                statusCode: StatusCodes.Status401Unauthorized,
                title: InvalidCodeTitle,
                detail: result switch
                {
                    SecondFactor.Unreadable => UnreadableDetail,
                    SecondFactor.NoApp => NoAppDetail,
                    _ => CodeLockoutDetail,
                });
        }

        if (await registry.CreateSessionAsync(admin, cancellationToken, secondFactor: true) is not { } secret)
        {
            await audit.RecordAsync(TenantAuditActions.SignIn, null, "The password was changed meanwhile", AuditOutcome.Failure, ActorOf(admin), cancellationToken);
            return TypedResults.Problem(statusCode: StatusCodes.Status401Unauthorized, title: InvalidCodeTitle, detail: CodeLockoutDetail);
        }

        // One who must set it up again (a moved registry) signs in with a recovery code they kept, to do that first.
        var setupRequired = !admin.TwoFactor;
        var details = result == SecondFactor.App
            ? "Password and authenticator code"
            : $"Password and a recovery code ({await registry.RecoveryCodesLeftAsync(admin.Id, cancellationToken)} left)"
                + (setupRequired ? "; must set up two-factor sign-in again" : "");
        await StartSessionAsync(http, admin, secret, details, auth.Value, audit, cancellationToken);
        return TypedResults.Ok(new SuperAdminName(admin.UserName, External: false, TwoFactor: admin.TwoFactor, TwoFactorSetupRequired: setupRequired));
    }

    /// <summary>
    /// Ends every way in: records the sign-in and hands the browser its session (<paramref name="secret"/>, from
    /// <see cref="TenantRegistry.CreateSessionAsync"/>). <paramref name="details"/> says how they got in.
    /// </summary>
    public static async Task StartSessionAsync(
        HttpContext http, SuperAdmin admin, string secret, string? details, AuthOptions auth, SuperAdminAudit audit, CancellationToken cancellationToken)
    {
        await audit.RecordAsync(TenantAuditActions.SignIn, details: details, actor: ActorOf(admin), cancellationToken: cancellationToken);
        http.Response.Cookies.Append(SuperAdminAuthentication.CookieName, secret, SessionCookie(http, auth, TenantRegistry.SessionLifetime));
    }

    private static async Task<IResult> SignOut(
        HttpContext http, TenantRegistry registry, SuperAdminAudit audit, IOptions<AuthOptions> auth, CancellationToken cancellationToken)
    {
        // With an access token there is no session to end: tokens are revoked.
        if (SuperAdminAuthentication.SessionIdOf(http.User) is { } session)
        {
            await registry.DeleteTokenAsync(SuperAdminAuthentication.IdOf(http.User), session, SuperAdminTokenKind.Session, cancellationToken);
            await audit.RecordAsync(TenantAuditActions.SignOut, cancellationToken: cancellationToken);
            http.Response.Cookies.Delete(SuperAdminAuthentication.CookieName, SessionCookie(http, auth.Value, lifetime: null));
        }

        return TypedResults.NoContent();
    }

    internal static CookieOptions SessionCookie(HttpContext http, AuthOptions auth, TimeSpan? lifetime) => new()
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Strict,
        Secure = auth.RequireHttps || http.Request.IsHttps,
        MaxAge = lifetime,
        Path = "/",
        IsEssential = true,
    };

    // Two-factor sign-in of the signed-in super-admin

    private static async Task<IResult> GetSetup(HttpContext http, TenantRegistry registry, ConsoleTwoFactor twoFactor, CancellationToken cancellationToken)
    {
        if (await SelfAsync(http, registry, cancellationToken) is not { } admin)
        {
            return Refusal(http);
        }

        http.Response.Headers.CacheControl = "no-store";
        var setup = twoFactor.NewSetup(admin);
        return TypedResults.Ok(new SetupDto(setup.Token, setup.Key, setup.Uri, setup.QrCode));
    }

    private static async Task<IResult> Enable(
        EnableRequest request, HttpContext http, TenantRegistry registry, ConsoleTwoFactor twoFactor, SuperAdminAudit audit, IOptions<AuthOptions> auth,
        CancellationToken cancellationToken)
    {
        if (await SelfAsync(http, registry, cancellationToken) is not { } admin)
        {
            return Refusal(http);
        }

        if (twoFactor.ReadSetup(request.SetupToken, admin.Id) is not { } key)
        {
            return Invalid("setupToken", "This setup ran out. Start again.");
        }

        if (twoFactor.Match(key, request.Code) is not { } step)
        {
            return Invalid("code", "That isn’t the code your app shows now. Check that its clock is right, and try the next code.");
        }

        // Replacing the app (a new phone, say) takes a code of the one it replaces, as removing it does.
        if (admin.TwoFactor && await CheckCodeAsync(admin, request.CurrentCode, "currentCode", TenantAuditActions.SuperAdminTwoFactorEnable, twoFactor, audit, cancellationToken) is { } wrong)
        {
            return wrong;
        }

        var (codes, hashes) = ConsoleTwoFactor.NewRecoveryCodes();
        var (enabled, session) = await registry.EnableTwoFactorAsync(
            admin.Id, admin.TwoFactorSecret, twoFactor.Protect(key), step, hashes, SuperAdminAuthentication.SessionIdOf(http.User), cancellationToken);
        if (!enabled || session is null)
        {
            return ChangedMeanwhile();
        }

        // This browser's session ended with the others: it goes on in a new one.
        http.Response.Cookies.Append(SuperAdminAuthentication.CookieName, session, SessionCookie(http, auth.Value, TenantRegistry.SessionLifetime));
        await audit.RecordAsync(
            TenantAuditActions.SuperAdminTwoFactorEnable, TenantConsole.TargetOf(admin),
            admin.TwoFactor ? "Replaced the authenticator app; new recovery codes" : "Authenticator app", cancellationToken: cancellationToken);
        return TypedResults.Ok(new RecoveryCodesDto(codes));
    }

    private static async Task<IResult> Disable(
        CodeRequest request, HttpContext http, TenantRegistry registry, ConsoleTwoFactor twoFactor, SuperAdminAudit audit, TenantOptions options,
        CancellationToken cancellationToken)
    {
        if (await SelfAsync(http, registry, cancellationToken) is not { } admin)
        {
            return Refusal(http);
        }

        if (!admin.TwoFactor)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "You don’t sign in with two factors");
        }

        if (options.Console.RequireTwoFactor)
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Two-factor sign-in is required here",
                detail: "Set up another authenticator app instead: it replaces this one.");
        }

        if (await CheckCodeAsync(admin, request.Code, "code", TenantAuditActions.SuperAdminTwoFactorDisable, twoFactor, audit, cancellationToken) is { } wrong)
        {
            return wrong;
        }

        if (await registry.RemoveTwoFactorAsync(admin.Id, cancellationToken, current: admin.TwoFactorSecret) is not { Had: true })
        {
            return ChangedMeanwhile();
        }

        await audit.RecordAsync(TenantAuditActions.SuperAdminTwoFactorDisable, TenantConsole.TargetOf(admin), cancellationToken: cancellationToken);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> NewRecoveryCodes(
        CodeRequest request, HttpContext http, TenantRegistry registry, ConsoleTwoFactor twoFactor, SuperAdminAudit audit, CancellationToken cancellationToken)
    {
        if (await SelfAsync(http, registry, cancellationToken) is not { } admin)
        {
            return Refusal(http);
        }

        if (!admin.TwoFactor)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "You don’t sign in with two factors");
        }

        if (await CheckCodeAsync(admin, request.Code, "code", TenantAuditActions.SuperAdminRecoveryCodes, twoFactor, audit, cancellationToken) is { } wrong)
        {
            return wrong;
        }

        var (codes, hashes) = ConsoleTwoFactor.NewRecoveryCodes();
        if (!await registry.SetRecoveryCodesAsync(admin.Id, admin.TwoFactorSecret!, hashes, cancellationToken))
        {
            return ChangedMeanwhile();
        }

        await audit.RecordAsync(TenantAuditActions.SuperAdminRecoveryCodes, TenantConsole.TargetOf(admin), "The earlier ones no longer work", cancellationToken: cancellationToken);
        return TypedResults.Ok(new RecoveryCodesDto(codes));
    }

    /// <summary>Another super-admin's way back in, after they lost their app and recovery codes: they sign in with the password alone again.</summary>
    private static async Task<IResult> Reset(int id, HttpContext http, TenantRegistry registry, SuperAdminAudit audit, CancellationToken cancellationToken)
    {
        if (SuperAdminAuthentication.TokenNameOf(http.User) is not null)
        {
            return TokenRefused("An access token can’t reset two-factor sign-in");
        }

        // Their own takes a code (Disable): a session left open shouldn't be enough to drop it.
        if (id == SuperAdminAuthentication.IdOf(http.User))
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Not your own",
                detail: "Turn off your own two-factor sign-in with a code from your app or a recovery code.");
        }

        var (admin, had) = await registry.RemoveTwoFactorAsync(id, cancellationToken);
        if (admin is null)
        {
            return TypedResults.NotFound();
        }

        if (!had)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: $"{admin.UserName} doesn’t sign in with two factors");
        }

        await audit.RecordAsync(TenantAuditActions.SuperAdminTwoFactorReset, TenantConsole.TargetOf(admin), "Their recovery codes no longer work", cancellationToken: cancellationToken);
        return TypedResults.NoContent();
    }

    /// <summary>
    /// The signed-in super-admin, as they are now, if they may manage their own second factor: with a session (not an access
    /// token) and a password (not single sign-on).
    /// </summary>
    private static async Task<SuperAdmin?> SelfAsync(HttpContext http, TenantRegistry registry, CancellationToken cancellationToken) =>
        SuperAdminAuthentication.TokenNameOf(http.User) is null && !SuperAdminAuthentication.IsExternal(http.User)
            ? await registry.FindSuperAdminAsync(SuperAdminAuthentication.IdOf(http.User), cancellationToken) is { External: false } admin ? admin : null
            : null;

    private static IResult Refusal(HttpContext http) =>
        SuperAdminAuthentication.TokenNameOf(http.User) is not null ? TokenRefused("An access token can’t manage two-factor sign-in")
        : SuperAdminAuthentication.IsExternal(http.User)
            ? TypedResults.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "You sign in with single sign-on",
                detail: "Your identity provider asks for your second factor.")
            : TypedResults.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Your session has ended", detail: "Sign in again.");

    private static IResult TokenRefused(string title) =>
        TypedResults.Problem(statusCode: StatusCodes.Status403Forbidden, title: title, detail: "Sign in with your password to do this.");

    /// <summary>Checks the signed-in super-admin's code, as a sign-in would, recording a wrong one; null when it is right.</summary>
    private static async Task<IResult?> CheckCodeAsync(
        SuperAdmin admin, string? code, string field, string action, ConsoleTwoFactor twoFactor, SuperAdminAudit audit, CancellationToken cancellationToken)
    {
        var result = await twoFactor.VerifyAsync(admin, code, cancellationToken);
        if (result is SecondFactor.App or SecondFactor.RecoveryCode)
        {
            return null;
        }

        await audit.RecordAsync(action, TenantConsole.TargetOf(admin), Reason(result), AuditOutcome.Failure, cancellationToken: cancellationToken);
        return Invalid(
            field,
            result switch
            {
                SecondFactor.LockedOut => "Too many wrong codes: try again later. " + CodeLockoutDetail,
                SecondFactor.Unreadable => UnreadableDetail,
                SecondFactor.Replayed => "That code was used already: wait for the next one your app shows.",
                _ => "Enter the code your app shows now, or one of your recovery codes.",
            });
    }

    private static string Reason(SecondFactor result) => result switch
    {
        SecondFactor.LockedOut => "Locked out after too many failed attempts",
        SecondFactor.Replayed => "A two-factor code that was used already",
        SecondFactor.Unreadable => "Their two-factor key can't be read with the console's key ring: reset it",
        SecondFactor.NoApp => "A code of an authenticator app that was left behind when the registry moved",
        _ => "Wrong two-factor code",
    };

    private static IResult ChangedMeanwhile() =>
        TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "Your two-factor sign-in changed meanwhile", detail: "Reload, and try again.");

    /// <summary>What wrong codes do (<see cref="TenantRegistry.CodeLockoutTime"/>).</summary>
    private static string CodeLockoutDetail =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"After {TenantRegistry.MaxFailedSignIns} wrong codes a super-admin is locked out for {TenantRegistry.LockoutTime.TotalMinutes:0} minutes, twice as long each time it happens again, up to a day.");

    /// <summary>They have no app here (<see cref="SecondFactor.NoApp"/>).</summary>
    private const string NoAppDetail =
        "Your authenticator app was reset when the console's registry moved: enter one of your recovery codes, then set the app up again.";

    /// <summary>Their key can't be decrypted here (<see cref="SecondFactor.Unreadable"/>).</summary>
    private const string UnreadableDetail =
        "Your authenticator app's key can't be read on this server (its key ring was lost or moved): sign in with a recovery code, or ask another super-admin to reset your two-factor sign-in.";

    private static string LockoutDetail =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"After {TenantRegistry.MaxFailedSignIns} failed attempts a super-admin is locked out for {TenantRegistry.LockoutTime.TotalMinutes:0} minutes.");

    private static IResult Invalid(string field, string message) =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] });

    private static AuditActor ActorOf(SuperAdmin admin) => new(AuditActorType.User, admin.Id.ToString(CultureInfo.InvariantCulture), admin.UserName);

    /// <summary>
    /// A super-admin, as the console's state and a sign-in name them. <see cref="External"/>: signs in with single sign-on, so
    /// has no password, access tokens or two-factor sign-in of the console's. <see cref="TwoFactor"/>: signs in with a code of
    /// an authenticator app too. <see cref="TwoFactorSetupRequired"/>: must set that up before anything else.
    /// </summary>
    internal sealed record SuperAdminName(string UserName, bool External, bool TwoFactor, bool TwoFactorSetupRequired);

    internal sealed record SignInRequest(string? UserName, string? Password);

    /// <summary>
    /// The password was right; <see cref="Challenge"/> goes back with the code, within <see cref="ExpiresInSeconds"/>.
    /// <see cref="RecoveryCodeOnly"/>: they have no app here (a moved registry left it behind), only their recovery codes.
    /// </summary>
    internal sealed record ChallengeDto(string Challenge, double ExpiresInSeconds, bool RecoveryCodeOnly);

    /// <summary><see cref="Code"/>: of their authenticator app, or a recovery code.</summary>
    internal sealed record CodeSignInRequest(string? Challenge, string? Code);

    internal sealed record CodeRequest(string? Code);

    /// <summary><see cref="CurrentCode"/>: when replacing an app, a code of the one it replaces (or a recovery code).</summary>
    internal sealed record EnableRequest(string? SetupToken, string? Code, string? CurrentCode);

    /// <summary><see cref="QrCode"/>: an SVG image of <see cref="Uri"/>, for the app to scan; <see cref="Key"/>, to type in instead.</summary>
    internal sealed record SetupDto(string SetupToken, string Key, string Uri, string QrCode);

    /// <summary>Shown this once: each signs in once in place of a code.</summary>
    internal sealed record RecoveryCodesDto(IReadOnlyList<string> RecoveryCodes);
}
