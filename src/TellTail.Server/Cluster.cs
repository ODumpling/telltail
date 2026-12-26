using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using StackExchange.Redis;
using TellTail.Core.Cluster;
using TellTail.Core.Events;
using TellTail.Core.Storage;
using TellTail.Data;

namespace TellTail.Server;

/// <summary>
/// <c>Cluster:*</c>: scaled mode, several stateless nodes behind a load balancer. Needs shared stores
/// (<c>Storage:Provider=ClickHouse</c>, <c>Metadata:Provider=Postgres</c>) and Redis for live tail.
/// </summary>
public sealed class ClusterOptions
{
    public const string SectionName = "Cluster";

    /// <summary>Scaled mode. Off (default): one node, everything in-process.</summary>
    public bool Enabled { get; set; }

    /// <summary>Redis connection string (StackExchange.Redis format, e.g. <c>redis:6379</c>); carries live tail between nodes.</summary>
    public string? Redis { get; set; }

    /// <summary>This node's name in logs (default: the machine name).</summary>
    public string? NodeName { get; set; }

    /// <summary>How often a node tries to take the leader lock, and the leader checks it still holds it.</summary>
    public TimeSpan LeaderCheckInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The Redis channel live tail goes through: one per tenant, so no node hands one's events to another's tails.</summary>
    internal string LiveTailChannel { get; set; } = "telltail:live-tail";

    /// <summary>A tenant's channel, of the process's <see cref="LiveTailChannel"/>: the only one its container (and its Redis user) knows.</summary>
    internal string TenantChannel(Guid tenant) => $"{LiveTailChannel}:{tenant:N}";

    internal string Node => string.IsNullOrWhiteSpace(NodeName) ? Environment.MachineName : NodeName;

    internal static ClusterOptions From(IConfiguration configuration) =>
        configuration.GetSection(SectionName).Get<ClusterOptions>() ?? new();
}

public static class Cluster
{
    // Postgres advisory lock keys (bigint), unique to TellTail.
    internal const long LeaderLockKey = 0x5454_4C45_4144_0001; // background jobs
    internal const long StartupLockKey = 0x5454_4C45_4144_0002; // migrations + first key ring
    internal const long RetentionLockKey = 0x5454_4C45_4144_0004; // retention passes (0003: UserGate, 0005: TemplateGate, 0006: ComputedFieldStore, 0007: LookupTableStore, 0008: RollupDefinition, 0009: RetentionSettings saves, 000A: RollupLateEvents)

