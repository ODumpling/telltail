using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TellTail.Core.Events;
using TellTail.Data;
using TellTail.Ingest;

namespace TellTail.Server;

/// <summary>
/// Forwards the events this node stores to the outputs set up in Settings (<see cref="Data.Forwarding.ForwardingOutput"/>):
/// each committed batch (after ingest filters and redaction: exactly what was stored) is handed off the ingest path,
/// matched against each enabled output's filter and appended to that output's durable queue
/// (<see cref="ForwardingQueue"/>, under <c>&lt;data&gt;/forwarding/&lt;id&gt;</c>), which a sender per output POSTs from,
/// retrying failures with back-off.
/// </summary>
/// <remarks>
/// <para>
/// Delivery is at-least-once once an event is in its output's queue: it is removed only once the output accepted it, and a
/// crash may send some again. The hand-off before that is in memory: events committed (stored here) but not yet queued
/// when the process crashes are not forwarded (a normal shutdown queues them first). Ingest never waits: when the hand-off
/// or a queue is full, events are dropped and counted (<see cref="ForwardingMetrics"/>). Spans aren't forwarded.
/// </para>
/// <para>
/// In scaled mode every node forwards the events it ingested itself, from its own queues (partitioned, no coordination).
/// Outputs are read from the metadata store every <see cref="RefreshInterval"/> and at once after a change on this node.
/// A filter that doesn't compile forwards nothing (fails closed: sending unintended events elsewhere is worse than
/// sending none) and is logged once.
/// </para>
/// </remarks>
public sealed partial class EventForwarder : BackgroundService, ICommittedEventsListener
{
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Most committed events waiting in memory to be queued on disk (twice the default ingest queue); beyond it a batch is
    /// dropped and counted (<c>queue_full</c>) for every enabled output, before any output's filter is applied. A batch is
    /// always taken when none is waiting, however large.
    /// </summary>
    internal const int InboxEvents = 100_000;

    private const int MaxEventsPerWrite = 20_000;

    private readonly IServiceScopeFactory _scopes;
    private readonly IngestFilters _filters;
    private readonly ForwardingSender _sender;
    private readonly ForwardingMetrics _metrics;
    private readonly ForwardingOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<EventForwarder> _logger;
    private readonly string _root;
    private readonly Channel<IReadOnlyList<LogEvent>> _inbox = Channel.CreateUnbounded<IReadOnlyList<LogEvent>>(
        new UnboundedChannelOptions { SingleReader = true });

    private readonly ConcurrentDictionary<int, OutputWorker> _workers = new();
    private readonly SemaphoreSlim _reload = new(1, 1);

    /// <summary>Folders of deleted outputs' queues still to delete (a file was in use), with the failed attempts; under <see cref="_reload"/>.</summary>
    private readonly Dictionary<string, int> _pendingDeletes = [];
    private readonly Lock _stopLock = new();
    private long _inboxEvents;
    private volatile OutputWorker[] _enabled = [];
    private volatile bool _loaded;

    /// <summary>Stopping or stopped: reloads start no sender.</summary>
    private volatile bool _stopped;
    private Task? _stopping;

    public EventForwarder(
        IServiceProvider services,
        IServiceScopeFactory scopes,
        IngestFilters filters,
        ForwardingSender sender,
        ForwardingMetrics metrics,
        IOptions<ForwardingOptions> options,
        TimeProvider time,
        ILogger<EventForwarder> logger)
    {
        _scopes = scopes;
        _filters = filters;
        _sender = sender;
        _metrics = metrics;
        _options = options.Value;
        _time = time;
        _logger = logger;
        _root = Path.Combine(EventStorage.ResolveDataPath(services), "forwarding");
        metrics.ObserveQueues(() => _workers.Values.Select(w => w.Observe()));
    }

    /// <summary>Whether this node forwards (<see cref="ForwardingOptions.Enabled"/>).</summary>
    public bool Enabled => _options.Enabled;

