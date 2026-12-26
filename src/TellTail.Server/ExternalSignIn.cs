using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using TellTail.Data;
using TellTail.Data.Access;
using TellTail.Data.Audit;
using TellTail.Data.Users;

namespace TellTail.Server;

/// <summary>
/// What OIDC (<see cref="OidcAuthentication"/>), LDAP (<see cref="LdapAuthentication"/>), SAML
/// (<see cref="SamlAuthentication"/>) and Windows (<see cref="WindowsSignIn"/>) sign-in share: role mapping from the
/// provider's groups, user names for provisioned users, applying a mapped role and storing the groups access policies
/// match (<see cref="ApplyGroupsAsync"/>). Callers hold the
/// <see cref="UserAuthentication.UserGate"/>.
/// </summary>
internal static class ExternalSignIn
{
    /// <summary>
    /// The highest role of <paramref name="mapping"/> (role → values granting it) with a value <paramref name="held"/>
    /// accepts, or null when none does.
    /// </summary>
    public static string? HighestRole(Dictionary<string, string[]> mapping, Func<string, bool> held) =>
        Role.All.FirstOrDefault(role => mapping
            .Where(m => Role.Normalize(m.Key) == role)
            .Any(m => m.Value.Any(held)));

    /// <summary>Fails startup on a <c>Roles</c> key of a provider's settings that isn't a role.</summary>
    public static void ValidateRoles(string section, Dictionary<string, string[]> roles)
    {
        foreach (var role in roles.Keys)
        {
            if (Role.Normalize(role) is null)
            {
                throw new InvalidOperationException($"{section}:Roles:{role} is not a role; use {string.Join(", ", Role.All)}.");
            }
        }
    }

    /// <summary>Keeps only characters Identity accepts in user names, short enough to take a <c>-N</c> suffix.</summary>
    public static string UserNameFrom(UserManager<TellTailUser> users, string value)
    {
        var allowed = users.Options.User.AllowedUserNameCharacters;
        var name = new string([.. value.Trim().Where(c => string.IsNullOrEmpty(allowed) || allowed.Contains(c))]);
        name = name[..Math.Min(name.Length, TellTailUser.MaxUserNameLength - 12)];
        return name.Length > 0 ? name : "user";
    }

    /// <summary>
    /// Applies a mapped role, except a demotion that would leave no enabled Admin (kept, with a warning), recording the
    /// change as made by <paramref name="actor"/> (<paramref name="provider"/> names the sign-in in logs). False when
    /// Identity refused the change.
    /// </summary>
    public static async Task<bool> ApplyRoleAsync(
        UserManager<TellTailUser> users,
        MetadataDbContext db,
        IAuditLog audit,
        ILogger logger,
        AuditActor actor,
        string provider,
        TellTailUser user,
        string role,
        CancellationToken cancellationToken)
    {
        var current = await users.GetRolesAsync(user);
        var currentRole = Role.All.FirstOrDefault(current.Contains);
        if (currentRole == role)
        {
            return true;
        }

        if (await UserEndpoints.RemovesLastAdminAsync(db, user, currentRole, cancellationToken))
        {
            logger.LogWarning("Kept {UserName} as Admin despite the role mapping ({Role}): at least one enabled Admin must remain", user.UserName, role);
            return true;
        }

        if (!Succeeded(logger, provider, await users.RemoveFromRolesAsync(user, current), "change role")
            || !Succeeded(logger, provider, await users.AddToRoleAsync(user, role), "change role"))
        {
            return false;
        }

        await audit.RecordAsync(
            AuditActions.UserRoleChange,
            UserEndpoints.Target(user),
            $"Role: {currentRole ?? "none"} → {role} (role mapping)",
            actor: actor,
            cancellationToken: cancellationToken);
        return true;
    }

    /// <summary>Most group names an audit entry of a membership change lists, added and removed each.</summary>
    public const int AuditedGroupNames = 20;

    /// <summary>Most characters of names an audit entry of a membership change lists, added and removed each.</summary>
    private const int AuditedNamesLength = 900;

