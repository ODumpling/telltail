using System.Net;
using System.Text.RegularExpressions;
using TellTail.Core.Storage;
using TellTail.Data.Tenants;

namespace TellTail.Server;

/// <summary>
/// <c>Tenants:*</c> (read at startup): several isolated tenants in one server, each at a host name of its own
/// (<see cref="TenantHosting"/>). What a tenant is configured with is <see cref="TenantConfiguration"/>'s.
/// </summary>
public sealed partial class TenantOptions
{
    public const string SectionName = "Tenants";

    /// <summary>Hosts tenants. Off (default): the server is as without the feature.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The domain tenants are under: tenant <c>acme</c> is served at <c>acme.&lt;BaseDomain&gt;</c>, the super-admins' console at
    /// <c>admin.&lt;BaseDomain&gt;</c>, the default tenant (this server's own) at the domain itself. Required while enabled.
    /// </summary>
    public string? BaseDomain { get; set; }

    /// <summary>
    /// More host names of the default tenant. The base domain, IP addresses and <c>localhost</c> always are; any other name
    /// is answered with 404 rather than by the default tenant.
    /// </summary>
    public string[]? DefaultHosts { get; set; }

    /// <summary>How often a node reads the registry, for changes made on another one.</summary>
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Most tenants there can be. Unset: as many as <see cref="MemoryBytes"/> each fit in the memory left beside the default
    /// tenant; no limit when tenants' events are in ClickHouse.
    /// </summary>
    public int? MaxTenants { get; set; }

    /// <summary>
    /// Most memory a tenant's embedded store takes (its <c>Storage:MemoryBytes</c>), at least
    /// <see cref="StorageOptions.MinMemoryBytes"/>.
    /// </summary>
    public long MemoryBytes { get; set; } = 1024L * 1024 * 1024;

    /// <summary>The super-admins' console's own settings: no tenant's reach it (<c>Tenants</c> is the operator's alone).</summary>
    public ConsoleOptions Console { get; set; } = new();

    /// <summary>A database user of its own for each tenant whose stores are on a database server (scaled mode).</summary>
    public TenantDatabaseUserOptions DatabaseUsers { get; set; } = new();

    internal static TenantOptions From(IConfiguration configuration) =>
        configuration.GetSection(SectionName).Get<TenantOptions>() ?? new();

    /// <summary>The share of the machine's memory DuckDB takes when it isn't told (its own default), split between the stores.</summary>
    private const double StoresShare = 0.8;

    /// <summary>The memory the process may use: the machine's, or its container's limit.</summary>
    internal static long MachineBytes => GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;

    /// <summary>The default tenant's embedded store's limit, when <c>Storage:MemoryBytes</c> is unset: half of what one store alone takes.</summary>
    internal static long DefaultTenantMemory(long machineBytes) =>
        Math.Max(StorageOptions.MinMemoryBytes, (long)(machineBytes * StoresShare / 2));

    /// <summary>How many embedded tenants fit in <paramref name="machineBytes"/> beside the default tenant; at least one.</summary>
    internal int Fitting(long machineBytes) => (int)Math.Clamp((long)(machineBytes * StoresShare / 2) / MemoryBytes, 1, int.MaxValue);

    /// <summary>The most tenants there can be; null without a limit.</summary>
    internal int? Limit(bool embedded) => MaxTenants ?? (embedded ? Fitting(MachineBytes) : null);

    /// <summary>A tenant store's threads: a quarter of the cores, 1 to 4.</summary>
    internal static int TenantThreads(int cores) => Math.Clamp(cores / 4, 1, 4);

    /// <summary>Whether <paramref name="host"/> is one of <see cref="DefaultHosts"/>, so no tenant's.</summary>
    internal bool IsDefaultHost(string host) => DefaultHosts?.Any(h => NormalizeHost(h) == NormalizeHost(host)) == true;

