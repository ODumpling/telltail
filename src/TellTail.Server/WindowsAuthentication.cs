using System.Net;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TellTail.Data.Access;
using TellTail.Data.Audit;
using TellTail.Data.Users;

namespace TellTail.Server;

/// <summary>What names a new user signed in with Windows: see <see cref="WindowsSignInOptions.UserNameFormat"/>.</summary>
public enum WindowsUserNameFormat
{
    /// <summary>The account name alone: <c>alice</c> for <c>CORP\alice</c> or <c>alice@CORP.EXAMPLE.COM</c>.</summary>
    Account,

    /// <summary>The account name and its domain: <c>alice@CORP</c> for <c>CORP\alice</c>, <c>alice@CORP.EXAMPLE.COM</c> as is.</summary>
    Qualified,
}

/// <summary>
/// Windows integrated sign-in settings (Negotiate: Kerberos, optionally NTLM), the <c>Auth:Windows</c> configuration
/// section. Turned on by <see cref="Enabled"/>.
/// </summary>
public sealed class WindowsSignInOptions
{
    public const string SectionName = "Auth:Windows";

    public bool Enabled { get; set; }

    /// <summary>Shown on the login page as "Sign in with ...".</summary>
    public string DisplayName { get; set; } = "Windows";

    /// <summary>
    /// The login page tries Windows sign-in on its own once (not after signing out, nor after a failed attempt, which comes
    /// back with an error), so domain users never see the form.
    /// </summary>
    public bool AutoSignIn { get; set; }

    /// <summary>
    /// Accept sign-ins the browser and server negotiated with NTLM rather than Kerberos (no SPN for TellTail, a client
    /// outside the domain, an IP address in the URL, ...). NTLM is weaker (relayable, no mutual authentication).
    /// </summary>
    public bool AllowNtlm { get; set; }

    /// <summary>The user name a new TellTail user gets (also the name <see cref="LinkLocalUsers"/> compares).</summary>
    public WindowsUserNameFormat UserNameFormat { get; set; } = WindowsUserNameFormat.Account;

    /// <summary>Create unknown users on their first sign-in. Off: only users already linked (or linkable) sign in.</summary>
    public bool AutoProvision { get; set; }

    /// <summary>
    /// Link a local user (one without single sign-on, LDAP or Windows sign-in, and not an Admin) whose user name equals
    /// the Windows account's (<see cref="UserNameFormat"/>; ignoring case; ASCII only) the first time that account signs
    /// in; the TellTail password is removed. Off: such an account is refused.
    /// </summary>
    public bool LinkLocalUsers { get; set; }

    /// <summary>
    /// Role for new users, and for users whose groups match none of <see cref="Roles"/>; <c>none</c> refuses them (needs
    /// <see cref="Roles"/>).
    /// </summary>
    public string? DefaultRole { get; set; } = Role.Viewer;

    /// <summary>
    /// Role → groups granting it: SIDs (<c>S-1-5-21-...</c>) or <c>DOMAIN\Group</c> names from the Windows token (a
    /// server on Windows), or, with <see cref="LdapGroups"/>, group DNs or names from the directory. When set, Windows
    /// sign-in owns the role of users who sign in with it: every sign-in applies the highest matching role, or
    /// <see cref="DefaultRole"/> (except demoting the last enabled Admin).
    /// </summary>
    public Dictionary<string, string[]> Roles { get; set; } = [];

    /// <summary>
    /// Look the user up in the directory configured under <c>Auth:Ldap</c> (bound as its service account; no password)
    /// with <see cref="LdapUserFilter"/>, and map roles from their groups' DNs there too. Needed on Linux, where a
    /// Kerberos ticket brings no groups.
    /// </summary>
    public bool LdapGroups { get; set; }