    /// <summary>
    /// Stores the groups the provider said the user is in (#363), replacing those of their last sign-in, as access
    /// policies match them (<see cref="PolicyGroups"/>): recorded at every sign-in, whatever the role mapping, so policies
    /// listing groups apply to every session of the user at once. Over <see cref="TellTailUser.MaxGroups"/>, those
    /// <paramref name="mapped"/> (the role mapping's values) or a policy lists are kept first, with a warning. A change of
    /// the set is audited as made by <paramref name="actor"/>. Saved with the caller's other changes, under its gate.
    /// Stored values <paramref name="keep"/> accepts stay: those another sign-in of the same user records and this one
    /// can't see (an LDAP form sign-in keeps the SIDs a Windows sign-in recorded for the same directory account).
    /// </summary>
    public static async Task ApplyGroupsAsync(
        MetadataDbContext db,
        IAuditLog audit,
        ILogger logger,
        TimeProvider time,
        AuditActor actor,
        string provider,
        TellTailUser user,
        IEnumerable<string> groups,
        IEnumerable<string> mapped,
        CancellationToken cancellationToken,
        Func<string, bool>? keep = null)
    {
        var sent = groups.ToList();
        if (keep is not null)
        {
            sent.AddRange(user.Groups.Where(keep));
        }

        IReadOnlyCollection<string> listed = [.. mapped];
        if (sent.Count > TellTailUser.MaxGroups)
        {
            var policies = await db.AccessPolicies.AsNoTracking().Select(p => new AccessPolicy { Name = p.Name, Groups = p.Groups, GroupNames = p.GroupNames }).ToListAsync(cancellationToken);
            listed = [.. listed, .. policies.SelectMany(p => p.MatchedGroups())];
        }

        var kept = PolicyGroups.Cap(sent, listed, out var dropped);
        if (dropped > 0)
        {
            logger.LogWarning(
                "{Provider} sign-in of {UserName}: kept {Kept} of the groups sent and left out {Dropped} (at most {Max}, of at most {Length} characters each;"
                + " those the role mapping or an access policy lists are kept first)",
                provider,
                user.UserName,
                kept.Count,
                dropped,
                TellTailUser.MaxGroups,
                TellTailUser.MaxGroupLength);
        }

        var before = user.Groups;
        var added = kept.Except(before, StringComparer.Ordinal).ToList();
        var removed = before.Except(kept, StringComparer.Ordinal).ToList();
        user.Groups = kept;
        user.GroupsUpdatedAt = time.GetUtcNow();
        user.GroupsProvider = provider;
        if (db.Entry(user).State == EntityState.Detached)
        {
            db.Users.Attach(user);
        }

        db.Entry(user).Property(u => u.Groups).IsModified = true;
        db.Entry(user).Property(u => u.GroupsUpdatedAt).IsModified = true;
        db.Entry(user).Property(u => u.GroupsProvider).IsModified = true;
        await db.SaveChangesAsync(cancellationToken);

        if (added.Count > 0 || removed.Count > 0)
        {
            await audit.RecordAsync(
                AuditActions.UserGroupsChange,
                UserEndpoints.Target(user),
                GroupChanges(provider, added, removed),
                actor: actor,
                cancellationToken: cancellationToken);
        }
    }

    /// <summary>A membership change for the audit log: <c>+N −M</c>, then the names (at most <see cref="AuditedGroupNames"/> each).</summary>
    internal static string GroupChanges(string provider, IReadOnlyList<string> added, IReadOnlyList<string> removed)
    {
        var parts = new List<string> { string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Groups: +{added.Count} −{removed.Count} ({provider} sign-in)") };
        if (added.Count > 0)
        {
            parts.Add("added: " + AuditedNames(added));
        }

        if (removed.Count > 0)
        {
            parts.Add("removed: " + AuditedNames(removed));
        }

        return string.Join("; ", parts);
    }

    /// <summary>
    /// Group names for an audit entry within <paramref name="budget"/> characters and <see cref="AuditedGroupNames"/> names,
    /// then how many more: each list of an entry within its share, so a long one never cuts off what follows.
    /// </summary>
    internal static string AuditedNames(IReadOnlyList<string> names, int budget = AuditedNamesLength)
    {
        var listed = new List<string>();
        var length = 0;
        foreach (var name in names.Take(AuditedGroupNames))
        {
            if (length + name.Length + 2 > budget && listed.Count > 0)
            {
                break;
            }

            listed.Add(name.Length > budget ? name[..budget] + "…" : name);
            length += name.Length + 2;
        }

        return string.Join(", ", listed)
            + (names.Count > listed.Count ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $", … ({names.Count - listed.Count} more)") : "");
    }

