using System.Diagnostics.Metrics;
using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using TellTail.Core;
using TellTail.Data.Audit;
using TellTail.Data.Tenants;

namespace TellTail.Server;

/// <summary>
/// The super-admins' console at <c>admin.&lt;base domain&gt;</c>: who signs in here sees every tenant's state and numbers,
/// and creates, renames, disables and deletes tenants. It is an app of its own (<see cref="TenantApp"/>), at an origin of
/// its own, with no tenant's store in it: a super-admin can't read a tenant's events here. They can add an Admin to a
/// tenant, who can; its audit log, and the registry's, then say so.
/// </summary>
internal static class TenantConsole
{
    public const string TenantsPath = $"{ApiEndpoints.Prefix}/tenants";
    public const string ConsolePath = $"{ApiEndpoints.Prefix}/console";

    internal const string SignInRateLimit = "SuperAdminSignIn";
    private const int MaxAuditPage = 500;

    /// <summary>
    /// What the console takes from the process's settings: its key ring is encrypted at rest as the server's is
    /// (<c>DataProtection:*</c>). Its single sign-on is in <see cref="TenantOptions.Console"/>, not here.
    /// </summary>
    public static Dictionary<string, string?> Settings(IConfiguration process) =>
        new[] { "Auth:RequireHttps", "Auth:LoginAttemptsPerMinute", "HTTPS_PORT", "ANCM_HTTPS_PORT" }
            .Where(key => process[key] is not null)
            .Select(key => KeyValuePair.Create(key, process[key]))
            .Concat(process.GetSection(KeyProtectionOptions.SectionName).AsEnumerable().Where(s => s.Value is not null))
            .ToDictionary(s => s.Key, s => s.Value);

