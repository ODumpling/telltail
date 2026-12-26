using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using StackExchange.Redis;
using TellTail.Data.Tenants;

namespace TellTail.Server;

/// <summary>
/// Tenants' own Redis users in scaled mode (<c>Tenants:DatabaseUsers</c>, #405): with them on, a tenant's live tail between
/// nodes signs in to Redis as an ACL user that may only publish and subscribe to its own channel, so Redis too keeps tenants
/// apart. Made as a tenant starts on this node, on every Redis node the server's connection reaches (ACL users aren't
/// replicated), and made again there by a sweep while it runs (a Redis that restarted without an ACL file has lost them);
/// dropped with the tenant.
/// <para>
/// Found out, not configured: a Redis that has no ACLs (older than 6.2, which has channel rules), has the command taken away
/// (managed services) or doesn't let the server's user run it (<c>NOPERM</c>), and one reached through Sentinel, are told apart
/// from a failure, said once in the log, and tenants there sign in with the server's credentials as before. Another error is
/// a failure: the tenant doesn't start, and is tried again, as when its database users can't be made. A Redis that can't be
/// reached isn't one: live tail between nodes is down anyway, so the tenant starts as its own user, made (or, should Redis
/// turn out not to have users, said in the log) once Redis answers.
/// </para>
/// </summary>
internal sealed partial class TenantRedisUsers(
    TenantStorage storage, IServiceProvider services, TimeProvider time, ILogger<TenantRedisUsers> logger) : BackgroundService
{
    /// <summary>How often running tenants' users are checked on every Redis node, and made where they are missing.</summary>
    internal static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(10);

    private const int Unknown = 0;
    private const int Supported = 1;
    private const int Unsupported = 2;

    // What a tenant's user may run: publish and subscribe, and what the client sends as it connects (its name, its id, a ping,
    // the server's role, by which it finds the primary among several nodes, and a Redis Cluster's slots). The channel rules
    // keep that to the tenant's channel: no keys, no other channel, no pattern but the channel itself. Nothing a Redis from
    // 6.2 on doesn't know: it refuses the whole rule then.
    private static readonly string[] Commands =
    [
        "+subscribe", "+unsubscribe", "+publish", "+ping", "+echo", "+hello", "+role", "+client|setname", "+client|id",
        "+cluster|nodes", "+cluster|slots",
    ];

    // The tenants running on this node as their own users: what the sweep makes again. No passwords.
    private readonly ConcurrentDictionary<Guid, RedisUser> _running = new();

    // Sweeps and drops one at a time: a sweep never makes again what a drop just took away.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _state = Unknown;

    /// <summary>The server's Redis connection (<c>Cluster:Redis</c>); null outside scaled mode.</summary>
    private IConnectionMultiplexer? Redis => services.GetService<IConnectionMultiplexer>();

    private ClusterOptions? Cluster => services.GetService<ClusterOptions>();

    /// <summary>Tests: whether the tenant's user is swept on this node.</summary>
    internal bool Sweeps(Guid tenant) => _running.ContainsKey(tenant);

    /// <summary>
    /// Makes the tenant's Redis user, or brings it to how it must be, on every Redis node the server reaches; done before each
    /// start. Returns the connection string the tenant's container signs in with, or null for the server's: outside scaled
    /// mode, with <c>Tenants:DatabaseUsers</c> (or its <c>Redis</c>) off, or where Redis doesn't support it.
    /// </summary>
    /// <exception cref="TenantStorageException">Redis refused for another reason.</exception>
    public async Task<string?> EnsureAsync(Tenant tenant, CancellationToken cancellationToken)
    {
        if (!storage.RedisUsers || Redis is not { } redis || Cluster is not { } cluster || Volatile.Read(ref _state) == Unsupported)
        {
            return null;
        }

        // The tenant's client would sign in to the Sentinels too, where its user isn't made (they keep users of their own).
        if (!string.IsNullOrEmpty(ConfigurationOptions.Parse(cluster.Redis!).ServiceName))
        {
            MarkUnsupported("Sentinel", null, "Cluster:Redis goes through Sentinel, where tenants' users aren't made");
            return null;
        }

        var user = UserOf(tenant, cluster);
        foreach (var server in Servers(redis, connected: true))
        {
            try
            {
                await SetAsync(server, user).WaitAsync(cancellationToken);

                // At once: a node after this one that answers as one without users is then a failure, not Redis without them.
                Interlocked.CompareExchange(ref _state, Supported, Unknown);
            }
            catch (Exception ex) when (Unavailable(ex))
            {
                // Lost since it was listed, or loading after a restart: as for one that wasn't reached, the sweep makes it there.
                LogSkipped(ex, user.Name, Name(server));
            }
            catch (Exception ex) when (NotSupported(ex) is { } reason && MarkUnsupported(Name(server), ex, reason))
            {
                return null;
            }
            catch (Exception ex) when (ex is RedisException or TimeoutException)
            {
                throw new TenantStorageException(
                    $"The tenant's own Redis user {user.Name} (Tenants:DatabaseUsers:Enabled) couldn't be made on {server.EndPoint} ({ex.Message}). The tenant starts once it can be.",
                    ex);
            }
        }

        // With no Redis node reached, it is made by the sweep once one is.
        _running[tenant.Id] = user;

        // Found meanwhile (by the sweep, or another start) to have no users: those running already were named, and this one isn't one.
        if (Volatile.Read(ref _state) == Unsupported)
        {
            _running.TryRemove(tenant.Id, out _);
            return null;
        }

        return ConnectionString(cluster.Redis!, user.Name, storage.RedisPasswordOf(tenant), cluster.TenantChannel(tenant.Id));
    }

    /// <summary>The tenant stopped on this node, or didn't start: its user isn't swept here any more (it stays, for the other nodes).</summary>
    public void Forget(Tenant tenant) => _running.TryRemove(tenant.Id, out _);

    /// <summary>
    /// Drops the tenant's Redis user, whatever the setting is now, from every Redis node the server reaches. Best effort: a
    /// node that can't be reached is said in the log (a Redis that restarted has lost it anyway), and nothing is done where
    /// Redis has no ACLs.
    /// </summary>
    public async Task DropAsync(Tenant tenant, CancellationToken cancellationToken)
    {
        Forget(tenant);
        if (Redis is not { } redis)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var unreachable = new List<string>();
            var found = false;
            foreach (var server in Servers(redis, connected: false))
            {
                if (!server.IsConnected)
                {
                    unreachable.Add(Name(server));
                    continue;
                }

                try
                {
                    found |= (long)await server.ExecuteAsync("ACL", "DELUSER", tenant.DatabaseName).WaitAsync(cancellationToken) > 0;
                }
                catch (Exception ex) when (NotSupported(ex) is not null && Volatile.Read(ref _state) != Supported)
                {
                    // No users there: none to drop. (Once users were made, a refusal leaves one behind: said below.)
                }
                catch (Exception ex) when (Unavailable(ex))
                {
                    // Lost since it was listed, loading or slow: as one that isn't connected.
                    unreachable.Add(Name(server));
                }
                catch (Exception ex) when (ex is RedisException or TimeoutException || NotSupported(ex) is not null)
                {
                    LogDropFailed(ex, tenant.DatabaseName, Name(server));
                }
            }

            // Where it may have been made: with the setting on, once users were made, or found on a node that was reached. Not for
            // every tenant deleted where users never were (the default).
            var state = Volatile.Read(ref _state);
            if (found || state == Supported || (storage.RedisUsers && state != Unsupported))
            {
                foreach (var name in unreachable)
                {
                    LogDropFailed(null, tenant.DatabaseName, name);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(SweepInterval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await SweepAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    // Whatever a node (or a proxy before it) answers: never the host's end, the next sweep tries again.
                    LogSweepCrashed(ex);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// Makes the running tenants' users on every Redis node that lacks them: one that restarted, a new one, a replica that was
    /// down, or all of them for tenants started while Redis couldn't be reached.
    /// </summary>
    internal async Task SweepAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _state) == Unsupported || _running.IsEmpty || Redis is not { } redis)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            foreach (var server in Servers(redis, connected: true))
            {
                try
                {
                    var users = ((string?[]?)await server.ExecuteAsync("ACL", "USERS").WaitAsync(cancellationToken) ?? []).ToHashSet(StringComparer.Ordinal);
                    foreach (var user in _running.Values.Where(u => !users.Contains(u.Name)))
                    {
                        await SetAsync(server, user).WaitAsync(cancellationToken);
                        Interlocked.CompareExchange(ref _state, Supported, Unknown);
                        LogMadeAgain(user.Name, Name(server));
                    }
                }
                catch (Exception ex) when (NotSupported(ex) is { } reason && MarkUnsupported(Name(server), ex, reason))
                {
                    return;
                }
                catch (Exception ex) when (ex is RedisException or TimeoutException)
                {
                    LogSweepFailed(ex, Name(server));
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Takes Redis for one without tenants' users, unless users were made on it already (a node answering otherwise then is a
    /// failure on that node). Said once; tenants started meanwhile as their own users (Redis couldn't be reached) are named,
    /// as they can't sign in until they start again.
    /// </summary>
    /// <returns>Whether Redis is taken for one without users.</returns>
    private bool MarkUnsupported(string endPoint, Exception? exception, string reason)
    {
        var was = Interlocked.CompareExchange(ref _state, Unsupported, Unknown);
        if (was == Unknown)
        {
            LogUnsupported(exception, endPoint, reason);
            var stranded = _running.Values.Select(u => u.Name).Order(StringComparer.Ordinal).ToList();
            _running.Clear();
            if (stranded.Count > 0)
            {
                LogStranded(string.Join(", ", stranded));
            }
        }

        return was != Supported;
    }

    /// <summary>The Redis nodes the server's connection knows (with <paramref name="connected"/>, those it reaches now); not Sentinels.</summary>
    private static List<IServer> Servers(IConnectionMultiplexer redis, bool connected) =>
        redis.GetServers().Where(s => (s.IsConnected || !connected) && s.ServerType != ServerType.Sentinel).ToList();

    private static string Name(IServer server) => server.EndPoint.ToString() ?? "";

    /// <summary>
    /// One command, the whole user: <c>reset</c> first, so whatever was set by hand goes. The password goes as its SHA-256
    /// (<c>#</c>), never itself.
    /// </summary>
    private static Task<RedisResult> SetAsync(IServer server, RedisUser user) =>
        server.ExecuteAsync("ACL", ["SETUSER", user.Name, "reset", "on", "#" + user.PasswordHash, "resetchannels", "&" + user.Channel, "&" + ConfigurationChannel(user.Channel), .. Commands]);

    /// <summary>Whether <paramref name="exception"/> says the node can't answer now (rather than refusing): left to the sweep.</summary>
    internal static bool Unavailable(Exception exception) => exception switch
    {
        RedisConnectionException or TimeoutException => true,
        RedisServerException e => e.Message.StartsWith("LOADING", StringComparison.Ordinal) || e.Message.StartsWith("MASTERDOWN", StringComparison.Ordinal),
        _ => false,
    };

    /// <summary>Why <paramref name="exception"/> says Redis won't make users at all (rather than failing to now), or null.</summary>
    internal static string? NotSupported(Exception exception) => exception switch
    {
        // By the messages: the client's error kinds are guesses (it takes the 6.0 syntax error for an unknown command).
        // The client was told not to send it (a command map in Cluster:Redis).
        RedisCommandException => "the command is turned off in Cluster:Redis",
        RedisServerException e when e.Message.StartsWith("NOPERM", StringComparison.Ordinal) => "the server's Redis user may not run ACL",
        RedisServerException e when e.Message.StartsWith("ERR unknown command", StringComparison.OrdinalIgnoreCase) => "this Redis has no ACL command",
        // Redis 6.0 has ACLs but no channel rules, which are what keeps tenants apart.
        RedisServerException e when e.Message.Contains("Error in ACL SETUSER modifier 'resetchannels'", StringComparison.Ordinal)
            || e.Message.Contains("Error in ACL SETUSER modifier '&", StringComparison.Ordinal) => "this Redis has no channel rules (6.2 and later have)",
        _ => null,
    };

    /// <summary>The tenant's user: named as its databases, its password derived as theirs are (kept as its hash), with its channel only.</summary>
    private RedisUser UserOf(Tenant tenant, ClusterOptions cluster) => new(
        tenant.DatabaseName,
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(storage.RedisPasswordOf(tenant)))),
        // As the client names it on the wire: after the channel prefix of Cluster:Redis, if it has one.
        ConfigurationOptions.Parse(cluster.Redis!).ChannelPrefix + cluster.TenantChannel(tenant.Id));

    /// <summary>
    /// The configuration channel of the tenant's clients, next to its own: the client subscribes to one as it connects (and with
    /// none it can't tell the primary from replicas steadily, sending publishes where the other nodes' subscriptions aren't).
    /// Of its own, so a tenant reaches only its own clients through it, never the server's or another tenant's.
    /// </summary>
    internal static string ConfigurationChannel(string channel) => channel + ":config";

    /// <summary>
    /// <c>Cluster:Redis</c> as the tenant's user, without what of the client's it may not run, so it doesn't fill Redis's ACL log
    /// with refusals: its tie-breaker key, its library (<c>CLIENT SETINFO</c>, which Redis 7.0 doesn't have, so it can't be
    /// granted there), <c>CONFIG</c> and <c>INFO</c>, which it asks again every minute (it tells the primary from replicas by
    /// <c>HELLO</c> and <c>ROLE</c>); its configuration channel is the tenant's own. Appended as text: the client's own string
    /// leaves empty values out.
    /// </summary>
    /// <param name="channel">The tenant's channel as the server names it: the client puts the channel prefix before it, and before this one.</param>
    internal static string ConnectionString(string redis, string user, string password, string channel)
    {
        var options = ConfigurationOptions.Parse(redis);
        options.User = user;
        options.Password = password;
        options.ConfigurationChannel = ConfigurationChannel(channel);
        return options.ToString(includePassword: true) + ",tiebreaker=,setlib=false,$CONFIG=,$INFO=";
    }

    private sealed record RedisUser(string Name, string PasswordHash, string Channel);

    public override void Dispose()
    {
        _gate.Dispose();
        base.Dispose();
    }

    [LoggerMessage(LogLevel.Warning,
        "Tenants' own Redis users (Tenants:DatabaseUsers) can't be made on {EndPoint}: {Reason}. Tenants' live tail between nodes signs in with the server's credentials (Cluster:Redis). "
        + "They need Redis 6.2 or later, not through Sentinel, and the server's Redis user allowed ACL SETUSER, DELUSER and USERS; or set Tenants:DatabaseUsers:Redis to false")]
    private partial void LogUnsupported(Exception? exception, string endPoint, string reason);

    [LoggerMessage(LogLevel.Warning,
        "Tenants started while Redis couldn't be reached sign in to it as their own users, which it doesn't have: their live tail between nodes is off until they start again "
        + "(restart this node, or disable and enable them): {Users}")]
    private partial void LogStranded(string users);

    [LoggerMessage(LogLevel.Warning, "The Redis user {User} of a deleted tenant may be left on {EndPoint}, which couldn't be reached or refused: drop it there with ACL DELUSER")]
    private partial void LogDropFailed(Exception? exception, string user, string endPoint);

    [LoggerMessage(LogLevel.Warning, "The tenant's Redis user {User} couldn't be made on {EndPoint}, which couldn't answer now (lost, loading or slow): it is made there once it answers")]
    private partial void LogSkipped(Exception exception, string user, string endPoint);

    [LoggerMessage(LogLevel.Information, "Made the tenant's Redis user {User} on {EndPoint}, which didn't have it")]
    private partial void LogMadeAgain(string user, string endPoint);

    [LoggerMessage(LogLevel.Warning, "Couldn't check tenants' Redis users on {EndPoint}")]
    private partial void LogSweepFailed(Exception exception, string endPoint);

    [LoggerMessage(LogLevel.Warning, "Couldn't check tenants' Redis users; trying again in 10 seconds")]
    private partial void LogSweepCrashed(Exception exception);
}
