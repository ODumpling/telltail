using TellTail.Core.Events;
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
        return api;
    }

    private static async Task<IResult> List(ApiKeyService keys, CancellationToken cancellationToken) =>
        TypedResults.Ok((await keys.ListAsync(cancellationToken)).Select(ToDto));

    private static async Task<IResult> Create(
        CreateApiKeyRequest request, ApiKeyService keys, IAuditLog audit, CancellationToken cancellationToken)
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

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var (key, token) = await keys.CreateAsync(title, minimumLevel, applied, permissions, cancellationToken);
        var dto = ToDto(key);

        // Never the token, its hash or its prefix; applied property names only (values are free text).
        var details = $"Permissions: {string.Join(", ", dto.Permissions)}"
            + (minimumLevel is null ? "" : $"; minimum level: {minimumLevel}")
            + (applied.Count == 0 ? "" : $"; applied properties: {string.Join(", ", applied.Keys.Order(StringComparer.Ordinal))}");
        await audit.RecordAsync(AuditActions.ApiKeyCreate, Target(key), details, cancellationToken: cancellationToken);
        return TypedResults.Created((string?)null, new CreatedApiKey(dto, token));
    }

    private static async Task<IResult> Revoke(int id, ApiKeyService keys, IAuditLog audit, CancellationToken cancellationToken)
    {
        if (await keys.RevokeAsync(id, cancellationToken) is not { } revoked)
        {
            return TypedResults.NotFound();
        }

        var (key, changed) = revoked;
        if (changed)
        {
            await audit.RecordAsync(AuditActions.ApiKeyRevoke, Target(key), cancellationToken: cancellationToken);
        }

        return TypedResults.NoContent();
    }

    private static AuditTarget Target(ApiKey key) =>
        new(AuditTargets.ApiKey, key.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), key.Title);

    private static ApiKeyDto ToDto(ApiKey key) => new(
        key.Id,
        key.Title,
        key.TokenPrefix,
        key.MinimumLevel,
        key.AppliedProperties,
        [
            .. key.Permissions.HasFlag(ApiKeyPermissions.Ingest) ? [IngestPermission] : Array.Empty<string>(),
            .. key.Permissions.HasFlag(ApiKeyPermissions.Read) ? [ReadPermission] : Array.Empty<string>(),
        ],
        RedactionEndpoints.ToDto(key.RedactionRules),
        IngestFilterEndpoints.ToDto(key.IngestFilters),
        PipelineEndpoints.ToDto(key.Pipeline),
        key.CreatedAt,
        key.RevokedAt);

    public sealed record CreateApiKeyRequest(
        string? Title,
        string? MinimumLevel,
        Dictionary<string, string?>? AppliedProperties,
        List<string?>? Permissions);

    public sealed record ApiKeyDto(
        int Id,
        string Title,
        string TokenPrefix,
        string? MinimumLevel,
        IReadOnlyDictionary<string, string> AppliedProperties,
        IReadOnlyList<string> Permissions,
        IReadOnlyList<RedactionEndpoints.RuleDto> RedactionRules,
        IReadOnlyList<IngestFilterEndpoints.FilterDto> IngestFilters,
        IReadOnlyList<PipelineEndpoints.ProcessorDto> Pipeline,
        DateTimeOffset CreatedAt,
        DateTimeOffset? RevokedAt);

    public sealed record CreatedApiKey(ApiKeyDto ApiKey, string Token);
}
