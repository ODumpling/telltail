using System.Globalization;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using TellTail.Core.Access;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.HttpChecks;

namespace TellTail.Server;

/// <summary>
/// HTTP checks: <c>/api/http-checks</c>. Viewers list them with their latest result; Editors also see request bodies,
/// create, edit, delete and run them now. Header values are write-only: responses list header names, an update keeps the
/// saved value of a header sent without one, and <c>headers: null</c> keeps all saved headers.
/// </summary>
public static partial class HttpCheckEndpoints
{
    /// <summary>Most checks a server has.</summary>
    public const int MaxChecks = 200;

    /// <summary>Methods a check can use, if <c>HttpChecks:AllowedMethods</c> allows them.</summary>
    public static IReadOnlyList<string> Methods => HttpCheckOptions.SupportedMethods;

    /// <summary>Headers HTTP itself sets (or the content type field does), which a check can't send.</summary>
    private static readonly HashSet<string> ReservedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Content-Type", "Content-Length", "Content-Encoding", "Transfer-Encoding", "Connection", "Keep-Alive",
        "Proxy-Connection", "Proxy-Authorization", "Upgrade", "Expect", "TE", "Trailer",
    };

    /// <summary>Headers that describe a request body (sent with it), so only checks with a body can send them.</summary>
    private static readonly HashSet<string> ContentHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Allow", "Content-Disposition", "Content-Language", "Content-Location", "Content-MD5", "Content-Range", "Expires", "Last-Modified",
    };

    public static RouteGroupBuilder MapHttpCheckEndpoints(this RouteGroupBuilder api)
    {
        var checks = api.MapGroup("/http-checks").RequireAuthorization(UserAuthentication.ViewerPolicy).WithDataAccess(DataAccess.Unfiltered, HttpCheckRunner.EventAttributes);
        checks.MapGet("", List).WithName("ListHttpChecks");
        checks.MapGet("/config", Config).WithName("GetHttpCheckConfig");
        checks.MapGet("/{id:int}", Get).WithName("GetHttpCheck");

        var manage = checks.MapGroup("").RequireAuthorization(UserAuthentication.EditorPolicy);
        manage.MapPost("", Create).WithName("CreateHttpCheck");
        manage.MapPut("/{id:int}", Update).WithName("UpdateHttpCheck");
        manage.MapDelete("/{id:int}", Delete).WithName("DeleteHttpCheck");
        manage.MapPost("/{id:int}/run", Run).WithName("RunHttpCheck");
        return api;
    }

    private static async Task<IResult> List(
        MetadataDbContext db, RequestAccessScope access, IAuthorizationService authorization, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        var editor = await IsEditorAsync(authorization, user);
        var scope = await access.GetAsync(cancellationToken);
        var checks = (await db.HttpChecks.AsNoTracking().ToListAsync(cancellationToken))
            .OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(c => c.Id)
            .Select(c => ToDto(c, editor, scope))
            .ToList();
        return TypedResults.Ok(checks);
    }

    /// <summary>What this server lets checks do: the methods (<c>HttpChecks:AllowedMethods</c>), in the order of <see cref="Methods"/>.</summary>
    private static IResult Config(HttpCheckRunner runner) =>
        TypedResults.Ok(new HttpCheckConfigDto([.. Methods.Where(runner.AllowedMethods.Contains)]));

    private static async Task<IResult> Get(
        int id, MetadataDbContext db, RequestAccessScope access, IAuthorizationService authorization, ClaimsPrincipal user, CancellationToken cancellationToken) =>
        await db.HttpChecks.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, cancellationToken) is { } check
            ? TypedResults.Ok(ToDto(check, await IsEditorAsync(authorization, user), await access.GetAsync(cancellationToken)))
            : TypedResults.NotFound();

    private static async Task<IResult> Create(
        HttpCheckInput request,
        MetadataDbContext db,
        RequestAccessScope access,
        HttpCheckRunner runner,
        HttpCheckScheduler scheduler,
        IAuditLog audit,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var scope = await access.GetAsync(cancellationToken);
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await db.HttpChecks.CountAsync(cancellationToken) >= MaxChecks)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: $"There can be at most {MaxChecks} HTTP checks.");
        }

        var now = time.GetUtcNow();
        var check = new HttpCheck { Name = "", Url = "", CreatedAt = now, UpdatedAt = now, Version = 1 };
        if (await ApplyAsync(request, check, db, runner, scope, cancellationToken) is { } errors)
        {
            return Invalid(errors);
        }

        db.HttpChecks.Add(check);
        if (!await TrySaveAsync(db, cancellationToken))
        {
            return Invalid(NameTaken());
        }

        await audit.RecordAsync(AuditActions.HttpCheckCreate, Target(check), Summary(check), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        scheduler.Invalidate();
        return TypedResults.Created($"/api/http-checks/{check.Id}", ToDto(check, editor: true, scope));
    }

    private static async Task<IResult> Update(
        int id,
        HttpCheckInput request,
        MetadataDbContext db,
        RequestAccessScope access,
        HttpCheckRunner runner,
        HttpCheckScheduler scheduler,
        IAuditLog audit,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var scope = await access.GetAsync(cancellationToken);
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await db.HttpChecks.SingleOrDefaultAsync(c => c.Id == id, cancellationToken) is not { } check)
        {
            return TypedResults.NotFound();
        }

        if (request.Version is { } version && version != check.Version)
        {
            return Conflict();
        }

        var before = Settings.From(check);
        if (await ApplyAsync(request, check, db, runner, scope, cancellationToken) is { } errors)
        {
            return Invalid(errors);
        }

        // The latest result was of another request.
        if (check.Url != before.Url || check.Method != before.Method)
        {
            (check.LastRunAt, check.LastOutcome, check.LastStatusCode, check.LastDurationMs, check.LastError) = (null, null, null, null, null);
        }

        // Saved only where the version is still the one read above.
        check.UpdatedAt = time.GetUtcNow();
        check.Version++;
        try
        {
            if (!await TrySaveAsync(db, cancellationToken))
            {
                return Invalid(NameTaken());
            }
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict();
        }

        await audit.RecordAsync(AuditActions.HttpCheckUpdate, Target(check), Changes(before, Settings.From(check)), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        runner.Forget(id);
        scheduler.Invalidate();
        return TypedResults.Ok(ToDto(check, editor: true, scope));
    }

    private static async Task<IResult> Delete(
        int id, MetadataDbContext db, HttpCheckRunner runner, HttpCheckScheduler scheduler, IAuditLog audit, CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await db.HttpChecks.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, cancellationToken) is not { } check
            || await db.HttpChecks.Where(c => c.Id == id).ExecuteDeleteAsync(cancellationToken) == 0)
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(AuditActions.HttpCheckDelete, Target(check), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        runner.Forget(id);
        scheduler.Invalidate();
        return TypedResults.NoContent();
    }

    /// <summary>Runs the saved check now (enabled or not) on this node, stores its event and returns the result.</summary>
    private static async Task<IResult> Run(
        int id, MetadataDbContext db, HttpCheckRunner runner, MetadataRestoreGate restores, IAuditLog audit, CancellationToken cancellationToken)
    {
        var readIn = restores.Generation;
        if (await db.HttpChecks.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, cancellationToken) is not { } check)
        {
            return TypedResults.NotFound();
        }

        var result = await runner.RunAsync(check, readIn, manual: true, cancellationToken);

        // The outcome only: the error can name addresses, and the URL can carry a token.
        await audit.RecordAsync(
            AuditActions.HttpCheckRun,
            Target(check),
            $"Run: {result.Outcome}",
            result.Success ? AuditOutcome.Success : AuditOutcome.Failure,
            cancellationToken: cancellationToken);
        return TypedResults.Ok(new HttpCheckRunDto(
            result.At, result.Success, result.Outcome, result.StatusCode, result.DurationMs, result.Error, result.CertificateExpiresInDays));
    }

    /// <summary>
    /// Validates <paramref name="input"/> into <paramref name="check"/>; returns the field errors, or null. Properties of the
    /// check <paramref name="scope"/> (the caller's) hides are kept as they are: the caller doesn't see them, and can't set one.
    /// </summary>
    private static async Task<Dictionary<string, string[]>?> ApplyAsync(
        HttpCheckInput input, HttpCheck check, MetadataDbContext db, HttpCheckRunner runner, AccessScope scope, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();
        var name = input.Name?.Trim() ?? "";
        if (name.Length == 0 || name.Length > HttpCheck.MaxNameLength || name.Any(char.IsControl))
        {
            errors["name"] = [$"Enter a name of 1–{HttpCheck.MaxNameLength} characters."];
        }
        else if ((await db.HttpChecks.Where(c => c.Id != check.Id).Select(c => c.Name).ToListAsync(cancellationToken))
            .Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            errors["name"] = NameTaken()["name"];
        }

        var url = NormalizeUrl(input.Url?.Trim() ?? "", runner, out var urlError);
        if (urlError is not null)
        {
            errors["url"] = [urlError];
        }

        var method = string.IsNullOrWhiteSpace(input.Method) ? "GET" : input.Method.Trim().ToUpperInvariant();
        if (!Methods.Contains(method))
        {
            errors["method"] = [$"Choose {string.Join(", ", Methods.SkipLast(1))} or {Methods[^1]}."];
        }
        else if (!runner.AllowedMethods.Contains(method) && (check.Id == 0 || method != check.Method))
        {
            // Enforced where the method is set: a check saved before an admin disallowed its method can still be
            // disabled, renamed or deleted (it runs as blocked meanwhile).
            errors["method"] = [HttpCheckRunner.MethodNotAllowed(method)];
        }

        var headers = ValidHeaders(input.Headers, check.Headers, out var headerError);
        if (headerError is not null)
        {
            errors["headers"] = [headerError];
        }

        var body = string.IsNullOrEmpty(input.Body) ? null : input.Body;
        if (body is not null)
        {
            if (method is not ("POST" or "PUT" or "PATCH"))
            {
                errors["body"] = ["Only POST, PUT and PATCH checks send a body."];
            }
            else if (body.Length > HttpCheck.MaxBodyLength || body.Contains('\0'))
            {
                errors["body"] = [$"Use at most {HttpCheck.MaxBodyLength} characters."];
            }
        }

        if (headers?.FirstOrDefault(h => ContentHeaders.Contains(h.Name)) is { } contentHeader && body is null)
        {
            errors["headers"] = [$"{contentHeader.Name} describes a request body; only a check that sends a body (POST, PUT or PATCH) can send it."];
        }

        var contentType = string.IsNullOrWhiteSpace(input.ContentType) ? null : input.ContentType.Trim();
        if (contentType is not null
            && (contentType.Length > HttpCheck.MaxContentTypeLength || contentType.Any(char.IsControl)
                || !System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(contentType, out _)))
        {
            errors["contentType"] = ["Enter a media type, such as application/json."];
        }

        var interval = input.IntervalSeconds ?? 60;
        if (interval is < HttpCheck.MinIntervalSeconds or > HttpCheck.MaxIntervalSeconds)
        {
            errors["intervalSeconds"] = [$"Run every {HttpCheck.MinIntervalSeconds} seconds to 1 day ({HttpCheck.MaxIntervalSeconds} seconds)."];
        }

        var timeout = input.TimeoutSeconds ?? Math.Min(10, interval);
        if (timeout is < HttpCheck.MinTimeoutSeconds or > HttpCheck.MaxTimeoutSeconds)
        {
            errors["timeoutSeconds"] = [$"Use a timeout of {HttpCheck.MinTimeoutSeconds}–{HttpCheck.MaxTimeoutSeconds} seconds."];
        }
        else if (timeout > interval && !errors.ContainsKey("intervalSeconds"))
        {
            errors["timeoutSeconds"] = ["Use a timeout no longer than the interval."];
        }

        var expectedStatus = string.IsNullOrWhiteSpace(input.ExpectedStatus) ? "200-299" : Regex.Replace(input.ExpectedStatus.Trim(), @"\s+", "");
        if (expectedStatus.Length > HttpCheck.MaxExpectedStatusLength)
        {
            errors["expectedStatus"] = [$"Use at most {HttpCheck.MaxExpectedStatusLength} characters."];
        }
        else if (HttpStatusRanges.TryParse(expectedStatus, out var statusError) is null)
        {
            errors["expectedStatus"] = [statusError!];
        }

        var expectedBody = string.IsNullOrEmpty(input.ExpectedBody) ? null : input.ExpectedBody;
        var regex = input.ExpectedBodyIsRegex ?? false;
        if (expectedBody is not null)
        {
            if (expectedBody.Length > HttpCheck.MaxExpectedBodyLength || expectedBody.Contains('\0'))
            {
                errors["expectedBody"] = [$"Use at most {HttpCheck.MaxExpectedBodyLength} characters."];
            }
            else if (method == "HEAD")
            {
                errors["expectedBody"] = ["A HEAD response has no body to match."];
            }
            else if (regex && RegexError(expectedBody) is { } patternError)
            {
                errors["expectedBody"] = [patternError];
            }
        }

        var properties = ValidProperties(input.Properties, out var propertyError);
        if (propertyError is not null)
        {
            errors["properties"] = [propertyError];
        }
        else if (properties!.Keys.FirstOrDefault(scope.HidesAttribute) is { } hiddenProperty)
        {
            errors["properties"] = [$"{hiddenProperty} is hidden from you by an access policy."];
        }
        else
        {
            foreach (var (key, value) in check.Properties.Where(p => scope.HidesAttribute(p.Key)))
            {
                properties[key] = value;
            }
        }

        if (errors.Count > 0)
        {
            return errors;
        }

        check.Name = name;
        check.Url = url!;
        check.Method = method;
        check.Headers = headers!;
        check.Body = body;
        check.ContentType = body is null ? null : contentType;
        check.IntervalSeconds = interval;
        check.TimeoutSeconds = timeout;
        check.ExpectedStatus = expectedStatus;
        check.ExpectedBody = expectedBody;
        check.ExpectedBodyIsRegex = expectedBody is not null && regex;
        check.FollowRedirects = input.FollowRedirects ?? false;
        check.Properties = properties!;
        check.Enabled = input.Enabled ?? check.Enabled;
        return null;
    }

    /// <summary>
    /// The URL as saved: absolute http(s) without a fragment, and without user info (credentials go in a header). Null
    /// with <paramref name="error"/> when it can't be, also when its host is an IP address checks may not reach.
    /// </summary>
    private static string? NormalizeUrl(string text, HttpCheckRunner runner, out string? error)
    {
        error = null;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || uri.Host.Length == 0)
        {
            error = "Enter an absolute http:// or https:// URL.";
            return null;
        }

        if (uri.UserInfo.Length > 0)
        {
            error = "Leave user name and password out of the URL; send them in a header (such as Authorization) instead.";
            return null;
        }

        var url = uri.Fragment.Length > 0 ? uri.GetLeftPart(UriPartial.Query) : uri.AbsoluteUri;
        if (url.Length > HttpCheck.MaxUrlLength)
        {
            error = $"Use at most {HttpCheck.MaxUrlLength} characters.";
            return null;
        }

        if (runner.CheckHost(uri) is { } blocked)
        {
            error = $"Checks can't reach this address: {blocked}";
            return null;
        }

        return url;
    }

    /// <summary>
    /// The headers to save: <paramref name="input"/> null keeps <paramref name="saved"/>; a header without a value keeps
    /// the saved value of the header with its name.
    /// </summary>
    private static List<HttpCheckHeader>? ValidHeaders(IReadOnlyList<HttpCheckHeaderInput?>? input, List<HttpCheckHeader> saved, out string? error)
    {
        error = null;
        if (input is null)
        {
            return saved;
        }

        if (input.Count > HttpCheck.MaxHeaders)
        {
            error = $"Send at most {HttpCheck.MaxHeaders} headers.";
            return null;
        }

        var headers = new List<HttpCheckHeader>();
        foreach (var header in input)
        {
            var name = header?.Name?.Trim() ?? "";
            if (name.Length == 0 || name.Length > HttpCheck.MaxHeaderNameLength || !HeaderName().IsMatch(name) || ReservedHeaders.Contains(name))
            {
                error = $"Enter header names of at most {HttpCheck.MaxHeaderNameLength} characters (such as Authorization), not ones HTTP sets itself"
                    + (name.Length > 0 ? $" ({name})." : ".");
                return null;
            }

            if (headers.Any(h => h.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                error = $"Send each header once ({name}).";
                return null;
            }

            var value = header!.Value ?? saved.FirstOrDefault(h => h.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value;
            if (value is null)
            {
                error = $"Enter a value for {name}.";
                return null;
            }

            value = value.Trim();
            if (value.Length > HttpCheck.MaxHeaderValueLength || value.Any(char.IsControl))
            {
                error = $"Use header values of at most {HttpCheck.MaxHeaderValueLength} characters, without line breaks or control characters ({name}).";
                return null;
            }

            headers.Add(new HttpCheckHeader(name, value));
        }

        return headers;
    }

    private static Dictionary<string, string>? ValidProperties(IReadOnlyDictionary<string, string?>? input, out string? error)
    {
        error = null;
        var properties = new Dictionary<string, string>(StringComparer.Ordinal);
        if (input is null)
        {
            return properties;
        }

        if (input.Count > HttpCheck.MaxProperties)
        {
            error = $"Add at most {HttpCheck.MaxProperties} properties.";
            return null;
        }

        foreach (var (rawName, rawValue) in input)
        {
            var name = rawName.Trim();
            if (name.Length == 0 || name.Length > HttpCheck.MaxPropertyNameLength || name.StartsWith('@') || name.Any(char.IsControl))
            {
                error = $"Enter property names of 1–{HttpCheck.MaxPropertyNameLength} characters, not starting with @.";
                return null;
            }

            if (HttpCheckRunner.ReservedProperties.Contains(name))
            {
                error = $"{name} is set by the check itself; use another name.";
                return null;
            }

            if (properties.Keys.Any(k => k.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                error = $"Add each property once ({name}).";
                return null;
            }

            var value = rawValue ?? "";
            if (value.Length > HttpCheck.MaxPropertyValueLength || value.Contains('\0'))
            {
                error = $"Use property values of at most {HttpCheck.MaxPropertyValueLength} characters ({name}).";
                return null;
            }

            properties[name] = value;
        }

        return properties;
    }

    private static string? RegexError(string pattern)
    {
        try
        {
            _ = new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
            return null;
        }
        catch (ArgumentException ex)
        {
            return $"Not a valid regular expression: {ex.Message}";
        }
    }

    private static async Task<bool> TrySaveAsync(MetadataDbContext db, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException ex) when (ex is not DbUpdateConcurrencyException)
        {
            // The unique name, taken meanwhile.
            return false;
        }
    }

    private static async Task<bool> IsEditorAsync(IAuthorizationService authorization, ClaimsPrincipal user) =>
        (await authorization.AuthorizeAsync(user, UserAuthentication.EditorPolicy)).Succeeded;

    private static IResult Conflict() => TypedResults.Problem(
        statusCode: StatusCodes.Status409Conflict,
        title: "Someone else saved this check since this edit started. Load their version, then edit again.");

    private static Dictionary<string, string[]> NameTaken() => new() { ["name"] = ["Another check has this name."] };

    private static IResult Invalid(IReadOnlyDictionary<string, string[]> errors) =>
        TypedResults.ValidationProblem(errors, title: "Invalid HTTP check");

    private static AuditTarget Target(HttpCheck check) =>
        new(AuditTargets.HttpCheck, check.Id.ToString(CultureInfo.InvariantCulture), check.Name);

    /// <summary>The method and interval, and what else is set; never the URL, headers or body (they can hold credentials).</summary>
    private static string Summary(HttpCheck check)
    {
        var parts = new List<string> { $"{check.Method} every {Interval(check.IntervalSeconds)}" };
        if (check.Headers.Count > 0)
        {
            parts.Add(check.Headers.Count == 1 ? "1 header" : $"{check.Headers.Count} headers");
        }

        if (check.Body is not null)
        {
            parts.Add("body");
        }

        if (!check.Enabled)
        {
            parts.Add("disabled");
        }

        return string.Join(", ", parts);
    }

    private static string Interval(int seconds) =>
        seconds % 3600 == 0 ? $"{seconds / 3600}h" : seconds % 60 == 0 ? $"{seconds / 60}m" : $"{seconds}s";

    /// <summary>Names of the changed settings, never their values (the URL, headers and body can hold credentials).</summary>
    private static string Changes(Settings before, Settings after)
    {
        var changed = new (string Name, bool Changed)[]
        {
            ("name", before.Name != after.Name),
            ("URL", before.Url != after.Url),
            ("method", before.Method != after.Method),
            ("headers", !before.Headers.SequenceEqual(after.Headers)),
            ("body", before.Body != after.Body || before.ContentType != after.ContentType),
            ("interval", before.IntervalSeconds != after.IntervalSeconds),
            ("timeout", before.TimeoutSeconds != after.TimeoutSeconds),
            ("expected status", before.ExpectedStatus != after.ExpectedStatus),
            ("expected body", before.ExpectedBody != after.ExpectedBody || before.ExpectedBodyIsRegex != after.ExpectedBodyIsRegex),
            ("redirects", before.FollowRedirects != after.FollowRedirects),
            ("properties", before.Properties.Count != after.Properties.Count || before.Properties.Except(after.Properties).Any()),
        }.Where(c => c.Changed).Select(c => c.Name).ToList();
        var parts = new List<string>();
        if (changed.Count > 0)
        {
            parts.Add($"Changed {string.Join(", ", changed)}");
        }

        if (before.Enabled != after.Enabled)
        {
            parts.Add(after.Enabled ? "Enabled" : "Disabled");
        }

        return parts.Count == 0 ? "No change" : string.Join("; ", parts);
    }

    // A check as the caller sees it: without the properties (attributes of its events) their access policies hide.
    private static HttpCheckDto ToDto(HttpCheck check, bool editor, AccessScope scope) => new(
        check.Id,
        check.Name,
        check.Url,
        check.Method,
        [.. check.Headers.Select(h => h.Name)],
        editor ? check.Body : null,
        check.Body is not null,
        check.ContentType,
        check.IntervalSeconds,
        check.TimeoutSeconds,
        check.ExpectedStatus,
        check.ExpectedBody,
        check.ExpectedBodyIsRegex,
        check.FollowRedirects,
        check.Properties.Where(p => !scope.HidesAttribute(p.Key)).ToDictionary(),
        check.Enabled,
        check.CreatedAt,
        check.UpdatedAt,
        check.Version,
        check.LastRunAt is { } at && check.LastOutcome is { } outcome
            ? new HttpCheckLastRunDto(at, outcome == HttpCheckOutcome.Ok, outcome, check.LastStatusCode, check.LastDurationMs, check.LastError)
            : null);

    // RFC 9110 token characters.
    [GeneratedRegex("^[!#$%&'*+.^_`|~0-9A-Za-z-]+$")]
    private static partial Regex HeaderName();

    /// <summary>A check's settings as read before an update, for the audit entry.</summary>
    private sealed record Settings(
        string Name,
        string Url,
        string Method,
        IReadOnlyList<HttpCheckHeader> Headers,
        string? Body,
        string? ContentType,
        int IntervalSeconds,
        int TimeoutSeconds,
        string ExpectedStatus,
        string? ExpectedBody,
        bool ExpectedBodyIsRegex,
        bool FollowRedirects,
        IReadOnlyDictionary<string, string> Properties,
        bool Enabled)
    {
        public static Settings From(HttpCheck c) => new(
            c.Name, c.Url, c.Method, [.. c.Headers], c.Body, c.ContentType, c.IntervalSeconds, c.TimeoutSeconds, c.ExpectedStatus,
            c.ExpectedBody, c.ExpectedBodyIsRegex, c.FollowRedirects, new Dictionary<string, string>(c.Properties), c.Enabled);
    }

    /// <param name="Value">Null keeps the saved value of the header with this name.</param>
    public sealed record HttpCheckHeaderInput(string? Name, string? Value);

    /// <param name="Method">GET (default), HEAD, POST, PUT, PATCH or OPTIONS, if <c>HttpChecks:AllowedMethods</c> allows it.</param>
    /// <param name="Headers">Null keeps the saved headers (none for a new check); a list replaces them.</param>
    /// <param name="Body">POST, PUT and PATCH only; null or empty: none.</param>
    /// <param name="ContentType">The body's media type; null: <c>application/json</c>.</param>
    /// <param name="IntervalSeconds">10–86400; null: 60.</param>
    /// <param name="TimeoutSeconds">1–60 and at most the interval; null: 10 (or the interval, if shorter).</param>
    /// <param name="ExpectedStatus">Codes and ranges, comma-separated; null: <c>200-299</c>.</param>
    /// <param name="ExpectedBody">Text the body must contain (or match, with <paramref name="ExpectedBodyIsRegex"/>); null: any.</param>
    /// <param name="Properties">Added to the check's events.</param>
    /// <param name="Enabled">Null: enabled for a new check, unchanged for an update.</param>
    /// <param name="Version">On update, the version the edit started from: a save over a newer one is refused (409). Null skips the check.</param>
    public sealed record HttpCheckInput(
        string? Name,
        string? Url,
        string? Method = null,
        IReadOnlyList<HttpCheckHeaderInput?>? Headers = null,
        string? Body = null,
        string? ContentType = null,
        int? IntervalSeconds = null,
        int? TimeoutSeconds = null,
        string? ExpectedStatus = null,
        string? ExpectedBody = null,
        bool? ExpectedBodyIsRegex = null,
        bool? FollowRedirects = null,
        IReadOnlyDictionary<string, string?>? Properties = null,
        bool? Enabled = null,
        int? Version = null);

    /// <param name="HeaderNames">The headers sent (their values are never returned).</param>
    /// <param name="Body">The request body; null for Viewers (see <paramref name="HasBody"/>).</param>
    /// <param name="LastRun">The latest run as last saved; null if it never ran.</param>
    public sealed record HttpCheckDto(
        int Id,
        string Name,
        string Url,
        string Method,
        IReadOnlyList<string> HeaderNames,
        string? Body,
        bool HasBody,
        string? ContentType,
        int IntervalSeconds,
        int TimeoutSeconds,
        string ExpectedStatus,
        string? ExpectedBody,
        bool ExpectedBodyIsRegex,
        bool FollowRedirects,
        IReadOnlyDictionary<string, string> Properties,
        bool Enabled,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt,
        int Version,
        HttpCheckLastRunDto? LastRun);

    /// <param name="AllowedMethods">The methods checks may use on this server (<c>HttpChecks:AllowedMethods</c>).</param>
    public sealed record HttpCheckConfigDto(IReadOnlyList<string> AllowedMethods);

    public sealed record HttpCheckLastRunDto(DateTimeOffset At, bool Success, string Outcome, int? StatusCode, int? DurationMs, string? Error);

    public sealed record HttpCheckRunDto(
        DateTimeOffset At, bool Success, string Outcome, int? StatusCode, int DurationMs, string? Error, int? CertificateExpiresInDays);
}
