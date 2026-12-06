using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TellTail.Plugins;

/// <summary>The instance a plugin process runs for, and its way to talk back to the server.</summary>
public sealed class PluginContext
{
    private readonly PluginConnection _connection;

    internal PluginContext(PluginConnection connection, JsonElement initialize)
    {
        _connection = connection;
        InstanceId = initialize.TryGetProperty("instanceId", out var id) && id.TryGetInt32(out var n) ? n : 0;
        InstanceName = initialize.TryGetProperty("instanceName", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString()! : "";
        Capabilities = initialize.TryGetProperty("capabilities", out var caps) && caps.ValueKind == JsonValueKind.Array
            ? caps.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.String).Select(c => c.GetString()!).ToHashSet()
            : [];
        Settings = new PluginSettings(initialize.TryGetProperty("settings", out var settings) ? settings.Clone() : default);
        MaxBatchEvents = initialize.TryGetProperty("maxBatchEvents", out var max) && max.TryGetInt32(out var m) && m > 0 ? m : 1000;
    }

    public int InstanceId { get; }

    public string InstanceName { get; }

    /// <summary>The capabilities enabled for this process (on this node): a subset of the manifest's.</summary>
    public IReadOnlySet<string> Capabilities { get; }

    public PluginSettings Settings { get; }

    /// <summary>Most events the server takes in one <c>events</c> message; <see cref="SendEventsAsync"/> splits larger lists.</summary>
    public int MaxBatchEvents { get; }

    /// <summary>
    /// Sends events (CLEF objects, see <see cref="PluginEvents"/>) to the server and waits until they are queued for
    /// storage: while the server's ingest queue is full, this waits (back-pressure).
    /// </summary>
    public async Task<PluginEventsResult> SendEventsAsync(IReadOnlyList<JsonObject> events, CancellationToken cancellationToken)
    {
        int accepted = 0, rejected = 0;
        for (var i = 0; i < events.Count; i += MaxBatchEvents)
        {
            var batch = events.Skip(i).Take(MaxBatchEvents).ToList();
            var result = await _connection.RequestAsync(
                PluginProtocol.Events,
                writer =>
                {
                    writer.WriteStartObject();
                    writer.WriteStartArray("events");
                    foreach (var e in batch)
                    {
                        e.WriteTo(writer);
                    }

                    writer.WriteEndArray();
                    writer.WriteEndObject();
                },
                Timeout.InfiniteTimeSpan,
                cancellationToken);
            accepted += result.TryGetProperty("accepted", out var a) && a.TryGetInt32(out var na) ? na : 0;
            rejected += result.TryGetProperty("rejected", out var r) && r.TryGetInt32(out var nr) ? nr : 0;
        }

        return new PluginEventsResult(accepted, rejected);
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

            if (!parameters.TryGetProperty("protocol", out var p) || !p.TryGetInt32(out var protocol) || protocol != PluginProtocol.Version)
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
