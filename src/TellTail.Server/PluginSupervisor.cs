using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TellTail.Core;
using TellTail.Core.Cluster;
using TellTail.Core.Events;
using TellTail.Data;
using TellTail.Data.Plugins;
using TellTail.Plugins;

namespace TellTail.Server;

public static class PluginServices
{
    /// <summary>
    /// Plugins: discovery, the supervisor that runs instances, input storage, the plugin alert notifier and the checks
    /// forwarding and alert channels use. Registered before the ingest pipeline and alerts, so the supervisor stops after
    /// them (outputs and notifiers still answer while those finish).
    /// </summary>
    public static IHostApplicationBuilder AddPlugins(this IHostApplicationBuilder builder)
    {
        builder.Services.AddOptions<PluginOptions>()
            .BindConfiguration(PluginOptions.SectionName)
            .Validate(
                o => o.RefreshInterval > TimeSpan.Zero && o.StartTimeout > TimeSpan.Zero && o.RequestTimeout > TimeSpan.Zero
                    && o.StopTimeout > TimeSpan.Zero && o.RestartDelay > TimeSpan.Zero && o.MaxRestartDelay >= o.RestartDelay
                    && o.MaxCrashes > 0 && o.CrashWindow > TimeSpan.Zero && o.MaxBatchEvents > 0 && o.MaxLogLinesPerMinute > 0,
                "Plugins: RefreshInterval, StartTimeout, RequestTimeout, StopTimeout, RestartDelay, MaxCrashes, CrashWindow, MaxBatchEvents and MaxLogLinesPerMinute must be positive, and MaxRestartDelay at least RestartDelay.")
            .Validate(
                o => o.MaxLineBytes is >= 64 * 1024 and <= 64 * 1024 * 1024,
                "Plugins: MaxLineBytes must be between 65536 (64 KiB) and 67108864 (64 MiB).")
            .ValidateOnStart();
        builder.Services.AddSingleton<PluginCatalog>();
        builder.Services.AddSingleton<PluginInputSink>();
        builder.Services.AddSingleton<PluginSupervisor>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<PluginSupervisor>());
        builder.Services.AddSingleton<Alerts.IAlertNotifier, PluginNotifier>();
        builder.Services.AddScoped<PluginChecks>();
        builder.Services.AddScoped<Alerts.IPluginNotifierCheck>(sp => sp.GetRequiredService<PluginChecks>());
        return builder;
    }
}

/// <summary>An instance's process on this node.</summary>
/// <param name="State">
/// <c>starting</c>, <c>running</c>, <c>backoff</c> (waiting to restart after a crash), <c>failed</c> (crashed too often,
/// or can't run: see <paramref name="LastError"/>), <c>stopped</c> (disabled) or <c>standby</c> (nothing to run on this
/// node: an input-only plugin runs on the leader).
/// </param>
/// <param name="Restarts">Restarts after a crash since this node started.</param>
/// <param name="Capabilities">The capabilities enabled for the process on this node.</param>
/// <param name="PluginVersion">The version the running plugin reported.</param>
public sealed record PluginInstanceStatus(
    string State,
    int Restarts,
    string? LastError,
    DateTimeOffset? LastErrorAt,
    DateTimeOffset? StartedAt,
    IReadOnlyList<string> Capabilities,
    string? PluginVersion);

/// <summary>
/// Runs the enabled plugin instances (<see cref="PluginInstance"/>) as processes on this node and routes requests to
/// them: <see cref="SendEventsAsync"/> for forwarding outputs, <see cref="NotifyAsync"/> for alert channels; inputs'
/// events go through <see cref="PluginInputSink"/>.
/// </summary>
/// <remarks>
/// <para>
/// A process that exits (or fails to start) is restarted after <see cref="PluginOptions.RestartDelay"/>, doubling for
/// each crash in a row up to <see cref="PluginOptions.MaxRestartDelay"/>; after <see cref="PluginOptions.MaxCrashes"/>
/// crashes within <see cref="PluginOptions.CrashWindow"/> the instance is <c>failed</c> until it is changed or restarted.
/// A crash never affects the server: requests to the instance fail (and are retried by forwarding and alerts).
/// </para>
/// <para>
/// Scaled mode: every node runs each enabled instance's <c>output</c> and <c>notifier</c> capabilities (forwarding runs on
/// every node, and any node may deliver an alert or a test); <c>input</c> runs only on the leader
/// (<see cref="ILeaderElection"/>), so events are produced once. An instance's process is restarted when its capabilities
/// on this node change (leadership moved). Instances are read every <see cref="PluginOptions.RefreshInterval"/> (and at
/// once after a change on this node); a new <see cref="PluginInstance.Version"/> restarts the process.
/// </para>
/// </remarks>
public sealed partial class PluginSupervisor : BackgroundService
{
    private readonly PluginCatalog _catalog;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILeaderElection _leadership;
    private readonly PluginInputSink _sink;
    private readonly PluginOptions _options;
    private readonly FailureText _failures;
    private readonly TimeProvider _time;
    private readonly ILogger<PluginSupervisor> _logger;
    private readonly ILoggerFactory _loggers;
    private readonly ConcurrentDictionary<int, InstanceRunner> _runners = new();
    private readonly SemaphoreSlim _reload = new(1, 1);
    private readonly Lock _stopLock = new();
    private TaskCompletionSource _changed = NewSignal();
    private volatile bool _leader;
    private volatile bool _stopped;
    private Task? _stopping;

