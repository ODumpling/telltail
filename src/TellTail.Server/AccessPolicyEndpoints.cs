using System.Globalization;
using Microsoft.EntityFrameworkCore;
using TellTail.Core.Access;
using TellTail.Data;
using TellTail.Data.Access;
using TellTail.Data.Audit;

namespace TellTail.Server;

/// <summary>
/// Access policies (#181): <c>/api/access-policies</c>, Admins only. A policy's filter is ANDed into every read of the
/// callers it applies to, and its hidden attributes are kept from them (<see cref="AccessPolicy"/>). A change applies at
/// once, on every node; an update from an older <c>version</c> is 409.
/// </summary>
public static class AccessPolicyEndpoints
{
    public static RouteGroupBuilder MapAccessPolicyEndpoints(this RouteGroupBuilder api)
    {
        var policies = api.MapGroup("/access-policies").RequireAuthorization(UserAuthentication.AdminPolicy);
        policies.MapGet("", List).WithName("ListAccessPolicies");
        policies.MapGet("/{id:int}", Get).WithName("GetAccessPolicy");
        policies.MapPost("", Create).WithName("CreateAccessPolicy");
        policies.MapPut("/{id:int}", Update).WithName("UpdateAccessPolicy");
        policies.MapDelete("/{id:int}", Delete).WithName("DeleteAccessPolicy");
        return api;
    }

    private static async Task<IResult> List(AccessPolicyService policies, CancellationToken cancellationToken) =>
        TypedResults.Ok((await policies.ListAsync(cancellationToken)).Select(ToDto));

    private static async Task<IResult> Get(int id, AccessPolicyService policies, CancellationToken cancellationToken) =>
        await policies.GetAsync(id, cancellationToken) is { } policy ? TypedResults.Ok(ToDto(policy)) : TypedResults.NotFound();