    public static void Add(
        WebApplicationBuilder builder, TenantOptions options, TenantSupervisor supervisor, TenantRegistry registry, ILoggerFactory loggers, TimeProvider time)
    {
        builder.Services.AddSingleton<ILoggerFactory>(new TenantLoggerFactory(loggers, Tenant.ConsoleSlug, new TenantErrors()));
        builder.Services.AddSingleton<IMeterFactory>(_ => new TenantMeterFactory(Tenant.ConsoleSlug));
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(supervisor);
        builder.Services.AddSingleton(registry);
        builder.Services.AddSingleton(time);

        var auth = builder.Configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>() ?? new();
        builder.Services.AddSingleton(Options.Create(auth));
        builder.AddHttpsRequirement();
        ConsoleOidc.AddKeyRing(builder, registry);
        var authentication = builder.Services.AddAuthentication(SuperAdminAuthentication.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, SuperAdminAuthentication>(SuperAdminAuthentication.SchemeName, null);
        ConsoleOidc.Add(builder, authentication, options.Console.Oidc);
        ConsoleSaml.Add(builder, options.Console.Saml, auth);

        // Everything needs a super-admin unless it says otherwise, and one who has set up what they must.
        ConsoleSignIn.AddPolicies(builder.Services.AddAuthorizationBuilder());
        builder.Services.AddSingleton<ExternalSignIn.NetworkLimits>();
        builder.Services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiter.AddPolicy(SignInRateLimit, http => ExternalSignIn.ClientLimit(http, SignInRateLimit, Math.Max(1, auth.LoginAttemptsPerMinute)));

            // Single sign-on starts with the browser going there: it is sent back to the sign-in page to say so, not shown a bare 429.
            limiter.OnRejected = (context, _) =>
            {
                if (HttpMethods.IsGet(context.HttpContext.Request.Method))
                {
                    context.HttpContext.Response.Headers.CacheControl = "no-store";
                    context.HttpContext.Response.StatusCode = StatusCodes.Status303SeeOther;
                    context.HttpContext.Response.Headers.Location = ExternalSignIn.BrowserRateLimit.BusyRedirect;
                }

                return ValueTask.CompletedTask;
            };
        });
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton<SuperAdminAudit>();
        builder.Services.AddSingleton<ConsoleTwoFactor>();
    }

    public static void Use(WebApplication app)
    {
        app.UseHttpsRequirement();
        app.Use((http, next) =>
        {
            // Not in a frame: a tenant's page, next door, could dress it up and have a super-admin click in it.
            http.Response.Headers.ContentSecurityPolicy = "frame-ancestors 'none'";
            http.Response.Headers.XFrameOptions = "DENY";
            return next(http);
        });
        app.UseSpaFiles();
        app.Use(RequireCsrfHeaderAsync);
        app.UseAuthentication();
        app.UseUnservedPaths();
        app.UseAuthorization();
        app.UseRateLimiter();

        var api = app.MapGroup(ApiEndpoints.Prefix);
        api.MapGet("/version", () => TypedResults.Ok(BuildInfo.FromAssembly(typeof(TenantConsole).Assembly))).WithName("GetConsoleVersion").AllowAnonymous();

        // The web app asks every host this first; here the answer says it is the console.
        api.MapGet("/auth/state", GetState).WithName("GetConsoleState").AllowAnonymous();

        var console = app.MapGroup(ConsolePath);
        if (app.Services.GetRequiredService<TenantOptions>().Console.Oidc.Enabled)
        {
            console.MapGet("/oidc/login", ConsoleOidc.Login).WithName("SuperAdminOidcLogin").AllowAnonymous().RequireRateLimiting(SignInRateLimit);
        }

        if (app.Services.GetRequiredService<TenantOptions>().Console.Saml.Protocol is not null)
        {
            ConsoleSaml.Map(console);
        }

        ConsoleSignIn.Map(console);
        console.MapGet("/super-admins", ListSuperAdmins).WithName("ListSuperAdmins");
        console.MapPost("/super-admins", CreateSuperAdmin).WithName("CreateSuperAdmin");
        console.MapPut("/super-admins/{id:int}/password", SetPassword).WithName("SetSuperAdminPassword");
        console.MapDelete("/super-admins/{id:int}", DeleteSuperAdmin).WithName("DeleteSuperAdmin");
        console.MapGet("/tokens", ListTokens).WithName("ListSuperAdminTokens");
        console.MapPost("/tokens", CreateToken).WithName("CreateSuperAdminToken");
        console.MapDelete("/tokens/{id:int}", DeleteToken).WithName("DeleteSuperAdminToken");
        console.MapGet("/audit", GetAudit).WithName("GetTenantAudit");

        var tenants = app.MapGroup(TenantsPath);
        tenants.MapGet("", List).WithName("ListTenants");
        tenants.MapPost("", Create).WithName("CreateTenant");
        tenants.MapGet("/{slug}", Get).WithName("GetTenant");
        tenants.MapPut("/{slug}", Rename).WithName("RenameTenant");
        tenants.MapPost("/{slug}/disable", Disable).WithName("DisableTenant");
        tenants.MapPost("/{slug}/enable", Enable).WithName("EnableTenant");
        tenants.MapPost("/{slug}/admins", AddAdmin).WithName("AddTenantAdmin");
        tenants.MapDelete("/{slug}", Delete).WithName("DeleteTenant");
        app.MapSpa();
    }

    /// <summary>
    /// Every request that may change something as the cookie's super-admin must carry the CSRF header, and the sign-in too,
    /// unless it carries an access token: a browser adds neither to a request another site makes it send. The cookie's
    /// <c>SameSite</c> alone isn't enough, as tenants' hosts are the same site as this one. Only SAML's assertion consumer
    /// goes without (<see cref="ConsoleSaml.IsAssertionConsumer"/>).
    /// </summary>
    private static Task RequireCsrfHeaderAsync(HttpContext http, RequestDelegate next)
    {
        var method = http.Request.Method;
        var safe = HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method);
        return safe
            || SuperAdminAuthentication.TryGetToken(http.Request, out _)
            || ConsoleSaml.IsAssertionConsumer(http)
            || !string.IsNullOrEmpty(http.Request.Headers[UserAuthentication.CsrfHeader])
            || !(http.Request.Cookies.ContainsKey(SuperAdminAuthentication.CookieName) || http.Request.Path.StartsWithSegments(ConsolePath))
            ? next(http)
            : TypedResults.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Missing CSRF header",
                detail: $"Requests from the browser must send the {UserAuthentication.CsrfHeader} header.").ExecuteAsync(http);
    }

    private static async Task<IResult> GetState(HttpContext http, TenantRegistry registry, TenantOptions options, CancellationToken cancellationToken)
    {
        var user = http.User.Identity is { IsAuthenticated: true, Name: { } name }
            ? new ConsoleSignIn.SuperAdminName(
                name, SuperAdminAuthentication.IsExternal(http.User), SuperAdminAuthentication.HasTwoFactor(http.User), SuperAdminAuthentication.MustSetUpTwoFactor(http.User))
            : null;
        var (oidc, saml) = (options.Console.Oidc, options.Console.Saml);
        List<SsoInfo> sso = [];
        if (oidc.Enabled)
        {
            sso.Add(new SsoInfo(oidc.DisplayName, ConsoleOidc.LoginPath));
        }

        if (saml.Protocol is not null)
        {
            sso.Add(new SsoInfo(saml.DisplayName, ConsoleSaml.LoginPath));
        }

        // With single sign-on, someone can sign in before there is any super-admin: that makes the first.
        var anyone = user is not null || sso.Count > 0 || (await registry.ListSuperAdminsAsync(cancellationToken)).Count > 0;
        return TypedResults.Ok(new ConsoleState(
            Enabled: true, SetupRequired: false, User: null, new ConsoleInfo(user, TenantOptions.NormalizeHost(options.BaseDomain)!, NoSuperAdmins: !anyone, sso.Count > 0 ? sso : null, options.Console.RequireTwoFactor)));
    }

    // Super-admins and their tokens

    private static async Task<IResult> ListSuperAdmins(TenantRegistry registry, CancellationToken cancellationToken) =>
        TypedResults.Ok((await registry.ListSuperAdminsAsync(cancellationToken)).Select(ToDto));

    private static async Task<IResult> CreateSuperAdmin(
        CredentialsRequest request, HttpContext http, TenantRegistry registry, SuperAdminAudit audit, CancellationToken cancellationToken)
    {
        if (RefuseToken(http, "An access token can't add super-admins") is { } refused)
        {
            return refused;
        }

        if (TenantRegistry.CheckPassword(request.Password) is { } badPassword)
        {
            return Invalid("password", badPassword);
        }

        if (TenantRegistry.CheckCredentials(request.UserName, request.Password) is { } badName)
        {
            return Invalid("userName", badName);
        }

        if (await registry.AddSuperAdminAsync(request.UserName!, request.Password!, cancellationToken) is not { } admin)
        {
            return Invalid("userName", $"There is a super-admin {request.UserName!.Trim()} already.");
        }

        await audit.RecordAsync(TenantAuditActions.SuperAdminCreate, TargetOf(admin), cancellationToken: cancellationToken);
        return TypedResults.Created((string?)null, ToDto(admin));
    }

    private static async Task<IResult> SetPassword(
        int id, PasswordRequest request, HttpContext http, TenantRegistry registry, SuperAdminAudit audit, CancellationToken cancellationToken)
    {
        if (RefuseToken(http, "An access token can't set passwords") is { } refused)
        {
            return refused;
        }

        if (TenantRegistry.CheckPassword(request.Password) is { } problem)
        {
            return Invalid("password", problem);
        }

        var (admin, external, _) = await registry.SetPasswordAsync(id, request.Password!, cancellationToken);
        if (external)
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "This super-admin signs in with single sign-on",
                detail: "They have no password here; their identity provider signs them in.");
        }

        if (admin is null)
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(
            TenantAuditActions.SuperAdminPasswordReset, TargetOf(admin), "Their sessions and access tokens ended", cancellationToken: cancellationToken);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> DeleteSuperAdmin(
        int id, HttpContext http, TenantRegistry registry, SuperAdminAudit audit, CancellationToken cancellationToken)
    {
        if (RefuseToken(http, "An access token can't remove super-admins") is { } refused)
        {
            return refused;
        }

        var (removed, last) = await registry.RemoveSuperAdminAsync(id, cancellationToken);
        if (last)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "The last super-admin can't be removed", detail: "Add another one first.");
        }

        if (removed is null)
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(TenantAuditActions.SuperAdminDelete, TargetOf(removed), cancellationToken: cancellationToken);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> ListTokens(HttpContext http, TenantRegistry registry, CancellationToken cancellationToken) =>
        TypedResults.Ok((await registry.ListTokensAsync(SuperAdminAuthentication.IdOf(http.User), cancellationToken)).Select(ToDto));

    private static async Task<IResult> CreateToken(
        TokenRequest request, HttpContext http, TenantRegistry registry, SuperAdminAudit audit, CancellationToken cancellationToken)
    {
        if (RefuseToken(http, "An access token can't create tokens") is { } refused)
        {
            return refused;
        }

        // A token would outlive their leaving the super-admin groups, which only a sign-in checks.
        if (SuperAdminAuthentication.IsExternal(http.User))
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "Single sign-on accounts can't create access tokens",
                detail: "A token would go on working after you leave the super-admin groups. For scripts, use a super-admin with a password.");
        }

        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > SuperAdminToken.MaxNameLength)
        {
            return Invalid("name", $"Name the token, in at most {SuperAdminToken.MaxNameLength} characters.");
        }

        var days = request.ExpiresInDays ?? SuperAdminToken.DefaultLifetimeDays;
        if (days is < 1 or > SuperAdminToken.MaxLifetimeDays)
        {
            return Invalid("expiresInDays", $"Choose 1 to {SuperAdminToken.MaxLifetimeDays} days.");
        }

        // With a session, as a token was refused above.
        if (await registry.CreateTokenAsync(
            SuperAdminAuthentication.IdOf(http.User), SuperAdminAuthentication.SessionIdOf(http.User)!.Value, name, TimeSpan.FromDays(days), cancellationToken) is not var (token, secret))
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Your session has ended", detail: "Sign in again.");
        }

        await audit.RecordAsync(
            TenantAuditActions.TokenCreate, TargetOf(token), string.Create(CultureInfo.InvariantCulture, $"Expires {token.ExpiresAt:yyyy-MM-dd}"),
            cancellationToken: cancellationToken);
        return TypedResults.Created((string?)null, new CreatedTokenDto(ToDto(token), secret));
    }

    private static async Task<IResult> DeleteToken(int id, HttpContext http, TenantRegistry registry, SuperAdminAudit audit, CancellationToken cancellationToken)
    {
        if (await registry.DeleteTokenAsync(SuperAdminAuthentication.IdOf(http.User), id, SuperAdminTokenKind.Access, cancellationToken) is not { } token)
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(TenantAuditActions.TokenRevoke, TargetOf(token), cancellationToken: cancellationToken);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> GetAudit(TenantRegistry registry, long? before, int? limit, CancellationToken cancellationToken)
    {
        var take = Math.Clamp(limit ?? AuditLogStore.DefaultLimit, 1, MaxAuditPage);
        var entries = await registry.AuditAsync(before, take + 1, cancellationToken);
        var page = entries.Take(take).Select(AuditEndpoints.ToDto).ToList();
        return TypedResults.Ok(new AuditEndpoints.AuditPage(page, entries.Count > take ? page[^1].Id : null));
    }

    // Tenants

    private static async Task<IResult> List(HttpContext http, TenantRegistry registry, TenantSupervisor supervisor, TenantOptions options, CancellationToken cancellationToken)
    {
        var tenants = await registry.ListAsync(cancellationToken);
        var reports = await Task.WhenAll(tenants.Select(t => supervisor.ReportAsync(t, cancellationToken)));
        return TypedResults.Ok(new TenantList([.. reports.Select(r => ToDto(r, http, options))], supervisor.Limit));
    }

    private static async Task<IResult> Get(
        string slug, HttpContext http, TenantRegistry registry, TenantSupervisor supervisor, TenantOptions options, CancellationToken cancellationToken) =>
        await registry.FindAsync(slug, cancellationToken) is { } tenant
            ? TypedResults.Ok(ToDto(await supervisor.ReportAsync(tenant, cancellationToken), http, options))
            : TypedResults.NotFound();

    private static async Task<IResult> Create(
        CreateTenantRequest request, HttpContext http, TenantSupervisor supervisor, TenantOptions options, SuperAdminAudit audit, CancellationToken cancellationToken)
    {
        var slug = request.Slug?.Trim();
        if (!Tenant.IsValidSlug(slug) || options.IsDefaultHost($"{slug}.{TenantOptions.NormalizeHost(options.BaseDomain)}"))
        {
            return Invalid(
                "slug",
                $"Use the first label of the tenant's host name: 1 to {Tenant.MaxSlugLength} of a-z, 0-9 and, not first or last, -. '{Tenant.ConsoleSlug}' and a few others are taken.");
        }

        var name = string.IsNullOrWhiteSpace(request.Name) ? slug : request.Name.Trim();
        if (CheckName(name) is { } badName)
        {
            return badName;
        }

        // The tenant itself checks these too, but only once it runs.
        if (string.IsNullOrWhiteSpace(request.Admin?.UserName))
        {
            return Invalid("userName", "Name the tenant's first Admin.");
        }

        if (string.IsNullOrEmpty(request.Admin.Password))
        {
            return Invalid("password", "Choose a password for the tenant's first Admin.");
        }

        var (tenant, refusal, invalid) = await supervisor.CreateAsync(slug, name, request.Admin.UserName, request.Admin.Password, audit.ActorInTenant(), cancellationToken);
        if (tenant is null)
        {
            await audit.RecordAsync(
                TenantAuditActions.TenantCreate, new AuditTarget(AuditTargets.Tenant, slug, name), refusal?.Title ?? "Its first Admin's user name or password was refused",
                AuditOutcome.Failure, cancellationToken: CancellationToken.None);
            return refusal is null ? invalid! : ToResult(refusal);
        }

        await audit.RecordAsync(
            TenantAuditActions.TenantCreate, TargetOf(tenant), $"First Admin: {request.Admin.UserName.Trim()}", cancellationToken: CancellationToken.None);
        return TypedResults.Created($"{TenantsPath}/{slug}", ToDto(await supervisor.ReportAsync(tenant, cancellationToken), http, options));
    }

    private static Task<IResult> Rename(
        string slug, RenameRequest request, HttpContext http, TenantRegistry registry, TenantSupervisor supervisor, TenantOptions options, SuperAdminAudit audit,
        CancellationToken cancellationToken) =>
        ChangeAsync(slug, http, registry, supervisor, options, async tenant =>
        {
            var name = request.Name?.Trim() ?? "";
            if (CheckName(name) is { } invalid)
            {
                return invalid;
            }

            if (!await registry.RenameAsync(tenant.Id, name, cancellationToken))
            {
                return TypedResults.NotFound();
            }

            var details = $"Name: {tenant.Name} → {name}";
            await audit.RecordAsync(TenantAuditActions.TenantRename, TargetOf(tenant), details, cancellationToken: CancellationToken.None);
            await supervisor.NoteAsync(tenant, TenantAuditActions.TenantRename, details, audit.ActorInTenant());
            return null;
        }, cancellationToken);

    private static Task<IResult> Disable(
        string slug, HttpContext http, TenantRegistry registry, TenantSupervisor supervisor, TenantOptions options, SuperAdminAudit audit, CancellationToken cancellationToken) =>
        ChangeAsync(slug, http, registry, supervisor, options, async tenant =>
        {
            var refusal = await supervisor.DisableAsync(tenant, audit.ActorInTenant(), cancellationToken);
            await audit.RecordAsync(TenantAuditActions.TenantDisable, tenant, refusal);
            return refusal is null ? null : ToResult(refusal);
        }, cancellationToken);

    private static Task<IResult> Enable(
        string slug, HttpContext http, TenantRegistry registry, TenantSupervisor supervisor, TenantOptions options, SuperAdminAudit audit, CancellationToken cancellationToken) =>
        ChangeAsync(slug, http, registry, supervisor, options, async tenant =>
        {
            var refusal = await supervisor.EnableAsync(tenant, audit.ActorInTenant(), cancellationToken);
            await audit.RecordAsync(TenantAuditActions.TenantEnable, tenant, refusal);
            return refusal is null ? null : ToResult(refusal);
        }, cancellationToken);

    private static async Task<IResult> AddAdmin(
        string slug, CredentialsRequest request, HttpContext http, TenantRegistry registry, TenantSupervisor supervisor, SuperAdminAudit audit,
        CancellationToken cancellationToken)
    {
        // It opens the tenant's data to whoever has the password: not for a token that leaked.
        if (RefuseToken(http, "An access token can't add Admins to a tenant") is { } refused)
        {
            return refused;
        }

        if (await registry.FindAsync(slug, cancellationToken) is not { } tenant)
        {
            return TypedResults.NotFound();
        }

        var (refusal, invalid) = await supervisor.AddAdminAsync(tenant, request.UserName, request.Password, audit.ActorInTenant(), cancellationToken);
        if (invalid is not null)
        {
            return invalid;
        }

        await audit.RecordAsync(TenantAuditActions.TenantAdminCreate, tenant, refusal, $"Admin: {request.UserName?.Trim()}");
        return refusal is null ? TypedResults.NoContent() : ToResult(refusal);
    }

    private static async Task<IResult> Delete(
        string slug, string? confirm, TenantRegistry registry, TenantSupervisor supervisor, SuperAdminAudit audit, CancellationToken cancellationToken)
    {
        if (await registry.FindAsync(slug, cancellationToken) is not { } tenant)
        {
            return TypedResults.NotFound();
        }

        if (confirm != tenant.Slug)
        {
            return Invalid("confirm", $"This removes the tenant with all of its data. Pass confirm={tenant.Slug} to go on.");
        }

        var refusal = await supervisor.DeleteAsync(tenant, cancellationToken);
        await audit.RecordAsync(TenantAuditActions.TenantDelete, tenant, refusal,
            tenant.State == TenantState.Adopting ? "Gave up its adoption; no data was removed" : "With all of its data");
        return refusal is null ? TypedResults.NoContent() : ToResult(refusal);
    }

    /// <summary>Finds the tenant, runs <paramref name="change"/> (null: done), and answers with the tenant as it then is.</summary>
    private static async Task<IResult> ChangeAsync(
        string slug, HttpContext http, TenantRegistry registry, TenantSupervisor supervisor, TenantOptions options, Func<Tenant, Task<IResult?>> change,
        CancellationToken cancellationToken)
    {
        if (await registry.FindAsync(slug, cancellationToken) is not { } tenant)
        {
            return TypedResults.NotFound();
        }

        return await change(tenant) ?? await Get(slug, http, registry, supervisor, options, cancellationToken);
    }

    private static IResult? RefuseToken(HttpContext http, string title) =>
        SuperAdminAuthentication.TokenNameOf(http.User) is null
            ? null
            : TypedResults.Problem(statusCode: StatusCodes.Status403Forbidden, title: title, detail: "Sign in with your password to do this.");

    private static IResult? CheckName(string name) =>
        name.Length is 0 or > Tenant.MaxNameLength ? Invalid("name", $"Use a name of 1 to {Tenant.MaxNameLength} characters.") : null;

    private static IResult Invalid(string field, string message) =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] });

    private static IResult ToResult(TenantRefusal refusal) => TypedResults.Problem(statusCode: refusal.StatusCode, title: refusal.Title, detail: refusal.Detail);

    internal static AuditTarget TargetOf(Tenant tenant) => new(AuditTargets.Tenant, tenant.Slug, tenant.Name);

    internal static AuditTarget TargetOf(SuperAdmin admin) => new(AuditTargets.SuperAdmin, admin.Id.ToString(CultureInfo.InvariantCulture), admin.UserName);

    private static AuditTarget TargetOf(SuperAdminToken token) => new(AuditTargets.AccessToken, token.Id.ToString(CultureInfo.InvariantCulture), token.Name);

    private static SuperAdminDto ToDto(SuperAdmin admin) =>
        new(admin.Id, admin.UserName, admin.CreatedAt, admin.External, admin.TwoFactor, admin.MustSetUpTwoFactor && !admin.TwoFactor);

    private static TokenDto ToDto(SuperAdminToken token) => new(token.Id, token.Name, token.TokenPrefix, token.CreatedAt, token.ExpiresAt);

    private static TenantDto ToDto(TenantReport report, HttpContext http, TenantOptions options)
    {
        var tenant = report.Tenant;
        var host = $"{tenant.Slug}.{TenantOptions.NormalizeHost(options.BaseDomain)}";
        var url = new HostString(host, http.Request.Host.Port ?? (http.Request.IsHttps ? 443 : 80));
        return new(
            tenant.Slug,
            tenant.Name,
            $"{http.Request.Scheme}://{(http.Request.Host.Port is null ? host : url.ToUriComponent())}/",
            tenant.State.ToString().ToLowerInvariant(),
            report.Status.ToString().ToLowerInvariant(),
            report.Error,
            report.NextAttemptAt,
            tenant.StorageProvider,
            tenant.MetadataProvider,
            tenant.CreatedAt,
            tenant.StateChangedAt,
            report.Errors,
            report.LastErrorAt,
            report.Overview is { } o ? new OverviewDto(o.Users, o.Events, o.StorageBytes, o.EventsPerMinute, o.LastEventAt) : null);
    }

    /// <summary>
    /// The answer to <c>GET /api/auth/state</c> on the console's host: that of a server nobody is signed in to, with
    /// <see cref="Console"/>, which no other host's has.
    /// </summary>
    internal sealed record ConsoleState(bool Enabled, bool SetupRequired, object? User, ConsoleInfo Console);

    /// <summary>
    /// <see cref="NoSuperAdmins"/>: nobody can sign in yet; the first super-admin is added on the server. <see cref="Sso"/>:
    /// the ways of single sign-on that are set up (<c>Tenants:Console:Oidc</c>, then <c>Tenants:Console:Saml</c>); null
    /// without (not an empty list, which an older page still open would show as a button). <see cref="RequireTwoFactor"/>:
    /// super-admins with a password must sign in with two factors (<c>Tenants:Console:RequireTwoFactor</c>).
    /// </summary>
    internal sealed record ConsoleInfo(ConsoleSignIn.SuperAdminName? User, string BaseDomain, bool NoSuperAdmins, IReadOnlyList<SsoInfo>? Sso, bool RequireTwoFactor);

    /// <summary>Sign-in with <see cref="DisplayName"/> starts at <see cref="LoginUrl"/> (<c>?returnUrl=</c> a page of the console's).</summary>
    internal sealed record SsoInfo(string DisplayName, string LoginUrl);

    internal sealed record CredentialsRequest(string? UserName, string? Password);

    internal sealed record PasswordRequest(string? Password);

    /// <summary>
    /// <see cref="External"/>: made by single sign-on, which signs them in; they have no password. <see cref="TwoFactor"/>:
    /// signs in with a code of an authenticator app too. <see cref="MustSetUpTwoFactor"/>: theirs was left behind by a moved
    /// registry; they set it up again with a recovery code.
    /// </summary>
    internal sealed record SuperAdminDto(int Id, string UserName, DateTimeOffset CreatedAt, bool External, bool TwoFactor, bool MustSetUpTwoFactor);

    internal sealed record TokenRequest(string? Name, int? ExpiresInDays);

    internal sealed record TokenDto(int Id, string Name, string Prefix, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt);

    /// <summary><see cref="Token"/> is shown this once.</summary>
    internal sealed record CreatedTokenDto(TokenDto AccessToken, string Token);

    internal sealed record CreateTenantRequest(string? Slug, string? Name, CredentialsRequest? Admin);

    internal sealed record RenameRequest(string? Name);

    /// <summary><see cref="Limit"/>: the most tenants there can be; null without one.</summary>
    internal sealed record TenantList(IReadOnlyList<TenantDto> Tenants, int? Limit);

    /// <summary>
    /// <see cref="State"/>: <c>provisioning</c>, <c>adopting</c>, <c>active</c>, <c>disabled</c> or <c>deleting</c>; <see cref="Status"/>,
    /// on the node that answered: <c>stopped</c>, <c>starting</c>, <c>running</c> or <c>failed</c> (<see cref="Error"/> says why,
    /// <see cref="NextAttemptAt"/> when it is tried again). <see cref="Errors"/>: since the tenant last started there.
    /// <see cref="Overview"/> is null while it isn't running.
    /// </summary>
    internal sealed record TenantDto(
        string Slug,
        string Name,
        string Url,
        string State,
        string Status,
        string? Error,
        DateTimeOffset? NextAttemptAt,
        string StorageProvider,
        string MetadataProvider,
        DateTimeOffset CreatedAt,
        DateTimeOffset StateChangedAt,
        long Errors,
        DateTimeOffset? LastErrorAt,
        OverviewDto? Overview);

    /// <summary><see cref="EventsPerMinute"/>: over the last 5 minutes, by the events' own times.</summary>
    internal sealed record OverviewDto(int Users, long Events, long StorageBytes, double EventsPerMinute, DateTimeOffset? LastEventAt);
}

