using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TellTail.Core;
using TellTail.Plugins;

namespace TellTail.Server;

/// <summary>A plugin couldn't be started (or answered <c>initialize</c> with an error); the message says why.</summary>
public sealed class PluginStartException(string message) : Exception(message);

/// <summary>What starting one plugin process takes.</summary>
/// <param name="Capabilities">The capabilities enabled for this process on this node (in <c>initialize</c>).</param>
/// <param name="Settings">The instance's settings, secrets included.</param>
/// <param name="OnEvents">Stores the events of an input's <c>events</c> message; returns the reply.</param>
internal sealed record PluginStart(
    InstalledPlugin Plugin,
    int InstanceId,
    string InstanceName,
    IReadOnlyList<string> Capabilities,
    JsonObject Settings,
    PluginOptions Options,
    Func<JsonElement, CancellationToken, Task<JsonNode>> OnEvents,
    PluginLog Log,
    FailureText Failures);

/// <summary>
/// One running plugin process and its <see cref="PluginConnection"/>: started with a scrubbed environment (no
/// configuration variables of the server's), its standard error logged line by line (capped, rate limited), malformed
/// output skipped and logged. <see cref="Exited"/> completes when the process exits, closes its standard output (then it
/// is killed if it doesn't exit within a second) or stops reading its input (a write to it didn't finish in time: then it
/// is killed at once). Stopping asks it to <c>shutdown</c>, then kills it and the processes it started
/// (<see cref="PluginProcessTree"/>), which are also killed when it exits by itself.
/// </summary>
internal sealed class PluginProcess : IAsyncDisposable
{
    /// <summary>
    /// Input <c>events</c> requests being stored at once; while that many are, as many more wait (answers to the server's
    /// own requests are still read), and beyond those the server stops reading the plugin's output until one is answered,
    /// so a plugin that doesn't wait for answers blocks on writing (back-pressure). Sent in <c>initialize</c>.
    /// </summary>
    internal const int MaxConcurrentRequests = 4;

    /// <summary>Longest standard error line logged; the rest of the line is dropped.</summary>
    private const int MaxStderrLine = 4096;

    /// <summary>Input <c>events</c> notifications being stored at once; beyond it they are dropped (requests wait instead).</summary>
    private const int MaxPendingNotifications = 4;

    /// <summary>How long a plugin that closed its standard output gets to exit by itself (its exit code is then its own) before it is killed.</summary>
    private static readonly TimeSpan ExitGrace = TimeSpan.FromSeconds(1);

    private readonly Process _process;
    private readonly PluginProcessTree _tree;
    private readonly PluginStart _start;
    private readonly PluginConnection _connection;
    private readonly Task _reading;
    private readonly Task _stderr;
    private readonly CancellationTokenSource _stopping = new();
    private readonly SemaphoreSlim _notifications = new(MaxPendingNotifications);
    private volatile string? _killedBecause;
    private int _disposed;

    private PluginProcess(Process process, PluginProcessTree tree, PluginStart start)
    {
        _process = process;
        _tree = tree;
        _start = start;
        var log = start.Log;
        _connection = new PluginConnection(process.StandardOutput.BaseStream, process.StandardInput.BaseStream, start.Options.MaxLineBytes)
        {
            OnRequest = HandleRequestAsync,
            OnNotification = HandleNotification,
            OnProtocolError = error => log.Write(LogLevel.Warning, error),
            MaxConcurrentRequests = MaxConcurrentRequests,
            WriteTimeout = start.Options.RequestTimeout,
        };
        _reading = Task.Run(() => _connection.RunAsync(CancellationToken.None));
        _stderr = Task.Run(ReadStandardErrorAsync);
        Exited = WaitForExitAsync();
    }

    /// <summary>Completes when the process has exited (or stopped talking and was killed); never faults.</summary>
    public Task Exited { get; }