    private static async Task<IResult> Create(
        AccessPolicyInput request, AccessPolicyService policies, IAuditLog audit, MetadataDbContext db, CancellationToken cancellationToken)
    {
        // Group names are looked up first: a lookup may take seconds, and must not hold the store's write lock meanwhile.
        var lookups = await policies.LookUpGroupsAsync(request, null, cancellationToken);

        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        AccessPolicy? policy;
        Dictionary<string, string[]>? errors;
        try
        {
            (policy, errors) = await policies.CreateAsync(request, lookups, cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Another policy took the name meanwhile (it is unique).
            return Conflict();
        }

        if (errors is not null)
        {
            return Invalid(errors);
        }

        await audit.RecordAsync(AuditActions.AccessPolicyCreate, Target(policy!), Describe(policy!), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.Created($"/api/access-policies/{policy!.Id}", ToDto(policy));
    }

    private static async Task<IResult> Update(
        int id, AccessPolicyInput request, AccessPolicyService policies, IAuditLog audit, MetadataDbContext db, CancellationToken cancellationToken)
    {
        var lookups = await policies.LookUpGroupsAsync(request, id, cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        (AccessPolicy? Before, AccessPolicy? Policy, Dictionary<string, string[]>? Errors) change;
        try
        {
            change = await policies.UpdateAsync(id, request, lookups, cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Changed (or its name taken) meanwhile: the concurrency token, or the unique name.
            return Conflict();
        }

        if (change.Errors is { } errors)
        {
            return Invalid(errors);
        }

        if (change is not { Before: { } before, Policy: { } policy })
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(AuditActions.AccessPolicyUpdate, Target(policy), Changes(before, policy), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.Ok(ToDto(policy));
    }

    private static async Task<IResult> Delete(int id, AccessPolicyService policies, IAuditLog audit, MetadataDbContext db, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await policies.DeleteAsync(id, cancellationToken) is not { } policy)
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(AuditActions.AccessPolicyDelete, Target(policy), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.NoContent();
    }

    private static IResult Invalid(Dictionary<string, string[]> errors) =>
        TypedResults.ValidationProblem(errors, title: "Invalid access policy");

    private static IResult Conflict() =>
        TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "The access policy changed meanwhile; reload and try again.");

    private static AuditTarget Target(AccessPolicy policy) =>
        new(AuditTargets.AccessPolicy, policy.Id.ToString(CultureInfo.InvariantCulture), policy.Name);

    // What it does, for the audit log: whether it filters, and has a metric filter (not the filters: its values may be ones the log shouldn't hold,
    // as with other filters), what it hides and whom it applies to (groups, users and keys by count).
    private static string Describe(AccessPolicy policy) =>
        $"{(policy.Filter is null ? "No filter" : "Filtered")}; metric filter: {(policy.MetricFilter is null ? "none" : "set")}; hidden: {(policy.HiddenAttributes.Count == 0 ? "(none)" : string.Join(", ", policy.HiddenAttributes))}; "
        + $"roles: {(policy.Roles.Count == 0 ? "(none)" : string.Join(", ", policy.Roles))}; "
        + string.Create(CultureInfo.InvariantCulture, $"groups: {policy.Groups.Count}; users: {policy.UserIds.Count}; API keys: {policy.ApiKeyIds.Count}");

    private static string Changes(AccessPolicy before, AccessPolicy after)
    {
        var parts = new List<string>();
        if (before.Name != after.Name)
        {
            parts.Add($"Renamed from {before.Name}");
        }

        if (before.Description != after.Description)
        {
            parts.Add("Changed description");
        }

        if (before.Filter != after.Filter)
        {
            parts.Add("Changed filter");
        }

        if (before.MetricFilter != after.MetricFilter)
        {
            parts.Add("Changed metric filter");
        }

        List(parts, "Hid", after.HiddenAttributes.Except(before.HiddenAttributes, StringComparer.Ordinal));
        List(parts, "Unhid", before.HiddenAttributes.Except(after.HiddenAttributes, StringComparer.Ordinal));
        List(parts, "Added roles", after.Roles.Except(before.Roles, StringComparer.Ordinal));
        List(parts, "Removed roles", before.Roles.Except(after.Roles, StringComparer.Ordinal));
        // By what is stored (a SID for a DOMAIN\Group name, shown with it: one looked up again as another SID reads as
        // replaced); a name changed for the same SID (other than in case) as renamed.
        Groups(parts, "Added groups", [.. after.Groups.Except(before.Groups, StringComparer.Ordinal).Select(g => Audited(after, g))]);
        Groups(parts, "Removed groups", [.. before.Groups.Except(after.Groups, StringComparer.Ordinal).Select(g => Audited(before, g))]);
        Groups(parts, "Renamed groups", [.. after.Groups.Intersect(before.Groups, StringComparer.Ordinal)
            .Where(g => !string.Equals(Shown(before, g), Shown(after, g), StringComparison.OrdinalIgnoreCase))
            .Select(g => $"{Shown(before, g)} to {Shown(after, g)} ({g})")]);
        Count(parts, "users", after.UserIds.Except(before.UserIds, StringComparer.Ordinal).Count(), before.UserIds.Except(after.UserIds, StringComparer.Ordinal).Count());
        Count(parts, "API keys", after.ApiKeyIds.Except(before.ApiKeyIds).Count(), before.ApiKeyIds.Except(after.ApiKeyIds).Count());
        return parts.Count == 0 ? "No change" : string.Join("; ", parts);

        static string Shown(AccessPolicy policy, string group) => policy.GroupNames.GetValueOrDefault(group, group);

        static string Audited(AccessPolicy policy, string group) =>
            policy.GroupNames.TryGetValue(group, out var name) ? $"{name} ({group})" : group;

        static void List(List<string> parts, string label, IEnumerable<string> names)
        {
            var list = names.ToList();
            if (list.Count > 0)
            {
                parts.Add($"{label}: {string.Join(", ", list)}");
            }
        }

        // Up to 100 DNs of 512 characters each: within a share of the entry, so the counts after them are kept.
        static void Groups(List<string> parts, string label, List<string> names)
        {
            if (names.Count > 0)
            {
                parts.Add($"{label}: {ExternalSignIn.AuditedNames(names, budget: 400)}");
            }
        }

        static void Count(List<string> parts, string what, int added, int removed)
        {
            if (added > 0)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"Added {added} {what}"));
            }

            if (removed > 0)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"Removed {removed} {what}"));
            }
        }
    }

    private static AccessPolicyDto ToDto(AccessPolicy policy)
    {
        var problem = AccessPolicyService.Problem(policy);
        return new(
            policy.Id,
            policy.Name,
            policy.Description,
            policy.Filter,
            policy.HiddenAttributes,
            policy.Roles,
            policy.UserIds,
            policy.ApiKeyIds,
            policy.ListedGroups(),
            policy.GroupSids(),
            policy.CreatedAt,
            policy.UpdatedAt,
            policy.Version,
            problem,
            policy.MetricFilter,
            problem is null && AccessScope.Of([policy.ToRule()]).RefusesSeries);
    }

    /// <param name="Groups">As listed: a Windows group listed by <c>DOMAIN\Group</c> name as that name.</param>
    /// <param name="GroupSids">The SID each <c>DOMAIN\Group</c> name of <paramref name="Groups"/> was looked up as (and is matched by), by name.</param>
    /// <param name="Problem">Why it can't be applied (its callers then read nothing); null when it can.</param>
    /// <param name="MetricFilter">What it lets through of metric data points (#428); null for none.</param>
    /// <param name="MetricsRefused">
    /// Whether it keeps metrics from its callers: its filter reads more than <c>@Service</c>, <c>@Environment</c> and
    /// <c>@Resource.&lt;key&gt;</c> and it has no metric filter. False when it can't be applied (<paramref name="Problem"/>).
    /// </param>
    public sealed record AccessPolicyDto(
        int Id,
        string Name,
        string? Description,
        string? Filter,
        IReadOnlyList<string> HiddenAttributes,
        IReadOnlyList<string> Roles,
        IReadOnlyList<string> UserIds,
        IReadOnlyList<int> ApiKeyIds,
        IReadOnlyList<string> Groups,
        IReadOnlyDictionary<string, string> GroupSids,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt,
        int Version,
        string? Problem,
        string? MetricFilter,
        bool MetricsRefused);
}
