namespace TellTail.Data.Users;

/// <summary>
/// User roles, stored as standard Identity roles so local and external sign-ins share them. Each role includes
/// everything the ones below it can do: Viewer reads, Editor also manages signals, dashboards and alerts, Admin
/// also manages users, API keys and settings.
/// </summary>
public static class Role
{
    public const string Admin = "Admin";
    public const string Editor = "Editor";
    public const string Viewer = "Viewer";

    private static readonly string[] Ordered = [Admin, Editor, Viewer];

    /// <summary>Highest first.</summary>
    public static IReadOnlyList<string> All => Ordered;

    /// <summary>The roles that grant at least <paramref name="minimum"/>.</summary>
    public static IReadOnlyList<string> AtLeast(string minimum) => Ordered[..(Array.IndexOf(Ordered, minimum) + 1)];

    /// <summary>The canonical spelling of <paramref name="role"/> (any case), or null if it isn't a role.</summary>
    public static string? Normalize(string? role) => All.FirstOrDefault(r => string.Equals(r, role?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Fixed role row id (seeded by migration).</summary>
    public static string Id(string role) => role.ToLowerInvariant();
}