    /// <summary>The exit code once exited; null before (or once disposed).</summary>
    public int? ExitCode
    {
        get
        {
            try
            {
                return _process.HasExited ? _process.ExitCode : null;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }
    }

    /// <summary>Why the process ended, once <see cref="Exited"/>: <c>Exited with code N</c>, or why it was killed.</summary>
    public string ExitDescription => _killedBecause ?? $"Exited{ExitText()}";

    /// <summary>Whether a write to the plugin didn't finish in time (it isn't reading its input); it is then killed.</summary>
    public bool Broken => _connection.IsBroken;

    /// <summary>What the plugin reported in its <c>initialize</c> reply.</summary>
    public string? ReportedVersion { get; private set; }

    public IReadOnlyList<string> Capabilities => _start.Capabilities;

    /// <summary>Starts the process and initializes it; throws <see cref="PluginStartException"/> (the process killed) when it can't.</summary>
    public static async Task<PluginProcess> StartAsync(PluginStart start, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = start.Plugin.Folder,
            CreateNoWindow = true,
        };
        foreach (var arg in start.Plugin.Manifest.Args)
        {
            info.ArgumentList.Add(arg);
        }

        if (!File.Exists(start.Plugin.CommandPath))
        {
            // Removed since it was found (checked here too: through setsid, a missing program would look like a crash).
            throw new PluginStartException($"Couldn't start {Path.GetFileName(start.Plugin.CommandPath)}: it doesn't exist (any more).");
        }

        var ownSession = PluginProcessTree.Prepare(info, start.Plugin.CommandPath);
        ScrubEnvironment(info.Environment);
        info.Environment[PluginProtocol.InstanceEnvironmentVariable] = start.InstanceId.ToString(CultureInfo.InvariantCulture);
        info.Environment[PluginProtocol.ProtocolEnvironmentVariable] = PluginProtocol.Version.ToString(CultureInfo.InvariantCulture);

        Process process;
        try
        {
            process = Process.Start(info) ?? throw new PluginStartException("The process didn't start.");
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new PluginStartException($"Couldn't start {Path.GetFileName(start.Plugin.CommandPath)}: {start.Failures.Of(ex)}");
        }

        var plugin = new PluginProcess(process, PluginProcessTree.Track(process, ownSession), start);
        try
        {
            var parameters = new JsonObject
            {
                ["protocol"] = PluginProtocol.Version,
                ["instanceId"] = start.InstanceId,
                ["instanceName"] = start.InstanceName,
                ["plugin"] = start.Plugin.Manifest.Id,
                ["capabilities"] = new JsonArray([.. start.Capabilities.Select(c => (JsonNode)c)]),
                ["settings"] = start.Settings.DeepClone(),
                ["maxBatchEvents"] = start.Options.MaxBatchEvents,
                ["maxLineBytes"] = start.Options.MaxLineBytes,
                ["maxConcurrentRequests"] = MaxConcurrentRequests,
            };
            var initialize = plugin._connection.RequestAsync(PluginProtocol.Initialize, parameters, start.Options.StartTimeout, cancellationToken);
            await Task.WhenAny(initialize, plugin.Exited);
            if (!initialize.IsCompleted)
            {
                // It fails once the connection is disposed (below): observed, so its failure isn't unobserved.
                _ = initialize.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                throw new PluginStartException($"{plugin.ExitDescription} while starting.");
            }

            var result = await initialize;
            plugin.ReportedVersion = result.ValueKind == JsonValueKind.Object && result.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String
                ? Truncate(v.GetString()!, 50)
                : null;
            return plugin;
        }
        catch (Exception ex)
        {
            if (ex is PluginConnectionClosedException)
            {
                // It closed its output: it is most likely exiting, so its own exit code is reported.
                await plugin.Exited.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }

            await plugin.KillAsync();

            // Read before disposing: the process can't be asked afterwards.
            var exited = plugin.ExitDescription;
            await plugin.DisposeAsync();
            throw ex switch
            {
                PluginStartException => ex,
                TimeoutException => new PluginStartException($"No answer to initialize within {start.Options.StartTimeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s."),
                PluginRpcException rpc => new PluginStartException($"initialize failed: {Truncate(rpc.Message, 500)}"),
                PluginConnectionClosedException => new PluginStartException($"{exited} while starting."),
                OperationCanceledException => ex,
                _ => new PluginStartException($"Starting failed: {start.Failures.Of(ex)}"),
            };
        }
    }

    /// <summary>
    /// Sends a request: waiting for earlier writes to the plugin, and then writing it and the answer, each within
    /// <see cref="PluginOptions.RequestTimeout"/>; failures are thrown as
    /// <see cref="PluginRpcException"/>, <see cref="TimeoutException"/> (then <see cref="Broken"/> says whether the
    /// plugin wasn't reading) or <see cref="PluginConnectionClosedException"/>.
    /// </summary>
    public Task<JsonElement> RequestAsync(string method, Action<Utf8JsonWriter> writeParameters, CancellationToken cancellationToken) =>
        _connection.RequestAsync(method, writeParameters, _start.Options.RequestTimeout, cancellationToken);