    /// <summary>Logs an Identity change <paramref name="provider"/> sign-in made that was refused (failing to <paramref name="action"/> the user).</summary>
    public static bool Succeeded(ILogger logger, string provider, IdentityResult result, string action)
    {
        if (!result.Succeeded)
        {
            logger.LogWarning(
                "{Provider} sign-in failed to {Action} the user: {Errors}", provider, action, string.Join("; ", result.Errors.Select(e => e.Description)));
        }

        return result.Succeeded;
    }

    /// <summary>
    /// The rate limit of a browser sign-in's own endpoints (SAML's, Windows'): <see cref="ClientLimit"/> under
    /// <c>policy</c>, partitioned apart from password login (each policy keeps its own), so neither can use up the other.
    /// Over it, the browser, which got here by a navigation (or an identity provider's form post), is sent to the login
    /// page to say so (<see cref="BusyRedirect"/>) rather than shown a bare 429.
    /// </summary>
    internal sealed class BrowserRateLimit(string policy, int perMinute) : IRateLimiterPolicy<string>
    {
        /// <summary>Where a browser over the limit is sent: the login page says to try again shortly.</summary>
        public const string BusyRedirect = "/login?error=busy";

        public Func<OnRejectedContext, CancellationToken, ValueTask>? OnRejected { get; } = (context, _) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            context.HttpContext.Response.StatusCode = StatusCodes.Status303SeeOther;
            context.HttpContext.Response.Headers.Location = BusyRedirect;
            return ValueTask.CompletedTask;
        };

