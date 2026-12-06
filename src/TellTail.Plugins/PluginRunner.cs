using System.Buffers;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TellTail.Plugins;

/// <summary>The instance a plugin process runs for, and its way to talk back to the server.</summary>
public sealed class PluginContext
{
    /// <summary>Room left in a line for the <c>events</c> request around the events (its other members, brackets, newline).</summary>
    private const int EnvelopeBytes = 256;

    private readonly PluginConnection _connection;
    private readonly SemaphoreSlim _sending;

    internal PluginContext(PluginConnection connection, JsonElement initialize)
    {
        _connection = connection;
        InstanceId = initialize.TryGetProperty("instanceId", out var id) && id.TryInt32(out var n) ? n : 0;
        InstanceName = initialize.TryGetProperty("instanceName", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString()! : "";
        Capabilities = initialize.TryGetProperty("capabilities", out var caps) && caps.ValueKind == JsonValueKind.Array
            ? caps.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.String).Select(c => c.GetString()!).ToHashSet()
            : [];
        Settings = new PluginSettings(initialize.TryGetProperty("settings", out var settings) ? settings.Clone() : default);
        MaxBatchEvents = initialize.TryGetProperty("maxBatchEvents", out var max) && max.TryInt32(out var m) && m > 0 ? m : 1000;
        MaxLineBytes = initialize.TryGetProperty("maxLineBytes", out var line) && line.TryInt32(out var l) && l >= 4096 ? l : 1024 * 1024;
        MaxConcurrentRequests = initialize.TryGetProperty("maxConcurrentRequests", out var concurrent) && concurrent.TryInt32(out var c) && c > 0 ? c : 4;
        _sending = new SemaphoreSlim(MaxConcurrentRequests, MaxConcurrentRequests);
    }

    public int InstanceId { get; }

    public string InstanceName { get; }

    /// <summary>The capabilities enabled for this process (on this node): a subset of the manifest's.</summary>
    public IReadOnlySet<string> Capabilities { get; }

    public PluginSettings Settings { get; }

    /// <summary>Most events the server takes in one <c>events</c> message; <see cref="SendEventsAsync"/> splits larger lists.</summary>
    public int MaxBatchEvents { get; }

    /// <summary>
    /// Longest line the server reads (<c>Plugins:MaxLineBytes</c>); <see cref="SendEventsAsync"/> keeps each message within
    /// it, and drops (as rejected) an event that alone doesn't fit.
    /// </summary>
    public int MaxLineBytes { get; }

    /// <summary>Most <c>events</c> requests the server stores at once; <see cref="SendEventsAsync"/> never has more outstanding.</summary>
    public int MaxConcurrentRequests { get; }

    /// <summary>
    /// How long one <c>events</c> message may take to be sent and answered (the server waits while its ingest queue is
    /// full) before <see cref="SendEventsAsync"/> throws <see cref="TimeoutException"/>; 5 minutes by default. It applies
    /// twice at most: to waiting for earlier messages to be written, then to writing the message and its answer (after any
    /// wait for a free request slot, see <see cref="MaxConcurrentRequests"/>).
    /// </summary>
    public TimeSpan EventsTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Sends events (CLEF objects, see <see cref="PluginEvents"/>) to the server and waits until they are queued for
    /// storage: while the server's ingest queue is full, this waits (back-pressure). The events go in messages of at most
    /// <see cref="MaxBatchEvents"/> events and <see cref="MaxLineBytes"/> bytes; an event that alone is larger is dropped,
    /// counted as rejected and logged.
    /// </summary>
    /// <remarks>
    /// The messages are sent in order. When one fails, the events of the messages before it were stored: a caller that
    /// sends the whole list again stores those twice.
    /// </remarks>
    /// <exception cref="PluginRpcException">The server answered with an error: the events of that message may not be stored.</exception>
    /// <exception cref="TimeoutException">A message wasn't answered within <see cref="EventsTimeout"/>: its events may or may not be stored.</exception>
    /// <exception cref="PluginConnectionClosedException">The server closed the connection (it is stopping the plugin).</exception>
    public async Task<PluginEventsResult> SendEventsAsync(IReadOnlyList<JsonObject> events, CancellationToken cancellationToken)
    {
        int accepted = 0, rejected = 0;
        var batch = new List<byte[]>();
        var batchBytes = 0;
        var room = MaxLineBytes - EnvelopeBytes;
        foreach (var e in events)
        {
            var bytes = Serialize(e);
            if (bytes.Length > room)
            {
                rejected++;
                Log(PluginLogLevel.Warning, $"An event of {bytes.Length} bytes was dropped: a message to the server is at most {MaxLineBytes} bytes (Plugins:MaxLineBytes).");
                continue;
            }

            if (batch.Count > 0 && (batch.Count == MaxBatchEvents || batchBytes + bytes.Length + 1 > room))
            {
                (accepted, rejected) = Add((accepted, rejected), await SendAsync(batch, cancellationToken));
                batch = [];
                batchBytes = 0;
            }

            batch.Add(bytes);
            batchBytes += bytes.Length + 1;
        }

        if (batch.Count > 0)
        {
            (accepted, rejected) = Add((accepted, rejected), await SendAsync(batch, cancellationToken));
        }

        return new PluginEventsResult(accepted, rejected);

        static (int, int) Add((int Accepted, int Rejected) total, (int Accepted, int Rejected) more) =>
            (total.Accepted + more.Accepted, total.Rejected + more.Rejected);
    }

