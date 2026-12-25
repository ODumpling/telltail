using Microsoft.EntityFrameworkCore;
using TellTail.Core.Access;
using TellTail.Data.Users;
using TellTail.Query;

namespace TellTail.Data.Access;

/// <summary>An access policy as submitted for create or update; null lists are empty. <c>Version</c> (update): the one read, or null to overwrite.</summary>
public sealed record AccessPolicyInput(
    string? Name,
    string? Description = null,
    string? Filter = null,
    IReadOnlyList<string>? HiddenAttributes = null,
    IReadOnlyList<string>? Roles = null,
    IReadOnlyList<string>? UserIds = null,
    IReadOnlyList<int>? ApiKeyIds = null,
    int? Version = null,
    IReadOnlyList<string>? Groups = null);

/// <summary>
/// Validates and stores access policies (<see cref="AccessPolicy"/>), and works out the <see cref="AccessScope"/> a
/// caller reads through. Always read from the metadata store, so every node applies a change at once.
/// </summary>
public sealed class AccessPolicyService(MetadataDbContext db, TimeProvider time)
{
    /// <summary>The roles a policy can apply to (an Admin is never restricted).</summary>
    public static readonly IReadOnlyList<string> RestrictableRoles = [Role.Editor, Role.Viewer];

    public async Task<IReadOnlyList<AccessPolicy>> ListAsync(CancellationToken cancellationToken = default) =>
        [.. (await db.AccessPolicies.AsNoTracking().ToListAsync(cancellationToken)).OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(p => p.Id)];