    public PluginSupervisor(
        PluginCatalog catalog,
        IServiceScopeFactory scopes,
        ILeaderElection leadership,
        PluginInputSink sink,
        IOptions<PluginOptions> options,
        FailureText failures,
        TimeProvider time,
        ILoggerFactory loggers)
    {
        _catalog = catalog;
        _scopes = scopes;
        _leadership = leadership;
        _sink = sink;
        _options = options.Value;
        _failures = failures;
        _time = time;
        _loggers = loggers;
        _logger = loggers.CreateLogger<PluginSupervisor>();
    }

    /// <summary>Whether this node runs plugin instances (<see cref="PluginOptions.Enabled"/>).</summary>
    public bool Enabled => _options.Enabled;

    /// <summary>Whether this node runs inputs (it leads).</summary>
    public bool IsLeader => _leader;

    /// <summary>The installed plugins (the latest discovery).</summary>
    public PluginScan Plugins => _catalog.Current;

    /// <summary>This node's view of each instance's process, by instance id.</summary>
    public IReadOnlyDictionary<int, PluginInstanceStatus> Status() => _runners.ToDictionary(r => r.Key, r => r.Value.Status());

    /// <summary>Wakes the refresh loop (after a change on this node); <see cref="ReloadAsync"/> does it at once.</summary>
    public void Invalidate() => Volatile.Read(ref _changed).TrySetResult();

    /// <summary>Discovers plugins and reads the instances again now: new and changed ones (re)start, deleted ones stop.</summary>
    public async Task ReloadAsync(CancellationToken cancellationToken)
    {
        if (_stopped)
        {
            return;
        }

        await _reload.WaitAsync(cancellationToken);
        try
        {
            if (_stopped)
            {
                // Stopped while waiting: the processes are stopped and stay so.
                return;
            }

            var scan = _catalog.Scan();
            if (!_options.Enabled)
            {
                return;
            }

            List<PluginInstance> instances;
            await using (var scope = _scopes.CreateAsyncScope())
            {
                instances = await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().PluginInstances.AsNoTracking().ToListAsync(cancellationToken);
            }

            var ids = instances.Select(i => i.Id).ToHashSet();
            var removed = _runners.Where(r => !ids.Contains(r.Key)).ToList();
            foreach (var (id, _) in removed)
            {
                _runners.TryRemove(id, out _);
            }

            await Task.WhenAll(removed.Select(r => r.Value.StopAsync()));
            foreach (var instance in instances)
            {
                var spec = Spec(instance, scan);
                if (_stopped)
                {
                    return;
                }

                _runners.GetOrAdd(instance.Id, _ => new InstanceRunner(this, spec)).Configure(spec);
            }
        }
        finally
        {
            _reload.Release();
        }
    }