    /// <summary>
    /// <c>Cluster:Enabled</c>: refuses node-local stores (embedded events, SQLite metadata), then registers Postgres
    /// leader election for background jobs, the Redis live tail relay and Data Protection keys in the metadata
    /// database (so every node reads every node's cookies). Single node: this node always leads.
    /// </summary>
    public static IHostApplicationBuilder AddCluster(this IHostApplicationBuilder builder)
    {
        var options = ClusterOptions.From(builder.Configuration);
        if (!options.Enabled)
        {
            builder.Services.AddSingleton<ILeaderElection, SingleNodeLeaderElection>();
            return builder;
        }

        var storage = builder.Configuration[$"{StorageOptions.SectionName}:{nameof(StorageOptions.Provider)}"] ?? StorageOptions.EmbeddedProvider;
        if (!storage.Equals(StorageOptions.ClickHouseProvider, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Cluster:Enabled needs a shared event store: set Storage:Provider=ClickHouse. The {storage} store lives on one node's disk, so it can't run with more than one node.");
        }

        var metadata = builder.Configuration.GetSection(MetadataOptions.SectionName).Get<MetadataOptions>() ?? new();
        if (!metadata.IsPostgres || string.IsNullOrWhiteSpace(metadata.ConnectionString))
        {
            throw new InvalidOperationException(
                "Cluster:Enabled needs a shared metadata store: set Metadata:Provider=Postgres and Metadata:ConnectionString.");
        }

        if (string.IsNullOrWhiteSpace(options.Redis))
        {
            throw new InvalidOperationException("Cluster:Enabled needs Cluster:Redis (live tail between nodes).");
        }

        if (options.LeaderCheckInterval <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("Cluster:LeaderCheckInterval must be positive.");
        }

        if (builder.Tenant() is { } tenant)
        {
            options.LiveTailChannel = options.TenantChannel(tenant.Id);
        }

        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(sp => new PostgresLeaderElection(
            metadata.ConnectionString, LeaderLockKey, options.Node, options.LeaderCheckInterval,
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<PostgresLeaderElection>>()));
        builder.Services.AddSingleton<ILeaderElection>(sp => sp.GetRequiredService<PostgresLeaderElection>());
        builder.Services.AddHostedService(sp => sp.GetRequiredService<PostgresLeaderElection>());

        // Not AbortOnConnectFail: a node starts (and ingests) while Redis is down, and reconnects on its own.
        builder.Services.AddSingleton<IConnectionMultiplexer>(_ =>
        {
            var redis = ConfigurationOptions.Parse(options.Redis);
            redis.AbortOnConnectFail = false;
            redis.ClientName = $"telltail-{options.Node}";
            return ConnectionMultiplexer.Connect(redis);
        });
        builder.Services.AddSingleton<LiveTailRelay>();
        builder.Services.AddSingleton<ICommittedEventsListener>(sp => sp.GetRequiredService<LiveTailRelay>());
        builder.Services.AddHostedService(sp => sp.GetRequiredService<LiveTailRelay>());

        builder.Services.AddDataProtection().PersistKeysToDbContext<MetadataDbContext>();
        return builder;
    }

    /// <summary>The connection string with pooling off: closing the connection ends the session (and frees its locks).</summary>
    internal static string Unpooled(string connectionString) => PostgresLeaderElection.Dedicated(connectionString);

    /// <summary>
    /// Migrates the metadata store. In scaled mode nodes start together, so this runs under a Postgres advisory lock
    /// and also creates the first Data Protection key there: otherwise two nodes could each create one and reject
    /// each other's cookies until their key rings refresh.
    /// </summary>
    public static WebApplication InitializeMetadata(this WebApplication app, CancellationToken cancellationToken = default)
    {
        if (app.Services.GetService<ClusterOptions>() is null)
        {
            return app.MigrateMetadataStorage();
        }

        var metadata = app.Configuration.GetSection(MetadataOptions.SectionName).Get<MetadataOptions>()!;
        NpgsqlConnection turn;
        try
        {
            turn = TakeTurn();
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InvalidCatalogName)
        {
            // A new database: create it first (the lock lives in it). Another node may win that race.
            using (var scope = app.Services.CreateScope())
            {
                try
                {
                    scope.ServiceProvider.GetRequiredService<MetadataDbContext>().GetService<IRelationalDatabaseCreator>().Create();
                }
                catch (PostgresException exists) when (exists.SqlState is PostgresErrorCodes.DuplicateDatabase or PostgresErrorCodes.UniqueViolation)
                {
                }
            }

            turn = TakeTurn();
        }

        // Closing the (unpooled) connection releases the lock.
        using (turn)
        {
            app.MigrateMetadataStorage();
            app.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("TellTail.Cluster.Startup").Protect([0]);
        }

        return app;

        // Another node may hold it for long, or hang with it: a start that is cancelled doesn't wait for that.
        NpgsqlConnection TakeTurn() => TakeStartupTurnAsync(metadata.ConnectionString!, cancellationToken).GetAwaiter().GetResult();
    }

    /// <summary>Waits for the lock nodes starting together take turns with; disposing the (unpooled) connection passes it on.</summary>
    internal static async Task<NpgsqlConnection> TakeStartupTurnAsync(string connectionString, CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(Unpooled(connectionString));
        try
        {
            await connection.OpenAsync(cancellationToken);
            await using var command = StartupLock(connection);
            await command.ExecuteNonQueryAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static NpgsqlCommand StartupLock(NpgsqlConnection connection)
    {
        var command = new NpgsqlCommand("SELECT pg_advisory_lock(@key)", connection) { CommandTimeout = 0 };
        command.Parameters.AddWithValue("key", StartupLockKey);
        return command;
    }
}

/// <summary>
/// Leader election over a Postgres session-level advisory lock, held on a dedicated (unpooled) connection: the node
/// holding the lock leads. The leader checks every <c>interval</c> that its session still holds the lock; if the check
/// fails (connection lost, query error, timeout), the term token is cancelled at once and the node campaigns again.
/// Postgres frees the lock when the session ends, so another node takes over after a crash. Needs a direct
/// connection (not a transaction-pooling proxy, which would not keep the session).
/// </summary>
public sealed partial class PostgresLeaderElection(
    string connectionString, long lockKey, string node, TimeSpan interval, TimeProvider time, ILogger<PostgresLeaderElection> logger)
    : BackgroundService, ILeaderElection
{
    private readonly string _connectionString = Dedicated(connectionString);
    private readonly Lock _gate = new();
    private TaskCompletionSource<CancellationToken> _leading = NewWaiter();
    private CancellationTokenSource? _term;

    public bool IsLeader
    {
        get
        {
            lock (_gate)
            {
                return _term is not null;
            }
        }
    }

    public async ValueTask<CancellationToken> WaitForLeadershipAsync(CancellationToken cancellationToken)
    {
        Task<CancellationToken> leading;
        lock (_gate)
        {
            leading = _leading.Task;
        }

        return await leading.WaitAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var connection = new NpgsqlConnection(_connectionString);
                await connection.OpenAsync(stoppingToken);
                try
                {
                    while (!await QueryAsync(connection, "SELECT pg_try_advisory_lock(@key)", stoppingToken))
                    {
                        await Task.Delay(interval, time, stoppingToken);
                    }

                    StepUp();
                    while (true)
                    {
                        await Task.Delay(interval, time, stoppingToken);
                        if (!await QueryAsync(connection, HoldsLockSql, stoppingToken))
                        {
                            throw new InvalidOperationException("The leader lock is no longer held by this session.");
                        }
                    }
                }
                finally
                {
                    // Before the connection closes (and frees the lock), so jobs stop before another node can start.
                    StepDown();
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                LogConnectionFailed(ex, node);
            }

            try
            {
                await Task.Delay(interval, time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>The connection string with pooling off: closing the connection must end the session (and free its locks).</summary>
    internal static string Dedicated(string connectionString) =>
        new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ToString();

    // Advisory locks on one bigint show up in pg_locks as (classid, objid) = (high, low) 32 bits, objsubid 1.
    private const string HoldsLockSql = """
        SELECT EXISTS (SELECT 1 FROM pg_locks WHERE locktype = 'advisory' AND pid = pg_backend_pid() AND granted
            AND objsubid = 1 AND ((classid::bigint << 32) | objid::bigint) = @key)
        """;

    private async Task<bool> QueryAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("key", lockKey);
        command.CommandTimeout = Math.Max(1, (int)Math.Ceiling(interval.TotalSeconds));
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private void StepUp()
    {
        lock (_gate)
        {
            _term = new CancellationTokenSource();
            _leading.TrySetResult(_term.Token);
        }

        LogLeading(node);
    }

    private void StepDown()
    {
        CancellationTokenSource? term;
        lock (_gate)
        {
            term = _term;
            _term = null;
            if (term is not null)
            {
                _leading = NewWaiter();
            }
        }

        if (term is not null)
        {
            // Not disposed: jobs may still be linking to its token.
            term.Cancel();
            LogStepDown(node);
        }
    }

    private static TaskCompletionSource<CancellationToken> NewWaiter() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [LoggerMessage(LogLevel.Information, "Node {Node} is now the cluster leader (runs alerts and retention)")]
    private partial void LogLeading(string node);

    [LoggerMessage(LogLevel.Warning, "Node {Node} is no longer the cluster leader")]
    private partial void LogStepDown(string node);

    [LoggerMessage(LogLevel.Warning, "Node {Node}: leader lock connection failed; retrying")]
    private partial void LogConnectionFailed(Exception exception, string node);
}

/// <summary>
/// Scaled mode live tail: publishes each batch committed on this node to a Redis channel, and feeds batches from other
/// nodes into the local <see cref="LiveTailBroadcaster"/>, so every node's tails see events ingested anywhere (each
/// subscriber still filters on its own side). Publishing is off the ingest loop: committed batches wait in a bounded
/// queue (full: oldest dropped) and are sent best-effort; Redis being down never slows ingest.
/// </summary>
public sealed partial class LiveTailRelay(
    IConnectionMultiplexer redis, LiveTailBroadcaster broadcaster, ClusterOptions options, ILogger<LiveTailRelay> logger)
    : BackgroundService, ICommittedEventsListener
{
    private readonly RedisChannel _topic = RedisChannel.Literal(options.LiveTailChannel);

    /// <summary>Most events in one Redis message.</summary>
    public const int MaxEventsPerMessage = 1_000;

    private const int QueueCapacity = 256;

    // Room for any attribute nesting ingest accepts (OTLP values: 256), plus the envelope (list, event, attributes).
    private static readonly JsonSerializerOptions Json = new() { MaxDepth = 512 };

    // Messages start with this node's id and a newline, so a node skips its own without parsing.
    private readonly byte[] _prefix = Encoding.UTF8.GetBytes(Guid.NewGuid().ToString("N") + "\n");
    private readonly Channel<IReadOnlyList<LogEvent>> _outbox = Channel.CreateBounded<IReadOnlyList<LogEvent>>(
        new BoundedChannelOptions(QueueCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });

    public void OnCommitted(IReadOnlyList<LogEvent> events)
    {
        if (events.Count > 0)
        {
            _outbox.Writer.TryWrite(events);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var subscriber = redis.GetSubscriber();
        // Retried until Redis answers (the node keeps ingesting meanwhile); the client resubscribes after reconnects.
        // A queue delivers in order, one message at a time.
        ChannelMessageQueue? queue = null;
        while (queue is null)
        {
            try
            {
                queue = await subscriber.SubscribeAsync(_topic);
            }
            catch (Exception ex) when (ex is RedisException or TimeoutException)
            {
                LogSubscribeFailed(ex, options.Node);
                // The failed attempt stays registered locally (with a queue nobody reads): drop it before retrying.
                try
                {
                    await subscriber.UnsubscribeAsync(_topic, null, CommandFlags.FireAndForget);
                }
                catch (Exception cleanup) when (cleanup is RedisException or TimeoutException)
                {
                }

                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }

        queue.OnMessage(message => Receive(message.Message));
        try
        {
            await foreach (var events in _outbox.Reader.ReadAllAsync(stoppingToken))
            {
                for (var start = 0; start < events.Count; start += MaxEventsPerMessage)
                {
                    var chunk = events.Skip(start).Take(MaxEventsPerMessage).ToList();
                    try
                    {
                        await subscriber.PublishAsync(_topic, Serialize(chunk));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // Best effort: a batch that can't be sent (Redis down, unserializable) is skipped, never fatal.
                        LogPublishFailed(ex, options.Node, chunk.Count);
                    }
                }
            }
        }
        finally
        {
            await queue.UnsubscribeAsync();
        }
    }

    private byte[] Serialize(IReadOnlyList<LogEvent> events)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(events, Json);
        return [.. _prefix, .. json];
    }

    private void Receive(RedisValue message)
    {
        // Nobody tails here: skip the parse.
        if (broadcaster.Count == 0)
        {
            return;
        }

        ReadOnlyMemory<byte> bytes = (byte[])message!;
        if (bytes.Span.StartsWith(_prefix))
        {
            return;
        }

        var newline = bytes.Span.IndexOf((byte)'\n');
        try
        {
            var events = JsonSerializer.Deserialize<List<LogEvent>>(bytes.Span[(newline + 1)..], Json);
            if (events is { Count: > 0 })
            {
                broadcaster.OnCommitted(events);
            }
        }
        catch (JsonException ex)
        {
            LogBadMessage(ex, options.Node);
        }
    }

    [LoggerMessage(LogLevel.Warning, "Node {Node}: live tail relay could not publish {Count} events")]
    private partial void LogPublishFailed(Exception exception, string node, int count);

    [LoggerMessage(LogLevel.Warning, "Node {Node}: live tail relay could not subscribe to Redis; retrying")]
    private partial void LogSubscribeFailed(Exception exception, string node);

    [LoggerMessage(LogLevel.Warning, "Node {Node}: live tail relay got an unreadable message")]
    private partial void LogBadMessage(Exception exception, string node);
}