    public Task<AccessPolicy?> GetAsync(int id, CancellationToken cancellationToken = default) =>
        db.AccessPolicies.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, cancellationToken);

    /// <summary>The new policy, or the field errors.</summary>
    public async Task<(AccessPolicy? Policy, Dictionary<string, string[]>? Errors)> CreateAsync(
        AccessPolicyInput input, CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        var policy = new AccessPolicy { Name = "", CreatedAt = now, UpdatedAt = now, Version = 1 };
        if (await ApplyAsync(input, policy, cancellationToken) is { } errors)
        {
            return (null, errors);
        }

        db.AccessPolicies.Add(policy);
        await db.SaveChangesAsync(cancellationToken);
        return (policy, null);
    }

    /// <summary>
    /// The policy as read for this update (for the audit entry) and as saved, or the field errors; all null if it
    /// doesn't exist. Throws <see cref="DbUpdateConcurrencyException"/> when <c>Version</c> isn't the stored one.
    /// </summary>
    public async Task<(AccessPolicy? Before, AccessPolicy? Policy, Dictionary<string, string[]>? Errors)> UpdateAsync(
        int id, AccessPolicyInput input, CancellationToken cancellationToken = default)
    {
        var policy = await db.AccessPolicies.SingleOrDefaultAsync(p => p.Id == id, cancellationToken);
        if (policy is null)
        {
            return (null, null, null);
        }

        if (input.Version is { } version && version != policy.Version)
        {
            throw new DbUpdateConcurrencyException("The access policy was changed meanwhile.");
        }

        var before = Copy(policy);
        if (await ApplyAsync(input, policy, cancellationToken) is { } errors)
        {
            return (before, null, errors);
        }

        policy.UpdatedAt = time.GetUtcNow();
        policy.Version++;
        await db.SaveChangesAsync(cancellationToken);
        return (before, policy, null);
    }

    /// <summary>The deleted policy, or null if it doesn't exist. The callers it applied to read without it at once.</summary>
    public async Task<AccessPolicy?> DeleteAsync(int id, CancellationToken cancellationToken = default)
    {
        var policy = await db.AccessPolicies.SingleOrDefaultAsync(p => p.Id == id, cancellationToken);
        if (policy is null)
        {
            return null;
        }

        db.AccessPolicies.Remove(policy);
        await db.SaveChangesAsync(cancellationToken);
        return policy;
    }

    /// <summary>
    /// The scope of a signed-in user of <paramref name="role"/> (an Admin, or no role, reads everything), with the groups
    /// stored at their last sign-in (never the session's: a new sign-in applies to every session at once).
    /// </summary>
    public async Task<AccessScope> ScopeForUserAsync(string userId, string? role, CancellationToken cancellationToken = default)
    {
        if (role is null || role == Role.Admin)
        {
            return AccessScope.Unrestricted;
        }

        var policies = await RulesAsync(cancellationToken);
        if (!policies.Any(p => p.Groups.Count > 0))
        {
            return ScopeForUser(policies, userId, role, []);
        }

        var groups = (await GroupsOfAsync([userId], cancellationToken)).GetValueOrDefault(userId);
        return groups is { Known: false } ? AccessScope.Refused(PolicyGroups.SignInAgain) : ScopeForUser(policies, userId, role, groups?.Groups ?? []);
    }

    /// <summary>The scope of a read API key.</summary>
    public async Task<AccessScope> ScopeForApiKeyAsync(int keyId, CancellationToken cancellationToken = default) =>
        ScopeForApiKey(await RulesAsync(cancellationToken), keyId);

    /// <summary>
    /// The scope of the stored user <paramref name="userId"/> as they are now (their role read from the store); null when
    /// they no longer exist, have no role or are disabled (unless <paramref name="includeDisabled"/>). For what reads as a
    /// user beyond one request: a live tail, or an alert rule (which goes on reading as a user who is disabled since).
    /// </summary>
    public async Task<AccessScope?> ScopeForStoredUserAsync(string userId, bool includeDisabled = false, CancellationToken cancellationToken = default) =>
        (await ScopesForStoredUsersAsync([userId], includeDisabled, cancellationToken)).GetValueOrDefault(userId);

    /// <summary>
    /// <see cref="ScopeForStoredUserAsync"/> for several users at once: those that no longer exist, have no role or are
    /// disabled (unless <paramref name="includeDisabled"/>) are left out.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, AccessScope>> ScopesForStoredUsersAsync(
        IReadOnlyCollection<string> userIds, bool includeDisabled = false, CancellationToken cancellationToken = default)
    {
        var scopes = new Dictionary<string, AccessScope>(StringComparer.Ordinal);
        if (userIds.Count == 0)
        {
            return scopes;
        }

        var ids = userIds.ToArray();
        var users = await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id) && (includeDisabled || !u.Disabled)).Select(u => u.Id).ToListAsync(cancellationToken);
        var roles = await db.UserRoles.AsNoTracking().Where(r => users.Contains(r.UserId)).ToListAsync(cancellationToken);
        IReadOnlyList<AccessPolicy> policies = users.Count == 0 ? [] : await RulesAsync(cancellationToken);
        var groups = policies.Any(p => p.Groups.Count > 0) ? await GroupsOfAsync(users, cancellationToken) : null;
        foreach (var id in users)
        {
            var roleIds = roles.Where(r => r.UserId == id).Select(r => r.RoleId).ToList();
            if (Role.All.FirstOrDefault(role => roleIds.Contains(Role.Id(role))) is { } role)
            {
                var stored = groups?.GetValueOrDefault(id);
                scopes[id] = role != Role.Admin && stored is { Known: false }
                    ? AccessScope.Refused(PolicyGroups.SignInAgain)
                    : ScopeForUser(policies, id, role, stored?.Groups ?? []);
            }
        }

        return scopes;
    }

    /// <summary>Every policy as a scope reads it.</summary>
    private async Task<IReadOnlyList<AccessPolicy>> RulesAsync(CancellationToken cancellationToken = default) =>
        await db.AccessPolicies.AsNoTracking().ToListAsync(cancellationToken);

    /// <summary>
    /// The groups stored for <paramref name="userIds"/> at their last sign-in. <c>Known</c> is false for a user with an
    /// external login whose groups were never recorded (they last signed in before groups were kept): they must sign in
    /// again before a policy listing groups can tell whether it applies. A user with no external login has no groups.
    /// </summary>
    private async Task<Dictionary<string, StoredGroups>> GroupsOfAsync(
        IReadOnlyCollection<string> userIds, CancellationToken cancellationToken)
    {
        var ids = userIds.ToArray();
        var users = await db.Users.AsNoTracking()
            .Where(u => ids.Contains(u.Id))
            .Select(u => new { u.Id, u.Groups, u.GroupsUpdatedAt, External = db.UserLogins.Any(l => l.UserId == u.Id) })
            .ToListAsync(cancellationToken);
        return users.ToDictionary(u => u.Id, u => new StoredGroups(u.GroupsUpdatedAt is not null || !u.External, u.Groups), StringComparer.Ordinal);
    }

    private sealed record StoredGroups(bool Known, List<string> Groups);

    /// <summary>
    /// The scope of a user of <paramref name="role"/> in <paramref name="groups"/> (as stored at their last sign-in) under
    /// <paramref name="policies"/>: those listing the role, the user or one of the groups (<see cref="PolicyGroups.Matches"/>).
    /// </summary>
    public static AccessScope ScopeForUser(IEnumerable<AccessPolicy> policies, string userId, string role, IEnumerable<string> groups)
    {
        if (role == Role.Admin)
        {
            return AccessScope.Unrestricted;
        }

        var stored = new PolicyGroups.Stored(groups);
        return AccessScope.Of(policies
            .Where(p => p.Roles.Contains(role) || p.UserIds.Contains(userId) || stored.NamesAny(p.Groups))
            .Select(p => p.ToRule()));
    }

    /// <summary>The scope of an API key under <paramref name="policies"/>.</summary>
    public static AccessScope ScopeForApiKey(IEnumerable<AccessPolicy> policies, int keyId) =>
        AccessScope.Of(policies.Where(p => p.ApiKeyIds.Contains(keyId)).Select(p => p.ToRule()));

    /// <summary>
    /// Whether a reader of <paramref name="reader"/> may see everything <paramref name="other"/> reads: it is no wider. A
    /// refused scope (<see cref="AccessScope.IsRefused"/>: groups not known yet) neither covers nor is covered by a
    /// restricted one, whatever it is compared with: what either will read once known isn't.
    /// </summary>
    public static bool Covers(AccessScope reader, AccessScope other) =>
        !reader.IsRestricted
        || (!reader.IsRefused && !other.IsRefused && other.IsRestricted && reader.PolicyIds.All(other.PolicyIds.Contains));

    private async Task<Dictionary<string, string[]>?> ApplyAsync(AccessPolicyInput input, AccessPolicy policy, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();
        var name = input.Name?.Trim() ?? "";
        if (name.Length is 0 or > AccessPolicy.MaxNameLength || name.Any(char.IsControl))
        {
            errors["name"] = [$"Enter a name of 1–{AccessPolicy.MaxNameLength} characters."];
        }
        else if (await db.AccessPolicies.AnyAsync(p => p.Id != policy.Id && p.Name == name, cancellationToken))
        {
            errors["name"] = ["Another access policy has this name."];
        }

        var description = string.IsNullOrWhiteSpace(input.Description) ? null : input.Description.Trim();
        if (description is { Length: > AccessPolicy.MaxDescriptionLength } || description?.Contains('\0') == true)
        {
            errors["description"] = [$"Keep the description to {AccessPolicy.MaxDescriptionLength} characters."];
        }

        var filter = string.IsNullOrWhiteSpace(input.Filter) ? null : input.Filter.Trim();
        if (filter is not null)
        {
            try
            {
                _ = AccessScope.ParseFilter(filter, TqlTarget.Events);
            }
            catch (TqlException ex)
            {
                errors["filter"] = [ex.Message];
            }

            if (!errors.ContainsKey("filter"))
            {
                try
                {
                    _ = AccessScope.ParseFilter(filter, TqlTarget.Spans);
                }
                catch (TqlException ex)
                {
                    errors["filter"] = [$"The filter also narrows spans, so it can only use what spans have: {ex.Message}"];
                }
            }
        }

        var hidden = new List<string>();
        var hiddenErrors = new List<string>();
        foreach (var entry in input.HiddenAttributes ?? [])
        {
            if (entry is null || entry.Length > AccessPolicy.MaxHiddenLength)
            {
                hiddenErrors.Add($"Enter attribute names of at most {AccessPolicy.MaxHiddenLength} characters.");
                continue;
            }

            var (parsed, error) = AccessScope.ParseHidden(entry);
            if (parsed is not { } h)
            {
                hiddenErrors.Add($"{entry.Trim()}: {error}");
                continue;
            }

            var canonical = h.Resource ? new ResourceProperty(h.Key, default).ToString() : TqlNames.Name(h.Key);
            if (!hidden.Contains(canonical, StringComparer.Ordinal))
            {
                hidden.Add(canonical);
            }
        }

        if (hidden.Count > AccessPolicy.MaxHidden)
        {
            hiddenErrors.Add($"Hide at most {AccessPolicy.MaxHidden} attributes.");
        }

        if (hiddenErrors.Count > 0)
        {
            errors["hiddenAttributes"] = [.. hiddenErrors];
        }

        var roles = new List<string>();
        foreach (var entry in input.Roles ?? [])
        {
            var role = Role.Normalize(entry);
            if (role is null || !RestrictableRoles.Contains(role))
            {
                errors["roles"] = [role == Role.Admin ? "An Admin is never restricted: pick Viewer or Editor." : "Pick Viewer or Editor."];
                break;
            }

            if (!roles.Contains(role))
            {
                roles.Add(role);
            }
        }

        var userIds = (input.UserIds ?? []).Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.Ordinal).ToList();
        if (userIds.Count > AccessPolicy.MaxMembers)
        {
            errors["userIds"] = [$"List at most {AccessPolicy.MaxMembers} users."];
        }
        else if (userIds.Count > 0)
        {
            var known = await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id)).Select(u => u.Id).ToListAsync(cancellationToken);
            // A listed user deleted since is dropped rather than refused: saving the policy again never fails on them.
            if (userIds.Except(known).Any(id => !policy.UserIds.Contains(id)))
            {
                errors["userIds"] = ["Pick existing users."];
            }

            userIds = [.. userIds.Where(known.Contains)];
        }

        var (groups, groupErrors) = PolicyGroups.Validate(input.Groups);
        if (groupErrors.Count > 0)
        {
            errors["groups"] = [.. groupErrors];
        }

        var keyIds = (input.ApiKeyIds ?? []).Distinct().ToList();
        if (keyIds.Count > AccessPolicy.MaxMembers)
        {
            errors["apiKeyIds"] = [$"List at most {AccessPolicy.MaxMembers} API keys."];
        }
        else if (keyIds.Count > 0)
        {
            var keys = await db.ApiKeys.AsNoTracking().Where(k => keyIds.Contains(k.Id)).Select(k => new { k.Id, k.IsPublic }).ToListAsync(cancellationToken);
            // As for users: one listed before and deleted since is dropped.
            if (keyIds.Except(keys.Select(k => k.Id)).Any(id => !policy.ApiKeyIds.Contains(id)) || keys.Any(k => k.IsPublic))
            {
                errors["apiKeyIds"] = ["Pick existing API keys that can read (public keys only ingest)."];
            }

            keyIds = [.. keyIds.Where(id => keys.Any(k => k.Id == id))];
        }

        if (errors.Count > 0)
        {
            return errors;
        }

        policy.Name = name;
        policy.Description = description;
        policy.Filter = filter;
        policy.HiddenAttributes = hidden;
        policy.Roles = [.. RestrictableRoles.Where(roles.Contains)];
        policy.UserIds = userIds;
        policy.Groups = groups;
        policy.ApiKeyIds = [.. keyIds.Order()];
        return null;
    }

    /// <summary>
    /// Why a stored policy can't be applied (its filter or a hidden name no longer parses, after an upgrade): then the
    /// callers it applies to read nothing (<see cref="AccessScope.Problem"/>). Null when it can.
    /// </summary>
    public static string? Problem(AccessPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (policy.Filter is { } filter)
        {
            try
            {
                _ = AccessScope.ParseFilter(filter, TqlTarget.Events);
                _ = AccessScope.ParseFilter(filter, TqlTarget.Spans);
            }
            catch (TqlException ex)
            {
                return "Its filter no longer parses: " + ex.Message;
            }
        }

        foreach (var name in policy.HiddenAttributes)
        {
            if (AccessScope.ParseHidden(name).Error is { } error)
            {
                return "It hides " + name + ", which is no longer an attribute name: " + error;
            }
        }

        return null;
    }

    private static AccessPolicy Copy(AccessPolicy p) => new()
    {
        Id = p.Id,
        Name = p.Name,
        Description = p.Description,
        Filter = p.Filter,
        HiddenAttributes = [.. p.HiddenAttributes],
        Roles = [.. p.Roles],
        UserIds = [.. p.UserIds],
        Groups = [.. p.Groups],
        ApiKeyIds = [.. p.ApiKeyIds],
        CreatedAt = p.CreatedAt,
        UpdatedAt = p.UpdatedAt,
        Version = p.Version,
    };
}