    public void OnCommitted(IReadOnlyList<LogEvent> events)
    {
        if (!_options.Enabled || events.Count == 0)
        {
            return;
        }

        // Until the outputs are first read, every batch waits (one may need it).
        var enabled = _enabled;
        if (_loaded && enabled.Length == 0)
        {
            return;
        }

        var waiting = Interlocked.Add(ref _inboxEvents, events.Count);
        if ((waiting > InboxEvents && waiting != events.Count) || !_inbox.Writer.TryWrite(events))
        {
            Interlocked.Add(ref _inboxEvents, -events.Count);

            // Counted before the outputs' filters (testing them here would slow ingest just when it is busiest).
            foreach (var worker in enabled)
            {
                worker.Drop("queue_full", events.Count);
            }
        }
    }

    /// <summary>This node's view of each output's queue and deliveries, by output id.</summary>
    public IReadOnlyDictionary<int, OutputStatus> Status() => _workers.ToDictionary(w => w.Key, w => w.Value.Status());

    /// <summary>Reads the outputs again now (after a change on this node): new ones start, deleted ones' queues are deleted.</summary>
    public async Task ReloadAsync(CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
        {
            return;
        }

        await _reload.WaitAsync(cancellationToken);
        try
        {
            if (_stopped)
            {
                return;
            }

            List<Data.Forwarding.ForwardingOutput> outputs;
            await using (var scope = _scopes.CreateAsyncScope())
            {
                outputs = await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().ForwardingOutputs.AsNoTracking().ToListAsync(cancellationToken);
            }

            var ids = outputs.Select(o => o.Id).ToHashSet();
            foreach (var (id, worker) in _workers)
            {
                if (!ids.Contains(id) && _workers.TryRemove(id, out _))
                {
                    await worker.StopAsync();
                    _pendingDeletes.TryAdd(worker.Queue.Directory, 0);
                }
            }

            if (!_loaded)
            {
                AddOrphans(ids);
            }

            // Once per refresh, never waiting: a folder still in use is tried again at the next.
            DeletePendingQueues();
            foreach (var output in outputs)
            {
                var settings = OutputSettings.From(output);
                if (_workers.TryGetValue(output.Id, out var worker))
                {
                    if (worker.Settings != settings || !worker.FilterExact)
                    {
                        await worker.ConfigureAsync(settings, cancellationToken);
                    }

                    continue;
                }

                if (_pendingDeletes.ContainsKey(QueueDirectory(output.Id)))
                {
                    // An earlier output's queue with the same id isn't deleted yet.
                    continue;
                }

                ForwardingQueue queue;
                try
                {
                    queue = ForwardingQueue.Open(QueueDirectory(output.Id), _options.MaxQueueBytes);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    LogQueueOpenFailed(_logger, ex, output.Name);
                    continue;
                }

                worker = new OutputWorker(this, queue);
                await worker.ConfigureAsync(settings, cancellationToken);
                if (_stopped)
                {
                    // Stopping (waiting for this reload, or out of time): start no sender it won't stop. The queue stays on disk.
                    queue.Dispose();
                    return;
                }

                _workers[output.Id] = worker;
                worker.Start();
            }

            _enabled = [.. _workers.Values.Where(w => w.Settings.Enabled)];
            _loaded = true;
        }
        finally
        {
            _reload.Release();
        }
    }

    /// <summary>Sends one made-up event to the output as given, bypassing its queue and filter.</summary>
    public Task<SendResult> TestAsync(OutputSettings output, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        const string template = "Test event from TellTail forwarding output {Output}";
        var attributes = new Dictionary<string, JsonElement> { ["Output"] = JsonSerializer.SerializeToElement(output.Name) };
        var test = new LogEvent
        {
            Id = Guid.CreateVersion7(now),
            Timestamp = now,
            IngestedAt = now,
            Level = LogLevels.Information,
            MessageTemplate = template,
            Message = MessageTemplates.Render(template, attributes),
            TemplateHash = MessageTemplates.Hash(template),
            Service = "telltail",
            Attributes = attributes,
        };
        return _sender.SendAsync(output, [test], cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            return;
        }

        var refresh = RefreshAsync(stoppingToken);
        try
        {
            await foreach (var first in _inbox.Reader.ReadAllAsync(stoppingToken))
            {
                // Batches wait for the first read of the outputs.
                while (!_loaded)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(100), _time, stoppingToken);
                }

                Write(first);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }

        await refresh;
    }

    /// <summary>
    /// Stops after the batch writer (registered before it), so the last committed batches are queued first. Never throws,
    /// returns once <paramref name="cancellationToken"/> is cancelled (senders still running then end at <see cref="Dispose"/>),
    /// and runs once: a host can be stopped twice at once (its owner's shutdown and the app's own, as under test).
    /// </summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        Task stopping;
        lock (_stopLock)
        {
            stopping = _stopping ??= StopOnceAsync(cancellationToken);
        }

        await stopping.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    /// <summary>Ends every sender and closes the queues; never throws.</summary>
    public override void Dispose()
    {
        _stopped = true;
        foreach (var worker in _workers.Values)
        {
            worker.Abandon();
        }

        base.Dispose();
    }

    private async Task StopOnceAsync(CancellationToken cancellationToken)
    {
        _stopped = true;
        try
        {
            await base.StopAsync(cancellationToken);

            // A reload in progress (after a change on this node) finishes first; one after this starts nothing (_stopped).
            var reloading = false;
            try
            {
                await _reload.WaitAsync(cancellationToken);
                reloading = true;
            }
            catch (OperationCanceledException)
            {
            }

            try
            {
                // Not while the loop still writes (out of time): the inbox has a single reader.
                if (_loaded && ExecuteTask is null or { IsCompleted: true })
                {
                    while (_inbox.Reader.TryRead(out var events))
                    {
                        Write(events);
                    }
                }
            }
            finally
            {
                if (reloading)
                {
                    _reload.Release();
                }
            }

            await Task.WhenAll(_workers.Values.Select(w => w.StopAsync()));
        }
        catch (Exception ex)
        {
            LogStopFailed(_logger, ex);
        }
    }

    private string QueueDirectory(int id) => Path.Combine(_root, id.ToString(CultureInfo.InvariantCulture));

    private async Task RefreshAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ReloadAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LogReloadFailed(_logger, ex);
            }

            try
            {
                await Task.Delay(_loaded ? RefreshInterval : TimeSpan.FromSeconds(1), _time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Queues a batch for each enabled output, more batches with it if they are waiting.</summary>
    private void Write(IReadOnlyList<LogEvent> first)
    {
        var events = first;
        if (_inbox.Reader.TryPeek(out _))
        {
            var all = new List<LogEvent>(first);
            while (all.Count < MaxEventsPerWrite && _inbox.Reader.TryRead(out var more))
            {
                all.AddRange(more);
            }

            events = all;
        }

        try
        {
            var payloads = new byte[]?[events.Count];
            var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
            foreach (var worker in _enabled)
            {
                worker.Enqueue(events, payloads, now);
            }
        }
        finally
        {
            Interlocked.Add(ref _inboxEvents, -events.Count);
        }
    }

    /// <summary>Queues of outputs deleted while this node was down (or on another node) are to be deleted.</summary>
    private void AddOrphans(HashSet<int> ids)
    {
        if (!Directory.Exists(_root))
        {
            return;
        }

        foreach (var directory in Directory.EnumerateDirectories(_root))
        {
            if (int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && !ids.Contains(id))
            {
                _pendingDeletes.TryAdd(directory, 0);
            }
        }
    }

    private void DeletePendingQueues()
    {
        foreach (var (directory, failures) in _pendingDeletes.ToList())
        {
            if (ForwardingQueue.TryDeleteDirectory(directory, out var error))
            {
                _pendingDeletes.Remove(directory);
                continue;
            }

            _pendingDeletes[directory] = failures + 1;
            if (failures == 0)
            {
                LogQueueDeleteFailed(_logger, error!, directory);
            }
        }
    }

    [LoggerMessage(LogLevel.Error, "Forwarding: stopping failed; events not yet queued may not be forwarded")]
    private static partial void LogStopFailed(ILogger logger, Exception exception);

    [LoggerMessage(LogLevel.Warning, "Forwarding: couldn't read the outputs; retrying")]
    private static partial void LogReloadFailed(ILogger logger, Exception exception);

    [LoggerMessage(LogLevel.Error, "Forwarding output {Output}: couldn't open its queue; retrying at the next refresh")]
    private static partial void LogQueueOpenFailed(ILogger logger, Exception exception, string output);

    [LoggerMessage(LogLevel.Warning, "Forwarding: couldn't delete the queue of a deleted output ({Directory}); retrying at each refresh")]
    private static partial void LogQueueDeleteFailed(ILogger logger, Exception exception, string directory);

    [LoggerMessage(LogLevel.Warning, "Forwarding output {Output}: its filter is not valid (error at position {Position}); nothing is forwarded until it is fixed")]
    private static partial void LogInvalidFilter(ILogger logger, string output, int? position);

    [LoggerMessage(LogLevel.Warning, "Forwarding output {Output}: its filter failed on an event ({ExceptionType}); such events are not forwarded")]
    private static partial void LogFilterFailed(ILogger logger, string output, string exceptionType);

    [LoggerMessage(LogLevel.Warning, "Forwarding output {Output}: dropped {Count} events ({Reason})")]
    private static partial void LogDropped(ILogger logger, string output, long count, string reason);

    [LoggerMessage(LogLevel.Error, "Forwarding output {Output}: couldn't queue {Count} events")]
    private static partial void LogQueueWriteFailed(ILogger logger, Exception exception, string output, int count);

    [LoggerMessage(LogLevel.Error, "Forwarding output {Output}: couldn't read its queue")]
    private static partial void LogQueueReadFailed(ILogger logger, Exception exception, string output);

    [LoggerMessage(LogLevel.Warning, "Forwarding output {Output}: request failed ({Error}); retrying in {Delay}")]
    private static partial void LogSendFailed(ILogger logger, string output, string? error, TimeSpan delay);

    [LoggerMessage(LogLevel.Error, "Forwarding output {Output}: sending failed unexpectedly; retrying")]
    private static partial void LogSendLoopFailed(ILogger logger, Exception exception, string output);

    [LoggerMessage(LogLevel.Information, "Forwarding output {Output}: delivering again after {Failures} failed requests")]
    private static partial void LogRecovered(ILogger logger, string output, int failures);

    /// <summary>One output on this node: its settings and compiled filter, its queue and the loop that sends from it.</summary>
    internal sealed class OutputWorker(EventForwarder owner, ForwardingQueue queue)
    {
        private static readonly TimeSpan DropLogInterval = TimeSpan.FromMinutes(1);

        private readonly SemaphoreSlim _wake = new(0, 1);
        private readonly CancellationTokenSource _stop = new();
        private volatile OutputSettings _settings = null!;
        private volatile Filter _filter = Filter.All;
        private CancellationTokenSource _changed = new();
        private Task? _loop;
        private long _sent;
        private long _dropped;
        private long _lastSuccessTicks;
        private volatile ErrorState? _lastError;
        private long _lastDropLogTicks;
        private string? _warnedFilter;

        /// <summary>The compiled filter: <c>Test</c> null with <c>Invalid</c> false forwards every event.</summary>
        private sealed record Filter(Func<LogEvent, bool>? Test, bool Invalid)
        {
            public static readonly Filter All = new(null, false);
        }

        private sealed record ErrorState(string Message, DateTimeOffset At);

        public ForwardingQueue Queue { get; } = queue;

        public OutputSettings Settings => _settings;

        /// <summary>False when the filter changes case but was compiled before the store's case mapping was read.</summary>
        public bool FilterExact { get; private set; } = true;

        private ForwardingOptions Options => owner._options;

        public async Task ConfigureAsync(OutputSettings settings, CancellationToken cancellationToken)
        {
            var filter = Filter.All;
            var exact = true;
            if (!string.IsNullOrEmpty(settings.Filter))
            {
                try
                {
                    var (test, storeCase) = await owner._filters.CompileAsync(settings.Filter, cancellationToken);
                    (filter, exact) = (new Filter(test, false), storeCase);
                }
                catch (Exception ex) when (IngestFilters.IsInvalid(ex))
                {
                    filter = new Filter(null, true);
                    if (_warnedFilter != settings.Filter)
                    {
                        _warnedFilter = settings.Filter;
                        LogInvalidFilter(owner._logger, settings.Name, (ex as Query.TqlException)?.Span.Start);
                    }
                }
            }

            _filter = filter;
            FilterExact = exact;
            var before = _settings;
            _settings = settings;
            if (before is not null && before != settings)
            {
                // A back-off ends early: the change may be the fix.
                // Not disposed: a back-off may be linking to it right now.
                Interlocked.Exchange(ref _changed, new CancellationTokenSource()).Cancel();
                Wake();
            }
        }

        public void Start() => _loop = Task.Run(() => RunAsync(_stop.Token));

        public async Task StopAsync()
        {
            if (!_stop.IsCancellationRequested)
            {
                await _stop.CancelAsync();
            }

            if (_loop is not null)
            {
                try
                {
                    await _loop;
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    LogSendLoopFailed(owner._logger, ex, _settings.Name);
                }
            }

            Queue.Dispose();
        }

        /// <summary>Ends the sender without waiting and closes the queue; never throws.</summary>
        public void Abandon()
        {
            try
            {
                _stop.Cancel();
            }
            catch (AggregateException)
            {
                // A callback failed; the token is cancelled all the same.
            }

            Queue.Dispose();
        }

        public void Drop(string reason, long events)
        {
            if (events <= 0)
            {
                return;
            }

            Interlocked.Add(ref _dropped, events);
            owner._metrics.Dropped(_settings.Name, reason, events);
            var now = owner._time.GetUtcNow().UtcTicks;
            var last = Interlocked.Read(ref _lastDropLogTicks);
            if (now - last >= DropLogInterval.Ticks && Interlocked.CompareExchange(ref _lastDropLogTicks, now, last) == last)
            {
                LogDropped(owner._logger, _settings.Name, events, reason);
            }
        }

        /// <summary>Queues the events the filter matches; <paramref name="payloads"/> holds each event serialized, shared by the outputs.</summary>
        public void Enqueue(IReadOnlyList<LogEvent> events, byte[]?[] payloads, long now)
        {
            var filter = _filter;
            if (filter.Invalid)
            {
                Drop("filter_error", events.Count);
                return;
            }

            var batch = new List<byte[]>(events.Count);
            long filterErrors = 0, tooLarge = 0;
            for (var i = 0; i < events.Count; i++)
            {
                if (filter.Test is { } test)
                {
                    bool matches;
                    try
                    {
                        matches = test(events[i]);
                    }
                    catch (Exception ex)
                    {
                        filterErrors++;
                        if (filterErrors == 1)
                        {
                            LogFilterFailed(owner._logger, _settings.Name, ex.GetType().Name);
                        }

                        continue;
                    }

                    if (!matches)
                    {
                        continue;
                    }
                }

                var payload = payloads[i] ??= ForwardingEncoding.Serialize(events[i]);
                if (payload.Length > ForwardingQueue.MaxRecordBytes)
                {
                    tooLarge++;
                    continue;
                }

                batch.Add(payload);
            }

            Drop("filter_error", filterErrors);
            Drop("error", tooLarge);
            if (batch.Count == 0)
            {
                return;
            }

            try
            {
                Drop("queue_full", Queue.Append(batch, now));
            }
            catch (ObjectDisposedException)
            {
                // Deleted or stopping.
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogQueueWriteFailed(owner._logger, ex, _settings.Name, batch.Count);
                Drop("error", batch.Count);
                return;
            }

            Wake();
        }

        public OutputStatus Status()
        {
            var (bytes, events, lag) = QueueState();
            var success = Interlocked.Read(ref _lastSuccessTicks);
            var error = _lastError;
            return new OutputStatus(
                bytes,
                events,
                lag,
                success == 0 ? null : new DateTimeOffset(success, TimeSpan.Zero),
                error?.Message,
                error?.At,
                Interlocked.Read(ref _sent),
                Interlocked.Read(ref _dropped),
                _filter.Invalid);
        }

        public (string Output, long Bytes, long Events, double Lag) Observe()
        {
            var (bytes, events, lag) = QueueState();
            return (_settings.Name, bytes, events, lag ?? 0);
        }

        private (long Bytes, long Events, double? Lag) QueueState()
        {
            try
            {
                var oldest = Queue.OldestEnqueuedAt;
                var lag = oldest is { } at ? Math.Max(0, (owner._time.GetUtcNow().ToUnixTimeMilliseconds() - at) / 1000.0) : (double?)null;
                return (Queue.Bytes, Queue.Events, lag);
            }
            catch (ObjectDisposedException)
            {
                return (0, 0, null);
            }
        }

        private void Wake()
        {
            if (_wake.CurrentCount == 0)
            {
                try
                {
                    _wake.Release();
                }
                catch (SemaphoreFullException)
                {
                }
            }
        }

        private void RecordError(string? message) =>
            _lastError = new ErrorState(message ?? "Failed.", owner._time.GetUtcNow());

        private async Task RunAsync(CancellationToken stopping)
        {
            var failures = 0;
            var limit = Options.MaxBatchEvents;
            while (!stopping.IsCancellationRequested)
            {
                // Taken before the settings are read: a change saved while a request is in flight ends the back-off after it.
                var changed = Volatile.Read(ref _changed).Token;
                try
                {
                    (failures, limit) = await SendNextAsync(failures, limit, changed, stopping);
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    // Never leaves the output stuck: logged, then retried like a failed request.
                    LogSendLoopFailed(owner._logger, ex, _settings.Name);
                    RecordError("Unexpected error on this node; see its log.");
                    await BackOffAsync(++failures, null, changed, stopping);
                }
            }
        }

        /// <summary>One step: waits for events, or sends the next batch and handles the outcome; returns the updated state.</summary>
        private async Task<(int Failures, int Limit)> SendNextAsync(int failures, int limit, CancellationToken changed, CancellationToken stopping)
        {
            var settings = _settings;
            if (!settings.Enabled)
            {
                await _wake.WaitAsync(stopping);
                return (failures, limit);
            }

            ForwardingQueue.Batch? batch;
            try
            {
                batch = Queue.Peek(limit, Options.MaxBatchBytes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogQueueReadFailed(owner._logger, ex, settings.Name);
                RecordError("Couldn't read the queue on this node.");
                await BackOffAsync(++failures, null, changed, stopping);
                return (failures, limit);
            }

            if (batch is null)
            {
                await _wake.WaitAsync(stopping);
                return (failures, limit);
            }

            var events = new List<LogEvent>(batch.Records.Count);
            foreach (var record in batch.Records)
            {
                try
                {
                    events.Add(ForwardingEncoding.Deserialize(record.Payload));
                }
                catch (JsonException)
                {
                    break;
                }
            }

            if (events.Count == 0)
            {
                // Damaged at the cursor (a torn record after a crash), or an event that can't be read back: skipped.
                var skipped = batch.Records.Count == 0 ? Queue.Commit(batch, 0) : Queue.Commit(batch, 1) + 1;
                Drop("damaged", skipped);
                return (failures, limit);
            }

            var result = await owner._sender.SendAsync(settings, events, stopping);
            switch (result.Outcome)
            {
                case SendOutcome.Sent:
                    Drop("damaged", Queue.Commit(batch, events.Count));
                    Interlocked.Add(ref _sent, events.Count);
                    owner._metrics.Sent(settings.Name, events.Count);
                    Interlocked.Exchange(ref _lastSuccessTicks, owner._time.GetUtcNow().UtcTicks);
                    if (failures > 0)
                    {
                        LogRecovered(owner._logger, settings.Name, failures);
                    }

                    return (0, (int)Math.Min(Options.MaxBatchEvents, (long)limit * 2));
                case SendOutcome.TooLarge when events.Count > 1:
                    RecordError($"{result.Error}: sending fewer events per request.");
                    return (failures, Math.Max(1, events.Count / 2));
                case SendOutcome.TooLarge:
                    Drop("damaged", Queue.Commit(batch, 1));
                    Drop("rejected", 1);
                    RecordError($"{result.Error}: an event larger than the receiver accepts was dropped.");
                    return (failures, limit);
                case SendOutcome.Rejected:
                    // Refused for good (a plugin's retry: false): retrying would block the queue behind it forever.
                    Drop("damaged", Queue.Commit(batch, events.Count));
                    Drop("rejected", events.Count);
                    RecordError($"{result.Error}: refused for good, {events.Count} event{(events.Count == 1 ? " was" : "s were")} dropped.");
                    return (0, limit);
                default:
                    owner._metrics.Failed(settings.Name);
                    RecordError(result.Error);
                    await BackOffAsync(++failures, result.RetryAfter, changed, stopping);
                    return (failures, limit);
            }
        }

        /// <summary>
        /// Waits before retrying: exponential with jitter, or the receiver's <paramref name="retryAfter"/> when longer (so
        /// <c>Retry-After: 0</c> can't make it retry in a loop), at most <see cref="ForwardingOptions.MaxRetryDelay"/>;
        /// <paramref name="changed"/> (a settings change) ends it.
        /// </summary>
        private async Task BackOffAsync(int failures, TimeSpan? retryAfter, CancellationToken changed, CancellationToken stopping)
        {
            var delay = RetryBackoff.Delay(failures, Options.RetryDelay, Options.MaxRetryDelay, retryAfter);
            if (changed.IsCancellationRequested)
            {
                // Saved while the request was in flight: retry with the new settings now.
                delay = TimeSpan.Zero;
            }

            LogSendFailed(owner._logger, _settings.Name, _lastError?.Message, delay);
            if (delay == TimeSpan.Zero)
            {
                return;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping, changed);
            try
            {
                await Task.Delay(delay, owner._time, linked.Token);
            }
            catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
            {
            }
        }
    }
}

/// <param name="QueueBytes">Disk space of the output's queue on this node.</param>
/// <param name="QueueEvents">Events queued on this node, not yet accepted by the output.</param>
/// <param name="LagSeconds">Age of the oldest queued event; null when none is queued.</param>
/// <param name="LastSuccessAt">The last request the output accepted (since this node started).</param>
/// <param name="LastError">The last failure: a status line or network error, never a response body.</param>
/// <param name="Sent">Events the output accepted since this node started.</param>
/// <param name="Dropped">Events dropped since this node started (full queue, rejected, filter errors).</param>
/// <param name="FilterInvalid">The stored filter doesn't compile: nothing is forwarded.</param>
public sealed record OutputStatus(
    long QueueBytes,
    long QueueEvents,
    double? LagSeconds,
    DateTimeOffset? LastSuccessAt,
    string? LastError,
    DateTimeOffset? LastErrorAt,
    long Sent,
    long Dropped,
    bool FilterInvalid);