    /// <summary>
    /// Finds the user's directory entry for <see cref="LdapGroups"/>: <c>{0}</c> is the account name (<c>alice</c>),
    /// <c>{1}</c> the name as signed in (<c>CORP\alice</c> or <c>alice@CORP.EXAMPLE.COM</c>), both escaped. Not
    /// <c>Auth:Ldap:UserFilter</c>: restrictions there (a group, an OU) apply to password sign-in only.
    /// </summary>
    public string LdapUserFilter { get; set; } = "(&(objectCategory=person)(objectClass=user)(sAMAccountName={0}))";

    /// <summary>
    /// The Kerberos realms (<c>CORP.EXAMPLE.COM</c>, compared exactly, as Kerberos does) and NetBIOS domains (<c>CORP</c>,
    /// how a server on Windows names accounts, ignoring case) whose accounts may sign in; any other's (a trusted domain's
    /// or forest's) are refused. Unset: <see cref="WindowsAuthentication.DefaultRealms"/>, or startup asks for it.
    /// </summary>
    public string[]? Realms { get; set; }

    /// <summary>
    /// How long looking up the SID of a <c>DOMAIN\Group</c> name that <see cref="Roles"/> maps may take (it may ask a
    /// domain controller) before the sign-in is refused as unavailable.
    /// </summary>
    public TimeSpan GroupLookupTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary><see cref="Realms"/>, trimmed, or the default; set at startup.</summary>
    internal IReadOnlyList<string> AcceptedRealms { get; set; } = [];

