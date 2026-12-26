using System.Globalization;
using TellTail.Alerts;
using TellTail.Core.Storage;
using TellTail.Data.Tenants;
using TellTail.Storage.ClickHouse;

namespace TellTail.Server;

/// <summary>A tenant's settings can't be used; the message names them.</summary>
internal sealed class TenantConfigurationException(string message) : Exception(message);

/// <summary>
/// What a tenant's container is configured with. Nothing of the process's configuration (its files, environment variables
/// and command line) reaches a tenant unless it is on the list of <see cref="Copied"/> settings; then come the tenant
/// defaults, <c>Tenants:Defaults</c>, <c>Tenants:Settings:&lt;slug&gt;</c>, and last what makes it a tenant (its stores, its
/// cluster, sign-in and API keys required), which nothing overrides.
/// </summary>
internal static class TenantConfiguration
{
    public const string DefaultsSection = $"{TenantOptions.SectionName}:Defaults";
    public const string SettingsSection = $"{TenantOptions.SectionName}:Settings";

    /// <summary>Stands for the tenant's slug in a value of <c>Tenants:Defaults</c> and <c>Tenants:Settings</c>.</summary>
    public const string SlugPlaceholder = "{tenant}";

    /// <summary>Profile stacks a store may sort at once, as a share of its memory (1 GiB of them can take a few GB).</summary>
    private const int MemoryPerStackByte = 4;