    /// <summary>Writes a line to the server's log (prefixed with the instance); never blocks for long, never throws.</summary>
    public void Log(PluginLogLevel level, string message)
    {
        try
        {
            _ = _connection.NotifyAsync(
                PluginProtocol.Log,
                new JsonObject { ["level"] = level.ToString().ToLowerInvariant(), ["message"] = message },
                CancellationToken.None).ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
        }
        catch (Exception ex) when (ex is PluginConnectionClosedException or ObjectDisposedException)
        {
        }
    }

    private static byte[] Serialize(JsonObject e)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            e.WriteTo(writer);
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>One <c>events</c> message; one the server finds too large anyway is sent again in halves.</summary>
    private async Task<(int Accepted, int Rejected)> SendAsync(List<byte[]> batch, CancellationToken cancellationToken)
    {
        JsonElement result;
        PluginRpcException? tooLarge = null;
        await _sending.WaitAsync(cancellationToken);
        try
        {
            result = await _connection.RequestAsync(
                PluginProtocol.Events,
                writer =>
                {
                    writer.WriteStartObject();
                    writer.WriteStartArray("events");
                    foreach (var e in batch)
                    {
                        writer.WriteRawValue(e, skipInputValidation: true);
                    }

                    writer.WriteEndArray();
                    writer.WriteEndObject();
                },
                EventsTimeout,
                cancellationToken);
        }
        catch (PluginRpcException ex) when (ex.TooLarge)
        {
            tooLarge = ex;
            result = default;
        }
        finally
        {
            _sending.Release();
        }

        if (tooLarge is not null)
        {
            if (batch.Count == 1)
            {
                Log(PluginLogLevel.Warning, $"An event was dropped: {tooLarge.Message}");
                return (0, 1);
            }

            var half = batch.Count / 2;
            var first = await SendAsync(batch[..half], cancellationToken);
            var second = await SendAsync(batch[half..], cancellationToken);
            return (first.Accepted + second.Accepted, first.Rejected + second.Rejected);
        }

        return (
            result.TryMember("accepted", out var a) && a.TryInt32(out var na) ? na : 0,
            result.TryMember("rejected", out var r) && r.TryInt32(out var nr) ? nr : 0);
    }
}

/// <summary>
/// Runs a .NET plugin: speaks <see cref="PluginProtocol"/> on standard input and output and calls the plugin object,
/// which implements any of <see cref="IInputPlugin"/>, <see cref="IOutputPlugin"/> and <see cref="INotifierPlugin"/>
/// (and <see cref="IAsyncDisposable"/> or <see cref="IDisposable"/> to clean up). Returns the process exit code: 0 after
/// <c>shutdown</c> or when the server closes standard input, 1 when the plugin couldn't start or its input failed.
/// </summary>
/// <example><code>return await PluginRunner.RunAsync(context => new MyPlugin(context.Settings));</code></example>
public static class PluginRunner
{
    /// <summary>Longest line read from the server (an <c>events</c> batch can be several MiB).</summary>
    public const int MaxLineBytes = 64 * 1024 * 1024;

    /// <summary>
    /// Runs on the process's standard streams. <see cref="Console.Out"/> is sent to standard error meanwhile, so stray
    /// <c>Console.WriteLine</c> calls can't break the protocol (they end up in the server's log).
    /// </summary>
    /// <param name="create">Makes the plugin object once <c>initialize</c> arrives; throwing fails the start (the message goes to the server).</param>
    public static async Task<int> RunAsync(Func<PluginContext, object> create, CancellationToken cancellationToken = default)
    {
        var stdout = Console.OpenStandardOutput();
        Console.SetOut(Console.Error);
        await using var stdin = Console.OpenStandardInput();
        return await RunAsync(stdin, stdout, create, cancellationToken);
    }

    /// <summary>Runs on the given streams (tests).</summary>
    public static async Task<int> RunAsync(Stream input, Stream output, Func<PluginContext, object> create, CancellationToken cancellationToken = default)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var state = new State();
        PluginConnection connection = null!;
        connection = new PluginConnection(input, output, MaxLineBytes)
        {
            OnRequest = (method, parameters, ct) => HandleAsync(connection, state, create, method, parameters, stop, ct),
            OnProtocolError = error => Console.Error.WriteLine($"telltail plugin: {error}"),
        };