    /// <summary>
    /// Whether <paramref name="realm"/> (an account's domain or realm) is one of <see cref="AcceptedRealms"/>: a Windows
    /// account's NetBIOS domain (<paramref name="windows"/>: the account has a SID) ignoring case, a Kerberos realm exactly.
    /// </summary>
    internal bool AcceptsRealm(string? realm, bool windows) =>
        realm is { Length: > 0 } && AcceptedRealms.Contains(realm, windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
}

/// <summary>The server's own Windows domain (NetBIOS name, when joined to one) and computer name: none off Windows.</summary>
internal sealed record MachineIdentity(string? Domain, string? ComputerName)
{
    public static MachineIdentity Current { get; } = OperatingSystem.IsWindows() ? new(JoinedDomain(), Environment.MachineName) : new(null, null);

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string? JoinedDomain()
    {
        try
        {
            if (NetGetJoinInformation(null, out var buffer, out var status) != 0)
            {
                return null;
            }

            try
            {
                // 3: NetSetupDomainName. A workgroup's name (2) is no authority over its accounts.
                return status == 3 ? Marshal.PtrToStringUni(buffer) : null;
            }
            finally
            {
                _ = NetApiBufferFree(buffer);
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

#pragma warning disable SYSLIB1054 // Blittable arguments: DllImport needs no generated marshalling (or unsafe code).
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetGetJoinInformation(string? server, out IntPtr name, out int status);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);
#pragma warning restore SYSLIB1054
}

/// <summary>
/// Windows integrated sign-in: <see cref="LoginPath"/> answers a browser without credentials with
/// <c>401 WWW-Authenticate: Negotiate</c>; the browser retries with a Kerberos ticket (or NTLM, when allowed) for the
/// signed-in Windows user, and the matched, linked or created TellTail user gets the usual sign-in cookie. Each Windows
/// account maps onto an Identity user through an external login: with <see cref="WindowsSignInOptions.LdapGroups"/> its
/// directory entry's (LDAP sign-in's, so both sign-ins share the user), else provider <see cref="LoginProvider"/> keyed by
/// its SID, or on a server without one (Linux) by its Kerberos principal name, so roles, disabling and sessions work as
/// for local users. Only accounts of <see cref="WindowsSignInOptions.Realms"/> sign in.
/// <para>
/// Negotiate never becomes a default scheme and only the <see cref="LoginPath"/> endpoint, behind its rate limit,
/// challenges or reads <c>Authorization: Negotiate</c> (<see cref="LoginPathNegotiateHandler"/>): API clients and other
/// sign-ins never see it. Nothing is cached
/// on the connection (<c>Persist*Credentials</c> off), so a proxy that reuses one connection for several users can't
/// sign one in as another; each sign-in authenticates afresh.
/// </para>
/// </summary>
public static class WindowsAuthentication
{
    /// <summary>The authentication scheme of the Negotiate handler, and the sign-in's authentication method (<c>amr</c>).</summary>
    public const string Scheme = "windows";

    /// <summary>External login provider of users linked to a Windows account.</summary>
    public const string LoginProvider = "windows";

    public const string LoginPath = $"{AuthEndpoints.Path}/windows/login";

    /// <summary>
    /// Windows sign-in's own rate limit (<see cref="ExternalSignIn.ClientLimit"/>: per client address, and per IPv6 /64), apart from password login's: <c>3 × Auth:LoginAttemptsPerMinute</c>
    /// requests to <see cref="LoginPath"/> a minute (a sign-in takes two: the challenge and the answer; three with NTLM).
    /// Every step of the handshake counts, failed ones too: the endpoint, not the authentication middleware, runs it.
    /// </summary>
    internal const string RateLimit = "Windows";

    public static void AddWindows(this AuthenticationBuilder authentication, IHostApplicationBuilder builder)
    {
        var options = builder.Configuration.GetSection(WindowsSignInOptions.SectionName).Get<WindowsSignInOptions>() ?? new WindowsSignInOptions();
        builder.Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(options));
        if (!options.Enabled)
        {
            return;
        }

        var ldap = builder.Configuration.GetSection(LdapOptions.SectionName).Get<LdapOptions>() ?? new LdapOptions();
        Validate(options, ldap, MachineIdentity.Current);
        ProbeGssApi();

        builder.Services.TryAddSingleton<IWindowsGroupLookup, WindowsGroupLookup>();
        builder.Services.AddSingleton<WindowsGroupSids>();
        builder.Services.AddSingleton<IWindowsGroupNames, PolicyWindowsGroups>();
        builder.Services.AddScoped<WindowsSignIn>();
        builder.Services.AddHostedService<SettingsWarnings>();

        // What AddNegotiate does, with the handler limited to the login path.
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IPostConfigureOptions<NegotiateOptions>, PostConfigureNegotiateOptions>());
        authentication.AddScheme<NegotiateOptions, LoginPathNegotiateHandler>(Scheme, options.DisplayName, negotiate =>
        {
            // Never reuse a connection's earlier sign-in: behind a proxy, the connection may carry another user's requests.
            negotiate.PersistKerberosCredentials = false;
            negotiate.PersistNtlmCredentials = false;
            negotiate.Events = new NegotiateEvents { OnAuthenticationFailed = HandshakeFailedAsync };
        });

        var auth = builder.Configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>() ?? new AuthOptions();
        var perMinute = 3 * Math.Max(1, auth.LoginAttemptsPerMinute);
        builder.Services.Configure<RateLimiterOptions>(limiter => limiter.AddPolicy(RateLimit, new ExternalSignIn.BrowserRateLimit(RateLimit, perMinute)));
    }

