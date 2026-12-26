using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using DotNet.Testcontainers.Builders;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Testcontainers.ClickHouse;
using Testcontainers.PostgreSql;
using Testcontainers.Redis;
using TellTail.Core.Cluster;
using TellTail.Data.Users;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>Postgres, Redis and ClickHouse for scaled-mode tests, one set per class. Skipped (per test) without Docker.</summary>
public sealed class ClusterFixture : IAsyncLifetime
{
    private const string ClickHouseUser = "telltail";
    private const string ClickHousePassword = "telltail-test";

    private PostgreSqlContainer? _postgres;
    private RedisContainer? _redis;
    private ClickHouseContainer? _clickHouse;

    public async ValueTask InitializeAsync()
    {
        try
        {
            _postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();
            _redis = new RedisBuilder("redis:7-alpine").Build();
            _clickHouse = new ClickHouseBuilder("clickhouse/clickhouse-server:25.8")
                .WithUsername(ClickHouseUser)
                .WithPassword(ClickHousePassword)
                // SQL access management: tenants' own users (Tenants:DatabaseUsers) are made by this one.
                .WithEnvironment("CLICKHOUSE_DEFAULT_ACCESS_MANAGEMENT", "1")
                .Build();
            await Task.WhenAll(_postgres.StartAsync(), _redis.StartAsync(), _clickHouse.StartAsync());
        }
        catch (DockerUnavailableException)
        {
            _postgres = null;
        }
    }

    /// <summary>Whether Docker is there.</summary>
    public bool Available => _postgres is not null;

    /// <summary>A new Postgres database's connection string (created by the first server's migrations).</summary>
    public string NewPostgresDatabase()
    {
        if (_postgres is null)
        {
            Assert.Skip("Docker is not available.");
        }

        return new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString()) { Database = $"telltail_{Guid.NewGuid():N}" }.ToString();
    }

    /// <summary>An existing Postgres database's connection string (for lock tests that need no schema).</summary>
    public string PostgresServer()
    {
        if (_postgres is null)
        {
            Assert.Skip("Docker is not available.");
        }

        return _postgres.GetConnectionString();
    }

    /// <summary>The Redis server's connection string, as its default user.</summary>
    public string RedisServer()
    {
        if (_redis is null || _postgres is null)
        {
            Assert.Skip("Docker is not available.");
        }

        return _redis.GetConnectionString();
    }

    /// <summary>Settings for one node of a cluster; nodes given the same settings share every store.</summary>
    public Dictionary<string, string> ClusterSettings()
    {
        if (_postgres is null || _redis is null)
        {
            Assert.Skip("Docker is not available.");
        }

        return new()
        {
            ["Cluster:Enabled"] = "true",
            ["Cluster:Redis"] = _redis.GetConnectionString(),
            ["Cluster:LeaderCheckInterval"] = "00:00:00.200",
            ["Storage:Provider"] = "ClickHouse",
            ["Storage:ClickHouse:ConnectionString"] =
                $"Host={_clickHouse!.Hostname};Port={_clickHouse.GetMappedPublicPort(8123)};Protocol=http;Database=t{Guid.NewGuid():N};Username={ClickHouseUser};Password={ClickHousePassword}",
            ["Metadata:Provider"] = "Postgres",
            ["Metadata:ConnectionString"] = NewPostgresDatabase(),
            ["Alerts:Enabled"] = "false",
        };
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var container in new IAsyncDisposable?[] { _postgres, _redis, _clickHouse })
        {
            if (container is not null)
            {
                await container.DisposeAsync();
            }
        }
    }
}

