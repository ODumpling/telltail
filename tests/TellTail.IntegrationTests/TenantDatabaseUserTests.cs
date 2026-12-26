using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using StackExchange.Redis;
using TellTail.Data.Tenants;
using TellTail.Server;
using TellTail.Storage.ClickHouse;

namespace TellTail.IntegrationTests;

/// <summary>
/// Tenants' own database users in scaled mode (<c>Tenants:DatabaseUsers</c>, #372). The server's PostgreSQL user is no
/// superuser here, as in production: on PostgreSQL 16 and later, a role it makes doesn't give it that role's rights.
/// </summary>
public sealed class TenantDatabaseUserTests(ClusterFixture cluster) : IClassFixture<ClusterFixture>
{
    private const string Secret = "the tenants' database users' secret, for tests";
    private const string ServerPassword = "the server password";

    // ClickHouse's ACCESS_DENIED.
    private const int AccessDenied = 497;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Each_tenant_opens_its_databases_as_its_own_user_which_can_use_only_them_and_goes_with_it()
    {
        var settings = await SettingsAsync(users: true);
        var clock = new MovableClock();
        await using var node = TellTailFactory.With(settings, services => services.AddSingleton<TimeProvider>(clock));
        var root = await node.SuperAdminAsync();
        await node.CreateTenantAsync(root, "acme");
        await node.CreateTenantAsync(root, "globex");
        var acme = await StoresAsync(node, "acme");
        var globex = await StoresAsync(node, "globex");

        // It works as its own users, and its container knows no other credentials.
        await IngestAndReadAsync(node, "acme", "acme's");
        var name = acme.Tenant.DatabaseName;
        var configuration = node.TenantServices("acme").GetRequiredService<IConfiguration>();
        Assert.Equal(name, new NpgsqlConnectionStringBuilder(configuration["Metadata:ConnectionString"]).Username);
        Assert.Equal(name, new ClickHouseClientSettings(configuration["Storage:ClickHouse:ConnectionString"]!).Username);
        Assert.Equal(name, await PostgresScalarAsync<string>("SELECT pg_get_userbyid(datdba) FROM pg_database WHERE datname = @name", name));

        // PostgreSQL: not another tenant's database, nor the registry in the server's.
        var other = new NpgsqlConnectionStringBuilder(acme.Postgres) { Database = globex.Tenant.DatabaseName, Pooling = false };
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await Assert.ThrowsAsync<PostgresException>(() => OpenAsync(other.ConnectionString))).SqlState);
        var server = new NpgsqlConnectionStringBuilder(acme.Postgres) { Database = new NpgsqlConnectionStringBuilder(settings["Metadata:ConnectionString"]).Database, Pooling = false };
        await using (var connection = await OpenAsync(server.ConnectionString))
        {
            await using var command = new NpgsqlCommand($"""SELECT count(*) FROM {PostgresTenantRegistryDbContext.Schema}."Tenants" """, connection);
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteScalarAsync(Ct))).SqlState);
        }

        // ClickHouse: its own database only.
        using (var asAcme = new ClickHouseClient(acme.ClickHouse!))
        {
            Assert.Equal(1L, Convert.ToInt64(await asAcme.ExecuteScalarAsync($"SELECT count() FROM {name}.{TenantStorage.OwnerTable}", null, null, Ct), CultureInfo.InvariantCulture));
            foreach (var database in new[] { globex.Tenant.DatabaseName, new ClickHouseClientSettings(settings["Storage:ClickHouse:ConnectionString"]).Database })
            {
                var refused = await Assert.ThrowsAsync<ClickHouseServerException>(() =>
                    asAcme.ExecuteScalarAsync($"SELECT count() FROM {database}.{ClickHouseSchema.MigrationsTable}", null, null, Ct));
                Assert.Equal(AccessDenied, refused.ErrorCode);
            }
        }

        Assert.Equal(1L, await ClickHousePoliciesAsync(settings, name));

        // Redis (#405): its live tail signs in as its own user, which may reach its own channel only.
        Assert.Equal(name, ConfigurationOptions.Parse(configuration["Cluster:Redis"]!).User);
        var redis = node.TenantServices("acme").GetRequiredService<IConnectionMultiplexer>();
        var cluster = node.Services.GetRequiredService<ClusterOptions>();
        Assert.Equal(1, await redis.GetSubscriber().PublishAsync(RedisChannel.Literal(cluster.TenantChannel(acme.Tenant.Id)), "not events"));
        var elsewhere = await Assert.ThrowsAsync<RedisServerException>(
            () => redis.GetSubscriber().PublishAsync(RedisChannel.Literal(cluster.TenantChannel(globex.Tenant.Id)), "not events"));
        Assert.StartsWith("NOPERM", elsewhere.Message, StringComparison.Ordinal);
        Assert.Contains(name, await RedisUsersAsync());

        // A start that fails after its Redis user is made leaves it to the other nodes: this one doesn't make it again.
        var redisUsers = node.Services.GetRequiredService<TenantRedisUsers>();
        Assert.True(redisUsers.Sweeps(acme.Tenant.Id));
        Assert.Equal(HttpStatusCode.OK, (await root.PostAsJsonAsync("/api/tenants/acme/disable", new { }, Ct)).StatusCode);
        Assert.False(redisUsers.Sweeps(acme.Tenant.Id));
        var apps = node.Services.GetRequiredService<TenantApps>();
        apps.ConfigureServices = (_, slug) =>
        {
            if (slug == "acme")
            {
                throw new InvalidOperationException("acme can't start");
            }
        };
        Assert.Equal("failed", (await (await root.PostAsync("/api/tenants/acme/enable", null, Ct)).JsonAsync()).GetProperty("status").GetString());
        Assert.False(redisUsers.Sweeps(acme.Tenant.Id));
        Assert.True(redisUsers.Sweeps(globex.Tenant.Id));
        apps.ConfigureServices = null;

        // Deleted with its users.
        Assert.Equal(HttpStatusCode.OK, (await root.PostAsJsonAsync("/api/tenants/acme/disable", new { }, Ct)).StatusCode);
        clock.Advance(TenantSupervisor.StoppedAfter);
        var deleted = await root.DeleteAsync("/api/tenants/acme?confirm=acme", Ct);
        Assert.True(deleted.StatusCode == HttpStatusCode.NoContent, await deleted.Content.ReadAsStringAsync(Ct));
        Assert.False(await PostgresUserExistsAsync(name));
        Assert.Equal(0, await ClickHouseUsersAsync(settings, name));
        Assert.Equal(0L, await ClickHousePoliciesAsync(settings, name));
        Assert.True(await PostgresUserExistsAsync(globex.Tenant.DatabaseName));
        Assert.DoesNotContain(name, await RedisUsersAsync());
        Assert.Contains(globex.Tenant.DatabaseName, await RedisUsersAsync());
    }

    [Fact]
    public async Task A_tenant_made_without_users_of_its_own_gets_them_on_its_next_start_and_a_wrong_password_is_set_again()
    {
        var settings = await SettingsAsync(users: false);
        string name;
        await using (var before = TellTailFactory.With(settings))
        {
            await before.CreateTenantAsync(await before.SuperAdminAsync(), "acme");
            await IngestAndReadAsync(before, "acme", "from before");
            name = (await StoresAsync(before, "acme")).Tenant.DatabaseName;
        }

        Assert.False(await PostgresUserExistsAsync(name));

        // On, on two nodes starting at once: what is in its database becomes its user's, made once.
        settings["Tenants:DatabaseUsers:Enabled"] = "true";
        await using (var converted = TellTailFactory.With(settings))
        await using (var other = TellTailFactory.With(settings))
        {
            await Task.WhenAll(Task.Run(converted.ConsoleAsync, Ct), Task.Run(other.ConsoleAsync, Ct));
            await IngestAndReadAsync(converted, "acme", "from before", "converted");
            await IngestAndReadAsync(other, "acme", "from before", "converted", "also converted");
            Assert.Equal(name, new NpgsqlConnectionStringBuilder((await StoresAsync(converted, "acme")).Postgres).Username);
        }

        Assert.Equal(name, await PostgresScalarAsync<string>("SELECT pg_get_userbyid(datdba) FROM pg_database WHERE datname = @name", name));
        Assert.Equal(0L, await PostgresScalarAsync<long>(
            """
            SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'public' AND c.relkind IN ('r', 'S') AND pg_get_userbyid(c.relowner) <> @name
            """,
            name,
            name));

        // Passwords changed behind its back (a restored server, say) are set again.
        await AdminPostgresAsync($"ALTER ROLE {name} PASSWORD 'not the one'");
        using (var server = ClickHouseAdmin(settings))
        {
            await server.ExecuteNonQueryAsync($"ALTER USER {name} IDENTIFIED WITH sha256_password BY 'not the one'", null, null, Ct);
        }

        await using (var healed = TellTailFactory.With(settings))
        {
            await healed.ConsoleAsync();
            await IngestAndReadAsync(healed, "acme", "from before", "converted", "also converted", "healed");
        }

        // Off again: back to the server's credentials, which still have every right; deleting it drops its users all the same.
        settings["Tenants:DatabaseUsers:Enabled"] = "false";
        settings.Remove("Tenants:DatabaseUsers:Secret");
        var clock = new MovableClock();
        await using var after = TellTailFactory.With(settings, services => services.AddSingleton<TimeProvider>(clock));
        var root = await after.SuperAdminAsync();
        await IngestAndReadAsync(after, "acme", "from before", "converted", "also converted", "healed", "after");
        Assert.NotEqual(name, new NpgsqlConnectionStringBuilder((await StoresAsync(after, "acme")).Postgres).Username);
        Assert.Null(ConfigurationOptions.Parse(after.TenantServices("acme").GetRequiredService<IConfiguration>()["Cluster:Redis"]!).User);
        Assert.Contains(name, await RedisUsersAsync());

        Assert.Equal(HttpStatusCode.OK, (await root.PostAsJsonAsync("/api/tenants/acme/disable", new { }, Ct)).StatusCode);
        clock.Advance(TenantSupervisor.StoppedAfter);
        var deleted = await root.DeleteAsync("/api/tenants/acme?confirm=acme", Ct);
        Assert.True(deleted.StatusCode == HttpStatusCode.NoContent, await deleted.Content.ReadAsStringAsync(Ct));
        Assert.False(await PostgresUserExistsAsync(name));
        Assert.Equal(0, await ClickHouseUsersAsync(settings, name));
        Assert.Equal(0L, await ClickHousePoliciesAsync(settings, name));
        Assert.DoesNotContain(name, await RedisUsersAsync());
    }

    [Theory]
    [InlineData("PostgreSQL", "the CREATEROLE right")]
    [InlineData("ClickHouse", "access_management")]
    public async Task Without_the_right_to_make_users_a_tenant_isnt_made_and_the_console_says_what_is_missing(string server, string missing)
    {
        var settings = await SettingsAsync(users: true, createRole: server != "PostgreSQL");
        var asServer = new Dictionary<string, string>(settings);
        if (server == "ClickHouse")
        {
            // Every right, but none it may pass on.
            var user = "limited_" + Guid.NewGuid().ToString("N")[..12];
            using var admin = ClickHouseAdmin(asServer);
            await admin.ExecuteNonQueryAsync($"CREATE USER {user} IDENTIFIED WITH sha256_password BY '{ServerPassword}'", null, null, Ct);
            await admin.ExecuteNonQueryAsync($"GRANT CURRENT GRANTS ON *.* TO {user}", null, null, Ct);
            settings["Storage:ClickHouse:ConnectionString"] = new ClickHouseConnectionStringBuilder(settings["Storage:ClickHouse:ConnectionString"])
            {
                Username = user,
                Password = ServerPassword,
            }.ConnectionString;
        }

        await using var node = TellTailFactory.With(settings);
        var root = await node.SuperAdminAsync();
        var response = await root.PostAsJsonAsync("/api/tenants", Tenancy.NewTenant("denied"), Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.InternalServerError, body);
        Assert.Contains(missing, body, StringComparison.Ordinal);
        Assert.Contains("Tenants:DatabaseUsers:Enabled", body, StringComparison.Ordinal);

        // Nothing of it is left.
        Assert.Null(await node.Services.GetRequiredService<TenantRegistry>().FindAsync("denied", Ct));
        Assert.Equal(0L, await PostgresScalarAsync<long>("SELECT count(*) FROM pg_database WHERE datname LIKE @name", "telltail\\_denied\\_%"));
        Assert.Equal(0L, await PostgresScalarAsync<long>("SELECT count(*) FROM pg_roles WHERE rolname LIKE @name", "telltail\\_denied\\_%"));
        Assert.Equal(0L, await ClickHouseUsersAsync(asServer, "telltail\\_denied\\_%"));
    }

    [Fact]
    public async Task A_tenant_whose_users_cant_be_made_doesnt_start_and_the_console_says_why()
    {
        // Made with the setting off by a server's user that may not make roles; then the setting is turned on.
        var settings = await SettingsAsync(users: false, createRole: false);
        await using (var before = TellTailFactory.With(settings))
        {
            await before.CreateTenantAsync(await before.SuperAdminAsync(), "stuck");
        }

        settings["Tenants:DatabaseUsers:Enabled"] = "true";
        await using var node = TellTailFactory.With(settings);
        var root = await node.SuperAdminAsync();
        string? error = null;
        await Tenancy.EventuallyAsync(
            async () =>
            {
                var tenant = (await (await root.GetAsync("/api/tenants", Ct)).JsonAsync()).GetProperty("tenants").EnumerateArray().Single(t => t.GetProperty("slug").GetString() == "stuck");
                error = tenant.GetProperty("status").GetString() == "failed" ? tenant.GetProperty("error").GetString() : null;
                return error is not null;
            },
            "the tenant to fail");
        Assert.Contains("the CREATEROLE right", error, StringComparison.Ordinal);
        Assert.Contains("Tenants:DatabaseUsers:Enabled", error, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await node.Tenant("stuck").GetAsync("/api/version", Ct)).StatusCode);
    }

    /// <summary>A node's settings: tenants in scaled mode, as a PostgreSQL user of their own that may create databases (and roles).</summary>
    private async Task<Dictionary<string, string>> SettingsAsync(bool users, bool createRole = true)
    {
        var settings = Tenancy.Settings();
        foreach (var (key, value) in cluster.ClusterSettings())
        {
            settings[key] = value;
        }

        var name = "server_" + Guid.NewGuid().ToString("N")[..12];
        await AdminPostgresAsync($"CREATE ROLE {name} LOGIN PASSWORD '{ServerPassword}' CREATEDB{(createRole ? " CREATEROLE" : "")}");
        settings["Metadata:ConnectionString"] = new NpgsqlConnectionStringBuilder(settings["Metadata:ConnectionString"])
        {
            Username = name,
            Password = ServerPassword,
        }.ConnectionString;
        settings["Tenants:DatabaseUsers:Enabled"] = users ? "true" : "false";
        settings["Tenants:DatabaseUsers:Secret"] = Secret;
        return settings;
    }

    private static async Task<TenantStores> StoresAsync(TellTailFactory node, string slug) =>
        node.Services.GetRequiredService<TenantStorage>().Of((await node.Services.GetRequiredService<TenantRegistry>().FindAsync(slug, Ct))!);

    /// <summary>Sends <paramref name="messages"/>' last one, and waits until the tenant shows them all.</summary>
    private static async Task IngestAndReadAsync(TellTailFactory node, string slug, params string[] messages)
    {
        await Tenancy.EventuallyAsync(async () => (await node.Tenant(slug).GetAsync("/api/version", Ct)).StatusCode == HttpStatusCode.OK, $"{slug} to answer");
        var admin = await node.SignInAsync(slug);
        Assert.Equal(HttpStatusCode.OK, await Tenancy.IngestAsync(node.Tenant(slug), await Tenancy.ApiKeyAsync(admin), messages[^1]));
        await Tenancy.EventuallyAsync(async () => (await Tenancy.MessagesAsync(admin)).SequenceEqual(messages.Order()), $"{slug}'s events");
    }

    private static async Task<NpgsqlConnection> OpenAsync(string connectionString)
    {
        var connection = new NpgsqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(Ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private async Task AdminPostgresAsync(string sql)
    {
        await using var connection = await OpenAsync(new NpgsqlConnectionStringBuilder(cluster.PostgresServer()) { Pooling = false }.ConnectionString);
#pragma warning disable CA2100
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(Ct);
    }

    private async Task<T> PostgresScalarAsync<T>(string sql, string name, string? database = null)
    {
        // Unpooled: a superuser's connection left open to a tenant's database would keep the server's user from dropping it.
        var target = new NpgsqlConnectionStringBuilder(cluster.PostgresServer()) { Pooling = false };
        target.Database = database ?? target.Database;
        await using var connection = await OpenAsync(target.ConnectionString);
#pragma warning disable CA2100
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        command.Parameters.AddWithValue("name", name);
        return (T)(await command.ExecuteScalarAsync(Ct))!;
    }

    /// <summary>The Redis server's ACL users.</summary>
    private async Task<string[]> RedisUsersAsync()
    {
        await using var redis = await ConnectionMultiplexer.ConnectAsync(cluster.RedisServer());
        return (string[])(await redis.GetServers().Single().ExecuteAsync("ACL", "USERS"))!;
    }

    private Task<bool> PostgresUserExistsAsync(string name) =>
        PostgresScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = @name)", name);

    // The server's ClickHouse user, in a database that is there before the server makes its own.
    private static ClickHouseClient ClickHouseAdmin(Dictionary<string, string> settings) =>
        new(new ClickHouseClientSettings(settings["Storage:ClickHouse:ConnectionString"]) { Database = "default" });

    /// <summary>How many ClickHouse users there are whose name is LIKE <paramref name="name"/>.</summary>
    private static async Task<long> ClickHouseUsersAsync(Dictionary<string, string> settings, string name)
    {
        using var client = ClickHouseAdmin(settings);
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("name", name);
        return Convert.ToInt64(await client.ExecuteScalarAsync("SELECT count() FROM system.users WHERE name LIKE {name:String}", parameters, null, Ct), CultureInfo.InvariantCulture);
    }

    /// <summary>How many ClickHouse row policies there are of the user <paramref name="name"/> (the one on system.processes).</summary>
    private static async Task<long> ClickHousePoliciesAsync(Dictionary<string, string> settings, string name)
    {
        using var client = ClickHouseAdmin(settings);
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("name", name);
        return Convert.ToInt64(await client.ExecuteScalarAsync("SELECT count() FROM system.row_policies WHERE short_name = {name:String}", parameters, null, Ct), CultureInfo.InvariantCulture);
    }
}