    /// <summary>Asks the plugin to shut down, then kills its process tree if it hasn't exited within <see cref="PluginOptions.StopTimeout"/>.</summary>
    public async Task StopAsync()
    {
        await _stopping.CancelAsync();
        if (!Exited.IsCompleted)
        {
            try
            {
                using var timeout = new CancellationTokenSource(_start.Options.StopTimeout);
                await _connection.RequestAsync(PluginProtocol.Shutdown, (JsonNode?)null, _start.Options.StopTimeout, timeout.Token);
                await Exited.WaitAsync(timeout.Token);
            }
            catch (Exception)
            {
                // Didn't answer or didn't exit in time.
            }
        }

        await KillAsync();
    }

    /// <summary>Kills the process and what it started (if still running); never throws.</summary>
    public async Task KillAsync()
    {
        KillNow();
        try
        {
            await Exited.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        await _stopping.CancelAsync();
        await _connection.DisposeAsync();
        try
        {
            await Task.WhenAll(_reading, _stderr).WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (Exception)
        {
        }

        _tree.Dispose();
        _process.Dispose();
        _stopping.Dispose();
    }

    /// <summary>" with code N" once exited.</summary>
    public string ExitText() => ExitCode is { } code ? $" with code {code.ToString(CultureInfo.InvariantCulture)}" : "";

    /// <summary>
    /// Leaves out the server's own configuration: variables in the <c>Section__Key</c> form (connection strings, sign-in
    /// secrets) and <c>ASPNETCORE_*</c>/<c>TELLTAIL*</c> ones. Plugins get their settings through <c>initialize</c>.
    /// </summary>
    internal static void ScrubEnvironment(IDictionary<string, string?> environment)
    {
        foreach (var name in environment.Keys.ToList())
        {
            if (name.Contains("__", StringComparison.Ordinal)
                || name.StartsWith("ASPNETCORE_", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("TELLTAIL", StringComparison.OrdinalIgnoreCase))
            {
                environment.Remove(name);
            }
        }
    }

    private static string Truncate(string text, int length) => text.Length > length ? text[..length] + "…" : text;

    /// <summary>Kills the process tree (the process, if it still runs, and what it started); never throws.</summary>
    private void KillNow()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
        }

        _tree.Kill();
    }

    private async Task WaitForExitAsync()
    {
        try
        {
            var exit = _process.WaitForExitAsync();

            // Closing its standard output counts as exiting: it can't talk any more. So does not reading its input.
            await Task.WhenAny(exit, Task.Delay(Timeout.Infinite, _connection.Closed));
            if (!exit.IsCompleted)
            {
                if (!_connection.IsBroken)
                {
                    await Task.WhenAny(exit, Task.Delay(ExitGrace));
                }

                if (!exit.IsCompleted)
                {
                    _killedBecause ??= _connection.IsBroken
                        ? $"Killed: it didn't read its input within {_start.Options.RequestTimeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s"
                        : "Killed: it closed its standard output";
                    KillNow();
                    await exit.WaitAsync(TimeSpan.FromSeconds(10));
                }
            }

            // What it started and left running.
            _tree.Kill();
        }
        catch (Exception)
        {
            // Never faults.
        }
    }

    private async Task<JsonNode?> HandleRequestAsync(string method, JsonElement parameters, CancellationToken cancellationToken)
    {
        if (method != PluginProtocol.Events)
        {
            throw new PluginRpcException(PluginErrorCodes.MethodNotFound, $"Unknown method {method}.", retry: false);
        }

        if (!_start.Capabilities.Contains(PluginProtocol.InputCapability))
        {
            throw new PluginRpcException(PluginErrorCodes.InvalidRequest, "input isn't enabled for this process (on this node).", retry: false);
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
        try
        {
            return await _start.OnEvents(parameters, linked.Token);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            // Cancelled before the events were queued (once queued, the sink answers itself).
            throw new PluginRpcException(PluginErrorCodes.Failed, "Not stored: the plugin is stopping.");
        }
    }

    private void HandleNotification(string method, JsonElement parameters)
    {
        switch (method)
        {
            case PluginProtocol.Log:
                var level = parameters.TryGetProperty("level", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() : null;
                var message = parameters.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                _start.Log.Write(
                    level?.ToLowerInvariant() switch
                    {
                        "debug" or "trace" or "verbose" => LogLevel.Debug,
                        "warning" or "warn" => LogLevel.Warning,
                        "error" or "fatal" or "critical" => LogLevel.Error,
                        _ => LogLevel.Information,
                    },
                    message ?? "");
                break;
            case PluginProtocol.Events when _start.Capabilities.Contains(PluginProtocol.InputCapability):
                if (!_notifications.Wait(0))
                {
                    _start.Log.Write(LogLevel.Warning, "An events notification was dropped: too many are being stored; send events as requests to wait instead.");
                    return;
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await _start.OnEvents(parameters, _stopping.Token);
                    }
                    catch (Exception ex)
                    {
                        _start.Log.Write(LogLevel.Warning, $"Events sent as a notification weren't stored: {ex.Message}");
                    }
                    finally
                    {
                        _notifications.Release();
                    }
                });
                break;
            case PluginProtocol.Events:
                _start.Log.Write(LogLevel.Warning, "Events were dropped: input isn't enabled for this process (on this node).");
                break;
            default:
                _start.Log.Write(LogLevel.Warning, $"An unknown notification was skipped ({Truncate(method, 50)}).");
                break;
        }
    }

    private async Task ReadStandardErrorAsync()
    {
        var reader = _process.StandardError;
        var buffer = new char[4096];
        var line = new StringBuilder();
        var dropping = false;
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer, CancellationToken.None)) > 0)
            {
                for (var i = 0; i < read; i++)
                {
                    var c = buffer[i];
                    if (c == '\n')
                    {
                        Flush(line);
                        dropping = false;
                    }
                    else if (!dropping)
                    {
                        line.Append(c);
                        if (line.Length >= MaxStderrLine)
                        {
                            line.Append('…');
                            Flush(line);
                            dropping = true;
                        }
                    }
                }
            }

            Flush(line);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }

        void Flush(StringBuilder text)
        {
            var value = text.ToString().TrimEnd('\r');
            text.Clear();
            if (value.Length > 0)
            {
                _start.Log.Write(LogLevel.Information, value);
            }
        }
    }
}