    /// <summary>
    /// Checks the settings, failing startup with what to fix; normalizes <see cref="WindowsSignInOptions.DefaultRole"/>
    /// and sets <see cref="WindowsSignInOptions.AcceptedRealms"/>.
    /// </summary>
    internal static void Validate(WindowsSignInOptions options, LdapOptions ldap, MachineIdentity machine)
    {
        var ldapEnabled = ldap.Enabled;
        const string section = WindowsSignInOptions.SectionName;
        ExternalSignIn.ValidateRoles(section, options.Roles);
        foreach (var (role, groups) in options.Roles)
        {
            foreach (var group in groups)
            {
                var kind = WindowsGroups.KindOf(group);
                if (kind == WindowsGroupKind.Invalid)
                {
                    throw new InvalidOperationException(
                        $"{section}:Roles:{role} value '{group}' is neither a SID (S-1-5-21-...), DOMAIN\\Group, nor a directory group.");
                }

                if (kind is WindowsGroupKind.DirectoryDn or WindowsGroupKind.DirectoryName && !options.LdapGroups)
                {
                    throw new InvalidOperationException(
                        $"{section}:Roles:{role} value '{group}' is a directory group: set {section}:LdapGroups=true (with {LdapOptions.SectionName}), "
                        + "or use a SID or DOMAIN\\Group.");
                }
            }
        }

        if (string.IsNullOrWhiteSpace(options.DefaultRole) || string.Equals(options.DefaultRole.Trim(), "none", StringComparison.OrdinalIgnoreCase))
        {
            if (options.Roles.Count == 0)
            {
                throw new InvalidOperationException($"{section}:DefaultRole none refuses users no group maps to a role: set {section}:Roles too.");
            }

            options.DefaultRole = null;
        }
        else
        {
            options.DefaultRole = Role.Normalize(options.DefaultRole.Trim())
                ?? throw new InvalidOperationException($"{section}:DefaultRole must be one of {string.Join(", ", Role.All)} or none.");
        }

        if (options.LdapGroups)
        {
            if (!ldapEnabled)
            {
                throw new InvalidOperationException($"{section}:LdapGroups looks users up in the directory of {LdapOptions.SectionName}: set {LdapOptions.SectionName}:Url too.");
            }

            options.LdapUserFilter = options.LdapUserFilter.Trim();
            if (!options.LdapUserFilter.Contains("{0}", StringComparison.Ordinal) && !options.LdapUserFilter.Contains("{1}", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"{section}:LdapUserFilter must contain {{0}} (the account name) or {{1}} (the name as signed in).");
            }

            if (LdapFilter.Problem(options.LdapUserFilter) is { } problem)
            {
                throw new InvalidOperationException($"{section}:LdapUserFilter '{options.LdapUserFilter}' {problem}.");
            }
        }

        if (string.IsNullOrWhiteSpace(options.DisplayName))
        {
            throw new InvalidOperationException($"{section}:DisplayName can't be empty.");
        }

        // At most a day: a timer waits no longer than about 49 days, and a policy lookup may wait 25 times as long for a slot.
        if (options.GroupLookupTimeout <= TimeSpan.Zero || options.GroupLookupTimeout > TimeSpan.FromDays(1))
        {
            throw new InvalidOperationException($"{section}:GroupLookupTimeout must be positive and at most 1.00:00:00 (a day).");
        }

        var realms = (options.Realms ?? []).Select(r => r?.Trim() ?? "").ToList();
        if (realms.FirstOrDefault(r => r.Length == 0 || r.IndexOfAny(['\\', '@', '/', '*', ' ']) >= 0) is { } badRealm)
        {
            throw new InvalidOperationException($"{section}:Realms value '{badRealm}' is neither a Kerberos realm (CORP.EXAMPLE.COM) nor a NetBIOS domain (CORP).");
        }

        options.AcceptedRealms = realms.Count > 0 ? realms : DefaultRealms(options, ldap, machine);
        if (options.AcceptedRealms.Count == 0)
        {
            throw new InvalidOperationException(
                $"{section}:Realms must be set: list the Kerberos realms whose accounts may sign in ({section}:Realms:0=CORP.EXAMPLE.COM). "
                + $"Only with {section}:LdapGroups (the realm of {LdapOptions.SectionName}:SearchBase's DC= parts) or on a server on Windows "
                + "is there a default.");
        }
    }

