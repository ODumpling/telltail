using System.Globalization;
using TellTail.Core.Events;
using TellTail.Data;
using TellTail.Data.ApiKeys;
using TellTail.Data.Audit;

namespace TellTail.Server;

/// <summary>API key management (Admins): <c>/api/apikeys</c>. The token is returned only by create.</summary>
public static class ApiKeyEndpoints
{
    private const string IngestPermission = "ingest";
    private const string ReadPermission = "read";

    public static RouteGroupBuilder MapApiKeyEndpoints(this RouteGroupBuilder api)
    {
        var keys = api.MapGroup("/apikeys").RequireAuthorization(UserAuthentication.AdminPolicy);
        keys.MapGet("", List).WithName("ListApiKeys");
        keys.MapPost("", Create).WithName("CreateApiKey");
        keys.MapDelete("/{id:int}", Revoke).WithName("RevokeApiKey");
        keys.MapPut("/{id:int}/browser", SaveBrowserAccess).WithName("SaveApiKeyBrowserAccess");
        return api;
    }

    private static async Task<IResult> List(ApiKeyService keys, CancellationToken cancellationToken) =>
        TypedResults.Ok((await keys.ListAsync(cancellationToken)).Select(ToDto));

    private static async Task<IResult> Create(
        CreateApiKeyRequest request, ApiKeyService keys, PublicKeyOrigins origins, IAuditLog audit, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();

        var title = request.Title?.Trim() ?? "";
        if (title.Length == 0 || title.Length > ApiKey.MaxTitleLength || title.Contains('\0'))
        {
            errors["title"] = [$"A title of 1–{ApiKey.MaxTitleLength} characters is required."];
        }

        string? minimumLevel = null;
        if (!string.IsNullOrWhiteSpace(request.MinimumLevel))
        {
            minimumLevel = LogLevels.Normalize(request.MinimumLevel);
            if (LogLevels.Rank(minimumLevel) is null)
            {
                errors["minimumLevel"] = [$"Expected one of {string.Join(", ", LogLevels.All)}."];
            }
        }

        var applied = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in request.AppliedProperties ?? [])
        {
            var trimmed = name.Trim();
            if (trimmed.Length == 0 || value is null || trimmed.Contains('\0') || value.Contains('\0'))
            {
                errors["appliedProperties"] = ["Property names must be non-empty and values must be strings without NUL characters."];
                break;
            }

            applied[trimmed] = value;
        }

        var permissions = ApiKeyPermissions.None;
        foreach (var permission in request.Permissions ?? [IngestPermission])
        {
            var flag = permission?.ToLowerInvariant() switch
            {
                IngestPermission => ApiKeyPermissions.Ingest,
                ReadPermission => ApiKeyPermissions.Read,
                _ => ApiKeyPermissions.None,
            };
            permissions = flag == ApiKeyPermissions.None ? ApiKeyPermissions.None : permissions | flag;
            if (flag == ApiKeyPermissions.None)
            {
                break;
            }
        }

        if (permissions == ApiKeyPermissions.None)
        {
            errors["permissions"] = [$"Expected one or more of '{IngestPermission}', '{ReadPermission}'."];
        }

        BrowserAccess? browser = null;
        if (request.Public == true)
        {
            if (permissions != ApiKeyPermissions.None && permissions != ApiKeyPermissions.Ingest)
            {
                errors["permissions"] = ["A public key only ingests: anyone can see it, so it can never read."];
            }

            browser = ParseBrowserAccess(request.AllowedOrigins, request.RequestsPerMinute, request.ClientRequestsPerMinute, errors);
        }
        else if (request.AllowedOrigins is { Count: > 0 } || request.RequestsPerMinute is not null || request.ClientRequestsPerMinute is not null)
        {
            errors["public"] = ["Only a public key has allowed origins and rate limits; set public to true."];
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var (key, token) = await keys.CreateAsync(title, minimumLevel, applied, permissions, browser, cancellationToken);
        if (key.IsPublic)
        {
            origins.Invalidate();
        }

        var dto = ToDto(key);

        // Never the token, its hash or its prefix; applied property names only (values are free text).
        var details = $"Permissions: {string.Join(", ", dto.Permissions)}"
            + (browser is null ? "" : $"; public; {Describe(browser)}")
            + (minimumLevel is null ? "" : $"; minimum level: {minimumLevel}")
            + (applied.Count == 0 ? "" : $"; applied properties: {string.Join(", ", applied.Keys.Order(StringComparer.Ordinal))}");
        await audit.RecordAsync(AuditActions.ApiKeyCreate, Target(key), details, cancellationToken: cancellationToken);
        return TypedResults.Created((string?)null, new CreatedApiKey(dto, token));
    }

