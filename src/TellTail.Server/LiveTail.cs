using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Threading.Channels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using TellTail.Core.Access;
using TellTail.Core.Events;
using TellTail.Data.Access;
using TellTail.Data.ApiKeys;
using TellTail.Data.Users;
using TellTail.Query;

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

    /// <summary>
    /// Most live tails one user (all their sessions and access tokens) or one API key holds across its connections, so a
    /// single client can't take every <see cref="MaxSubscriptions"/> slot.
    /// </summary>
    public int MaxSubscriptionsPerClient { get; set; } = 25;
}

/// <summary>
/// One message to a live tail subscriber: newly committed events (those matching its filter), and how many committed
/// events were dropped for it since the previous message because it fell behind. Drops happen before its filter (but
/// after an access policy's: only events the subscriber may read are counted), so with a filter they are an upper bound
/// on the matching events missed.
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

    /// <summary>
    /// Starts buffering committed events for <paramref name="owner"/> (a connection) of <paramref name="client"/> (a user
    /// or API key; null when sign-in is off); dispose to stop. Reads return only the events <paramref name="filter"/>
    /// accepts (all if null). Only events <paramref name="admit"/> accepts (an access policy's filter, #181) reach its buffer,
    /// so drops count only those; it runs on the subscription's own task, so a slow one ends that tail, never slows ingest.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The owner already has <see cref="MaxPerConnection"/> subscriptions, the client <see cref="LiveTailOptions.MaxSubscriptionsPerClient"/>,
    /// or the server <see cref="LiveTailOptions.MaxSubscriptions"/>.
    /// </exception>
    public LiveTailSubscription Subscribe(string owner, Func<LogEvent, bool>? filter = null, string? client = null, Func<LogEvent, bool>? admit = null)
    {
        var subscription = new LiveTailSubscription(this, owner, client, options.Value.BufferSize, filter, admit);
        lock (_gate)
        {
            if (_subscriptions.Count(s => s.Owner == owner) >= MaxPerConnection)
            {
                throw new InvalidOperationException($"At most {MaxPerConnection} live tails per connection.");
            }

            if (client is not null && _subscriptions.Count(s => s.Client == client) >= options.Value.MaxSubscriptionsPerClient)
            {
                throw new InvalidOperationException(
                    $"At most {options.Value.MaxSubscriptionsPerClient} live tails per user or API key; close one and try again.");
            }

            if (_subscriptions.Length >= options.Value.MaxSubscriptions)
            {
                throw new InvalidOperationException("Too many live tails are open on this server; try again later.");
            }

            _subscriptions = [.. _subscriptions, subscription];
        }

        subscription.Start();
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
/// are dropped (and counted). The filter runs on the reader's side, outside the lock, so it never slows ingest; the
/// buffer and the drop count are in committed events, before filtering. An access policy's filter (admit) runs between
/// the two, on a task of the subscription's own, so a restricted subscriber's buffer and drops hold only what it may read:
/// drops never count others. Events it hasn't been run on yet can't be dropped (the count would tell of events the
/// subscriber may not read), so a subscription more than <see cref="MaxUnadmitted"/> events behind on it ends instead.
/// </summary>
public sealed class LiveTailSubscription : IDisposable
{
    /// <summary>Events a subscription may have waiting for its access policy's filter before a commit ends it.</summary>
    public const int MaxUnadmitted = 100_000;

    private readonly LiveTailBroadcaster _broadcaster;
    private readonly int _capacity;
    private readonly Func<LogEvent, bool>? _filter;
    private readonly Func<LogEvent, bool>? _admit;
    private readonly Lock _gate = new();
    private readonly Queue<IReadOnlyList<LogEvent>> _batches = new();
    private readonly Channel<bool> _signal = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });

    // Events already taken (or dropped) from the head batch, events held, events dropped since the last read.
    private int _headOffset;
    private int _count;
    private long _dropped;

    // Commits waiting for admit (none without one), the events in them, and whether the subscription ended.
    private readonly Channel<IReadOnlyList<LogEvent>>? _unadmitted;
    private int _unadmittedCount;
    private volatile bool _ended;

    internal LiveTailSubscription(
        LiveTailBroadcaster broadcaster, string owner, string? client, int capacity, Func<LogEvent, bool>? filter, Func<LogEvent, bool>? admit)
    {
        _broadcaster = broadcaster;
        _capacity = capacity;
        _filter = filter;
        _admit = admit;
        _unadmitted = admit is null ? null : Channel.CreateUnbounded<IReadOnlyList<LogEvent>>(new() { SingleReader = true });
        Owner = owner;
        Client = client;
    }

    public string Owner { get; }

    /// <summary>The user or API key the subscription counts against, or null.</summary>
    public string? Client { get; }

    /// <summary>Starts running admit on the commits offered (nothing to do without one).</summary>
    internal void Start()
    {
        if (_unadmitted is not null)
        {
            _ = Task.Run(AdmitAsync);
        }
    }

    /// <summary>Takes a commit, on the writer's loop.</summary>
    internal void Offer(IReadOnlyList<LogEvent> events)
    {
        if (_unadmitted is null)
        {
            Buffer(events);
            return;
        }

        if (_ended || events.Count == 0)
        {
            return;
        }

        if (Volatile.Read(ref _unadmittedCount) > MaxUnadmitted)
        {
            End(new LiveTailBehindException());
            return;
        }

        Interlocked.Add(ref _unadmittedCount, events.Count);
        _unadmitted.Writer.TryWrite(events);
    }

    // Buffers the events admit accepts, commit by commit, until the subscription ends.
    private async Task AdmitAsync()
    {
        try
        {
            await foreach (var events in _unadmitted!.Reader.ReadAllAsync())
            {
                // The commit in hand doesn't count as waiting: one larger than MaxUnadmitted ends no tail that keeps up.
                Interlocked.Add(ref _unadmittedCount, -events.Count);
                var admitted = Admitted(events);
                if (_ended)
                {
                    return;
                }

                Buffer(admitted);
            }
        }
        catch (Exception ex)
        {
            // Never an event let through undecided: the tail ends (and its reader reports it).
            End(ex);
        }
    }

    // No more events: the reader gets the error once it has read what is buffered.
    private void End(Exception? error)
    {
        _ended = true;
        _unadmitted?.Writer.TryComplete();
        _signal.Writer.TryComplete(error);
    }

    private void Buffer(IReadOnlyList<LogEvent> events)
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

    // The events admit accepts: the same list when it accepts them all (each tested once).
    private IReadOnlyList<LogEvent> Admitted(IReadOnlyList<LogEvent> events)
    {
        List<LogEvent>? kept = null;
        for (var i = 0; i < events.Count; i++)
        {
            if (_ended)
            {
                return [];
            }

            if (_admit!(events[i]))
            {
                kept?.Add(events[i]);
            }
            else
            {
                kept ??= [.. events.Take(i)];
            }
        }

        return kept ?? events;
    }

    /// <summary>
    /// Waits for matching events (or drops), then returns up to <paramref name="max"/> of them with the drop count
    /// since the last call. Reads at most <paramref name="max"/> buffered events per message, so a message may hold
    /// fewer matches than that.
    /// </summary>
    /// <exception cref="LiveTailBehindException">The subscription ended: its access policy's filter fell too far behind.</exception>
    public async Task<LiveTailBatch> ReadAsync(int max, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Take(max) is { } taken)
            {
                if (_filter is not null)
                {
                    taken.Events.RemoveAll(e => !_filter(e));
                }

                if (taken.Events.Count > 0 || taken.Dropped > 0)
                {
                    return new(taken.Events, taken.Dropped);
                }

                // Nothing matched: read on.
                continue;
            }

            if (!await _signal.Reader.WaitToReadAsync(cancellationToken))
            {
                return LiveTailBatch.Empty;
            }

            _signal.Reader.TryRead(out _);
        }
    }

    // Takes up to max buffered events and the drop count; null if there are neither.
    private (List<LogEvent> Events, long Dropped)? Take(int max)
    {
        lock (_gate)
        {
            if (_count == 0 && _dropped == 0)
            {
                return null;
            }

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
            return (events, dropped);
        }
    }

    public void Dispose()
    {
        _broadcaster.Remove(this);
        End(null);
    }
}