    /// <summary>What is wrong with the settings, if anything.</summary>
    internal IEnumerable<string> Problems()
    {
        if (NormalizeHost(BaseDomain) is not { } domain || !DomainPattern().IsMatch(domain) || IPAddress.TryParse(domain, out _))
        {
            yield return "Tenants:BaseDomain must be set to a domain name such as logs.example.com: tenants are served at names under it.";
            yield break;
        }

        // Windows' and Postgres' limits on names aren't met by any domain that passes: only the host name's own matters.
        if (domain.Length + 1 + Tenant.MaxSlugLength > 253)
        {
            yield return "Tenants:BaseDomain is too long for tenants' names to fit in front of it.";
        }

        foreach (var host in DefaultHosts ?? [])
        {
            if (NormalizeHost(host) is not { } name || !DomainPattern().IsMatch(name))
            {
                yield return $"Tenants:DefaultHosts: '{host}' isn't a host name (no scheme, port or wildcard).";
            }
            else if (name == $"{Tenant.ConsoleSlug}.{domain}")
            {
                yield return $"Tenants:DefaultHosts: {name} is the super-admins' console.";
            }
        }

        if (RefreshInterval < TimeSpan.FromSeconds(1) || RefreshInterval > TimeSpan.FromSeconds(30))
        {
            yield return "Tenants:RefreshInterval must be 1 to 30 seconds.";
        }

        if (MaxTenants is <= 0)
        {
            yield return "Tenants:MaxTenants must be positive.";
        }

        if (MemoryBytes < StorageOptions.MinMemoryBytes)
        {
            yield return $"Tenants:MemoryBytes must be at least {StorageOptions.MinMemoryBytes} (640 MiB): sealing a tenant's events needs about that much.";
        }

        foreach (var problem in Console.Oidc.Problems().Concat(Console.Saml.Problems(domain)))
        {
            yield return problem;
        }

        if (DatabaseUsers.Enabled && (DatabaseUsers.Secret?.Length ?? 0) < TenantDatabaseUserOptions.MinSecretLength)
        {
            yield return $"Tenants:DatabaseUsers:Secret must be set, at least {TenantDatabaseUserOptions.MinSecretLength} characters, while Tenants:DatabaseUsers:Enabled is: "
                + "tenants' database passwords are derived from it.";
        }
    }

    /// <summary>A host name as compared: lower case, without the one trailing dot a name may have; null when empty.</summary>
    internal static string? NormalizeHost(string? host)
    {
        host = host?.Trim().ToLowerInvariant();
        if (host is { Length: > 1 } && host[^1] == '.')
        {
            host = host[..^1];
        }

        return string.IsNullOrEmpty(host) ? null : host;
    }