    private static async Task<IResult> Revoke(int id, ApiKeyService keys, PublicKeyOrigins origins, IAuditLog audit, CancellationToken cancellationToken)
    {
        if (await keys.RevokeAsync(id, cancellationToken) is not { } revoked)
        {
            return TypedResults.NotFound();
        }

        var (key, changed) = revoked;
        if (key.IsPublic)
        {
            origins.Invalidate();
        }

        if (changed)
        {
            await audit.RecordAsync(AuditActions.ApiKeyRevoke, Target(key), cancellationToken: cancellationToken);
        }

        return TypedResults.NoContent();
    }

    /// <summary>A public key's allowed origins and rate limits: 409 for a secret or revoked key.</summary>
    private static async Task<IResult> SaveBrowserAccess(
        int id,
        BrowserAccessRequest request,
        ApiKeyService keys,
        PublicKeyOrigins origins,
        MetadataDbContext db,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();
        var browser = ParseBrowserAccess(request.AllowedOrigins, request.RequestsPerMinute, request.ClientRequestsPerMinute, errors);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var existing = await db.ApiKeys.FindAsync([id], cancellationToken);
        if (existing is null)
        {
            return TypedResults.NotFound();
        }

        if (!existing.IsPublic || existing.IsRevoked)
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: existing.IsRevoked
                    ? "This key is revoked: it sends no events."
                    : "Only a public key has allowed origins and rate limits. Create a public key for browsers.");
        }

        var (key, before) = (await keys.SaveBrowserAccessAsync(id, browser!, cancellationToken))!.Value;
        await audit.RecordAsync(AuditActions.ApiKeyBrowserUpdate, Target(key), Changes(before, browser!), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        origins.Invalidate();
        return TypedResults.Ok(ToDto(key));
    }

    /// <summary>A public key's settings from a request, adding to <paramref name="errors"/>; null when invalid.</summary>
    private static BrowserAccess? ParseBrowserAccess(
        List<string?>? allowedOrigins, int? requestsPerMinute, int? clientRequestsPerMinute, Dictionary<string, string[]> errors)
    {
        var origins = new List<string>();
        var problems = new List<string>();
        foreach (var origin in allowedOrigins ?? [])
        {
            if (AllowedOrigins.TryNormalize(origin, out var normalized, out var error))
            {
                if (!origins.Contains(normalized, StringComparer.Ordinal))
                {
                    origins.Add(normalized);
                }
            }
            else
            {
                problems.Add(error);
            }
        }

        if (problems.Count > 0)
        {
            errors["allowedOrigins"] = [.. problems];
        }
        else if (origins.Count == 0)
        {
            errors["allowedOrigins"] = ["A public key needs at least one allowed origin, such as https://app.example.com."];
        }
        else if (origins.Count > AllowedOrigins.MaxCount)
        {
            errors["allowedOrigins"] = [$"At most {AllowedOrigins.MaxCount} origins."];
        }

        var range = $"Expected 1 to {BrowserIngestOptions.MaxRequestsPerMinute.ToString(CultureInfo.InvariantCulture)}, or none for the server default.";
        if (requestsPerMinute is < 1 or > BrowserIngestOptions.MaxRequestsPerMinute)
        {
            errors["requestsPerMinute"] = [range];
        }

        if (clientRequestsPerMinute is < 1 or > BrowserIngestOptions.MaxRequestsPerMinute)
        {
            errors["clientRequestsPerMinute"] = [range];
        }

        return errors.Count > 0 ? null : new BrowserAccess(origins, requestsPerMinute, clientRequestsPerMinute);
    }

    private static string Describe(BrowserAccess browser) =>
        $"origins: {string.Join(", ", browser.AllowedOrigins)}; requests per minute: {Limit(browser.RequestsPerMinute)}, per client: {Limit(browser.ClientRequestsPerMinute)}";

    private static string Changes(BrowserAccess before, BrowserAccess after)
    {
        var added = after.AllowedOrigins.Except(before.AllowedOrigins, StringComparer.Ordinal).ToList();
        var removed = before.AllowedOrigins.Except(after.AllowedOrigins, StringComparer.Ordinal).ToList();
        var changes = new List<string>();
        if (added.Count > 0)
        {
            changes.Add($"Added origins: {string.Join(", ", added)}");
        }

        if (removed.Count > 0)
        {
            changes.Add($"Removed origins: {string.Join(", ", removed)}");
        }

        if (before.RequestsPerMinute != after.RequestsPerMinute)
        {
            changes.Add($"requests per minute: {Limit(before.RequestsPerMinute)} → {Limit(after.RequestsPerMinute)}");
        }

        if (before.ClientRequestsPerMinute != after.ClientRequestsPerMinute)
        {
            changes.Add($"per client: {Limit(before.ClientRequestsPerMinute)} → {Limit(after.ClientRequestsPerMinute)}");
        }

        return changes.Count == 0 ? "No changes" : string.Join("; ", changes);
    }

    private static string Limit(int? perMinute) => perMinute?.ToString(CultureInfo.InvariantCulture) ?? "default";

    private static AuditTarget Target(ApiKey key) =>
        new(AuditTargets.ApiKey, key.Id.ToString(CultureInfo.InvariantCulture), key.Title);

    private static ApiKeyDto ToDto(ApiKey key) => new(
        key.Id,
        key.Title,
        key.TokenPrefix,
        key.MinimumLevel,
        key.AppliedProperties,
        [
            .. key.Permissions.HasFlag(ApiKeyPermissions.Ingest) ? [IngestPermission] : Array.Empty<string>(),
            .. key.CanRead ? [ReadPermission] : Array.Empty<string>(),
        ],
        key.IsPublic,
        key.AllowedOrigins,
        key.RequestsPerMinute,
        key.ClientRequestsPerMinute,
        RedactionEndpoints.ToDto(key.RedactionRules),
        IngestFilterEndpoints.ToDto(key.IngestFilters),
        PipelineEndpoints.ToDto(key.Pipeline),
        key.CreatedAt,
        key.RevokedAt);

    /// <param name="Public">A public (browser) key: ingest only, from <paramref name="AllowedOrigins"/>, rate limited.</param>
    /// <param name="RequestsPerMinute">Public keys: requests a minute from all clients; null for the server default.</param>
    /// <param name="ClientRequestsPerMinute">Public keys: requests a minute per client; null for the server default.</param>
    public sealed record CreateApiKeyRequest(
        string? Title,
        string? MinimumLevel,
        Dictionary<string, string?>? AppliedProperties,
        List<string?>? Permissions,
        bool? Public = null,
        List<string?>? AllowedOrigins = null,
        int? RequestsPerMinute = null,
        int? ClientRequestsPerMinute = null);

    /// <summary>A public key's browser settings, replacing what it had (a missing limit is the server default).</summary>
    public sealed record BrowserAccessRequest(List<string?>? AllowedOrigins, int? RequestsPerMinute, int? ClientRequestsPerMinute);

    public sealed record ApiKeyDto(
        int Id,
        string Title,
        string TokenPrefix,
        string? MinimumLevel,
        IReadOnlyDictionary<string, string> AppliedProperties,
        IReadOnlyList<string> Permissions,
        bool Public,
        IReadOnlyList<string> AllowedOrigins,
        int? RequestsPerMinute,
        int? ClientRequestsPerMinute,
        IReadOnlyList<RedactionEndpoints.RuleDto> RedactionRules,
        IReadOnlyList<IngestFilterEndpoints.FilterDto> IngestFilters,
        IReadOnlyList<PipelineEndpoints.ProcessorDto> Pipeline,
        DateTimeOffset CreatedAt,
        DateTimeOffset? RevokedAt);

    public sealed record CreatedApiKey(ApiKeyDto ApiKey, string Token);
}
