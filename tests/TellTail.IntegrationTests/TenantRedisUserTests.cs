using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;
using TellTail.Data.Tenants;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// Redis servers for tenants' own Redis users (#405): one with ACLs and a replica of it, one whose <c>ACL</c> command is
/// taken away (as managed services do), and a 6.0, which has ACLs but no channel rules. Skipped (per test) without Docker.
/// </summary>
public sealed class RedisAclFixture : IAsyncLifetime
{
    private const int Port = 6379;

    private INetwork? _network;
    private IContainer? _primary;
    private IContainer? _replica;
    private IContainer? _withoutAcl;
    private IContainer? _old;
    private IContainer? _v62;
    private IContainer? _v70;
    private IContainer? _v8;
    private IContainer? _primary62;
    private IContainer? _replica62;

    public async ValueTask InitializeAsync()
    {
        try
        {
            _network = new NetworkBuilder().Build();
            await _network.CreateAsync();
            _primary = Redis("redis:7-alpine").WithNetwork(_network).WithNetworkAliases("primary").Build();
            _replica = Redis("redis:7-alpine", "--replicaof", "primary", Port.ToString(System.Globalization.CultureInfo.InvariantCulture)).WithNetwork(_network).Build();
            _withoutAcl = Redis("redis:7-alpine", "--rename-command", "ACL", "").Build();
            _old = Redis("redis:6.0-alpine").Build();
            _v62 = Redis("redis:6.2-alpine").Build();
            _v70 = Redis("redis:7.0-alpine").Build();
            _v8 = Redis("redis:8-alpine").Build();
            _primary62 = Redis("redis:6.2-alpine").WithNetwork(_network).WithNetworkAliases("primary62").Build();
            _replica62 = Redis("redis:6.2-alpine", "--replicaof", "primary62", Port.ToString(System.Globalization.CultureInfo.InvariantCulture)).WithNetwork(_network).Build();
            await Task.WhenAll(
                _primary.StartAsync(), _replica.StartAsync(), _withoutAcl.StartAsync(), _old.StartAsync(), _v62.StartAsync(), _v70.StartAsync(), _v8.StartAsync(),
                _primary62.StartAsync(), _replica62.StartAsync());
        }
        catch (DockerUnavailableException)
        {
            _primary = null;
        }
    }

    private static ContainerBuilder Redis(string image, params string[] arguments) =>
        new ContainerBuilder(image)
            .WithCommand(["redis-server", .. arguments])
            .WithPortBinding(Port, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Ready to accept connections"));

    /// <summary>Starts a Redis (with ACLs, or with the command taken away) at a port of this machine's that a test has been waiting on.</summary>
    public async Task<IContainer> StartLateAsync(int port, bool acl)
    {
        if (_primary is null)
        {
            Assert.Skip("Docker is not available.");
        }

        var container = (acl ? Redis("redis:7-alpine") : Redis("redis:7-alpine", "--rename-command", "ACL", "")).WithPortBinding(port, Port).Build();
        await container.StartAsync();
        return container;
    }

    /// <summary>The primary's connection string, as the server's (default) user.</summary>
    public string Primary => Endpoint(_primary);

    /// <summary>The primary and its replica.</summary>
    public string PrimaryAndReplica => $"{Endpoint(_primary)},{Endpoint(_replica)}";

    public string Replica => Endpoint(_replica);

    /// <summary>A primary and its replica of the version given (7.4 or 6.2): both, the primary, the replica.</summary>
    public (string Both, string Primary, string Replica) WithReplica(string version) => version == "6.2"
        ? ($"{Endpoint(_primary62)},{Endpoint(_replica62)}", Endpoint(_primary62), Endpoint(_replica62))
        : (PrimaryAndReplica, Primary, Replica);

    public string WithoutAcl => Endpoint(_withoutAcl);

    public string Old => Endpoint(_old);

    /// <summary>A Redis of the version given: 6.2, 7.0 (without CLIENT SETINFO), 7.4 or 8.</summary>
    public string Version(string version) => version switch
    {
        "6.2" => Endpoint(_v62),
        "7.0" => Endpoint(_v70),
        "8" => Endpoint(_v8),
        _ => Endpoint(_primary),
    };

    private static string Endpoint(IContainer? container)
    {
        if (container is null)
        {
            Assert.Skip("Docker is not available.");
        }

        return $"{container.Hostname}:{container.GetMappedPublicPort(Port)}";
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var container in new[] { _primary, _replica, _withoutAcl, _old, _v62, _v70, _v8, _primary62, _replica62 })
        {
            if (container is not null)
            {
                await container.DisposeAsync();
            }
        }

        if (_network is not null)
        {
            await _network.DisposeAsync();
        }
    }
}