        await using (connection)
        {
            var reading = connection.RunAsync(stop.Token);
            await Task.WhenAny(reading, state.Stopped.Task);
            await stop.CancelAsync();

            if (state.Input is { } input2)
            {
                try
                {
                    await input2.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
                }
                catch (Exception)
                {
                    // Reported when it failed (below); a slow one is left behind.
                }
            }

            await DisposeAsync(state.Plugin);
            try
            {
                await reading.WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None);
            }
            catch (Exception)
            {
            }
        }

        return state.ExitCode;
    }

    private static async Task<JsonNode?> HandleAsync(
        PluginConnection connection, State state, Func<PluginContext, object> create, string method, JsonElement parameters,
        CancellationTokenSource stop, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stop.Token);
        switch (method)
        {
            case PluginProtocol.Initialize:
                return Initialize(connection, state, create, parameters, stop);
            case PluginProtocol.Events:
                if (Initialized(state) is not IOutputPlugin output)
                {
                    throw new PluginRpcException(PluginErrorCodes.MethodNotFound, "This plugin is not an output.", retry: false);
                }

                if (!parameters.TryGetProperty("events", out var events) || events.ValueKind != JsonValueKind.Array)
                {
                    throw new PluginRpcException(PluginErrorCodes.InvalidParams, "events: an array is required.", retry: false);
                }

                await output.SendAsync([.. events.EnumerateArray()], linked.Token);
                return null;
            case PluginProtocol.Notify:
                if (Initialized(state) is not INotifierPlugin notifier)
                {
                    throw new PluginRpcException(PluginErrorCodes.MethodNotFound, "This plugin is not a notifier.", retry: false);
                }

                await notifier.NotifyAsync(PluginNotification.Read(parameters), linked.Token);
                return null;
            case PluginProtocol.Shutdown:
                // Answered first; the runner stops once the reply is on its way.
                _ = Task.Delay(50, CancellationToken.None).ContinueWith(_ => state.Stopped.TrySetResult(), TaskScheduler.Default);
                return null;
            default:
                throw new PluginRpcException(PluginErrorCodes.MethodNotFound, $"Unknown method {method}.", retry: false);
        }
    }

    private static JsonNode Initialize(
        PluginConnection connection, State state, Func<PluginContext, object> create, JsonElement parameters, CancellationTokenSource stop)
    {
        lock (state)
        {
            if (state.Plugin is not null)
            {
                throw new PluginRpcException(PluginErrorCodes.InvalidRequest, "Already initialized.", retry: false);
            }

            if (!parameters.TryGetProperty("protocol", out var p) || !p.TryInt32(out var protocol) || protocol != PluginProtocol.Version)
            {
                throw new PluginRpcException(PluginErrorCodes.InvalidParams, $"This plugin speaks protocol {PluginProtocol.Version}.", retry: false);
            }

            var context = new PluginContext(connection, parameters);
            object plugin;
            try
            {
                plugin = create(context) ?? throw new InvalidOperationException("The plugin factory returned null.");
            }
            catch (PluginRpcException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new PluginRpcException(PluginErrorCodes.Failed, ex.Message, retry: false);
            }

            state.Plugin = plugin;
            if (context.Capabilities.Contains(PluginProtocol.InputCapability) && plugin is IInputPlugin input)
            {
                state.Input = Task.Run(async () =>
                {
                    try
                    {
                        await input.RunAsync(context, stop.Token);
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested)
                    {
                    }
                    catch (Exception ex)
                    {
                        await Console.Error.WriteLineAsync($"The input failed: {ex}");
                        state.ExitCode = 1;
                        state.Stopped.TrySetResult();
                    }
                });
            }

            var assembly = Assembly.GetEntryAssembly()?.GetName();
            return new JsonObject
            {
                ["name"] = assembly?.Name,
                ["version"] = assembly?.Version?.ToString(),
            };
        }
    }

    private static object Initialized(State state) =>
        Volatile.Read(ref state.Plugin) ?? throw new PluginRpcException(PluginErrorCodes.InvalidRequest, "Not initialized.");

    private static async Task DisposeAsync(object? plugin)
    {
        try
        {
            switch (plugin)
            {
                case IAsyncDisposable asyncDisposable:
                    await asyncDisposable.DisposeAsync();
                    break;
                case IDisposable disposable:
                    disposable.Dispose();
                    break;
            }
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync($"Disposing the plugin failed: {ex.Message}");
        }
    }

    private sealed class State
    {
        public object? Plugin;
        public Task? Input;
        public volatile int ExitCode;
        public readonly TaskCompletionSource Stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