    /// <summary>
    /// Sends a forwarding batch to an output instance (CLEF objects in an <c>events</c> request); fails (to be retried)
    /// when the instance isn't running here, errs or doesn't answer in time; <see cref="SendOutcome.TooLarge"/> (the batch
    /// split in half) when the plugin errs with <c>tooLarge: true</c>; <see cref="SendOutcome.Rejected"/> (dropped by
    /// forwarding) when it errs with <c>retry: false</c>.
    /// </summary>
    public async Task<SendResult> SendEventsAsync(int instanceId, IReadOnlyList<LogEvent> events, CancellationToken cancellationToken)
    {
        if (Running(instanceId, PluginProtocol.OutputCapability, out var error) is not { } process)
        {
            return new SendResult(SendOutcome.Failed, error);
        }

        var clef = ForwardingEncoding.ToClef(events);
        var (failure, retry, tooLarge) = await RequestAsync(
            process,
            PluginProtocol.Events,
            writer =>
            {
                writer.WriteStartObject();
                writer.WriteStartArray("events");
                foreach (var line in Lines(clef))
                {
                    writer.WriteRawValue(line.Span, skipInputValidation: true);
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            },
            cancellationToken);
        return failure is null
            ? new SendResult(SendOutcome.Sent)
            : new SendResult(tooLarge ? SendOutcome.TooLarge : retry ? SendOutcome.Failed : SendOutcome.Rejected, failure);
    }

    /// <summary>
    /// Sends a <c>notify</c> request to a notifier instance: the error (null when delivered), whether to retry, and whether
    /// the plugin said the notification is too large (<c>tooLarge</c>).
    /// </summary>
    public async Task<(string? Error, bool Retry, bool TooLarge)> NotifyAsync(int instanceId, Action<Utf8JsonWriter> writeParameters, CancellationToken cancellationToken)
    {
        if (Running(instanceId, PluginProtocol.NotifierCapability, out var error) is not { } process)
        {
            return (error, true, false);
        }

        return await RequestAsync(process, PluginProtocol.Notify, writeParameters, cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            // Still discovered, for the Settings page.
            try
            {
                _catalog.Scan();
            }
            catch (Exception ex)
            {
                LogReloadFailed(_logger, ex);
            }

            return;
        }

        // Leadership first: with one node it is known at once, so input plugins start with their input right away.
        var leading = _leadership.RunWhileLeaderAsync(LeadAsync, stoppingToken);
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            var changed = Volatile.Read(ref _changed);
            try
            {
                await ReloadAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                LogReloadFailed(_logger, ex);
            }

            try
            {
                await changed.Task.WaitAsync(_options.RefreshInterval, _time, stoppingToken);
            }
            catch (TimeoutException)
            {
            }
            catch (OperationCanceledException)
            {
                break;
            }

            Interlocked.CompareExchange(ref _changed, NewSignal(), changed);
        }

        try
        {
            await leading;
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Stops every plugin process (asking each to shut down, then killing it); runs once, never throws.</summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        Task stopping;
        lock (_stopLock)
        {
            stopping = _stopping ??= StopOnceAsync(cancellationToken);
        }

        await stopping.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    /// <summary>Kills any process still running; never throws.</summary>
    public override void Dispose()
    {
        _stopped = true;
        foreach (var runner in _runners.Values)
        {
            runner.Abandon();
        }

        base.Dispose();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static IEnumerable<ReadOnlyMemory<byte>> Lines(byte[] ndjson)
    {
        var start = 0;
        for (var i = 0; i < ndjson.Length; i++)
        {
            if (ndjson[i] == (byte)'\n')
            {
                if (i > start)
                {
                    yield return ndjson.AsMemory(start, i - start);
                }

                start = i + 1;
            }
        }

        if (start < ndjson.Length)
        {
            yield return ndjson.AsMemory(start);
        }
    }

    private async Task StopOnceAsync(CancellationToken cancellationToken)
    {
        _stopped = true;
        try
        {
            await base.StopAsync(cancellationToken);
            var entered = false;
            try
            {
                // A reload under way finishes first, so it can't start processes after these are stopped.
                await _reload.WaitAsync(cancellationToken);
                entered = true;
            }
            catch (OperationCanceledException)
            {
            }

            try
            {
                await Task.WhenAll(_runners.Values.Select(r => r.StopAsync()));
            }
            finally
            {
                if (entered)
                {
                    // A reload that waited sees _stopped and returns.
                    _reload.Release();
                }
            }
        }
        catch (Exception ex)
        {
            LogStopFailed(_logger, ex);
        }
    }

    private async Task LeadAsync(CancellationToken term)
    {
        _leader = true;
        Invalidate();
        try
        {
            await Task.Delay(Timeout.Infinite, term);
        }
        finally
        {
            _leader = false;
            Invalidate();
        }
    }

    private PluginProcess? Running(int instanceId, string capability, out string? error)
    {
        error = null;
        if (!_options.Enabled)
        {
            error = "Plugins are turned off on this node (Plugins:Enabled=false).";
            return null;
        }

        if (!_runners.TryGetValue(instanceId, out var runner))
        {
            error = "The plugin instance isn't running on this node.";
            return null;
        }

        return runner.Running(capability, out error);
    }

    /// <summary>A request to a running process: the error (null when it succeeded), whether to retry, and whether it was too large.</summary>
    private async Task<(string? Error, bool Retry, bool TooLarge)> RequestAsync(
        PluginProcess process, string method, Action<Utf8JsonWriter> writeParameters, CancellationToken cancellationToken)
    {
        try
        {
            await process.RequestAsync(method, writeParameters, cancellationToken);
            return (null, false, false);
        }
        catch (PluginRpcException ex)
        {
            return (Short(ex.Message), ex.Retry, ex.TooLarge);
        }
        catch (TimeoutException)
        {
            var seconds = _options.RequestTimeout.TotalSeconds.ToString(CultureInfo.InvariantCulture);
            return (process.Broken
                ? $"The plugin didn't take the request within {seconds} s (it isn't reading its input); it is restarted."
                : $"The plugin didn't answer within {seconds} s.", true, false);
        }
        catch (PluginConnectionClosedException)
        {
            return ("The plugin exited before answering.", true, false);
        }
    }

    private static string Short(string text)
    {
        text = text.ReplaceLineEndings(" ").Trim();
        return text.Length > 300 ? text[..300] + "…" : text.Length == 0 ? "Failed." : text;
    }

    /// <summary>How the instance runs on this node now.</summary>
    private RunSpec Spec(PluginInstance instance, PluginScan scan)
    {
        var plugin = scan.Find(instance.PluginId);
        if (plugin is null)
        {
            return new RunSpec(instance, null, [], $"The plugin {instance.PluginId} isn't installed on this node.", "");
        }

        var manifest = plugin.Manifest;
        IReadOnlyList<string> capabilities = [.. manifest.Capabilities.Where(c => c != PluginProtocol.InputCapability || _leader)];
        var key = string.Join(
            '\n',
            instance.Version.ToString(CultureInfo.InvariantCulture),
            instance.Enabled ? "on" : "off",
            plugin.Folder,
            plugin.CommandPath,
            manifest.Version,
            string.Join('\0', manifest.Args),
            string.Join(',', capabilities));
        return new RunSpec(instance, plugin, capabilities, null, key);
    }

    [LoggerMessage(LogLevel.Warning, "Plugins: couldn't read the plugin instances; retrying")]
    private static partial void LogReloadFailed(ILogger logger, Exception exception);

    [LoggerMessage(LogLevel.Error, "Plugins: stopping failed; plugin processes may still be running")]
    private static partial void LogStopFailed(ILogger logger, Exception exception);

    [LoggerMessage(LogLevel.Information, "Plugin instance {Instance}: started ({Plugin} {Version}; {Capabilities})")]
    private static partial void LogStarted(ILogger logger, string instance, string plugin, string? version, string capabilities);

    [LoggerMessage(LogLevel.Warning, "Plugin instance {Instance}: {Error}; restarting in {Delay}")]
    private static partial void LogCrashed(ILogger logger, string instance, string error, TimeSpan delay);

    [LoggerMessage(LogLevel.Error, "Plugin instance {Instance}: {Error}; {Crashes} crashes within {Window}, not restarted until it is changed or restarted")]
    private static partial void LogFailed(ILogger logger, string instance, string error, int crashes, TimeSpan window);

    [LoggerMessage(LogLevel.Warning, "Plugin instance {Instance} can't run: {Error}")]
    private static partial void LogCantRun(ILogger logger, string instance, string error);

    [LoggerMessage(LogLevel.Error, "Plugin instance {Instance}: running it failed unexpectedly; handled as a crash")]
    private static partial void LogRunFailed(ILogger logger, Exception exception, string instance);

    [LoggerMessage(LogLevel.Information, "Plugin instance {Instance}: stopped")]
    private static partial void LogStopped(ILogger logger, string instance);

    /// <summary>How an instance runs on this node; <see cref="Key"/> changes when its process must restart.</summary>
    /// <param name="Problem">Why it can't run (the plugin isn't installed); null when it can.</param>
    private sealed record RunSpec(PluginInstance Instance, InstalledPlugin? Plugin, IReadOnlyList<string> Capabilities, string? Problem, string Key);

    /// <summary>One instance on this node: the loop that starts, watches and restarts its process.</summary>
    private sealed class InstanceRunner
    {
        private static readonly TimeSpan StableAfter = TimeSpan.FromMinutes(1);

        private readonly PluginSupervisor _owner;
        private readonly CancellationTokenSource _stop = new();
        private readonly Queue<DateTimeOffset> _crashes = new();
        private readonly Lock _stopLock = new();
        private volatile RunSpec _spec;
        private CancellationTokenSource _changed = new();
        private volatile PluginProcess? _process;
        private volatile string _state = "starting";
        private volatile ErrorState? _lastError;
        private DateTimeOffset? _startedAt;
        private int _restarts;
        private string? _failedKey;
        private string? _reportedVersion;
        private Task? _loop;
        private Task? _stopping;

        public InstanceRunner(PluginSupervisor owner, RunSpec spec)
        {
            _owner = owner;
            _spec = spec;
            Log = new PluginLog(owner._loggers.CreateLogger("TellTail.Plugins"), spec.Instance.Name, owner._options.MaxLogLinesPerMinute, owner._time);
            _loop = Task.Run(() => RunAsync(_stop.Token));
        }

        private sealed record ErrorState(string Message, DateTimeOffset At);

        /// <summary>What the loop keeps between turns.</summary>
        private sealed class RunState
        {
            /// <summary>Crashes in a row (for the back-off).</summary>
            public int Consecutive;

            /// <summary>The problem last logged, so it is logged once.</summary>
            public string? ReportedProblem;
        }

        private PluginLog Log { get; set; }

        private PluginOptions Options => _owner._options;

        public void Configure(RunSpec spec)
        {
            var before = _spec;
            _spec = spec;
            if (before.Key != spec.Key || before.Problem != spec.Problem || before.Instance.Name != spec.Instance.Name)
            {
                if (before.Instance.Name != spec.Instance.Name)
                {
                    Log = new PluginLog(_owner._loggers.CreateLogger("TellTail.Plugins"), spec.Instance.Name, Options.MaxLogLinesPerMinute, _owner._time);
                }

                // Not disposed: a wait may be linking to it right now.
                Interlocked.Exchange(ref _changed, new CancellationTokenSource()).Cancel();
            }
        }

        public PluginProcess? Running(string capability, out string? error)
        {
            error = null;
            var spec = _spec;
            if (spec.Plugin is { } plugin && !plugin.Manifest.Capabilities.Contains(capability))
            {
                error = $"The plugin {plugin.Manifest.Id} has no {capability} capability.";
                return null;
            }

            var process = _process;
            if (process is null || !process.Capabilities.Contains(capability) || process.Exited.IsCompleted)
            {
                var last = _lastError?.Message;
                error = $"The plugin instance isn't running on this node ({_state}{(last is null ? "" : $": {last}")}).";
                return null;
            }

            return process;
        }

        public PluginInstanceStatus Status()
        {
            var error = _lastError;
            var process = _process;
            return new PluginInstanceStatus(
                _state,
                Volatile.Read(ref _restarts),
                error?.Message,
                error?.At,
                process is null ? null : _startedAt,
                process?.Capabilities ?? _spec.Capabilities,
                process is null ? null : _reportedVersion);
        }

        /// <summary>Stops the process (shutdown, then kill) and the loop; runs once.</summary>
        public Task StopAsync()
        {
            lock (_stopLock)
            {
                return _stopping ??= StopOnceAsync();
            }
        }

        /// <summary>Kills the process without waiting; never throws.</summary>
        public void Abandon()
        {
            try
            {
                _stop.Cancel();
            }
            catch (AggregateException)
            {
            }

            _ = _process?.KillAsync();
        }

        private async Task StopOnceAsync()
        {
            await _stop.CancelAsync();
            if (_loop is not null)
            {
                await _loop;
            }
        }

        private void SetError(string message) => _lastError = new ErrorState(message, _owner._time.GetUtcNow());

        /// <summary>The loop; never faults: anything unexpected is logged, recorded as the last error and handled like a crash.</summary>
        private async Task RunAsync(CancellationToken stop)
        {
            var run = new RunState();
            while (!stop.IsCancellationRequested)
            {
                var changed = Volatile.Read(ref _changed).Token;
                var spec = _spec;
                try
                {
                    await RunOnceAsync(spec, run, changed, stop);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    LogRunFailed(_owner._logger, ex, spec.Instance.Name);
                    try
                    {
                        if (Interlocked.Exchange(ref _process, null) is { } broken)
                        {
                            await broken.KillAsync();
                            await broken.DisposeAsync();
                        }

                        run.Consecutive = await CrashedAsync(spec, $"Failed: {_owner._failures.Of(ex)}", ++run.Consecutive, changed, stop);
                    }
                    catch (Exception again)
                    {
                        // Can't even record it: wait for a change rather than spin.
                        LogRunFailed(_owner._logger, again, spec.Instance.Name);
                        _state = "failed";
                        await WaitAsync(Timeout.InfiniteTimeSpan, changed, stop);
                    }
                }
            }

            try
            {
                if (Interlocked.Exchange(ref _process, null) is { } left)
                {
                    await left.StopAsync();
                    await left.DisposeAsync();
                }
            }
            catch (Exception ex)
            {
                LogRunFailed(_owner._logger, ex, _spec.Instance.Name);
            }

            _state = "stopped";
        }

        /// <summary>One turn of the loop: waits while the instance can't or needn't run, else starts the process and watches it.</summary>
        private async Task RunOnceAsync(RunSpec spec, RunState run, CancellationToken changed, CancellationToken stop)
        {
            if (spec.Problem is not null || spec.Plugin is null)
            {
                _state = "failed";
                if (run.ReportedProblem != spec.Problem)
                {
                    run.ReportedProblem = spec.Problem;
                    SetError(spec.Problem ?? "Can't run.");
                    LogCantRun(_owner._logger, spec.Instance.Name, spec.Problem ?? "");
                }

                await WaitAsync(Timeout.InfiniteTimeSpan, changed, stop);
                return;
            }

            run.ReportedProblem = null;
            if (!spec.Instance.Enabled || spec.Capabilities.Count == 0)
            {
                _state = spec.Instance.Enabled ? "standby" : "stopped";
                await WaitAsync(Timeout.InfiniteTimeSpan, changed, stop);
                return;
            }

            if (_failedKey is not null)
            {
                if (_failedKey == spec.Key)
                {
                    _state = "failed";
                    await WaitAsync(Timeout.InfiniteTimeSpan, changed, stop);
                    return;
                }

                // Changed or restarted: a fresh start.
                _failedKey = null;
                _crashes.Clear();
                run.Consecutive = 0;
            }

            _state = "starting";
            PluginProcess process;
            try
            {
                process = await PluginProcess.StartAsync(Start(spec), stop);
            }
            catch (PluginStartException ex)
            {
                run.Consecutive = await CrashedAsync(spec, ex.Message, ++run.Consecutive, changed, stop);
                return;
            }

            _reportedVersion = process.ReportedVersion;
            _startedAt = _owner._time.GetUtcNow();
            _process = process;
            _state = "running";
            LogStarted(_owner._logger, spec.Instance.Name, spec.Plugin.Manifest.Id, process.ReportedVersion ?? spec.Plugin.Manifest.Version, string.Join(", ", process.Capabilities));

            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(changed, stop))
            {
                try
                {
                    await process.Exited.WaitAsync(linked.Token);
                }
                catch (OperationCanceledException)
                {
                }
            }

            _process = null;
            if (!process.Exited.IsCompleted)
            {
                // Changed, or the server is stopping.
                _state = "stopping";
                await process.StopAsync();
                await process.DisposeAsync();
                LogStopped(_owner._logger, spec.Instance.Name);
                run.Consecutive = 0;
                return;
            }

            var ran = _owner._time.GetUtcNow() - _startedAt.Value;

            // Read before disposing: the process can't be asked afterwards.
            var exit = process.ExitDescription;
            await process.DisposeAsync();
            if (ran >= StableAfter)
            {
                run.Consecutive = 0;
            }

            run.Consecutive = await CrashedAsync(spec, exit, ++run.Consecutive, changed, stop);
        }

        /// <summary>Records a crash, then waits to restart (or marks the instance failed); returns the crashes in a row.</summary>
        private async Task<int> CrashedAsync(RunSpec spec, string error, int consecutive, CancellationToken changed, CancellationToken stop)
        {
            if (stop.IsCancellationRequested)
            {
                return consecutive;
            }

            SetError(error);
            var now = _owner._time.GetUtcNow();
            _crashes.Enqueue(now);
            while (_crashes.Count > 0 && now - _crashes.Peek() > Options.CrashWindow)
            {
                _crashes.Dequeue();
            }

            if (_crashes.Count >= Options.MaxCrashes)
            {
                _failedKey = spec.Key;
                _state = "failed";
                LogFailed(_owner._logger, spec.Instance.Name, error, _crashes.Count, Options.CrashWindow);
                return consecutive;
            }

            var delay = RetryBackoff.Delay(consecutive, Options.RestartDelay, Options.MaxRestartDelay, null);
            _state = "backoff";
            LogCrashed(_owner._logger, spec.Instance.Name, error, delay);
            await WaitAsync(delay, changed, stop);
            if (!stop.IsCancellationRequested && !changed.IsCancellationRequested)
            {
                // A restart after the crash (one cut short by a change starts the changed instance instead).
                Interlocked.Increment(ref _restarts);
            }

            return consecutive;
        }

        private async Task WaitAsync(TimeSpan delay, CancellationToken changed, CancellationToken stop)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(changed, stop);
            try
            {
                await Task.Delay(delay, _owner._time, linked.Token);
            }
            catch (OperationCanceledException)
            {
            }
        }

        private PluginStart Start(RunSpec spec)
        {
            var instance = spec.Instance;
            var plugin = spec.Plugin!;
            return new PluginStart(
                plugin,
                instance.Id,
                instance.Name,
                spec.Capabilities,
                PluginInstanceSettings.Effective(plugin.Manifest, instance.Settings),
                Options,
                (parameters, ct) => _owner._sink.StoreAsync(plugin.Manifest.Id, instance.Name, parameters, ct),
                Log,
                _owner._failures);
        }
    }
}

/// <summary>
/// Stores the events inputs send (<c>events</c> messages of CLEF objects): read like CLEF ingest, tagged with the resource
/// attributes <see cref="PluginResource"/> and <see cref="InstanceResource"/>, then through the global parsing pipeline, ingest filters and
/// default redaction rules (as for HTTP ingest without an API key) into the ingest queue, waiting while it is full. The
/// reply comes once they are stored: <c>{ accepted, rejected, errors: [{ index, error }] }</c>. An error reply means they
/// may not have been stored (sending them again can duplicate them).
/// </summary>
public sealed class PluginInputSink(
    IngestFilters filters,
    ParsingPipelines pipelines,
    IngestRedaction redaction,
    IngestQueue queue,
    IOptions<IngestOptions> ingestOptions,
    IOptions<PluginOptions> options,
    TimeProvider time)
{
    /// <summary>Resource attribute with the plugin's id.</summary>
    public const string PluginResource = "telltail.plugin";

    /// <summary>Resource attribute with the instance's name.</summary>
    public const string InstanceResource = "telltail.plugin.instance";

    private const int MaxReportedErrors = 100;

    public async Task<JsonNode> StoreAsync(string pluginId, string instanceName, JsonElement parameters, CancellationToken cancellationToken)
    {
        if (!parameters.TryGetProperty("events", out var array) || array.ValueKind != JsonValueKind.Array)
        {
            throw new PluginRpcException(PluginErrorCodes.InvalidParams, "events: an array of CLEF objects is required.", retry: false);
        }

        var max = options.Value.MaxBatchEvents;
        if (array.GetArrayLength() > max)
        {
            throw new PluginRpcException(PluginErrorCodes.InvalidParams, $"Send at most {max} events per message.", retry: false);
        }

        var now = time.GetUtcNow();
        var events = new List<LogEvent>();
        var errors = new JsonArray();
        var rejected = 0;
        var index = 0;
        foreach (var item in array.EnumerateArray())
        {
            try
            {
                var e = Ingest.EventNormalizer.NormalizeClef(item, now);
                var resource = new Dictionary<string, string>(e.Resource) { [PluginResource] = pluginId, [InstanceResource] = instanceName };
                events.Add(e with { Resource = resource });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Only this object is rejected, whatever is wrong with it.
                rejected++;
                if (errors.Count < MaxReportedErrors)
                {
                    errors.Add(new JsonObject { ["index"] = index, ["error"] = ex is Ingest.InvalidEventException ? ex.Message : "Not a CLEF object." });
                }
            }

            index++;
        }

        var accepted = events.Count;
        IReadOnlyList<LogEvent> stored = await filters.ApplyAsync(await pipelines.ApplyAsync(events, null, cancellationToken), null, cancellationToken);
        if (stored.Count > 0)
        {
            stored = (await redaction.GetAsync(null, cancellationToken)).Apply(stored);
            var retryAfter = ingestOptions.Value.RetryAfter > TimeSpan.FromMilliseconds(50) ? ingestOptions.Value.RetryAfter : TimeSpan.FromMilliseconds(50);
            while (true)
            {
                var result = queue.TryEnqueue(stored, out var committed);
                if (result == EnqueueResult.Accepted)
                {
                    try
                    {
                        await committed.WaitAsync(cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        // Queued: they are most likely stored, so "not stored" would be wrong; resending may duplicate them.
                        throw new PluginRpcException(PluginErrorCodes.Failed, "Queued, but the plugin stopped before they were confirmed stored; they may be stored.");
                    }

                    break;
                }

                if (result is EnqueueResult.Full or EnqueueResult.Throttled)
                {
                    await Task.Delay(retryAfter, time, cancellationToken);
                    continue;
                }

                if (result == EnqueueResult.OverLimit)
                {
                    throw new PluginRpcException(PluginErrorCodes.Failed, $"Not stored: {StorageQuota.Message}");
                }

                throw result == EnqueueResult.TooLarge
                    ? new PluginRpcException(PluginErrorCodes.Failed, $"Too many events in one message; send at most {queue.Capacity}.", retry: false)
                    : new PluginRpcException(PluginErrorCodes.Failed, "Not stored: the server is shutting down.");
            }
        }

        return new JsonObject { ["accepted"] = accepted, ["rejected"] = rejected, ["errors"] = errors };
    }
}

/// <summary>The forwarding and alert channel checks that an instance exists and has the capability they need.</summary>
public sealed class PluginChecks(MetadataDbContext db, PluginCatalog catalog) : Alerts.IPluginNotifierCheck
{
    public Task<string?> CheckNotifierAsync(int? instanceId, CancellationToken cancellationToken) =>
        CheckAsync(instanceId, PluginProtocol.NotifierCapability, cancellationToken);

    /// <summary>Null when <paramref name="instanceId"/> is an instance whose plugin (if installed) has <paramref name="capability"/>; else why not.</summary>
    public async Task<string?> CheckAsync(int? instanceId, string capability, CancellationToken cancellationToken)
    {
        if (instanceId is not { } id)
        {
            return "Choose a plugin instance.";
        }

        var instance = await db.PluginInstances.AsNoTracking().SingleOrDefaultAsync(i => i.Id == id, cancellationToken);
        if (instance is null)
        {
            return "No such plugin instance.";
        }

        // A plugin not installed (on this node) can't be checked; it fails when used, and says why.
        var plugin = (catalog.Current.Plugins.Count == 0 ? catalog.Scan() : catalog.Current).Find(instance.PluginId);
        return plugin is not null && !plugin.Manifest.Capabilities.Contains(capability)
            ? $"The plugin {plugin.Manifest.Name} has no {capability} capability."
            : null;
    }
}

/// <summary>Instance settings against the plugin's manifest: validated when saved, filled with defaults when started, secrets left out when shown.</summary>
public static class PluginInstanceSettings
{
    /// <summary>Longest string or secret value.</summary>
    public const int MaxValueLength = 4000;

    /// <summary>
    /// Saved with the settings: the names of those that were secrets when saved, so a value stays hidden if a plugin upgrade
    /// declares the setting otherwise. Never a setting name (those start with a letter).
    /// </summary>
    internal const string SecretsKey = "$secrets";

    /// <summary>The saved settings (JSON object text), or <c>{}</c> if they can't be read.</summary>
    public static JsonObject Parse(string? json)
    {
        try
        {
            return JsonNode.Parse(string.IsNullOrEmpty(json) ? "{}" : json) as JsonObject ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// Validates <paramref name="input"/> (name → value; null or left out: unchanged for a secret, unset otherwise; an empty
    /// secret removes it) against <paramref name="manifest"/>, on top of <paramref name="saved"/>: the settings to save, or
    /// the errors by <c>settings.&lt;name&gt;</c>.
    /// </summary>
    public static JsonObject? Validate(PluginManifest manifest, JsonElement? input, JsonObject saved, Dictionary<string, string[]> errors)
    {
        var result = new JsonObject();
        var given = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (input is { ValueKind: JsonValueKind.Object } values)
        {
            foreach (var property in values.EnumerateObject())
            {
                if (manifest.Settings.All(f => f.Name != property.Name))
                {
                    errors[$"settings.{property.Name}"] = [$"{manifest.Name} has no setting {property.Name}."];
                    continue;
                }

                given[property.Name] = property.Value;
            }
        }
        else if (input is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) })
        {
            errors["settings"] = ["Settings must be an object of name → value."];
            return null;
        }

        foreach (var field in manifest.Settings)
        {
            var key = $"settings.{field.Name}";
            var has = given.TryGetValue(field.Name, out var value) && value.ValueKind != JsonValueKind.Null;
            if (field.Type == PluginSettingTypes.Secret)
            {
                if (!has)
                {
                    // Kept.
                    if (saved[field.Name] is JsonValue kept && kept.TryGetValue<string>(out var keptText))
                    {
                        result[field.Name] = keptText;
                    }
                }
                else if (value.ValueKind != JsonValueKind.String)
                {
                    errors[key] = ["Enter text."];
                }
                else if (value.GetString()!.Length > 0)
                {
                    var text = value.GetString()!;
                    if (text.Length > MaxValueLength || text.Contains('\0'))
                    {
                        errors[key] = [$"Use at most {MaxValueLength} characters."];
                    }
                    else
                    {
                        result[field.Name] = text;
                    }
                }

                if (field.Required && result[field.Name] is null && !errors.ContainsKey(key))
                {
                    errors[key] = [$"{field.Label} is required."];
                }

                continue;
            }

            if (!has || (value.ValueKind == JsonValueKind.String && value.GetString()!.Length == 0 && field.Type != PluginSettingTypes.String))
            {
                if (field.Required && field.Default is null)
                {
                    errors[key] = [$"{field.Label} is required."];
                }

                continue;
            }

            switch (field.Type)
            {
                case PluginSettingTypes.Number:
                    if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number))
                    {
                        result[field.Name] = JsonValue.Create(number);
                    }
                    else if (value.ValueKind == JsonValueKind.String && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number) && double.IsFinite(number))
                    {
                        result[field.Name] = JsonValue.Create(number);
                    }
                    else
                    {
                        errors[key] = ["Enter a number."];
                    }

                    break;
                case PluginSettingTypes.Boolean:
                    if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        result[field.Name] = value.GetBoolean();
                    }
                    else
                    {
                        errors[key] = ["Choose true or false."];
                    }

                    break;
                case PluginSettingTypes.Select:
                    if (value.ValueKind == JsonValueKind.String && field.Options.Any(o => o.Value == value.GetString()))
                    {
                        result[field.Name] = value.GetString();
                    }
                    else
                    {
                        errors[key] = [$"Choose one of {string.Join(", ", field.Options.Select(o => o.Value))}."];
                    }

                    break;
                default:
                    var text = value.ValueKind == JsonValueKind.String ? value.GetString()! : null;
                    if (text is null || text.Length > MaxValueLength || text.Contains('\0'))
                    {
                        errors[key] = [$"Enter text of at most {MaxValueLength} characters."];
                    }
                    else if (text.Length == 0)
                    {
                        if (field.Required && field.Default is null)
                        {
                            errors[key] = [$"{field.Label} is required."];
                        }
                    }
                    else
                    {
                        result[field.Name] = text;
                    }

                    break;
            }
        }

        var secretNames = manifest.Settings.Where(f => f.Type == PluginSettingTypes.Secret && result[f.Name] is not null).Select(f => (JsonNode)f.Name).ToArray();
        if (secretNames.Length > 0)
        {
            result[SecretsKey] = new JsonArray(secretNames);
        }

        return errors.Count > 0 ? null : result;
    }

    /// <summary>
    /// The saved values of the settings <paramref name="manifest"/> declares, as input to <see cref="Validate"/> (to check
    /// that saved settings still suit it).
    /// </summary>
    public static JsonElement AsInput(PluginManifest manifest, JsonObject saved)
    {
        var values = new JsonObject();
        foreach (var field in manifest.Settings)
        {
            if (saved[field.Name] is { } value)
            {
                values[field.Name] = value.DeepClone();
            }
        }

        using var document = JsonDocument.Parse(values.ToJsonString());
        return document.RootElement.Clone();
    }

    /// <summary>The settings a process starts with: the saved values of the manifest's settings, defaults for the rest.</summary>
    public static JsonObject Effective(PluginManifest manifest, string? saved)
    {
        var values = Parse(saved);
        var result = new JsonObject();
        foreach (var field in manifest.Settings)
        {
            if (values[field.Name] is { } value)
            {
                result[field.Name] = value.DeepClone();
            }
            else if (field.Default is { } d)
            {
                result[field.Name] = JsonNode.Parse(d.GetRawText());
            }
        }

        return result;
    }

    /// <summary>
    /// The saved settings the API may show, and the names of the secrets that are set: only values of settings the current
    /// manifest declares and not as secrets. A value saved under a name the manifest no longer has (or no longer declares
    /// that way, after an upgrade) may have been a secret, so it isn't shown; without the manifest none is.
    /// </summary>
    public static (JsonObject Values, IReadOnlyList<string> SecretsSet) Shown(PluginManifest? manifest, string? saved)
    {
        var values = Parse(saved);
        var savedSecrets = SavedSecrets(values);
        var shown = new JsonObject();
        var set = new List<string>();
        foreach (var field in manifest?.Settings ?? [])
        {
            if (values[field.Name] is not { } value)
            {
                continue;
            }

            if (field.Type == PluginSettingTypes.Secret)
            {
                set.Add(field.Name);
            }
            else if (!savedSecrets.Contains(field.Name))
            {
                // Saved as a secret, declared otherwise since (an upgrade): still not shown until saved again.
                shown[field.Name] = value.DeepClone();
            }
        }

        return (shown, set);
    }

    /// <summary>The names <see cref="SecretsKey"/> lists: the settings that were secrets when saved.</summary>
    private static HashSet<string> SavedSecrets(JsonObject values) =>
        values[SecretsKey] is JsonArray names
            ? [.. names.OfType<JsonValue>().Select(n => n.TryGetValue<string>(out var name) ? name : null).OfType<string>()]
            : [];

    /// <summary>Names of the settings that differ (for the audit log: never values).</summary>
    public static IReadOnlyList<string> Changed(string? before, string? after)
    {
        var a = Parse(before);
        var b = Parse(after);
        return [.. a.Select(p => p.Key).Union(b.Select(p => p.Key))
            .Where(k => k != SecretsKey && !JsonNode.DeepEquals(a[k], b[k]))
            .Order(StringComparer.Ordinal)];
    }

    internal static string Serialize(JsonObject settings) => settings.ToJsonString();

    internal static int Utf8Length(string text) => Encoding.UTF8.GetByteCount(text);
}