/// <summary>Scaled mode (<c>Cluster:Enabled</c>): shared stores only, one leader for background jobs, live tail across nodes.</summary>
public sealed class ClusterTests(ClusterFixture cluster) : IClassFixture<ClusterFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData(null, "Storage:Provider=ClickHouse")]
    [InlineData("Embedded", "Storage:Provider=ClickHouse")]
    [InlineData("ClickHouse", "Metadata:Provider=Postgres")]
    public async Task Scaled_mode_refuses_node_local_stores(string? storage, string expected)
    {
        var settings = new Dictionary<string, string> { ["Cluster:Enabled"] = "true", ["Cluster:Redis"] = "localhost:1" };
        if (storage is not null)
        {
            settings["Storage:Provider"] = storage;
            settings["Storage:ClickHouse:ConnectionString"] = "Host=localhost;Port=1";
        }

        var (exitCode, output) = await StartupTests.RunServerAsync(settings);
        Assert.Equal(1, exitCode);
        Assert.Contains("InvalidOperationException: Cluster:Enabled needs a shared", output);
        Assert.Contains(expected, output);
    }

    [Fact]
    public async Task One_node_leads_and_another_takes_over_when_it_loses_the_lock()
    {
        var connectionString = cluster.PostgresServer();
        var key = Random.Shared.NextInt64();
        using var a = Election(connectionString, key, "a");
        using var b = Election(connectionString, key, "b");
        await a.StartAsync(Ct);
        await b.StartAsync(Ct);

        // A job on each node; only the leader's runs, and it is cancelled when the leader loses the lock.
        var terms = new List<(string Node, CancellationToken Term)>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var jobs = new[] { (Name: "a", Election: a), (Name: "b", Election: b) }.Select(n => n.Election.RunWhileLeaderAsync(
            token =>
            {
                lock (terms)
                {
                    terms.Add((n.Name, token));
                }

                return Task.Delay(System.Threading.Timeout.Infinite, token);
            },
            stop.Token)).ToList();

        await WaitUntil(() => a.IsLeader || b.IsLeader);
        var (leader, follower) = a.IsLeader ? (a, b) : (b, a);
        await Task.Delay(600, Ct); // a few check intervals: the follower must not lead meanwhile
        Assert.False(follower.IsLeader);
        await WaitUntil(() => Count(terms) == 1);
        var first = terms.Single();

        // The leader's session dies (as on a crash or network loss): its job stops, the other node takes over.
        await TerminateLockHolders(connectionString, key);
        await WaitUntil(() => first.Term.IsCancellationRequested);
        await WaitUntil(() => follower.IsLeader);
        await WaitUntil(() => Count(terms) == 2);
        Assert.NotEqual(first.Node, terms[1].Node);

        // A clean shutdown hands back.
        await follower.StopAsync(Ct);
        await WaitUntil(() => terms[1].Term.IsCancellationRequested);
        await WaitUntil(() => leader.IsLeader && Count(terms) == 3);
        Assert.Equal(first.Node, terms[2].Node);

        await stop.CancelAsync();
        foreach (var job in jobs)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => job);
        }
    }

    [Fact]
    public async Task Live_tail_on_one_node_sees_events_ingested_on_another()
    {
        var settings = cluster.ClusterSettings();
        await using var a = TellTailFactory.With(settings);
        await using var b = TellTailFactory.With(settings);

        // Signed in on node A, tailing on node B: the cookie keys are shared through the metadata database.
        var cookie = await a.SignInCookieAsync(Role.Viewer);
        await using var hub = LiveTailTests.Hub(b, cookie);
        await hub.StartAsync(Ct);
        var all = await LiveTailTests.TailAsync(hub, Ct);
        var filtered = await LiveTailTests.TailAsync(hub, Ct, "@Message like 'keep%'");

        Assert.Equal(HttpStatusCode.OK, (await LiveTailTests.PostJson(a.CreateClient(), "from a", "keep a")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await LiveTailTests.PostJson(b.CreateClient(), "keep b")).StatusCode);

        // Each event exactly once: B's own events come from its writer, A's through Redis (B skips its own).
        Assert.Equal(["from a", "keep a", "keep b"], (await Read(all, 3)).Order());
        Assert.Equal(["keep a", "keep b"], (await Read(filtered, 2)).Order());
        await Task.Delay(500, Ct);
        Assert.False(all.TryRead(out _));
        Assert.False(filtered.TryRead(out _));
    }

    [Fact]
    public async Task Retention_passes_run_one_at_a_time_across_nodes()
    {
        var settings = cluster.ClusterSettings();
        var metadata = settings["Metadata:ConnectionString"];
        // A short command timeout, which the wait outlasts: it waits as long as the other pass takes.
        settings["Metadata:ConnectionString"] = metadata + ";Command Timeout=2";
        await using var node = TellTailFactory.With(settings);
        using var client = node.CreateAuthenticatedClient();

        // Stands in for another node's pass (Cluster.RetentionLockKey).
        await using var other = new NpgsqlConnection(metadata);
        await other.OpenAsync(Ct);
        await using (var take = new NpgsqlCommand("SELECT pg_advisory_lock(0x54544C4541440004)", other))
        {
            await take.ExecuteNonQueryAsync(Ct);
        }

        var run = client.PostAsync("/api/retention/run", null, Ct);
        await Task.Delay(3000, Ct);
        Assert.False(run.IsCompleted);

        await using (var release = new NpgsqlCommand("SELECT pg_advisory_unlock(0x54544C4541440004)", other))
        {
            await release.ExecuteNonQueryAsync(Ct);
        }

        var response = await run.WaitAsync(Timeout, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null((await response.Content.ReadFromJsonAsync<RetentionRun>(Ct))!.Error);
    }

    private static async Task<List<string>> Read(System.Threading.Channels.ChannelReader<LiveTailBatch> batches, int count)
    {
        var received = new List<string>();
        while (received.Count < count)
        {
            var batch = await batches.ReadAsync(Ct).AsTask().WaitAsync(Timeout, Ct);
            received.AddRange(batch.Events.Select(e => e.Message));
        }

        return received;
    }

    private static PostgresLeaderElection Election(string connectionString, long key, string node) =>
        new(connectionString, key, node, TimeSpan.FromMilliseconds(200), TimeProvider.System, NullLogger<PostgresLeaderElection>.Instance);

    private static async Task TerminateLockHolders(string connectionString, long key)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            """
            SELECT count(pg_terminate_backend(pid)) FROM pg_locks
            WHERE locktype = 'advisory' AND granted AND objsubid = 1 AND ((classid::bigint << 32) | objid::bigint) = @key
            """, connection);
        command.Parameters.AddWithValue("key", key);
        Assert.Equal(1L, await command.ExecuteScalarAsync(Ct));
    }

    private static int Count(List<(string, CancellationToken)> terms)
    {
        lock (terms)
        {
            return terms.Count;
        }
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var started = Stopwatch.GetTimestamp();
        while (!condition())
        {
            Assert.True(Stopwatch.GetElapsedTime(started) < Timeout, "Timed out waiting for the condition.");
            await Task.Delay(20, Ct);
        }
    }
}