/// <summary>
/// Tenants' own Redis users (<c>Tenants:DatabaseUsers</c> in scaled mode, #405) against real Redis servers: what a tenant's
/// user may reach, and how a Redis without ACLs is told apart from one that fails.
/// </summary>
public sealed class TenantRedisUserTests(RedisAclFixture redis) : IClassFixture<RedisAclFixture>
{
    private const string Secret = "the tenants' database users' secret, for tests";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_tenants_user_may_publish_and_subscribe_to_its_own_channel_only()
    {
        await using var server = await RedisProcess.ConnectAsync(redis.Primary);
        var acme = NewTenant("acme");
        var globex = NewTenant("globex");
        var connection = await server.Users.EnsureAsync(acme, Ct);
        Assert.NotNull(connection);
        Assert.NotNull(await server.Users.EnsureAsync(globex, Ct));

        var options = ConfigurationOptions.Parse(connection);
        Assert.Equal(acme.DatabaseName, options.User);
        await using var tenant = await ConnectionMultiplexer.ConnectAsync(connection);
        Assert.True(tenant.IsConnected);
        var subscriber = tenant.GetSubscriber();
        var own = RedisChannel.Literal(server.Cluster.TenantChannel(acme.Id));
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await subscriber.SubscribeAsync(own, (_, message) => received.TrySetResult(message!));
        Assert.Equal(1, await subscriber.PublishAsync(own, "hello"));
        Assert.Equal("hello", await received.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));

        // Not another tenant's channel, nor a pattern over them all, nor keys or the server's settings.
        var others = RedisChannel.Literal(server.Cluster.TenantChannel(globex.Id));
        await AssertRefusedAsync(() => subscriber.SubscribeAsync(others));
        await AssertRefusedAsync(() => subscriber.PublishAsync(others, "hello"));
        await AssertRefusedAsync(() => subscriber.SubscribeAsync(RedisChannel.Pattern("telltail:*")));
        // A client that sends admin commands too: Redis is what refuses them.
        var unmapped = ConfigurationOptions.Parse(connection + ",allowAdmin=true");
        unmapped.CommandMap = CommandMap.Default;
        await using var admin = await ConnectionMultiplexer.ConnectAsync(unmapped);
        var database = admin.GetDatabase();
        await AssertRefusedAsync(() => database.StringSetAsync("key", "value"));
        await AssertRefusedAsync(() => database.StringGetAsync("key"));
        await AssertRefusedAsync(() => database.ExecuteAsync("KEYS", "*"));
        await AssertRefusedAsync(() => database.ExecuteAsync("CONFIG", "GET", "*"));
        await AssertRefusedAsync(() => database.ExecuteAsync("ACL", "LIST"));
        await AssertRefusedAsync(() => database.ExecuteAsync("CLIENT", "LIST"));
        await AssertRefusedAsync(() => database.ExecuteAsync("PUBSUB", "CHANNELS"));

        // Its password is the one derived for it: another one is refused.
        // (On a socket of its own: the client takes AUTH as its own business.)
        Assert.StartsWith("-WRONGPASS", await AuthAsync(redis.Primary, acme.DatabaseName, "not the one"), StringComparison.Ordinal);
        Assert.Equal("+OK", await AuthAsync(redis.Primary, acme.DatabaseName, options.Password!));