/// <summary>Records what super-admins do in the registry's audit log, as <see cref="IAuditLog"/> does for a tenant's users.</summary>
internal sealed class SuperAdminAudit(TenantRegistry registry, IHttpContextAccessor accessor, TimeProvider time)
{
    /// <summary>Records a change to <paramref name="tenant"/> that was made, or refused; whether or not the client still waits.</summary>
    public Task RecordAsync(string action, Tenant tenant, TenantRefusal? refusal, string? details = null) =>
        RecordAsync(
            action, TenantConsole.TargetOf(tenant), refusal?.Title ?? details, refusal is null ? AuditOutcome.Success : AuditOutcome.Failure,
            cancellationToken: CancellationToken.None);

    public Task RecordAsync(
        string action,
        AuditTarget? target = null,
        string? details = null,
        AuditOutcome outcome = AuditOutcome.Success,
        AuditActor? actor = null,
        CancellationToken cancellationToken = default)
    {
        var http = accessor.HttpContext!;
        if (actor is null && SuperAdminAuthentication.TokenNameOf(http.User) is { } token)
        {
            details = details is null ? $"Via access token '{token}'" : $"{details}; via access token '{token}'";
        }

        actor ??= SignedIn(http.User);
        return registry.AppendAsync(
            new AuditEntry
            {
                Timestamp = time.GetUtcNow(),
                ActorType = actor.Type,
                ActorId = actor.Id,
                ActorName = actor.Name,
                Action = action,
                TargetType = target?.Type,
                TargetId = target?.Id,
                TargetName = target?.Name,
                Outcome = outcome,
                Details = details,
                IpAddress = http.Connection.RemoteIpAddress?.ToString(),
                UserAgent = http.Request.Headers.UserAgent.ToString() is { Length: > 0 } agent ? agent : null,
            },
            cancellationToken);
    }

    /// <summary>The signed-in super-admin as a tenant's own audit log names them: not one of its users.</summary>
    public AuditActor ActorInTenant() => new(AuditActorType.System, null, $"super-admin {accessor.HttpContext!.User.Identity?.Name}");

    private static AuditActor SignedIn(ClaimsPrincipal user) =>
        user.Identity is { IsAuthenticated: true, Name: { } name }
            ? new AuditActor(AuditActorType.User, SuperAdminAuthentication.IdOf(user).ToString(CultureInfo.InvariantCulture), name)
            : new AuditActor(AuditActorType.Anonymous, null, null);
}
