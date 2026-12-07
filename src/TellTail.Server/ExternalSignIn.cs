using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.Users;

namespace TellTail.Server;

/// <summary>
/// What OIDC (<see cref="OidcAuthentication"/>), LDAP (<see cref="LdapAuthentication"/>), SAML
/// (<see cref="SamlAuthentication"/>) and Windows (<see cref="WindowsSignIn"/>) sign-in share: role mapping from the
/// provider's groups, user names for provisioned users, and applying a mapped role. Callers hold the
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
    /// The rate limit of a browser sign-in's own endpoints (SAML's, Windows'): a fixed window per client IP, partitioned
    /// apart from password login (each policy keeps its own), so neither can use up the other. Over it, the browser, which
    /// got here by a navigation (or an identity provider's form post), is sent to the login page to say so
    /// (<see cref="BusyRedirect"/>) rather than shown a bare 429.
    /// </summary>
    internal sealed class BrowserRateLimit(int perMinute) : IRateLimiterPolicy<string>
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

        public RateLimitPartition<string> GetPartition(HttpContext httpContext) => RateLimitPartition.GetFixedWindowLimiter(
            ClientPartition(httpContext.Connection.RemoteIpAddress),
            _ => new FixedWindowRateLimiterOptions { PermitLimit = perMinute, Window = TimeSpan.FromMinutes(1) });
    }

    /// <summary>
    /// The client a sign-in rate limit counts a request against: its IPv4 address (also when written as IPv6,
    /// <c>::ffff:a.b.c.d</c>), or its IPv6 address's /64, which one host usually has all of (so it can't take a fresh
    /// address, and limit, per attempt).
    /// </summary>
    public static string ClientPartition(System.Net.IPAddress? address)
    {
        if (address is null)
        {
            return "";
        }

        if (address.IsIPv4MappedToIPv6)
        {
            return address.MapToIPv4().ToString();
        }

        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            return address.ToString();
        }

        var bytes = address.GetAddressBytes();
        bytes.AsSpan(8).Clear();
        return $"{new System.Net.IPAddress(bytes)}/64";
    }
}
