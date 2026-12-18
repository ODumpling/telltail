using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;

namespace TellTail.Data.Tenants;

public enum TenantState
{
    /// <summary>Being created; left behind by a creation that was cut off, it can only be deleted.</summary>
    Provisioning,

    /// <summary>Served, and its jobs run.</summary>
    Active,

    /// <summary>Not served and no job of it runs; its data stays.</summary>
    Disabled,

    /// <summary>Its data is being removed; a removal that failed is finished by deleting it again.</summary>
    Deleting,

    /// <summary>
    /// Another install's data is being moved in. Once any is, it can't be deleted: an adoption that was cut off is finished by
    /// running it again, and what was moved by then may be the only copy.
    /// </summary>
    Adopting,
}

/// <summary>
/// A tenant: a TellTail of its own (users, keys, dashboards, alerts, retention, events) in this process, served at
/// <c>&lt;slug&gt;.&lt;base domain&gt;</c>. Listed in the registry (<see cref="TenantRegistryDbContext"/>); everything else about it
/// is in its own stores, named by <see cref="StorageName"/>.
/// </summary>
public sealed partial class Tenant
{
    public const int MaxSlugLength = 32;
    public const int MaxNameLength = 200;
    public const int MaxStorageNameLength = MaxSlugLength + 9;

    /// <summary>The host name label the super-admins' console is served at; no tenant can have it.</summary>
    public const string ConsoleSlug = "admin";

    /// <summary>New for every creation: a slug used again is another tenant.</summary>
    public Guid Id { get; set; }

    /// <summary>The host name label (see <see cref="IsValidSlug"/>); never changes, as clients send to it.</summary>
    public required string Slug { get; set; }

    /// <summary>What people call it.</summary>
    public required string Name { get; set; }

    public TenantState State { get; set; }

    /// <summary>
    /// What its stores are called: the slug and the start of the id, so a slug used again never meets an earlier tenant's
    /// data. The folder <c>&lt;data&gt;/tenants/&lt;name&gt;</c>, and <see cref="DatabaseName"/> on a database server.
    /// </summary>
    public required string StorageName { get; set; }

    /// <summary><c>Embedded</c> or <c>ClickHouse</c>: where its events were put when it was created.</summary>
    public required string StorageProvider { get; set; }

    /// <summary><c>Sqlite</c> or <c>Postgres</c>: where its metadata was put when it was created.</summary>
    public required string MetadataProvider { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>When <see cref="State"/> last changed.</summary>
    public DateTimeOffset StateChangedAt { get; set; }

    /// <summary>Its database's name on a database server (Postgres, ClickHouse).</summary>
    public string DatabaseName => DatabaseNameOf(StorageName);

    public static string StorageNameOf(string slug, Guid id) => $"{slug}-{id.ToString("N", CultureInfo.InvariantCulture)[..8]}";

    public static string DatabaseNameOf(string storageName) => "telltail_" + storageName.Replace('-', '_');

    /// <summary>
    /// Whether <paramref name="slug"/> can name a tenant: a host name label (lower case) that is also safe as a folder name,
    /// and isn't kept for something else.
    /// </summary>
    public static bool IsValidSlug([NotNullWhen(true)] string? slug) =>
        slug is not null && SlugPattern().IsMatch(slug) && slug != ConsoleSlug
        // Punycode (names that only look like another's), and the names Windows keeps for devices.
        && !slug.StartsWith("xn--", StringComparison.Ordinal) && !DeviceNames().IsMatch(slug);

    [GeneratedRegex(@"\A[a-z0-9]([a-z0-9-]{0,30}[a-z0-9])?\z", RegexOptions.CultureInvariant)]
    private static partial Regex SlugPattern();

    [GeneratedRegex(@"\A(con|prn|aux|nul|com[0-9]|lpt[0-9])\z", RegexOptions.CultureInvariant)]
    private static partial Regex DeviceNames();
}
