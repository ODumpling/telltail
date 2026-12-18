using TellTail.Data.Audit;

namespace TellTail.Server;

/// <summary>
/// Audit log, read-only: <c>GET /api/audit</c> (Admins). There is no endpoint that changes or deletes entries;
/// retention prunes old ones.
/// </summary>
public static class AuditEndpoints
{
    public static RouteGroupBuilder MapAuditEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/audit", Search).WithName("SearchAudit").RequireAuthorization(UserAuthentication.AdminPolicy);
        return api;
    }

    private static async Task<IResult> Search(
        AuditLogStore store,
        string? action,
        string? actor,
        string? target,
        string? outcome,
        DateTimeOffset? from,
        DateTimeOffset? to,
        long? before,
        int? limit,
        CancellationToken cancellationToken)
    {
        AuditOutcome? parsedOutcome = null;
        if (!string.IsNullOrEmpty(outcome))
        {
            if (!Enum.TryParse<AuditOutcome>(outcome, ignoreCase: true, out var value) || !Enum.IsDefined(value))
            {
                return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["outcome"] = ["Expected 'success' or 'failure'."] });
            }

            parsedOutcome = value;
        }

        var take = Math.Clamp(limit ?? AuditLogStore.DefaultLimit, 1, AuditLogStore.MaxLimit);
        var entries = await store.SearchAsync(
            new AuditSearch(action?.Trim(), actor?.Trim(), target?.Trim(), parsedOutcome, from, to, before, take + 1), cancellationToken);
        var page = entries.Take(take).Select(ToDto).ToList();
        var next = entries.Count > take ? page[^1].Id : (long?)null;
        return TypedResults.Ok(new AuditPage(page, next));
    }

    internal static AuditEntryDto ToDto(AuditEntry e) => new(
        e.Id,
        e.Timestamp,
        new AuditActorDto(Camel(e.ActorType.ToString()), e.ActorId, e.ActorName),
        e.Action,
        e.TargetType is null ? null : new AuditTargetDto(e.TargetType, e.TargetId, e.TargetName),
        Camel(e.Outcome.ToString()),
        e.Details,
        e.IpAddress,
        e.UserAgent);

    private static string Camel(string name) => char.ToLowerInvariant(name[0]) + name[1..];

    /// <summary><see cref="Next"/>: pass as <c>before</c> for the next (older) page; null on the last page.</summary>
    public sealed record AuditPage(IReadOnlyList<AuditEntryDto> Entries, long? Next);

    /// <summary><see cref="Outcome"/> is <c>success</c> or <c>failure</c>.</summary>
    public sealed record AuditEntryDto(
        long Id,
        DateTimeOffset Timestamp,
        AuditActorDto Actor,
        string Action,
        AuditTargetDto? Target,
        string Outcome,
        string? Details,
        string? IpAddress,
        string? UserAgent);

    /// <summary><see cref="Type"/> is <c>user</c>, <c>apiKey</c>, <c>system</c> or <c>anonymous</c>.</summary>
    public sealed record AuditActorDto(string Type, string? Id, string? Name);

    public sealed record AuditTargetDto(string Type, string? Id, string? Name);
}