/// <summary>A subscription ended because its access policy's filter couldn't keep up with the events committed.</summary>
public sealed class LiveTailBehindException() : Exception(
    "Live tail stopped: checking events against your access policy couldn't keep up with how fast they arrive. Start it again, or ask an administrator for a simpler policy filter.");

/// <summary>
/// SignalR hub at <see cref="Path"/>: <c>Tail(filter, signals)</c> streams <see cref="LiveTailBatch"/>es of newly
/// committed events matching the TQL filter AND the selected signals' filters (ids; unknown ones ignored; all events if
/// neither; first an empty batch once subscribed) until the client cancels the stream or disconnects. An invalid filter
/// or a <c>select</c> query fails the stream before it starts. A signed-in user (cookie or access token) or an API key
/// with read permission (<see cref="UserAuthentication.ReadPolicy"/>). Under an access policy (#181) a stream gets only
/// the events the caller's scope lets them read, without its hidden attributes, and a filter reading one fails it; a
/// change to the caller's scope (a policy, their role) ends the connection at the next re-check.
/// </summary>
[Authorize(Policy = UserAuthentication.ReadPolicy)]
public sealed class TailHub(
    LiveTailBroadcaster broadcaster,
    StoreReads reads,
    IServiceScopeFactory scopes,
    IOptions<LiveTailOptions> options,
    IOptions<AuthOptions> auth,
    TimeProvider time,
    ILogger<TailHub> logger) : Hub
{
    public const string Path = "/hubs/tail";

    // Case mapping failures already logged (hubs are created per call; a failed read is reported to every caller).
    private static readonly ConditionalWeakTable<Exception, object> s_loggedCaseMappingErrors = [];

    public override Task OnConnectedAsync()
    {
        Context.Items[typeof(SignInCheck)] = new SignInCheck { At = time.GetTimestamp() };
        return base.OnConnectedAsync();
    }

    public async IAsyncEnumerable<LiveTailBatch> Tail(
        string? filter, int[]? signals, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // A new stream on an open connection (a new filter) can't put off the connection's re-check. Each stream then
        // re-checks on its own clock, started from the connection's, so its own scope is compared at its re-check: one
        // stream's re-check never stands in for another's.
        var connection = (SignInCheck)Context.Items[typeof(SignInCheck)]!;
        if (!await SignInHoldsAsync(connection, null, null))
        {
            Context.Abort();
            yield break;
        }

        var check = new SignInCheck { At = Volatile.Read(ref connection.At) };
        var access = await ScopeAsync(Context.User, cancellationToken);
        var (predicate, admit) = await CompileFilterAsync(filter, signals ?? [], access, cancellationToken);
        LiveTailSubscription subscription;
        try
        {
            subscription = broadcaster.Subscribe(Context.ConnectionId, predicate, ClientOf(Context.User), admit);
        }
        catch (InvalidOperationException ex)
        {
            throw new HubException(ex.Message);
        }

        using (subscription)
        {
            yield return LiveTailBatch.Empty;
            while (true)
            {
                // Wait no longer than the next re-check is due, so it runs even while nothing matches (nothing to send).
                var interval = options.Value.RecheckInterval;
                var due = interval - time.GetElapsedTime(Volatile.Read(ref check.At));
                var min = interval > TimeSpan.Zero ? 0 : IdleRecheckWait.Ticks;
                var batch = await ReadAsync(subscription, Math.Clamp(due.Ticks, min, MaxRecheckWait.Ticks), cancellationToken);
                if (!await SignInHoldsAsync(check, access, connection))
                {
                    Context.Abort();
                    yield break;
                }

                if (batch is not null)
                {
                    yield return access.IsRestricted ? batch with { Events = access.Strip(batch.Events) } : batch;
                }
            }
        }
    }

    // Who a subscription counts against for MaxSubscriptionsPerClient: the user (cookie or token) or the API key; none with sign-in off.
    private static string? ClientOf(ClaimsPrincipal? user) =>
        user is null ? null
        : user.GetRole() is not null && user.FindFirstValue(ClaimTypes.NameIdentifier) is { } id ? $"user:{id}"
        : ApiKeyAuthentication.GetApiKeyId(user) is { } key ? $"key:{key.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
        : null;

    // When a connection's (or a stream's) sign-in was last checked.
    private sealed class SignInCheck
    {
        public long At;
    }

    // The cookie, token or key was checked when the connection opened; re-check once RecheckInterval has passed so a disabled or
    // deleted user, one whose sessions or token were ended, one who lost the Viewer role, or a revoked key stops receiving events. (Expiry:
    // CloseOnAuthenticationExpiration.)
    // With a stream's scope (access), it must also be the caller's still: a stream never goes on under a policy changed since.
    // A stream's re-check also counts for its connection's clock (a new stream gets its own scope as it starts).
    private async Task<bool> SignInHoldsAsync(SignInCheck check, AccessScope? access, SignInCheck? connection)
    {
        if (time.GetElapsedTime(Volatile.Read(ref check.At)) < options.Value.RecheckInterval)
        {
            return true;
        }

        if (!await IsStillAllowedAsync(Context.User))
        {
            return false;
        }

        if (access is not null && (await TryScopeAsync(Context.User))?.Key != access.Key)
        {
            return false;
        }

        var now = time.GetTimestamp();
        Volatile.Write(ref check.At, now);
        if (connection is not null)
        {
            Volatile.Write(ref connection.At, now);
        }

        return true;
    }

    // The wait between re-checks while nothing is sent with RecheckInterval zero (which re-checks before every message),
    // and the longest one timer takes (a timer can't wait 50 days; a longer interval just wakes up idle now and then).
    private static readonly TimeSpan IdleRecheckWait = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxRecheckWait = TimeSpan.FromDays(1);

    // The next batch, or null once wait (ticks) has passed without one.
    private async Task<LiveTailBatch?> ReadAsync(LiveTailSubscription subscription, long wait, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromTicks(wait), time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            return await subscription.ReadAsync(options.Value.MaxBatch, linked.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (LiveTailBehindException ex)
        {
            throw new HubException(ex.Message);
        }
    }

    // The caller's access scope, as stored now (a fresh scope: the hub's lives as long as the stream), with the user's role
    // as stored now too: the connection's principal keeps the role it signed in with, so a role changed since (a Viewer
    // under a policy now) would otherwise go on reading as before.
    private async Task<AccessScope> ScopeAsync(ClaimsPrincipal? user, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        try
        {
            var access = await AccessControl.ResolveAsync(
                user ?? new ClaimsPrincipal(), scope.ServiceProvider.GetRequiredService<AccessPolicyService>(), auth.Value.Enabled, cancellationToken,
                storedRole: true);
            access.Demand(AccessNeed.Scoped);
            return access;
        }
        catch (AccessDeniedException ex)
        {
            throw new HubException(ex.Message);
        }
    }

    // ScopeAsync for a re-check: null when it is refused now.
    private async Task<AccessScope?> TryScopeAsync(ClaimsPrincipal? user)
    {
        try
        {
            return await ScopeAsync(user, CancellationToken.None);
        }
        catch (HubException)
        {
            return null;
        }
    }

    // Compiled once per subscription; they then run on every committed event (neither on the writer's loop).
    // The caller's filter (with the signals'), and the scope's (admit: what the caller may read; strict, so an event a
    // regular expression of the policy can't be decided on isn't let through).
    private async Task<(Func<LogEvent, bool>? Filter, Func<LogEvent, bool>? Admit)> CompileFilterAsync(
        string? filter, int[] signals, AccessScope access, CancellationToken cancellationToken)
    {
        // Read now, from the shared store, as the search endpoints read them: computed fields (as they are when the
        // subscription starts) and the signals' filters.
        await using var scope = scopes.CreateAsyncScope();
        var signalService = scope.ServiceProvider.GetRequiredService<SignalService>();
        var computed = await signalService.ComputedFieldsAsync(cancellationToken);
        Predicate? predicate = null;
        if (!string.IsNullOrWhiteSpace(filter))
        {
            if (TqlParser.IsAggregate(filter))
            {
                throw new HubException("Live mode shows events, so it takes a filter, not a select or piped query.");
            }

            try
            {
                predicate = TqlParser.Parse(filter, computed: computed);
                access.CheckReads(predicate);
            }
            catch (TqlException ex)
            {
                throw new HubException($"Invalid filter: {ex.Message}");
            }
        }

        var ids = signals.Distinct().ToArray();
        if (ids.Length > SignalService.MaxSelected)
        {
            throw new HubException(SignalService.InvalidIdsMessage);
        }

        if (ids.Length > 0)
        {
            var (combined, error, _) = await signalService.CombineAsync(ids, predicate, computed, cancellationToken: cancellationToken);
            predicate = error is null ? combined : throw new HubException(error);
            try
            {
                access.CheckReads(predicate);
            }
            catch (TqlException ex)
            {
                throw new HubException($"A chosen signal can't be used: {ex.Message}");
            }
        }

        if (predicate is null && access.EventFilter is null)
        {
            return (null, null);
        }

        // ci_contains, lower() and upper() change case as the store does, so live tail matches what a search matches;
        // other filters don't need the store's mapping (reading it may fail).
        CaseMapping? caseMapping = null;
        try
        {
            if ((predicate is not null && EventPredicate.ChangesCase(predicate)) || (access.EventFilter is { } scoped && EventPredicate.ChangesCase(scoped)))
            {
                caseMapping = await reads.Events.CaseMappingAsync(cancellationToken);
            }
        }
        catch (InvalidOperationException ex)
        {
            // The store's message may name its server: logged, not shown. A failed read is reported to every caller for a
            // while: logged once.
            if (s_loggedCaseMappingErrors.TryAdd(ex, ex))
            {
                logger.LogError(ex, "Live tail couldn't read how the event store changes case");
            }

            throw new HubException("Couldn't read how the event store lower-cases text (for ci_contains, lower() and upper()); the server log has the details.");
        }

        return (
            predicate is null ? null : EventPredicate.Compile(predicate, caseMapping, time),
            access.EventFilter is null ? null : EventPredicate.CompileStrict(access.EventFilter, caseMapping, time));
    }

    // A read API key must still be active with read permission; a user (cookie or access token) still enabled with the
    // same security stamp and the Viewer role, and an access token still unrevoked.
    private async Task<bool> IsStillAllowedAsync(ClaimsPrincipal? user)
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
        if (user.GetRole() is null && ApiKeyAuthentication.GetApiKeyId(user) is { } keyId)
        {
            return await scope.ServiceProvider.GetRequiredService<ApiKeyService>().IsActiveAsync(keyId, ApiKeyPermissions.Read);
        }

        if (user.GetAccessTokenId() is { } tokenId && !await scope.ServiceProvider.GetRequiredService<UserAccessTokenService>().IsActiveAsync(tokenId))
        {
            return false;
        }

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
            .Validate(o => o.BufferSize > 0 && o.MaxBatch > 0 && o.MaxSubscriptions > 0 && o.MaxSubscriptionsPerClient > 0 && o.RecheckInterval >= TimeSpan.Zero,
                "LiveTail: BufferSize, MaxBatch, MaxSubscriptions and MaxSubscriptionsPerClient must be positive, RecheckInterval not negative.")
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
        app.MapHub<TailHub>(TailHub.Path, o => o.CloseOnAuthenticationExpiration = true).WithDataAccess(DataAccess.Scoped).Add(endpoint =>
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