/// <summary>
/// An instance's lines in the server log (standard error, <c>log</c> messages, protocol errors), prefixed with the
/// instance: control characters replaced, at most <see cref="PluginOptions.MaxLogLinesPerMinute"/> a minute (the rest
/// counted, and the count logged).
/// </summary>
public sealed partial class PluginLog(ILogger logger, string instance, int maxPerMinute, TimeProvider time)
{
    private const int MaxMessageLength = 4096;
    private readonly Lock _lock = new();
    private long _windowStart = long.MinValue;
    private int _count;
    private int _suppressed;

    public void Write(LogLevel level, string message)
    {
        if (!logger.IsEnabled(level))
        {
            return;
        }

        int suppressed;
        lock (_lock)
        {
            var now = time.GetUtcNow().UtcTicks;
            suppressed = 0;
            if (now - _windowStart >= TimeSpan.TicksPerMinute)
            {
                suppressed = _suppressed;
                _windowStart = now;
                _count = 0;
                _suppressed = 0;
            }

            if (++_count > maxPerMinute)
            {
                _suppressed++;
                return;
            }
        }

        if (suppressed > 0)
        {
            LogSuppressed(logger, instance, suppressed);
        }

        LogLine(logger, level, instance, Clean(message));
    }

    private static string Clean(string message)
    {
        if (message.Length > MaxMessageLength)
        {
            message = message[..MaxMessageLength] + "…";
        }

        return message.Any(char.IsControl) ? string.Concat(message.Select(c => c == '\t' ? ' ' : char.IsControl(c) ? '�' : c)) : message;
    }

    [LoggerMessage("Plugin instance {Instance}: {Message}")]
    private static partial void LogLine(ILogger logger, LogLevel level, string instance, string message);

    [LoggerMessage(LogLevel.Warning, "Plugin instance {Instance}: {Count} lines weren't logged (Plugins:MaxLogLinesPerMinute)")]
    private static partial void LogSuppressed(ILogger logger, string instance, int count);
}
