using Microsoft.Extensions.Configuration;
using TellTail.Core.Storage;
using TellTail.Data.Tenants;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>What a tenant's container is configured with: nothing of the process's but what is listed, then its own settings, then what makes it a tenant.</summary>
public sealed class TenantConfigurationTests
{
    private static readonly string Data = Path.GetFullPath("data");

    private static readonly TenantOptions Options = new() { Enabled = true, BaseDomain = "Logs.Test" };

    private static TenantStores Stores(string slug = "my-team", string? clickHouse = null, string? postgres = null)
    {
        var id = new Guid("3f9c21aa-0000-0000-0000-000000000000");
        var name = Tenant.StorageNameOf(slug, id);
        var tenant = new Tenant { Id = id, Slug = slug, Name = slug, StorageName = name, StorageProvider = "Embedded", MetadataProvider = "Sqlite" };
        return new(tenant, Path.Combine(Data, "tenants", name), clickHouse, postgres);
    }

    private static Dictionary<string, string?> Build(Dictionary<string, string?> process, TenantStores? stores = null) =>
        TenantConfiguration.Build(new ConfigurationBuilder().AddInMemoryCollection(process).Build(), Options, stores ?? Stores(), Data);

    /// <summary>A new setting has to be thought about: is it how the server works, or the operator's own account, address, folder or reach?</summary>
    [Fact]
    public void Every_setting_is_either_passed_on_to_tenants_or_kept_from_them()
    {
        var undecided = DocsTests.SettingKeys()
            .Where(key => TenantConfiguration.Copied.Any(c => TenantConfiguration.Covers(c, key)) == TenantConfiguration.Withheld.Any(w => TenantConfiguration.Covers(w, key)))
            .ToList();
        Assert.True(undecided.Count == 0, $"In both or neither of TenantConfiguration.Copied and Withheld: {string.Join(", ", undecided)}");
        Assert.DoesNotContain(TenantConfiguration.Copied, c => !c.EndsWith("HTTPS_PORT", StringComparison.Ordinal) && !DocsTests.SettingKeys().Any(k => TenantConfiguration.Covers(c, k)));
    }