    /// <summary>
    /// The realms accepted when <see cref="WindowsSignInOptions.Realms"/> isn't set. With
    /// <see cref="WindowsSignInOptions.LdapGroups"/>: the realm of <see cref="LdapOptions.SearchBase"/> (its <c>DC=</c>
    /// parts, upper-cased: <c>DC=corp,DC=example,DC=com</c> → <c>CORP.EXAMPLE.COM</c>), and the domain a server on
    /// Windows is joined to (even when the directory holds another domain's users: an entry is a Windows account's only
    /// when its <c>objectSid</c> is the account's SID); never local accounts. Without: on Windows the joined domain, or on
    /// a server joined to none its own (local) accounts, which their SIDs key. Otherwise none.
    /// </summary>
    internal static List<string> DefaultRealms(WindowsSignInOptions options, LdapOptions ldap, MachineIdentity machine)
    {
        var realms = new List<string>();
        if (options.LdapGroups)
        {
            if (ldap.SearchBase is { } searchBase && LdapFilter.DnsDomainOf(searchBase) is { } realm)
            {
                realms.Add(realm.ToUpperInvariant());
            }

            if (machine.Domain is { } domain)
            {
                realms.Add(domain);
            }
        }
        else if ((machine.Domain ?? machine.ComputerName) is { } own)
        {
            // A domain member's local accounts (often only its administrators) sign in only when listed.
            realms.Add(own);
        }

        return [.. realms.Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Fails startup, not the first sign-in, where the Kerberos library (GSSAPI) is missing (Linux, macOS).</summary>
    private static void ProbeGssApi()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            new NegotiateAuthentication(new NegotiateAuthenticationServerOptions()).Dispose();
        }
        catch (Exception e) when (e is DllNotFoundException or TypeInitializationException or EntryPointNotFoundException)
        {
            throw new InvalidOperationException(
                $"{WindowsSignInOptions.SectionName}:Enabled is set but the Kerberos library (GSSAPI) can't be loaded: install it "
                + "(Debian and Ubuntu: libgssapi-krb5-2; RHEL: krb5-libs).",
                e);
        }
    }

    /// <summary>
    /// Maps <see cref="LoginPath"/> (only when Windows sign-in is on): anonymous, since nobody is signed in yet, and a
    /// <c>GET</c>, since browsers answer a Negotiate challenge by repeating the request (so no CSRF header either). Login
    /// CSRF can only sign a browser in as its own Windows user: the identity comes from the handshake on this request,
    /// which only the browser itself can make.
    /// </summary>
    internal static void MapWindowsEndpoints(this RouteGroupBuilder auth) =>
        auth.MapGet("/windows/login", Login).WithName("WindowsLogin").RequireRateLimiting(RateLimit);

    /// <summary>
    /// Signs the browser in with its Windows account and redirects to <paramref name="redirect"/> (a same-app path), or
    /// back to the login page with an error; without credentials yet, challenges.
    /// </summary>
    private static async Task<IResult> Login(
        string? redirect,
        HttpContext http,
        WindowsSignIn signIn,
        IAuthenticationHandlerProvider handlers,
        IOptions<WindowsSignInOptions> options,
        CancellationToken cancellationToken)
    {
        NoStore(http);
        if (RequireHttp11(http))
        {
            return Results.Empty;
        }

        // Without NTLM, only a Kerberos token (read as the handler would read it) reaches the handshake: answering NTLM,
        // bare or in SPNEGO, would tell anyone who asks the server's host and domain names and OS, and check passwords.
        if (!options.Value.AllowNtlm && NegotiateToken.Inspect(http.Request) is { } offered and not NegotiateTokenKind.Kerberos)
        {
            await signIn.RefuseTokenAsync(offered, cancellationToken);

            // The handler may hold a handshake it began on this connection (it answers a Kerberos-first SPNEGO token that
            // lists NTLM with a step of its own), which this step leaves unfinished: the connection's next request
            // without Authorization would fail for it. Closing the connection ends it.
            http.Response.Headers.Connection = "close";
            return TypedResults.Redirect(offered == NegotiateTokenKind.NotKerberos ? "/login?error=ntlm" : "/login?error=failed");
        }

        // The handshake runs here, behind the rate limit, rather than in the authentication middleware: every step counts.
        if (await handlers.GetHandlerAsync(http, Scheme) is LoginPathNegotiateHandler negotiate && await negotiate.HandshakeAsync())
        {
            return Results.Empty;
        }

        var result = await http.AuthenticateAsync(Scheme);
        if (result.Principal is not { Identity.IsAuthenticated: true } principal)
        {
            if (result.Failure is { } failure)
            {
                http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(WindowsAuthentication))
                    .LogWarning(failure, "Windows sign-in failed");
                return TypedResults.Redirect("/login?error=failed");
            }

            return Challenge(redirect);
        }