    [GeneratedRegex(@"\A([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?)(\.[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex DomainPattern();
}

/// <summary><c>Tenants:Console:*</c>: the super-admins' console's own settings.</summary>
public sealed class ConsoleOptions
{
    public ConsoleOidcOptions Oidc { get; set; } = new();

    public ConsoleSamlOptions Saml { get; set; } = new();

    /// <summary>
    /// Super-admins with a password must sign in with a code of an authenticator app too (<see cref="ConsoleTwoFactor"/>): one
    /// who hasn't set it up is asked to at their next sign-in, and can do nothing else until then, nor can their access
    /// tokens. Single sign-on's super-admins (OIDC or SAML) have no password, and are left to their identity provider.
    /// </summary>
    public bool RequireTwoFactor { get; set; }
}

/// <summary>
/// <c>Tenants:Console:Oidc:*</c>: single sign-on for super-admins (<see cref="ConsoleOidc"/>), on by setting
/// <see cref="Authority"/>. The console's own, apart from <c>Auth:Oidc</c> (a tenant's, the default one's included): a
/// tenant's identity provider never signs anyone in here.
/// </summary>
public sealed class ConsoleOidcOptions
{
    // Not SectionName: bound as part of TenantOptions, not on its own.
    internal const string Section = "Tenants:Console:Oidc";

    /// <summary>Issuer URL of the identity provider (its discovery document lives below it).</summary>
    public string? Authority { get; set; }

    public string? ClientId { get; set; }

    /// <summary>Optional: public clients rely on PKCE alone.</summary>
    public string? ClientSecret { get; set; }

    /// <summary>Space-separated scopes requested.</summary>
    public string Scope { get; set; } = "openid profile email";

    /// <summary>Redirect URI path registered at the provider, on the console's host.</summary>
    public string CallbackPath { get; set; } = "/api/console/oidc/callback";

    /// <summary>Shown on the console's sign-in page as "Sign in with ...".</summary>
    public string DisplayName { get; set; } = "single sign-on";

    /// <summary>Only for a provider on plain HTTP in local testing.</summary>
    public bool RequireHttpsMetadata { get; set; } = true;

    /// <summary>Claim holding the groups matched against <see cref="SuperAdminGroups"/>.</summary>
    public string GroupClaim { get; set; } = "groups";

    /// <summary>Values of <see cref="GroupClaim"/> that make someone a super-admin, checked at every sign-in. Required: never everyone at the provider.</summary>
    public string[]? SuperAdminGroups { get; set; }

    public bool Enabled => !string.IsNullOrWhiteSpace(Authority);

    /// <summary>What is wrong with the settings, if anything.</summary>
    internal IEnumerable<string> Problems()
    {
        if (!Enabled)
        {
            yield break;
        }

        if (string.IsNullOrWhiteSpace(ClientId))
        {
            yield return $"{Section}:ClientId is required when {Section}:Authority is set.";
        }

        if (Groups.Count == 0)
        {
            yield return $"{Section}:SuperAdminGroups must name at least one group ({Section}:SuperAdminGroups:0): "
                + "without, everyone the identity provider knows would be a super-admin.";
        }

        if (string.IsNullOrWhiteSpace(GroupClaim))
        {
            yield return $"{Section}:GroupClaim must name the claim that holds a user's groups.";
        }

        if (!CallbackPath.StartsWith('/'))
        {
            yield return $"{Section}:CallbackPath must be a path, starting with /.";
        }
    }

    /// <summary><see cref="SuperAdminGroups"/> without blanks.</summary>
    internal IReadOnlySet<string> Groups =>
        (SuperAdminGroups ?? []).Where(g => !string.IsNullOrWhiteSpace(g)).Select(g => g.Trim()).ToHashSet(StringComparer.Ordinal);
}

/// <summary>
/// <c>Tenants:Console:Saml:*</c>: SAML 2.0 single sign-on for super-admins (<see cref="ConsoleSaml"/>), on by setting
/// <see cref="IdpMetadataUrl"/> or <see cref="IdpSsoUrl"/>. The console's own, apart from <c>Auth:Saml</c> (a tenant's, the
/// default one's included): its own identity provider, certificates, entity ID and endpoints on the console's host, so a
/// tenant's identity provider never signs anyone in here. The settings it shares with <c>Auth:Saml</c> mean the same.
/// </summary>
public sealed class ConsoleSamlOptions
{
    // Not SectionName: bound as part of TenantOptions, not on its own.
    internal const string Section = "Tenants:Console:Saml";

    /// <summary>HTTPS URL of the identity provider's SAML metadata, fetched at the first sign-in and every <see cref="IdpMetadataRefreshInterval"/>.</summary>
    public string? IdpMetadataUrl { get; set; }

    public TimeSpan IdpMetadataRefreshInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>The identity provider's entity ID; required without metadata, checked against it with.</summary>
    public string? IdpEntityId { get; set; }

    /// <summary>Without metadata: the identity provider's single sign-on URL for the HTTP-Redirect binding.</summary>
    public string? IdpSsoUrl { get; set; }

    /// <summary>The identity provider's signing certificate(s), PEM or base64 DER; required without metadata.</summary>
    public string? IdpCertificate { get; set; }

    public string? IdpCertificateFile { get; set; }

    /// <summary>The console's public URL as browsers reach it. Default: <c>https://admin.&lt;BaseDomain&gt;</c>; its host must be that.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>The console's entity ID at the identity provider. Default: <c>{BaseUrl}/api/console/saml/metadata</c>.</summary>
    public string? EntityId { get; set; }

    /// <summary>Shown on the console's sign-in page as "Sign in with ...".</summary>
    public string DisplayName { get; set; } = "SAML single sign-on";

    /// <summary>NameID format asked for, and the only one accepted (empty: any but transient).</summary>
    public string NameIdFormat { get; set; } = "urn:oasis:names:tc:SAML:2.0:nameid-format:persistent";

    public bool AllowUnspecifiedNameIdFormat { get; set; }

    /// <summary>Attribute naming a new super-admin (unset: their email, else the NameID). Only a name: never matched to an account.</summary>
    public string? UserNameAttribute { get; set; }

    /// <summary>Attribute giving a new super-admin's email, which names them when <see cref="UserNameAttribute"/> doesn't.</summary>
    public string? EmailAttribute { get; set; } = "email";

    /// <summary>Attribute holding the user's groups, matched against <see cref="SuperAdminGroups"/>.</summary>
    public string GroupAttribute { get; set; } = "groups";

    /// <summary>Values of <see cref="GroupAttribute"/> that make someone a super-admin, checked at every sign-in. Required: never everyone at the provider.</summary>
    public string[]? SuperAdminGroups { get; set; }

    public TimeSpan ClockSkew { get; set; } = TimeSpan.FromMinutes(2);

    public bool AllowSha1 { get; set; }

    /// <summary>PFX file with the console's own certificate and key: decrypts encrypted assertions, and signs requests with <see cref="SignAuthnRequests"/>.</summary>
    public string? CertificateFile { get; set; }

    public string? CertificatePassword { get; set; }

    public bool SignAuthnRequests { get; set; }

    public bool Enabled => !string.IsNullOrWhiteSpace(IdpMetadataUrl) || !string.IsNullOrWhiteSpace(IdpSsoUrl);

    /// <summary>The protocol's settings (<see cref="Resolve"/>), once the server checked them at startup; null while off.</summary>
    internal SamlOptions? Protocol { get; private set; }

    /// <summary>What is wrong with the settings, if anything, for the console of <paramref name="domain"/>.</summary>
    internal IEnumerable<string> Problems(string domain)
    {
        if (!Enabled)
        {
            yield break;
        }

        if (Groups.Count == 0)
        {
            yield return $"{Section}:SuperAdminGroups must name at least one group ({Section}:SuperAdminGroups:0): "
                + "without, everyone the identity provider knows would be a super-admin.";
        }

        if (string.IsNullOrWhiteSpace(GroupAttribute))
        {
            yield return $"{Section}:GroupAttribute must name the attribute that holds a user's groups.";
        }

        var console = $"{Tenant.ConsoleSlug}.{domain}";
        if (!string.IsNullOrWhiteSpace(BaseUrl)
            && Uri.TryCreate(BaseUrl.Trim(), UriKind.Absolute, out var url)
            && url.Scheme is "https" or "http"
            && !string.Equals(TenantOptions.NormalizeHost(url.Host), console, StringComparison.Ordinal))
        {
            yield return $"{Section}:BaseUrl must be the console's own address, at {console} (not '{BaseUrl}'): its identity provider sends people back there.";
        }
    }

    /// <summary>
    /// Checks the protocol's settings as <c>Auth:Saml</c>'s are, with the console's endpoints, and keeps them
    /// (<see cref="Protocol"/>); the console's entity ID must be none a tenant's service provider uses in
    /// <paramref name="configuration"/> (the server's <c>Auth:Saml</c>, and each tenant's).
    /// </summary>
    /// <exception cref="InvalidOperationException">The settings can't be used: the server doesn't start.</exception>
    internal void Resolve(string domain, string contentRoot, IConfiguration configuration)
    {
        if (!Enabled)
        {
            return;
        }

        var protocol = new SamlOptions
        {
            Section = Section,
            Purposes = ["console"],
            IdpMetadataUrl = IdpMetadataUrl,
            IdpMetadataRefreshInterval = IdpMetadataRefreshInterval,
            IdpEntityId = IdpEntityId,
            IdpSsoUrl = IdpSsoUrl,
            IdpCertificate = IdpCertificate,
            IdpCertificateFile = IdpCertificateFile,
            BaseUrl = string.IsNullOrWhiteSpace(BaseUrl) ? $"https://{Tenant.ConsoleSlug}.{domain}" : BaseUrl,
            EntityId = EntityId,
            DisplayName = DisplayName,
            NameIdFormat = NameIdFormat,
            AllowUnspecifiedNameIdFormat = AllowUnspecifiedNameIdFormat,
            UserNameAttribute = UserNameAttribute,
            EmailAttribute = EmailAttribute,
            RoleAttribute = GroupAttribute.Trim(),
            ClockSkew = ClockSkew,
            AllowSha1 = AllowSha1,
            CertificateFile = CertificateFile,
            CertificatePassword = CertificatePassword,
            SignAuthnRequests = SignAuthnRequests,
        };
        SamlOptions.Validate(protocol, contentRoot, ConsoleSaml.BasePath);
        if (TenantEntityIds(configuration).FirstOrDefault(id => string.Equals(id, protocol.EntityId, StringComparison.Ordinal)) is { } taken)
        {
            throw new InvalidOperationException(
                $"{Section}:EntityId {taken} is a tenant's own (its Auth:Saml:EntityId, or the one its Auth:Saml:BaseUrl gives): the console needs one of its own, or assertions meant for one could be meant for the other.");
        }

        Protocol = protocol;
    }

    /// <summary>
    /// The entity IDs tenants' SAML sign-in has: the server's (the default tenant's), and those of
    /// <c>Tenants:Settings:&lt;slug&gt;</c>; each its <c>EntityId</c>, or without one the default its <c>BaseUrl</c> gives
    /// (as <see cref="SamlOptions.Validate"/> works it out), with <see cref="TenantConfiguration.SlugPlaceholder"/> the
    /// tenant's slug (lower-case, whatever case its key is written in), as <see cref="TenantConfiguration"/> gives it them.
    /// </summary>
    private static IEnumerable<string> TenantEntityIds(IConfiguration configuration) =>
        new[] { (Slug: (string?)null, Saml: configuration.GetSection(SamlOptions.SectionName)) }
            .Concat(configuration.GetSection("Tenants:Settings").GetChildren()
                .Select(tenant => (Slug: (string?)tenant.Key.Replace('_', '-').ToLowerInvariant(), Saml: tenant.GetSection(SamlOptions.SectionName))))
            .Select(t =>
            {
                string? Setting(string key) =>
                    t.Slug is null ? t.Saml[key] : t.Saml[key]?.Replace(TenantConfiguration.SlugPlaceholder, t.Slug, StringComparison.Ordinal);
                return Setting("EntityId")?.Trim() is { Length: > 0 } id ? id : DefaultEntityId(Setting("BaseUrl"));
            })
            .OfType<string>();

    private static string? DefaultEntityId(string? baseUrl) =>
        Uri.TryCreate(baseUrl?.Trim(), UriKind.Absolute, out var uri)
            ? $"{uri.GetLeftPart(UriPartial.Path).TrimEnd('/')}{SamlAuthentication.BasePath}/metadata"
            : null;

    /// <summary><see cref="SuperAdminGroups"/> without blanks.</summary>
    internal IReadOnlySet<string> Groups =>
        (SuperAdminGroups ?? []).Where(g => !string.IsNullOrWhiteSpace(g)).Select(g => g.Trim()).ToHashSet(StringComparer.Ordinal);
}

/// <summary>
/// <c>Tenants:DatabaseUsers:*</c>: each tenant opens its PostgreSQL and ClickHouse databases as a user of its own that can use
/// only them, rather than with the server's credentials. Defence in depth: then the database server, too, keeps tenants
/// apart. Stores in a tenant's folder (embedded events, SQLite metadata) ignore it. <see cref="TenantStorage"/> makes the users.
/// </summary>
public sealed class TenantDatabaseUserOptions
{
    /// <summary>The shortest <see cref="Secret"/>.</summary>
    public const int MinSecretLength = 32;

    /// <summary>Off (default): tenants use the server's credentials.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Also a Redis user for each tenant's live tail between nodes (<see cref="TenantRedisUsers"/>), where Redis has them. On by
    /// default with <see cref="Enabled"/>; off: tenants sign in to Redis with the server's credentials.
    /// </summary>
    public bool Redis { get; set; } = true;

    /// <summary>
    /// What tenants' passwords are derived from: they aren't kept anywhere. Required while enabled, at least
    /// <see cref="MinSecretLength"/> characters, the same on every node. A new one gives every tenant new passwords.
    /// </summary>
    public string? Secret { get; set; }
}
