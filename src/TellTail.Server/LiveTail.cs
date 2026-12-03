using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Threading.Channels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using TellTail.Core.Events;
using TellTail.Data.Users;

namespace TellTail.Server;

/// <summary>Live tail settings, bound from the <c>LiveTail</c> configuration section.</summary>
public sealed class LiveTailOptions
{
    public const string SectionName = "LiveTail";

    /// <summary>Events held per subscriber waiting to be sent; once full, the oldest are dropped (and counted) for that subscriber only.</summary>
    public int BufferSize { get; set; } = 1_000;

    /// <summary>Most events in one message to a subscriber.</summary>
    public int MaxBatch { get; set; } = 500;

    /// <summary>How long a subscriber's sign-in is trusted before it is checked again (disabled or deleted users, and lost roles, stop receiving).</summary>
    public TimeSpan RecheckInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Most live tails across all connections; bounds the work each commit does for subscribers.</summary>
    public int MaxSubscriptions { get; set; } = 100;
}

/// <summary>
/// One message to a live tail subscriber: newly committed events, and how many were dropped for it since the previous
/// message because it fell behind.
/// </summary>
public sealed record LiveTailBatch(IReadOnlyList<LogEvent> Events, long Dropped)
{
    public static LiveTailBatch Empty { get; } = new([], 0);
}

/// <summary>
/// Fans committed events out to live tail subscribers (in-process). Called on the batch writer's loop, so it never
/// waits: each subscriber has its own bounded buffer, and a subscriber that can't keep up loses events (counted)
/// instead of slowing ingest or growing memory. Another node's events (scaled mode) can be fed in the same way.
/// </summary>
public sealed class LiveTailBroadcaster(IOptions<LiveTailOptions> options) : ICommittedEventsListener
{
    /// <summary>Most concurrent tails on one hub connection.</summary>
    public const int MaxPerConnection = 4;

    private readonly Lock _gate = new();

    // Copy-on-write so the writer's loop reads it without locking.
    private LiveTailSubscription[] _subscriptions = [];

    public int Count => Volatile.Read(ref _subscriptions).Length;

    /// <summary>Starts buffering committed events for <paramref name="owner"/> (a connection); dispose to stop.</summary>
    /// <exception cref="InvalidOperationException">
    /// The owner already has <see cref="MaxPerConnection"/> subscriptions, or the server has <see cref="LiveTailOptions.MaxSubscriptions"/>.
    /// </exception>
    public LiveTailSubscription Subscribe(string owner)
    {
        var subscription = new LiveTailSubscription(this, owner, options.Value.BufferSize);
        lock (_gate)
        {
            if (_subscriptions.Count(s => s.Owner == owner) >= MaxPerConnection)
            {
                throw new InvalidOperationException($"At most {MaxPerConnection} live tails per connection.");
            }

            if (_subscriptions.Length >= options.Value.MaxSubscriptions)
            {
                throw new InvalidOperationException("Too many live tails are open on this server; try again later.");
            }

            _subscriptions = [.. _subscriptions, subscription];
        }

        return subscription;
    }

    public void OnCommitted(IReadOnlyList<LogEvent> events)
    {
        foreach (var subscription in Volatile.Read(ref _subscriptions))
        {
            subscription.Offer(events);
        }
    }

    internal void Remove(LiveTailSubscription subscription)
    {
        lock (_gate)
        {
            _subscriptions = [.. _subscriptions.Where(s => s != subscription)];
        }
    }
}

/// <summary>
/// A subscriber's bounded buffer of committed events. Offering a commit is O(1) (the batch is queued by reference),
/// so subscribers add almost nothing to the ingest loop; once more than <c>capacity</c> events are held, the oldest
/// are dropped (and counted). The place to apply a per-subscriber filter.
/// </summary>
public sealed class LiveTailSubscription : IDisposable
{
    private readonly LiveTailBroadcaster _broadcaster;
    private readonly int _capacity;
    private readonly Lock _gate = new();
    private readonly Queue<IReadOnlyList<LogEvent>> _batches = new();
    private readonly Channel<bool> _signal = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });

    // Events already taken (or dropped) from the head batch, events held, events dropped since the last read.
    private int _headOffset;
    private int _count;
    private long _dropped;

    internal LiveTailSubscription(LiveTailBroadcaster broadcaster, string owner, int capacity)
    {
        _broadcaster = broadcaster;
        _capacity = capacity;
        Owner = owner;
    }

    public string Owner { get; }

    internal void Offer(IReadOnlyList<LogEvent> events)
    {
        if (events.Count == 0)
        {
            return;
        }

        lock (_gate)
        {
            _batches.Enqueue(events);
            _count += events.Count;
            // Dropping the oldest keeps a lagging subscriber on the newest events.
            while (_count > _capacity)
            {
                var head = _batches.Peek();
                var excess = _count - _capacity;
                var left = head.Count - _headOffset;
                if (left <= excess)
                {
                    _batches.Dequeue();
                    _headOffset = 0;
                    _count -= left;
                    _dropped += left;
                }
                else
                {
                    _headOffset += excess;
                    _count -= excess;
                    _dropped += excess;
                }
            }
        }

        _signal.Writer.TryWrite(true);
    }

    /// <summary>Waits for events, then returns up to <paramref name="max"/> of them with the drop count since the last call.</summary>
    public async Task<LiveTailBatch> ReadAsync(int max, CancellationToken cancellationToken)
    {
        while (true)
        {
            lock (_gate)
            {
                if (_count > 0 || _dropped > 0)
                {
                    var events = new List<LogEvent>(Math.Min(max, _count));
                    while (events.Count < max && _batches.TryPeek(out var head))
                    {
                        var take = Math.Min(max - events.Count, head.Count - _headOffset);
                        for (var i = 0; i < take; i++)
                        {
                            events.Add(head[_headOffset + i]);
                        }

                        _headOffset += take;
                        _count -= take;
                        if (_headOffset == head.Count)
                        {
                            _batches.Dequeue();
                            _headOffset = 0;
                        }
                    }

                    if (_count > 0)
                    {
                        _signal.Writer.TryWrite(true);
                    }

                    var dropped = _dropped;
                    _dropped = 0;
                    return new(events, dropped);
                }
            }

            if (!await _signal.Reader.WaitToReadAsync(cancellationToken))
            {
                return LiveTailBatch.Empty;
            }

            _signal.Reader.TryRead(out _);
        }
    }

    public void Dispose()
    {
        _broadcaster.Remove(this);
        _signal.Writer.TryComplete();
    }
}