    /// <summary>
    /// The settings of the process that also hold in its tenants: how the server works, the same for everyone in it. A
    /// setting that names something outside (a destination, an account, a listener, a folder) isn't one, and a new one
    /// must be added here or to <see cref="Withheld"/> (<c>TenantConfigurationTests</c>).
    /// </summary>
    public static readonly IReadOnlySet<string> Copied = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Storage:Seal:Interval", "Storage:Seal:MaxRows", "Storage:Seal:MaxProfileStackBytes",
        "Storage:Retention:Interval",
        "Storage:Compaction:Enabled", "Storage:Compaction:Interval", "Storage:Compaction:MaxRows", "Storage:Compaction:MaxProfileStackBytes",
        "Storage:ShreddedProperties", "Storage:Bloom:Enabled", "Storage:Bloom:FalsePositiveRate",
        "Storage:ClickHouse:TraceSpillBytes", "Storage:ClickHouse:ServicePerformanceSpillBytes",
        "Storage:ClickHouse:ServiceMapSpillBytes", "Storage:ClickHouse:SpilledSortBlockBytes", "Storage:ClickHouse:SpillThreads",
        "Storage:ClickHouse:QuerySettings",
        "Ingest:OtlpGrpcUrl", "Ingest:QueueCapacity", "Ingest:OtlpMaxExpansion", "Ingest:BatchSize", "Ingest:BatchDelay", "Ingest:RetryAfter",
        "Ingest:MaxRecordsPerSecond", "Ingest:MaxBytesPerSecond",
        "Ingest:Browser:RequestsPerMinute", "Ingest:Browser:ClientRequestsPerMinute", "Ingest:Browser:MaxBodyBytes", "Ingest:Browser:PreflightMaxAge",
        "Ingest:Gelf:HttpMaxMessageSize",
        "Enrichment:GeoIp:CityDatabase", "Enrichment:GeoIp:AsnDatabase", "Enrichment:GeoIp:CheckInterval",
        "Forwarding:Enabled", "Forwarding:MaxQueueBytes", "Forwarding:MaxBatchEvents", "Forwarding:MaxBatchBytes", "Forwarding:RequestTimeout",
        "Forwarding:RetryDelay", "Forwarding:MaxRetryDelay",
        "Query:Timeout", "Query:AlertTimeout", "Query:MaxRange", "Query:MaxRows", "Query:MaxConcurrent", "Query:Properties:SampleSize", "Query:Properties:CacheDuration",
        "Auth:LoginAttemptsPerMinute", "Auth:RequireHttps",
        "DataProtection:CertificatePath", "DataProtection:CertificatePassword",
        "LiveTail:BufferSize", "LiveTail:MaxBatch", "LiveTail:RecheckInterval", "LiveTail:MaxSubscriptions", "LiveTail:MaxSubscriptionsPerClient",
        "Alerts:Enabled", "Alerts:TickInterval", "Alerts:MaxConcurrency", "Alerts:MaxGroupsPerRule",
        "Alerts:Anomaly:Lookback", "Alerts:Anomaly:RefreshInterval", "Alerts:Anomaly:MaxRows", "Alerts:Anomaly:MaxReadRows", "Alerts:Anomaly:RefreshTimeout",
        "Alerts:Webhook:Timeout", "Alerts:Webhook:MaxAttempts", "Alerts:Webhook:RetryDelay", "Alerts:Webhook:DeniedNetworks",
        "HttpChecks:Enabled", "HttpChecks:MaxConcurrency", "HttpChecks:RefreshInterval", "HttpChecks:AllowedMethods", "HttpChecks:DeniedNetworks",
        "Reports:Enabled", "Reports:TickInterval", "Reports:MaxConcurrency", "Reports:RunTimeout", "Reports:MissedRunWindow",
        "Reports:MaxAttachmentBytes", "Reports:MaxRows", "Reports:MaxReports", "Reports:PanelConcurrency",
        "Rollups:Enabled", "Rollups:Interval", "Rollups:Lag",
        "Assistant:Timeout", "Assistant:MaxOutputTokens", "Assistant:RequestsPerHour", "Assistant:MaxExplainCharacters", "Assistant:MaxPropertyNames",
        "Assistant:DeniedNetworks",
        // Not TellTail's own: where HTTPS is served, for the redirect of Auth:RequireHttps.
        "HTTPS_PORT", "ANCM_HTTPS_PORT",
    };

    /// <summary>
    /// The settings (and whole sections) a tenant doesn't take from the process, each by decision: they are the operator's
    /// own accounts, destinations, inputs and network reach, or the tenant's are worked out.
    /// </summary>
    public static readonly IReadOnlyList<string> Withheld =
    [
        "Storage:Provider", "Storage:DataPath", "Storage:ClickHouse:ConnectionString", "Storage:MemoryBytes", "Storage:Threads", "Storage:MaxBytes",
        "Storage:Archive", "Metadata", "Cluster", "Tenants",
        "Ingest:RequireApiKey", "Ingest:Syslog", "Ingest:Gelf:Listeners", "Ingest:Gelf:MaxBufferedBytes", "Ingest:Kafka", "Ingest:S3",
        "Auth:Enabled", "Auth:Oidc", "Auth:Ldap", "Auth:Saml", "Auth:Windows",
        "Alerts:PublicUrl", "Alerts:Email",
        "Alerts:Webhook:AllowLoopback", "Alerts:Webhook:AllowPrivateNetworks", "Alerts:Webhook:AllowedNetworks",
        "HttpChecks:AllowLoopback", "HttpChecks:AllowPrivateNetworks", "HttpChecks:AllowedNetworks",
        "Assistant:AllowLoopback", "Assistant:AllowPrivateNetworks", "Assistant:AllowedNetworks",
        "Templates", "Backup", "Snapshots", "Plugins",
    ];

    /// <summary>What every tenant starts from: a tenant's Admin may be someone the operator doesn't trust with the server's network or its programs.</summary>
    private static readonly Dictionary<string, string?> TenantDefaults = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Alerts:Webhook:AllowPrivateNetworks"] = "false",
        ["HttpChecks:AllowPrivateNetworks"] = "false",
        ["Assistant:AllowPrivateNetworks"] = "false",
        ["Plugins:Enabled"] = "false",
    };

    /// <summary>The sections <c>Tenants:Defaults</c> and <c>Tenants:Settings</c> may set; anything else is a mistake, and refused as one.</summary>
    private static readonly string[] Settable =
    [
        "Storage", "Ingest", "Enrichment", "Forwarding", "Query", "Auth", "DataProtection", "LiveTail", "Alerts", "HttpChecks", "Reports", "Rollups",
        "Assistant", "Templates", "Backup", "Snapshots", "Plugins",
    ];

    /// <summary>Worked out for each tenant: what would break its isolation if it could be set.</summary>
    private static readonly string[] Computed = ["Storage:Provider", "Storage:DataPath", "Storage:ClickHouse:ConnectionString", "Auth:Enabled", "Ingest:RequireApiKey"];

    /// <summary>
    /// Not for every tenant at once (<c>Tenants:Defaults</c>): the same listener or input would collide or feed them all,
    /// and the same identity provider would sign its users in to all of them.
    /// </summary>
    private static readonly string[] OnePerTenant =
    [
        "Ingest:Syslog:Listeners", "Ingest:Gelf:Listeners", "Ingest:Kafka", "Ingest:S3", "Auth:Oidc", "Auth:Ldap", "Auth:Saml", "Auth:Windows",
    ];

    /// <summary>What is wrong with <c>Tenants:Defaults</c>, which would fail every tenant: checked as the server starts.</summary>
    public static IEnumerable<string> DefaultsProblems(IConfiguration process) =>
        Flatten(process, DefaultsSection).Select(s => Problem(s.Key, s.Value, DefaultsSection, everyTenant: true)).OfType<string>();

    /// <summary>The settings of <paramref name="stores"/>' tenant.</summary>
    /// <exception cref="TenantConfigurationException">Its own settings can't be used.</exception>
    public static Dictionary<string, string?> Build(IConfiguration process, TenantOptions options, TenantStores stores, string processDataPath)
    {
        var tenant = stores.Tenant;
        var settings = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in Copied)
        {
            // A list is its section's children.
            foreach (var (path, value) in process.GetSection(key).AsEnumerable())
            {
                if (value is not null)
                {
                    settings[path] = value;
                }
            }
        }

        // Relative to the process's data folder, like the process's own.
        foreach (var key in new[] { "Enrichment:GeoIp:CityDatabase", "Enrichment:GeoIp:AsnDatabase" })
        {
            if (settings.GetValueOrDefault(key) is { } path && !string.IsNullOrWhiteSpace(path))
            {
                settings[key] = Path.GetFullPath(path.Trim(), processDataPath);
            }
        }

        foreach (var (key, value) in TenantDefaults)
        {
            settings[key] = value;
        }

        var problems = new List<string>();
        Apply(DefaultsSection, everyTenant: true);
        // Environment variable names can't hold a '-': TENANTS__SETTINGS__MY_TEAM__... is my-team's.
        if (tenant.Slug.Contains('-', StringComparison.Ordinal))
        {
            Apply($"{SettingsSection}:{tenant.Slug.Replace('-', '_')}", everyTenant: false);
        }

        Apply($"{SettingsSection}:{tenant.Slug}", everyTenant: false);
        if (problems.Count > 0)
        {
            throw new TenantConfigurationException(string.Join(" ", problems));
        }

        Compute(process, options, stores, settings);
        return settings;

        void Apply(string section, bool everyTenant)
        {
            foreach (var (key, value) in Flatten(process, section))
            {
                if (Problem(key, value, section, everyTenant) is { } problem)
                {
                    problems.Add(problem);
                }
                else
                {
                    settings[key] = value.Replace(SlugPlaceholder, tenant.Slug, StringComparison.Ordinal);
                }
            }
        }
    }

    private static void Compute(IConfiguration process, TenantOptions options, TenantStores stores, Dictionary<string, string?> settings)
    {
        var tenant = stores.Tenant;
        settings["Storage:Provider"] = stores.ClickHouse is null ? StorageOptions.EmbeddedProvider : StorageOptions.ClickHouseProvider;
        settings["Storage:DataPath"] = stores.DataPath;
        settings["Storage:ClickHouse:ConnectionString"] = stores.ClickHouse;
        settings["Metadata:Provider"] = stores.Postgres is null ? "Sqlite" : "Postgres";
        settings["Metadata:ConnectionString"] = stores.Postgres;
        foreach (var (key, value) in process.GetSection(ClusterOptions.SectionName).AsEnumerable())
        {
            if (value is not null)
            {
                settings[key] = value;
            }
        }

        // Its own Redis user, where it has one (TenantRedisUsers).
        if (stores.Redis is not null)
        {
            settings[$"{ClusterOptions.SectionName}:{nameof(ClusterOptions.Redis)}"] = stores.Redis;
        }

        settings["Auth:Enabled"] = "true";
        settings["Ingest:RequireApiKey"] = "true";

        if (stores.ClickHouse is null)
        {
            settings.TryAdd("Storage:MemoryBytes", options.MemoryBytes.ToString(CultureInfo.InvariantCulture));
            settings.TryAdd("Storage:Threads", TenantOptions.TenantThreads(Environment.ProcessorCount).ToString(CultureInfo.InvariantCulture));

            // What one seal or merge of profiles sorts must fit in the store's memory, whatever the process's own takes.
            var memory = long.TryParse(settings["Storage:MemoryBytes"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var bytes) ? bytes : options.MemoryBytes;
            Cap("Storage:Seal:MaxProfileStackBytes", new SealOptions().MaxProfileStackBytes, memory / MemoryPerStackByte);
            Cap("Storage:Compaction:MaxProfileStackBytes", CompactionOptions.DefaultMaxProfileStackBytes, memory / MemoryPerStackByte);
            Cap("Storage:Seal:MaxRows", new SealOptions().MaxRows, Math.Max(1, (long)(new SealOptions().MaxRows * ((double)memory / StorageOptions.MinMemoryBytes))));
        }

        // Links in alerts and reports: the process's URL at this tenant's host name.
        if (!settings.ContainsKey("Alerts:PublicUrl")
            && Uri.TryCreate(process[$"{AlertOptions.SectionName}:{nameof(AlertOptions.PublicUrl)}"], UriKind.Absolute, out var url))
        {
            settings["Alerts:PublicUrl"] = new UriBuilder(url) { Host = $"{tenant.Slug}.{TenantOptions.NormalizeHost(options.BaseDomain)}" }.Uri.AbsoluteUri;
        }

        // Places outside the tenant's folder that others may be given too get a folder of the tenant's own, by its id: a tenant
        // lists, and its retention deletes, what it finds there.
        if (settings.GetValueOrDefault("Backup:Directory") is { } backups)
        {
            var folder = Path.GetFullPath(backups, stores.DataPath);
            if (!IsInside(folder, stores.DataPath))
            {
                settings["Backup:Directory"] = Path.Combine(folder, tenant.StorageName);
            }
        }

        if (settings.GetValueOrDefault("Snapshots:Destination") is { } snapshots && !string.IsNullOrWhiteSpace(snapshots))
        {
            settings["Snapshots:Destination"] = snapshots.Trim().TrimEnd('/', '\\') + "/" + tenant.StorageName;
        }

        if (!string.IsNullOrWhiteSpace(settings.GetValueOrDefault("Storage:Archive:Bucket")))
        {
            var prefix = settings.GetValueOrDefault("Storage:Archive:Prefix")?.Trim().TrimEnd('/');
            settings["Storage:Archive:Prefix"] = string.IsNullOrEmpty(prefix) ? $"{tenant.StorageName}/" : $"{prefix}/{tenant.StorageName}/";
        }

        void Cap(string key, long unset, long most)
        {
            var value = long.TryParse(settings.GetValueOrDefault(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var set) ? set : unset;
            settings[key] = Math.Min(value, most).ToString(CultureInfo.InvariantCulture);
        }
    }

    private static bool IsInside(string path, string folder)
    {
        var relative = Path.GetRelativePath(folder, path);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
    }

    private static IEnumerable<KeyValuePair<string, string>> Flatten(IConfiguration process, string section) =>
        process.GetSection(section).AsEnumerable(makePathsRelative: true)
            .Where(s => s.Key.Length > 0 && s.Value is not null)
            .Select(s => new KeyValuePair<string, string>(s.Key, s.Value!));

    /// <summary>Why <c>Tenants:Defaults</c> or a tenant's settings can't set <paramref name="key"/>, or null. Never shows the value (it may be a secret).</summary>
    private static string? Problem(string key, string value, string section, bool everyTenant)
    {
        if (!Settable.Any(s => Covers(s, key)))
        {
            return $"{section}:{key} can't be set: only {string.Join(", ", Settable)} settings can.";
        }

        if (Computed.Any(c => Covers(c, key)))
        {
            return $"{section}:{key} can't be set: a tenant's are worked out from the server's.";
        }

        if (key.Equals("Ingest:OtlpGrpcUrl", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(value))
        {
            return $"{section}:{key} can only be empty (no OTLP/gRPC for the tenant): the server's own listener serves every tenant.";
        }

        if (everyTenant && OnePerTenant.Any(o => Covers(o, key)))
        {
            return $"{section}:{key} can't be set for every tenant at once: set it in {SettingsSection}:<tenant>.";
        }

        return null;
    }

    /// <summary>Whether <paramref name="key"/> is <paramref name="setting"/> or under it.</summary>
    public static bool Covers(string setting, string key) =>
        key.StartsWith(setting, StringComparison.OrdinalIgnoreCase) && (key.Length == setting.Length || key[setting.Length] == ':');
}