        var outcome = await signIn.SignInAsync(WindowsAccount.From(principal), cancellationToken);
        return TypedResults.Redirect(outcome switch
        {
            WindowsOutcome.SignedIn => OidcAuthentication.SafeRedirect(redirect),
            WindowsOutcome.Ntlm => "/login?error=ntlm",
            WindowsOutcome.Unavailable => "/login?error=failed",
            _ => "/login?error=denied",
        });
    }

    /// <summary>
    /// Negotiate authenticates the connection, which HTTP/2 and HTTP/3 share between requests, so the handler only reads it
    /// over HTTP/1.x. Over those, resets the request with the code that asks the client to retry it over HTTP/1.1
    /// (<c>HTTP_1_1_REQUIRED</c>, RFC 9113; <c>H3_VERSION_FALLBACK</c>, RFC 9114), which browsers do by themselves. True
    /// when it did.
    /// </summary>
    private static bool RequireHttp11(HttpContext http)
    {
        var protocol = http.Request.Protocol;
        var code = HttpProtocol.IsHttp2(protocol) ? 0xd : HttpProtocol.IsHttp3(protocol) ? 0x110 : 0;
        if (code == 0 || http.Features.Get<IHttpResetFeature>() is not { } reset)
        {
            return false;
        }

        reset.Reset(code);
        return true;
    }

    /// <summary>
    /// <c>401 WWW-Authenticate: Negotiate</c>. A browser that can sign in retries at once and never shows the page; one
    /// that can't (not on the domain, TellTail not in its intranet zone or allowlist) shows it, and it goes back to the
    /// login page with an error, where it isn't tried on its own again: no loop.
    /// </summary>
    private static IResult Challenge(string? redirect)
    {
        var back = $"/login?error=windows&redirect={Uri.EscapeDataString(OidcAuthentication.SafeRedirect(redirect))}";
        var href = HtmlEncoder.Default.Encode(back);
        var page = $"""
            <!doctype html>
            <html lang="en">
            <head><meta charset="utf-8"><meta http-equiv="refresh" content="0; url={href}"><title>Windows sign-in</title></head>
            <body><p>Your browser didn’t sign in with Windows. <a href="{href}">Back to sign-in</a></p></body>
            </html>
            """;
        return new ChallengeResult(page);
    }