        // Dropped with the tenant.
        await server.Users.DropAsync(acme, Ct);
        Assert.DoesNotContain(acme.DatabaseName, await AclUsersAsync(redis.Primary));
        Assert.Contains(globex.DatabaseName, await AclUsersAsync(redis.Primary));
    }

    [Fact]
    public async Task A_user_that_Redis_lost_is_made_again_while_the_tenant_runs()
    {
        await using var server = await RedisProcess.ConnectAsync(redis.Primary);
        var acme = NewTenant("acme");
        var connection = (await server.Users.EnsureAsync(acme, Ct))!;
        await using var tenant = await ConnectionMultiplexer.ConnectAsync(connection);
        var own = RedisChannel.Literal(server.Cluster.TenantChannel(acme.Id));
        Assert.Equal(0, await tenant.GetSubscriber().PublishAsync(own, "before"));

        // As after a restart of Redis without an ACL file (deleting the user also drops its connections).
        await AdminAsync(redis.Primary, "ACL", "DELUSER", acme.DatabaseName);
        await server.Users.SweepAsync(Ct);
        Assert.Contains(acme.DatabaseName, await AclUsersAsync(redis.Primary));
        await Tenancy.EventuallyAsync(
            async () =>
            {
                try
                {
                    return await tenant.GetSubscriber().PublishAsync(own, "after") == 0;
                }
                catch (RedisException)
                {
                    return false;
                }
            },
            "the tenant to sign in again");

        // Stopped on this node: not swept here any more.
        server.Users.Forget(acme);
        await AdminAsync(redis.Primary, "ACL", "DELUSER", acme.DatabaseName);
        await server.Users.SweepAsync(Ct);
        Assert.DoesNotContain(acme.DatabaseName, await AclUsersAsync(redis.Primary));
    }

    [Theory]
    [InlineData("7.4", "")]
    [InlineData("7.4", ",channelPrefix=prefix:")]
    [InlineData("6.2", "")]
    public async Task Users_are_made_on_every_node_the_server_reaches_replicas_too(string version, string options)
    {
        var (both, primary, replica) = redis.WithReplica(version);
        await using var server = await RedisProcess.ConnectAsync(both + options);
        var acme = NewTenant("acme");
        var connection = (await server.Users.EnsureAsync(acme, Ct))!;
        Assert.Contains(acme.DatabaseName, await AclUsersAsync(primary));
        Assert.Contains(acme.DatabaseName, await AclUsersAsync(replica));
        await AdminAsync(primary, "ACL", "LOG", "RESET");
        await AdminAsync(replica, "ACL", "LOG", "RESET");

        // As two TellTail nodes, again and again: each client finds the primary, so what one publishes reaches the other.
        var own = RedisChannel.Literal(server.Cluster.TenantChannel(acme.Id));
        for (var attempt = 0; attempt < 10; attempt++)
        {
            await using var listening = await ConnectionMultiplexer.ConnectAsync(connection);
            await using var publishing = await ConnectionMultiplexer.ConnectAsync(connection);
            var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            await listening.GetSubscriber().SubscribeAsync(own, (_, message) => received.TrySetResult(message!));
            Assert.Equal(1, await publishing.GetSubscriber().PublishAsync(own, "hello"));
            Assert.Equal("hello", await received.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        }

        // Nothing refused on either node: not the channel (the prefix is in its rule), nor the configuration channel.
        foreach (var node in new[] { primary, replica })
        {
            var log = (RedisResult[])(await AdminAsync(node, "ACL", "LOG"))!;
            Assert.True(log.Length == 0, string.Join(" | ", log.Select(e => string.Join(",", ((RedisResult[])e!).Select(x => x.ToString())))));
        }

        await server.Users.DropAsync(acme, Ct);
        Assert.DoesNotContain(acme.DatabaseName, await AclUsersAsync(primary));
        Assert.DoesNotContain(acme.DatabaseName, await AclUsersAsync(replica));
    }

    [Theory]
    [InlineData("without ACL", "this Redis has no ACL command")]
    [InlineData("6.0", "this Redis has no channel rules")]
    [InlineData("NOPERM", "the server's Redis user may not run ACL")]
    public async Task Where_Redis_wont_make_users_tenants_keep_the_servers_credentials_and_the_log_says_so_once(string kind, string reason)
    {
        var endpoint = kind switch
        {
            "without ACL" => redis.WithoutAcl,
            "6.0" => redis.Old,
            _ => await LimitedUserAsync(),
        };
        await using var server = await RedisProcess.ConnectAsync(endpoint);
        Assert.Null(await server.Users.EnsureAsync(NewTenant("acme"), Ct));
        Assert.Null(await server.Users.EnsureAsync(NewTenant("globex"), Ct));

        var warnings = server.Log.Messages.Where(m => m.Level == LogLevel.Warning).Select(m => m.Text).ToList();
        var warning = Assert.Single(warnings);
        Assert.True(warning.Contains(reason, StringComparison.Ordinal), warning);
        Assert.Contains("server's credentials", warning, StringComparison.Ordinal);

        // Deleting a tenant there does nothing, and says nothing.
        await server.Users.DropAsync(NewTenant("acme"), Ct);
        Assert.Single(server.Log.Messages, m => m.Level == LogLevel.Warning);

        async Task<string> LimitedUserAsync()
        {
            var name = "limited_" + Guid.NewGuid().ToString("N")[..8];
            await AdminAsync(redis.Primary, "ACL", "SETUSER", name, "on", ">limited", "~*", "&*", "+@all", "-acl");
            return $"{redis.Primary},user={name},password=limited";
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_tenant_started_while_Redis_cant_be_reached_is_its_own_user_made_once_Redis_answers(bool acl)
    {
        // A port nothing listens on yet, where Redis then starts.
        int port;
        using (var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
        {
            listener.Start();
            port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        }

        await using var server = await RedisProcess.ConnectAsync($"127.0.0.1:{port},connectTimeout=1000,connectRetry=1");
        var acme = NewTenant("acme");
        var connection = await server.Users.EnsureAsync(acme, Ct);
        Assert.Equal(acme.DatabaseName, ConfigurationOptions.Parse(connection!).User);
        Assert.True(server.Users.Sweeps(acme.Id));
        await server.Users.SweepAsync(Ct);

        await using var late = await redis.StartLateAsync(port, acl);
        await Tenancy.EventuallyAsync(() => Task.FromResult(server.Redis.IsConnected), "the server to reach Redis");
        await server.Users.SweepAsync(Ct);
        if (acl)
        {
            Assert.Contains(acme.DatabaseName, await AclUsersAsync($"127.0.0.1:{port}"));
            await using var tenant = await ConnectionMultiplexer.ConnectAsync(connection!);
            Assert.Equal(0, await tenant.GetSubscriber().PublishAsync(RedisChannel.Literal(server.Cluster.TenantChannel(acme.Id)), "hello"));
            Assert.DoesNotContain(server.Log.Messages, m => m.Level == LogLevel.Warning);
        }
        else
        {
            // Said, and which tenants are left without live tail between nodes until they start again; the next start uses the server's credentials.
            var warnings = server.Log.Messages.Where(m => m.Level == LogLevel.Warning).Select(m => m.Text).ToList();
            Assert.Equal(2, warnings.Count);
            Assert.Contains(warnings, w => w.Contains("this Redis has no ACL command", StringComparison.Ordinal));
            Assert.Contains(warnings, w => w.Contains(acme.DatabaseName, StringComparison.Ordinal) && w.Contains("start again", StringComparison.Ordinal));
            Assert.False(server.Users.Sweeps(acme.Id));
            Assert.Null(await server.Users.EnsureAsync(acme, Ct));
        }
    }

    [Theory]
    [InlineData("6.2")]
    [InlineData("7.0")]
    [InlineData("7.4")]
    [InlineData("8")]
    public async Task A_tenants_user_works_from_Redis_6_2_on_and_its_client_runs_nothing_it_may_not(string version)
    {
        var endpoint = redis.Version(version);
        await using var server = await RedisProcess.ConnectAsync(endpoint);
        var acme = NewTenant("acme");
        var connection = await server.Users.EnsureAsync(acme, Ct);
        Assert.NotNull(connection);
        await AdminAsync(endpoint, "ACL", "LOG", "RESET");

        // Checking its configuration every second, as it does every minute.
        await using (var tenant = await ConnectionMultiplexer.ConnectAsync(connection + ",configCheckSeconds=1"))
        {
            var own = RedisChannel.Literal(server.Cluster.TenantChannel(acme.Id));
            var subscriber = tenant.GetSubscriber();
            var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            await subscriber.SubscribeAsync(own, (_, message) => received.TrySetResult(message!));
            Assert.Equal(1, await subscriber.PublishAsync(own, "hello"));
            Assert.Equal("hello", await received.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
            await Task.Delay(TimeSpan.FromSeconds(3), Ct);
        }

        // Redis logs every refusal: the tenant's own client causes none, so the log shows only what a tenant did that it may not.
        var log = (RedisResult[])(await AdminAsync(endpoint, "ACL", "LOG"))!;
        Assert.True(log.Length == 0, string.Join(" | ", log.Select(e => string.Join(",", ((RedisResult[])e!).Select(x => x.ToString())))));
    }

    [Fact]
    public async Task Once_users_were_made_a_node_that_refuses_them_fails_the_start()
    {
        var name = "limited_" + Guid.NewGuid().ToString("N")[..8];
        await AdminAsync(redis.Primary, "ACL", "SETUSER", name, "on", ">limited", "~*", "&*", "+@all");
        await using var server = await RedisProcess.ConnectAsync($"{redis.Primary},user={name},password=limited");
        var acme = NewTenant("acme");
        Assert.NotNull(await server.Users.EnsureAsync(acme, Ct));

        // Its right taken away now: not taken for a Redis without users, but a failure, as on any other error.
        await AdminAsync(redis.Primary, "ACL", "SETUSER", name, "-acl");
        var ex = await Assert.ThrowsAsync<TenantStorageException>(() => server.Users.EnsureAsync(NewTenant("globex"), Ct));
        Assert.Contains("NOPERM", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(server.Log.Messages, m => m.Level == LogLevel.Warning);

        // Nor is a drop refused then: the user left behind is said.
        await server.Users.DropAsync(acme, Ct);
        var warning = Assert.Single(server.Log.Messages, m => m.Level == LogLevel.Warning).Text;
        Assert.Contains(acme.DatabaseName, warning, StringComparison.Ordinal);
        Assert.Contains("ACL DELUSER", warning, StringComparison.Ordinal);
        await AdminAsync(redis.Primary, "ACL", "DELUSER", acme.DatabaseName);
    }

    [Fact]
    public async Task Deleting_names_the_Redis_nodes_it_couldnt_reach()
    {
        await using var server = await RedisProcess.ConnectAsync($"{redis.Primary},127.0.0.1:1,connectTimeout=500");
        var acme = NewTenant("acme");
        Assert.NotNull(await server.Users.EnsureAsync(acme, Ct));
        await server.Users.DropAsync(acme, Ct);
        Assert.DoesNotContain(acme.DatabaseName, await AclUsersAsync(redis.Primary));
        var warning = Assert.Single(server.Log.Messages, m => m.Level == LogLevel.Warning).Text;
        Assert.Contains("127.0.0.1:1", warning, StringComparison.Ordinal);
        Assert.Contains(acme.DatabaseName, warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_the_setting_off_a_node_that_cant_be_reached_is_named_only_if_the_user_was_found_elsewhere()
    {
        await using var server = await RedisProcess.ConnectAsync($"{redis.Primary},127.0.0.1:1,connectTimeout=500", enabled: false);

        // Never made (the default): nothing to say.
        await server.Users.DropAsync(NewTenant("acme"), Ct);
        Assert.DoesNotContain(server.Log.Messages, m => m.Level == LogLevel.Warning);

        // Made while the setting was on, and found: the node it couldn't reach may keep it too.
        var globex = NewTenant("globex");
        await AdminAsync(redis.Primary, "ACL", "SETUSER", globex.DatabaseName, "on", "nopass");
        await server.Users.DropAsync(globex, Ct);
        Assert.DoesNotContain(globex.DatabaseName, await AclUsersAsync(redis.Primary));
        var warning = Assert.Single(server.Log.Messages, m => m.Level == LogLevel.Warning).Text;
        Assert.Contains("127.0.0.1:1", warning, StringComparison.Ordinal);
        Assert.Contains(globex.DatabaseName, warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Through_Sentinel_tenants_keep_the_servers_credentials()
    {
        // Its client would sign in to the Sentinels as the tenant's user too, which aren't given one.
        await using var server = await RedisProcess.ConnectAsync(redis.Primary, clusterRedis: $"{redis.Primary},serviceName=mymaster");
        var acme = NewTenant("acme");
        Assert.Null(await server.Users.EnsureAsync(acme, Ct));
        Assert.Contains("Sentinel", Assert.Single(server.Log.Messages, m => m.Level == LogLevel.Warning).Text, StringComparison.Ordinal);
        Assert.DoesNotContain(acme.DatabaseName, await AclUsersAsync(redis.Primary));
    }

    [Fact]
    public async Task With_the_setting_off_or_outside_scaled_mode_tenants_keep_the_servers_credentials()
    {
        await using (var off = await RedisProcess.ConnectAsync(redis.Primary, enabled: false))
        {
            var acme = NewTenant("acme");
            Assert.Null(await off.Users.EnsureAsync(acme, Ct));
            Assert.DoesNotContain(acme.DatabaseName, await AclUsersAsync(redis.Primary));
        }

        await using (var withoutRedis = await RedisProcess.ConnectAsync(redis.Primary, redisUsers: false))
        {
            var acme = NewTenant("acme");
            Assert.Null(await withoutRedis.Users.EnsureAsync(acme, Ct));
            Assert.DoesNotContain(acme.DatabaseName, await AclUsersAsync(redis.Primary));
        }

        await using var single = await RedisProcess.ConnectAsync(endpoint: null);
        Assert.Null(await single.Users.EnsureAsync(NewTenant("acme"), Ct));
        await single.Users.DropAsync(NewTenant("acme"), Ct);
    }

    [Theory]
    [InlineData("ERR unknown command 'ACL', with args beginning with: 'SETUSER' ", true)]
    [InlineData("NOPERM User x has no permissions to run the 'acl|setuser' command", true)]
    [InlineData("ERR Error in ACL SETUSER modifier 'resetchannels': Syntax error", true)]
    [InlineData("ERR Error in ACL SETUSER modifier '&telltail:live-tail:x': Syntax error", true)]
    [InlineData("ERR Error in ACL SETUSER modifier '#abc': The password hash must be exactly 64 characters", false)]
    [InlineData("ERR max number of clients reached", false)]
    [InlineData("LOADING Redis is loading the dataset in memory", false)]
    public void Only_a_Redis_without_ACLs_is_taken_as_not_supporting_them(string error, bool unsupported) =>
        Assert.Equal(unsupported, TenantRedisUsers.NotSupported(new RedisServerException(RedisErrorKind.Unknown, CommandFlags.None, error)) is not null);

    [Theory]
    [InlineData("LOADING Redis is loading the dataset in memory", true)]
    [InlineData("MASTERDOWN Link with MASTER is down and replica-serve-stale-data is set to 'no'.", true)]
    [InlineData("NOPERM User x has no permissions to run the 'acl|setuser' command", false)]
    [InlineData("ERR max number of clients reached", false)]
    public void A_node_that_cant_answer_now_is_left_to_the_sweep(string error, bool unavailable) =>
        Assert.Equal(unavailable, TenantRedisUsers.Unavailable(new RedisServerException(RedisErrorKind.Unknown, CommandFlags.None, error)));

    private static Tenant NewTenant(string slug)
    {
        var id = Guid.NewGuid();
        return new()
        {
            Id = id,
            Slug = slug,
            Name = slug,
            StorageName = Tenant.StorageNameOf(slug, id),
            StorageProvider = "ClickHouse",
            MetadataProvider = "Postgres",
        };
    }

    private static async Task AssertRefusedAsync(Func<Task> command)
    {
        var ex = await Assert.ThrowsAsync<RedisServerException>(command);
        Assert.StartsWith("NOPERM", ex.Message, StringComparison.Ordinal);
    }

    private static async Task<RedisResult> AdminAsync(string endpoint, string command, params object[] arguments)
    {
        await using var admin = await ConnectionMultiplexer.ConnectAsync(endpoint + ",allowAdmin=true");
        return await admin.GetServers().Single(s => s.EndPoint.ToString()!.Contains(endpoint.Split(':')[^1], StringComparison.Ordinal))
            .ExecuteAsync(command, arguments);
    }

    private static async Task<string[]> AclUsersAsync(string endpoint) => (string[])(await AdminAsync(endpoint, "ACL", "USERS"))!;

    /// <summary>Sends <c>AUTH</c> on a plain socket to <paramref name="endpoint"/> (<c>host:port</c>) and returns Redis's reply line.</summary>
    private static async Task<string> AuthAsync(string endpoint, string user, string password)
    {
        var colon = endpoint.LastIndexOf(':');
        using var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(endpoint[..colon], int.Parse(endpoint[(colon + 1)..], System.Globalization.CultureInfo.InvariantCulture), Ct);
        var stream = client.GetStream();
        string Bulk(string s) => $"${Encoding.UTF8.GetByteCount(s)}\r\n{s}\r\n";
        await stream.WriteAsync(Encoding.UTF8.GetBytes("*3\r\n" + Bulk("AUTH") + Bulk(user) + Bulk(password)), Ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadLineAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), Ct) ?? "";
    }

    /// <summary>A <see cref="TenantRedisUsers"/> of a process whose <c>Cluster:Redis</c> is <c>endpoint</c> (null: not in scaled mode).</summary>
    private sealed class RedisProcess(ServiceProvider services, ListLoggerProvider log) : IAsyncDisposable
    {
        public TenantRedisUsers Users { get; } = services.GetRequiredService<TenantRedisUsers>();

        public ListLoggerProvider Log => log;

        public ClusterOptions Cluster => services.GetRequiredService<ClusterOptions>();

        public IConnectionMultiplexer Redis => services.GetRequiredService<IConnectionMultiplexer>();

        public static async Task<RedisProcess> ConnectAsync(string? endpoint, bool enabled = true, bool redisUsers = true, string? clusterRedis = null)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Tenants:DatabaseUsers:Enabled"] = enabled ? "true" : "false",
                ["Tenants:DatabaseUsers:Redis"] = redisUsers ? "true" : "false",
                ["Tenants:DatabaseUsers:Secret"] = Secret,
            }).Build();
            var log = new ListLoggerProvider();
            var services = new ServiceCollection()
                .AddLogging(l => l.AddProvider(log))
                .AddSingleton(TimeProvider.System)
                .AddSingleton(new TenantStorage(configuration, Path.GetTempPath()))
                .AddSingleton<TenantRedisUsers>();
            if (endpoint is not null)
            {
                var options = ConfigurationOptions.Parse(endpoint);
                options.AbortOnConnectFail = false;
                services.AddSingleton(new ClusterOptions { Enabled = true, Redis = clusterRedis ?? endpoint })
                    .AddSingleton<IConnectionMultiplexer>(await ConnectionMultiplexer.ConnectAsync(options));
            }

            return new(services.BuildServiceProvider(), log);
        }

        public async ValueTask DisposeAsync() => await services.DisposeAsync();
    }
}