/// <summary>
/// SignalR hub at <see cref="Path"/>: <c>Tail</c> streams <see cref="LiveTailBatch"/>es of newly committed events
/// (first an empty one once subscribed) until the client cancels the stream or disconnects. Viewer cookie only.
/// </summary>
[Authorize(Policy = UserAuthentication.ViewerPolicy)]
public sealed class TailHub(
    LiveTailBroadcaster broadcaster,
    IServiceScopeFactory scopes,
    IOptions<LiveTailOptions> options,
    IOptions<AuthOptions> auth,
    TimeProvider time) : Hub
{
    public const string Path = "/hubs/tail";

    public async IAsyncEnumerable<LiveTailBatch> Tail([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        LiveTailSubscription subscription;
        try
        {
            subscription = broadcaster.Subscribe(Context.ConnectionId);
        }
        catch (InvalidOperationException ex)
        {
            throw new HubException(ex.Message);
        }

        using (subscription)
        {
            yield return LiveTailBatch.Empty;
            var checkedAt = time.GetTimestamp();
            while (true)
            {
                var batch = await subscription.ReadAsync(options.Value.MaxBatch, cancellationToken);

                // The cookie was checked when the connection opened; re-check before sending more so a disabled or
                // deleted user, or one who lost the Viewer role, stops receiving events. (Expiry: CloseOnAuthenticationExpiration.)
                if (time.GetElapsedTime(checkedAt) >= options.Value.RecheckInterval)
                {
                    if (!await IsStillViewerAsync(Context.User))
                    {
                        Context.Abort();
                        yield break;
                    }

                    checkedAt = time.GetTimestamp();
                }

                yield return batch;
            }
        }
    }

    private async Task<bool> IsStillViewerAsync(ClaimsPrincipal? user)
    {
        if (!auth.Value.Enabled)
        {
            return true;
        }

        if (user is null)
        {
            return false;
        }

        // A fresh scope: the hub's lives as long as the stream, and its context would serve a cached user.
        await using var scope = scopes.CreateAsyncScope();
        var signIn = scope.ServiceProvider.GetRequiredService<SignInManager<TellTailUser>>();
        if (await signIn.ValidateSecurityStampAsync(user) is not { } current)
        {
            return false;
        }

        var roles = await signIn.UserManager.GetRolesAsync(current);
        return roles.Any(Role.AtLeast(Role.Viewer).Contains);
    }
}

public static class LiveTail
{
    public static IHostApplicationBuilder AddLiveTail(this IHostApplicationBuilder builder)
    {
        builder.Services.AddOptions<LiveTailOptions>()
            .BindConfiguration(LiveTailOptions.SectionName)
            .Validate(o => o.BufferSize > 0 && o.MaxBatch > 0 && o.MaxSubscriptions > 0 && o.RecheckInterval >= TimeSpan.Zero,
                "LiveTail: BufferSize, MaxBatch and MaxSubscriptions must be positive, RecheckInterval not negative.")
            .ValidateOnStart();
        builder.Services.AddSingleton<LiveTailBroadcaster>();
        builder.Services.AddSingleton<ICommittedEventsListener>(sp => sp.GetRequiredService<LiveTailBroadcaster>());
        builder.Services.AddSignalR();
        return builder;
    }

    /// <summary>
    /// Maps <see cref="TailHub"/>. Browsers can't add the CSRF header to a WebSocket handshake, so besides the
    /// SameSite=Strict cookie, a request from a browser page (it has an <c>Origin</c>) must come from this host.
    /// </summary>
    public static WebApplication MapLiveTail(this WebApplication app)
    {
        app.MapHub<TailHub>(TailHub.Path, o => o.CloseOnAuthenticationExpiration = true).Add(endpoint =>
        {
            var next = endpoint.RequestDelegate!;
            endpoint.RequestDelegate = http =>
            {
                if (IsSameOrigin(http.Request))
                {
                    return next(http);
                }

                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            };
        });
        return app;
    }

    private static bool IsSameOrigin(HttpRequest request)
    {
        var origin = request.Headers.Origin.ToString();
        return origin.Length == 0
            || (Uri.TryCreate(origin, UriKind.Absolute, out var uri)
                && string.Equals(uri.Authority, request.Host.Value, StringComparison.OrdinalIgnoreCase));
    }
}