    private sealed class ChallengeResult(string page) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = StatusCodes.Status401Unauthorized;
            httpContext.Response.Headers.WWWAuthenticate = "Negotiate";
            httpContext.Response.ContentType = "text/html; charset=utf-8";
            return httpContext.Response.WriteAsync(page, httpContext.RequestAborted);
        }
    }

    /// <summary>
    /// A handshake the handler couldn't complete (a malformed or stale token, expired credentials, ...): logged, audited,
    /// and back to the login page rather than an empty error page.
    /// </summary>
    private static async Task HandshakeFailedAsync(AuthenticationFailedContext context)
    {
        var http = context.HttpContext;
        http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(WindowsAuthentication))
            .LogWarning("Windows sign-in handshake failed: {Message}", context.Exception.Message);
        await http.RequestServices.GetRequiredService<IAuditLog>().RecordAsync(
            AuditActions.Login,
            details: $"Windows: the handshake failed ({context.Exception.Message})",
            outcome: AuditOutcome.Failure,
            actor: new AuditActor(AuditActorType.Anonymous, null, null),
            cancellationToken: http.RequestAborted);
        NoStore(http);
        http.Response.Redirect("/login?error=failed");
        context.HandleResponse();
    }

    private static void NoStore(HttpContext http) => http.Response.Headers.CacheControl = "no-store";

    /// <summary>
    /// The Negotiate handler, but never run by the authentication middleware (which comes before the rate limiter): the
    /// <see cref="LoginPath"/> endpoint runs the handshake (<see cref="HandshakeAsync"/>), so every other request goes
    /// on as if it weren't registered, and every step of a handshake, failed ones included, counts against the rate limit.
    /// </summary>
    internal sealed class LoginPathNegotiateHandler(IOptionsMonitor<NegotiateOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : NegotiateHandler(options, logger, encoder), IAuthenticationRequestHandler
    {
        private bool _handshaken;

        Task<bool> IAuthenticationRequestHandler.HandleRequestAsync() => Task.FromResult(false);

        /// <summary>
        /// Reads <c>Authorization: Negotiate</c> and runs this request's step of the handshake. True when that wrote the
        /// response (a challenge for the next step, or a failure sent back to the login page): the endpoint is done.
        /// </summary>
        internal Task<bool> HandshakeAsync()
        {
            _handshaken = true;
            return HandleRequestAsync();
        }

        /// <summary>No result unless the endpoint ran the handshake first (the Negotiate handler would throw).</summary>
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            _handshaken ? base.HandleAuthenticateAsync() : Task.FromResult(AuthenticateResult.NoResult());
    }

    /// <summary>At startup, logs the settings that work but are risky or can't do what they say on this platform.</summary>
    private sealed class SettingsWarnings(IOptions<WindowsSignInOptions> options, ILogger<SettingsWarnings> logger) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            var o = options.Value;
            const string section = WindowsSignInOptions.SectionName;
            logger.LogInformation(
                "Windows sign-in accepts accounts of {Realms} only{Default}",
                string.Join(", ", o.AcceptedRealms),
                o.Realms is not { Length: > 0 } ? $" (the default: set {section}:Realms to change it)" : "");
            if (o.AllowNtlm)
            {
                logger.LogWarning(
                    "{Setting}=true: Windows sign-ins may use NTLM, which is weaker than Kerberos (no mutual authentication, open to relaying)",
                    $"{section}:AllowNtlm");
            }

            var groups = o.Roles.SelectMany(m => m.Value).ToList();
            if (!OperatingSystem.IsWindows() && groups.Any(g => WindowsGroups.KindOf(g) is WindowsGroupKind.Sid or WindowsGroupKind.AccountName))
            {
                logger.LogWarning(
                    "{Section}:Roles maps SIDs or DOMAIN\\Group names, which only a server on Windows reads from the sign-in: here they never match. "
                    + "Map directory groups with {Section}:LdapGroups=true instead",
                    section,
                    section);
            }

            var byName = Role.All.Where(role => o.Roles
                .Where(m => Role.Normalize(m.Key) == role)
                .Any(m => m.Value.Any(g => WindowsGroups.KindOf(g) == WindowsGroupKind.DirectoryName))).ToList();
            if (byName.Count > 0)
            {
                logger.LogWarning(
                    "{Section}:Roles maps {Roles} from directory group names, which match a group of that name in any OU: anyone who can create "
                    + "a group there can claim the role. Use group DNs, SIDs or DOMAIN\\Group, at least for Admin",
                    section,
                    string.Join(", ", byName));
            }

            if (!OperatingSystem.IsWindows()
                && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("KRB5_KTNAME"))
                && !File.Exists("/etc/krb5.keytab"))
            {
                logger.LogWarning(
                    "{Setting}=true but no keytab was found (KRB5_KTNAME is unset and /etc/krb5.keytab doesn't exist): Kerberos sign-ins will fail",
                    $"{section}:Enabled");
            }

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}

/// <summary>How a Windows sign-in ended, for the login page: signed in, or why not.</summary>
internal enum WindowsOutcome
{
    SignedIn,

    /// <summary>TellTail doesn't let the account in (unknown, disabled, no role, name clash, ...).</summary>
    Denied,

    /// <summary>The browser and server negotiated NTLM, which <see cref="WindowsSignInOptions.AllowNtlm"/> doesn't allow.</summary>
    Ntlm,

    /// <summary>Nothing was decided: the directory or a group name's lookup failed.</summary>
    Unavailable,
}