    [Fact]
    public void Nothing_of_the_process_arrives_that_isnt_listed()
    {
        var process = DocsTests.SettingKeys().Where(k => !k.StartsWith("Tenants:", StringComparison.Ordinal)).ToDictionary(
            k => k.Replace("<n>", "0", StringComparison.Ordinal).Replace("<", "", StringComparison.Ordinal).Replace(">", "", StringComparison.Ordinal), k => (string?)$"process's {k}");
        process["ConnectionStrings:warehouse"] = "process's secret";
        process["AWS_SECRET_ACCESS_KEY"] = "process's secret";
        process["URLS"] = "process's";
        process["Kestrel:Certificates:Default:Password"] = "process's secret";

        var settings = Build(process);
        var arrived = settings.Where(s => s.Value?.StartsWith("process's", StringComparison.Ordinal) == true).Select(s => s.Key).ToList();
        Assert.NotEmpty(arrived);

        // The cluster is the process's: its Redis, with a channel of each tenant's own.
        Assert.All(arrived.Where(key => !TenantConfiguration.Covers("Cluster", key)), key => Assert.Contains(TenantConfiguration.Copied, c => TenantConfiguration.Covers(c, key)));
        Assert.DoesNotContain(settings.Values, v => v?.Contains("secret", StringComparison.Ordinal) == true);

        // A new section with nothing listed stays out too.
        Assert.DoesNotContain(settings.Keys, k => k.StartsWith("Tenants:", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("Embedded", settings["Storage:Provider"]);
        Assert.Equal("Sqlite", settings["Metadata:Provider"]);
    }

    [Fact]
    public void A_tenants_own_settings_win_over_the_defaults_and_what_makes_it_a_tenant_over_both()
    {
        var settings = Build(new()
        {
            ["Ingest:RequireApiKey"] = "false",
            ["Auth:Enabled"] = "false",
            ["Query:Timeout"] = "00:00:10",
            ["Query:MaxRows"] = "100",
            ["Alerts:Webhook:AllowPrivateNetworks"] = "true",
            ["Alerts:Webhook:DeniedNetworks"] = "198.51.100.0/24",
            ["Alerts:PublicUrl"] = "https://logs.test:8443/base/",
            ["Tenants:Defaults:Query:Timeout"] = "00:00:20",
            ["Tenants:Defaults:Query:MaxRows"] = "200",
            ["Tenants:Defaults:Alerts:Email:From"] = "{tenant} <alerts@logs.test>",
            ["Tenants:Settings:my-team:Query:MaxRows"] = "400",
            ["Tenants:Settings:my_team:Query:MaxRows"] = "300",
            ["Tenants:Settings:my_team:Auth:Oidc:Authority"] = "https://idp.test/my-team",
            ["Tenants:Settings:other:Query:MaxRows"] = "1",
        });
        Assert.Equal("00:00:20", settings["Query:Timeout"]);
        Assert.Equal("400", settings["Query:MaxRows"]);
        Assert.Equal("my-team <alerts@logs.test>", settings["Alerts:Email:From"]);
        Assert.Equal("https://idp.test/my-team", settings["Auth:Oidc:Authority"]);

        // The server's reach into its own network isn't the tenants', and what is denied stays denied.
        Assert.Equal("false", settings["Alerts:Webhook:AllowPrivateNetworks"]);
        Assert.Equal("198.51.100.0/24", settings["Alerts:Webhook:DeniedNetworks"]);
        Assert.Equal("false", settings["Plugins:Enabled"]);
        Assert.Equal("true", settings["Auth:Enabled"]);
        Assert.Equal("true", settings["Ingest:RequireApiKey"]);
        Assert.Equal("https://my-team.logs.test:8443/base/", settings["Alerts:PublicUrl"]);
    }

    [Theory]
    [InlineData("Storage:DataPath", "/other")]
    [InlineData("Storage:Provider", "ClickHouse")]
    [InlineData("Storage:ClickHouse:ConnectionString", "Host=other;Password=hunter2")]
    [InlineData("Metadata:ConnectionString", "Host=other;Password=hunter2")]
    [InlineData("Cluster:Redis", "hunter2")]
    [InlineData("Auth:Enabled", "hunter2")]
    [InlineData("Ingest:RequireApiKey", "hunter2")]
    [InlineData("Ingest:OtlpGrpcUrl", "http://hunter2:4317")]
    [InlineData("Tenants:Enabled", "hunter2")]
    [InlineData("AWS_SECRET_ACCESS_KEY", "hunter2")]
    [InlineData("Kestrel:Certificates:Default:Password", "hunter2")]
    public void What_would_break_isolation_cant_be_set_and_the_refusal_never_shows_the_value(string key, string value)
    {
        var ex = Assert.Throws<TenantConfigurationException>(() => Build(new() { [$"Tenants:Settings:my-team:{key}"] = value }));
        Assert.Contains($"Tenants:Settings:my-team:{key} can", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_place_shared_by_the_defaults_becomes_one_for_each_tenant()
    {
        var outside = Path.GetFullPath("backups");
        var settings = Build(new()
        {
            ["Enrichment:GeoIp:CityDatabase"] = "geo/city.mmdb",
            ["Tenants:Defaults:Backup:Directory"] = outside,
            ["Tenants:Defaults:Snapshots:Destination"] = "s3://snapshots/telltail/",
            ["Tenants:Defaults:Storage:Archive:Bucket"] = "segments",
            ["Tenants:Defaults:Storage:Archive:Prefix"] = "prod/",
        });
        Assert.Equal(Path.Combine(Data, "geo", "city.mmdb"), settings["Enrichment:GeoIp:CityDatabase"]);
        Assert.Equal(Path.Combine(outside, "my-team-3f9c21aa"), settings["Backup:Directory"]);
        Assert.Equal("s3://snapshots/telltail/my-team-3f9c21aa", settings["Snapshots:Destination"]);
        Assert.Equal("prod/my-team-3f9c21aa/", settings["Storage:Archive:Prefix"]);

        // Even when a tenant's own setting names it: two could name the same.
        settings = Build(new() { ["Tenants:Settings:my-team:Backup:Directory"] = outside, ["Tenants:Settings:my-team:Storage:Archive:Bucket"] = "segments" });
        Assert.Equal(Path.Combine(outside, "my-team-3f9c21aa"), settings["Backup:Directory"]);
        Assert.Equal("my-team-3f9c21aa/", settings["Storage:Archive:Prefix"]);

        // In the tenant's own folder it is its own already.
        Assert.Equal("my-backups", Build(new() { ["Tenants:Defaults:Backup:Directory"] = "my-backups" })["Backup:Directory"]);
    }

    [Fact]
    public void An_embedded_tenant_gets_a_bounded_share_of_the_machine()
    {
        var settings = Build(new() { ["Storage:MemoryBytes"] = "99999999999", ["Storage:Threads"] = "99", ["Storage:Seal:MaxRows"] = "50000000" });
        Assert.Equal(Options.MemoryBytes.ToString(null as IFormatProvider), settings["Storage:MemoryBytes"]);
        Assert.Equal(TenantOptions.TenantThreads(Environment.ProcessorCount).ToString(null as IFormatProvider), settings["Storage:Threads"]);

        // What one seal or merge reads at once fits in it.
        Assert.True(long.Parse(settings["Storage:Seal:MaxRows"]!, null) < 2_000_000);
        Assert.True(long.Parse(settings["Storage:Seal:MaxProfileStackBytes"]!, null) <= Options.MemoryBytes / 4);

        settings = Build(new() { ["Tenants:Settings:my-team:Storage:MemoryBytes"] = "4294967296", ["Tenants:Settings:my-team:Storage:Threads"] = "8" });
        Assert.Equal(("4294967296", "8"), (settings["Storage:MemoryBytes"], settings["Storage:Threads"]));

        // Not with ClickHouse, which isn't in the process.
        Assert.False(Build([], Stores(clickHouse: "Host=x;Database=telltail_my_team_3f9c21aa")).ContainsKey("Storage:MemoryBytes"));
    }

    [Theory]
    [InlineData(64, 1, 25)] // GiB of memory, per tenant, tenants that fit: half of DuckDB's 80%, the rest is the default tenant's
    [InlineData(16, 1, 6)]
    [InlineData(16, 4, 1)]
    [InlineData(2, 1, 1)]
    public void As_many_tenants_fit_as_the_machine_has_memory_for(int machine, int each, int expected)
    {
        const long gib = 1024L * 1024 * 1024;
        Assert.Equal(expected, new TenantOptions { MemoryBytes = each * gib }.Fitting(machine * gib));
        Assert.InRange(TenantOptions.DefaultTenantMemory(machine * gib), StorageOptions.MinMemoryBytes, machine * gib / 2);
    }
}
