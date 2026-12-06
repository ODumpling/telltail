using System.Security.Claims;
using TellTail.Data.Audit;

namespace TellTail.Server;

/// <summary>Who did an audited action, when it isn't the request's signed-in user or API key.</summary>
public sealed record AuditActor(AuditActorType Type, string? Id, string? Name)
{
    public static AuditActor System(string name) => new(AuditActorType.System, null, name);
}

/// <summary>What an audited action changed.</summary>
public sealed record AuditTarget(string Type, string? Id, string? Name);

/// <summary>
/// Records security-relevant actions. Every state-changing endpoint (except ingest and read-only queries) must call
/// <see cref="RecordAsync"/>; <c>AuditTests</c> walks the route table to enforce it. Never pass secrets (passwords,
/// tokens, key hashes) in <c>details</c>.
/// </summary>
public interface IAuditLog
{
    /// <summary>
    /// Saves an entry in the request's metadata transaction (if any). The actor is <paramref name="actor"/>, else the
    /// signed-in user, else the request's API key, else anonymous; IP and user agent come from the current request. When
    /// the signed-in user acted through an access token, <paramref name="details"/> gets its name and id appended.
    /// </summary>
    Task RecordAsync(
        string action,
        AuditTarget? target = null,
        string? details = null,
        AuditOutcome outcome = AuditOutcome.Success,
        AuditActor? actor = null,
        CancellationToken cancellationToken = default);
}

internal sealed class AuditLog(AuditLogStore store, IHttpContextAccessor http, TimeProvider time) : IAuditLog
{
    public Task RecordAsync(
        string action,
        AuditTarget? target = null,
        string? details = null,
        AuditOutcome outcome = AuditOutcome.Success,
        AuditActor? actor = null,
        CancellationToken cancellationToken = default)
    {
        var context = http.HttpContext;
        if (actor is null && context?.User.GetAccessTokenId() is { } tokenId)
        {
            // The signed-in user acted through an access token: say which (never the secret).
            var token = $"access token '{context.User.GetAccessTokenName()}' (#{tokenId.ToString(System.Globalization.CultureInfo.InvariantCulture)})";
            details = details is null ? $"Via {token}" : $"{details}; via {token}";
        }

        actor ??= context is null ? AuditActor.System("server") : ActorOf(context);
        return store.AppendAsync(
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
                IpAddress = context?.Connection.RemoteIpAddress?.ToString(),
                UserAgent = context?.Request.Headers.UserAgent.ToString() is { Length: > 0 } agent ? agent : null,
            },
            cancellationToken);
    }

    private static AuditActor ActorOf(HttpContext context)
    {
        if (context.User.GetRole() is not null && context.User.FindFirstValue(ClaimTypes.NameIdentifier) is { } id)
        {
            return new AuditActor(AuditActorType.User, id, context.User.Identity?.Name);
        }

        return context.GetApiKey() is { } key
            ? new AuditActor(AuditActorType.ApiKey, key.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), key.Title)
            : new AuditActor(AuditActorType.Anonymous, null, null);
    }
}