        public RateLimitPartition<string> GetPartition(HttpContext httpContext) => ClientLimit(httpContext, policy, perMinute);
    }

    /// <summary>How many times a client's limit an IPv6 /64 gets, shared by all of its addresses (<see cref="ClientLimit"/>).</summary>
    public const int NetworkMultiplier = 10;

    /// <summary>
    /// A sign-in rate limit (<paramref name="policy"/>): <paramref name="perMinute"/> requests a minute per client address
    /// (<see cref="ClientPartition"/>), and for an IPv6 client also <see cref="NetworkMultiplier"/> times that per /64
    /// (<see cref="ClientNetwork"/>), shared by its addresses; a request must pass both. The /64 tier keeps a host that
    /// takes a fresh address per attempt bounded, without the hosts of one network (SLAAC puts a whole office LAN in one
    /// /64) sharing a single client's allowance.
    /// </summary>
    public static RateLimitPartition<string> ClientLimit(HttpContext http, string policy, int perMinute)
    {
        var address = http.Connection.RemoteIpAddress;
        var client = ClientPartition(address);
        if (ClientNetwork(address) is not { } network)
        {
            return RateLimitPartition.GetFixedWindowLimiter(client, _ => Window(perMinute));
        }

        if (http.RequestServices.GetRequiredService<NetworkLimits>().For(policy, perMinute * NetworkMultiplier) is not { } networks)
        {
            // Shutting down: the per-address tier alone.
            return RateLimitPartition.GetFixedWindowLimiter(client, _ => Window(perMinute));
        }

        return RateLimitPartition.Get(client, _ => new TwoTierLimiter(new FixedWindowRateLimiter(Window(perMinute)), networks, network));
    }

    /// <summary>A minute's window, replenished by whoever holds the limiter (the rate limiting middleware's partitions).</summary>
    private static FixedWindowRateLimiterOptions Window(int perMinute) =>
        new() { PermitLimit = perMinute, Window = TimeSpan.FromMinutes(1), AutoReplenishment = false };

    /// <summary>
    /// The client a sign-in rate limit counts a request against: its address, an IPv4 one also when written as IPv6
    /// (<c>::ffff:a.b.c.d</c>).
    /// </summary>
    public static string ClientPartition(System.Net.IPAddress? address) =>
        address is null ? ""
        : address.IsIPv4MappedToIPv6 ? address.MapToIPv4().ToString()
        : address.ToString();

    /// <summary>The /64 of an IPv6 client (<c>2001:db8:1:2::/64</c>), which one host usually has all of; null for IPv4.</summary>
    public static string? ClientNetwork(System.Net.IPAddress? address)
    {
        if (address is null || address.IsIPv4MappedToIPv6 || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            return null;
        }

        var bytes = address.GetAddressBytes();
        bytes.AsSpan(8).Clear();
        return $"{new System.Net.IPAddress(bytes)}/64";
    }

    /// <summary>
    /// The /64 tier of the sign-in rate limits: a fixed window per policy and /64. A singleton, so its limiters (and their
    /// timers) end with the server.
    /// </summary>
    internal sealed class NetworkLimits : IDisposable
    {
        private readonly Dictionary<string, NetworkTier> policies = [];
        private bool disposed;

        /// <summary>The /64 tier of <paramref name="policy"/>; null once disposed (the server is shutting down).</summary>
        public NetworkTier? For(string policy, int perMinute)
        {
            lock (policies)
            {
                if (disposed)
                {
                    return null;
                }

                if (!policies.TryGetValue(policy, out var tier))
                {
                    tier = new NetworkTier(PartitionedRateLimiter.Create<string, string>(network =>
                        RateLimitPartition.GetFixedWindowLimiter(network, _ => Window(perMinute))));
                    policies.Add(policy, tier);
                }

                return tier;
            }
        }

        public void Dispose()
        {
            lock (policies)
            {
                disposed = true;
                foreach (var tier in policies.Values)
                {
                    tier.Limiter.Dispose();
                }

                policies.Clear();
            }
        }
    }

    /// <summary>
    /// A policy's /64 limiter, and the lock its clients take to pass both tiers at once (<see cref="TwoTierLimiter"/>).
    /// </summary>
    internal sealed class NetworkTier(PartitionedRateLimiter<string> limiter)
    {
        public PartitionedRateLimiter<string> Limiter { get; } = limiter;

        public Lock Gate { get; } = new();
    }

    /// <summary>
    /// An IPv6 client's limit: its own window, then its /64's. A request its own window turns down, or that arrives while
    /// the /64's is used up, takes nothing from the other, so one address over its limit never uses up its network's (and
    /// the middleware trying again after a refusal costs nothing). The /64's clients pass both tiers under its lock, so
    /// none can take the /64's last permit between another's check and its acquiring. Replenished by the middleware, like
    /// its own limiters.
    /// </summary>
    private sealed class TwoTierLimiter(FixedWindowRateLimiter client, NetworkTier tier, string network)
        : ReplenishingRateLimiter
    {
        public override bool IsAutoReplenishing => false;

        public override TimeSpan ReplenishmentPeriod => client.ReplenishmentPeriod;

        public override TimeSpan? IdleDuration => client.IdleDuration;

        public override bool TryReplenish() => client.TryReplenish();

        public override RateLimiterStatistics? GetStatistics() => client.GetStatistics();

        protected override RateLimitLease AttemptAcquireCore(int permitCount)
        {
            lock (tier.Gate)
            {
                return AttemptAcquireBoth(tier.Limiter, permitCount);
            }
        }

        private RateLimitLease AttemptAcquireBoth(PartitionedRateLimiter<string> networks, int permitCount)
        {
            if (networks.GetStatistics(network) is { } shared && shared.CurrentAvailablePermits < permitCount)
            {
                return networks.AttemptAcquire(network, permitCount);
            }

            var lease = client.AttemptAcquire(permitCount);
            if (!lease.IsAcquired)
            {
                return lease;
            }

            var networkLease = networks.AttemptAcquire(network, permitCount);
            if (networkLease.IsAcquired)
            {
                // A fixed window's lease holds nothing to give back.
                networkLease.Dispose();
                return lease;
            }

            lease.Dispose();
            return networkLease;
        }

        // No queue: waiting is trying now.
        protected override ValueTask<RateLimitLease> AcquireAsyncCore(int permitCount, CancellationToken cancellationToken) =>
            ValueTask.FromResult(AttemptAcquireCore(permitCount));

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                client.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
