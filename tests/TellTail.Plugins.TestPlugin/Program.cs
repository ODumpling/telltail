using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TellTail.Plugins;

if (args is ["sleep", var childPidPath])
{
    // The child "spawn-child" starts: records its id and waits to be killed.
    File.WriteAllText(childPidPath, Environment.ProcessId.ToString());
    Thread.Sleep(Timeout.Infinite);
    return 0;
}

// As PluginRunner.RunAsync(create) does, with standard input that "no-read" can stop reading and standard output that
// "close-stdout" can close.
var stdout = StandardOutput.Open();
Console.SetOut(Console.Error);
var stdin = new PausableStream(Console.OpenStandardInput());
return await PluginRunner.RunAsync(stdin, stdout, context => new TestPlugin(context, stdin));

/// <summary>Behaves as its <c>mode</c> setting says; appends what it receives to <c>recordPath</c> (one JSON object per line).</summary>
internal sealed class TestPlugin : IInputPlugin, IOutputPlugin, INotifierPlugin
{
    private readonly PluginContext _context;
    private readonly string _mode;
    private readonly string? _record;
    private readonly Lock _lock = new();
    private int _failuresLeft;

    public TestPlugin(PluginContext context, PausableStream stdin)
    {
        _context = context;
        _mode = context.Settings.GetString("mode") ?? "output";
        _record = context.Settings.GetString("recordPath");
        _failuresLeft = (int)(context.Settings.GetNumber("failTimes") ?? 0);
        var delay = TimeSpan.FromMilliseconds(context.Settings.GetNumber("delayMs") ?? 200);
        if (context.Settings.GetString("pidPath") is { } pidPath)
        {
            File.WriteAllText(pidPath, Environment.ProcessId.ToString());
        }

        Record(new JsonObject
        {
            ["started"] = true,
            ["capabilities"] = new JsonArray([.. context.Capabilities.Order().Select(c => (JsonNode)c)]),
            ["token"] = context.Settings.GetString("token"),
            ["instance"] = context.InstanceName,
        });
        Console.Error.WriteLine($"test plugin starting in mode {_mode}");
        switch (_mode)
        {
            case "crash-on-start":
                Environment.Exit(3);
                break;
            case "hang-start":
                Thread.Sleep(Timeout.Infinite);
                break;
            case "crash-after":
                _ = Task.Delay(delay).ContinueWith(_ => Environment.Exit(4), TaskScheduler.Default);
                break;
            case "garbage":
                WriteRaw("this is not JSON\n[1,2,3]\n{\"jsonrpc\":\"2.0\",\"id\":999999,\"result\":{}}\n{\"neither\":true}\n"u8);
                break;
            case "huge-line":
                WriteRaw(Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"method\":\"log\",\"params\":{\"message\":\"" + new string('x', 2 * 1024 * 1024) + "\"}}\n"));
                break;
            case "env":
                Record(new JsonObject { ["env"] = new JsonArray([.. Environment.GetEnvironmentVariables().Keys.Cast<string>().Order().Select(k => (JsonNode)k)]) });
                break;
            case "no-read":
                // Stops reading requests (after this one): the server's writes block once the pipe is full.
                stdin.Pause();
                break;
            case "close-stdout":
                // Its output ends (before initialize is answered), then it exits.
                StandardOutput.Close();
                Environment.Exit(5);
                break;
            case "spawn-child":
                // Starts a child that outlives it, then exits.
                var child = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
                child.ArgumentList.Add(typeof(TestPlugin).Assembly.Location);
                child.ArgumentList.Add("sleep");
                child.ArgumentList.Add(context.Settings.GetString("childPidPath")!);
                Process.Start(child);
                _ = Task.Delay(delay).ContinueWith(_ => Environment.Exit(6), TaskScheduler.Default);
                break;
        }

        context.Log(PluginLogLevel.Information, $"test plugin started in mode {_mode}");
    }

    public async Task RunAsync(PluginContext context, CancellationToken cancellationToken)
    {
        if (_mode != "input")
        {
            return;
        }

        var count = (int)(context.Settings.GetNumber("count") ?? 3);
        var padding = new string('p', (int)(context.Settings.GetNumber("padBytes") ?? 0));
        var events = Enumerable.Range(1, count).Select(n => PluginEvents.Create(
            "Test event {N} from {Instance}",
            level: n == 1 ? "Warning" : null,
            properties: [new("N", n), new("Instance", context.InstanceName), new("Secretish", "password=hunter2"), new("Padding", padding)])).ToList();
        events.Add(new JsonObject { ["not"] = "an event" });
        if (context.Settings.GetBoolean("hugeEvent") == true)
        {
            // Larger than a line the server reads, alone: dropped by the SDK, counted as rejected.
            events.Add(PluginEvents.Create("Huge", properties: [new("Padding", new string('h', context.MaxLineBytes))]));
        }
        var result = await context.SendEventsAsync(events, cancellationToken);
        Record(new JsonObject { ["sent"] = result.Accepted, ["rejected"] = result.Rejected });
        await Task.Delay(Timeout.Infinite, cancellationToken);
    }

    public async Task SendAsync(IReadOnlyList<JsonElement> events, CancellationToken cancellationToken)
    {
        if (_mode == "hang")
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        if (Interlocked.Decrement(ref _failuresLeft) >= 0)
        {
            throw _mode == "reject"
                ? new PluginRpcException(PluginErrorCodes.Failed, "Refusing as asked (failTimes).", retry: false)
                : new InvalidOperationException("Failing as asked (failTimes).");
        }

        Record(new JsonObject { ["events"] = new JsonArray([.. events.Select(e => JsonNode.Parse(e.GetRawText()))]) });
    }

    public Task NotifyAsync(PluginNotification notification, CancellationToken cancellationToken)
    {
        if (Interlocked.Decrement(ref _failuresLeft) >= 0)
        {
            // "too-large": says the notification is too large, leaving retry as the SDK defaults it (true).
            throw _mode == "too-large"
                ? new PluginRpcException(PluginErrorCodes.Failed, "Too large as asked (failTimes).", tooLarge: true)
                : new PluginRpcException(PluginErrorCodes.Failed, "Failing as asked (failTimes).");
        }

        Record(new JsonObject
        {
            ["notify"] = new JsonObject
            {
                ["kind"] = notification.Kind,
                ["delivery"] = notification.Delivery,
                ["timestamp"] = notification.Timestamp,
                ["channel"] = notification.ChannelName,
                ["message"] = JsonNode.Parse(notification.Message.GetRawText()),
            },
        });
        return Task.CompletedTask;
    }

    private static void WriteRaw(ReadOnlySpan<byte> bytes)
    {
        // Not disposed: that could close the process's standard output.
        var stdout = Console.OpenStandardOutput();
        stdout.Write(bytes);
        stdout.Flush();
    }

    private void Record(JsonObject entry)
    {
        if (_record is null)
        {
            return;
        }

        lock (_lock)
        {
            File.AppendAllText(_record, entry.ToJsonString() + "\n");
        }
    }
}

/// <summary>Standard input that can stop being read: once paused, reads wait forever (until cancelled).</summary>
internal sealed class PausableStream(Stream inner) : Stream
{
    private volatile bool _paused;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public void Pause() => _paused = true;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_paused)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        return await inner.ReadAsync(buffer, cancellationToken);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count).GetAwaiter().GetResult();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>
/// The process's standard output, and closing it for real: on Linux and macOS <see cref="Console.OpenStandardOutput()"/>
/// wraps a duplicate of descriptor 1 (so both must be closed for the pipe to end), on Windows the handle itself (which
/// disposing the stream leaves open).
/// </summary>
internal static class StandardOutput
{
    private static Stream? _stream;

    /// <summary>The stream the plugin writes its messages to.</summary>
    public static Stream Open() => _stream = Console.OpenStandardOutput();

    public static void Close()
    {
        _stream?.Dispose();
        if (OperatingSystem.IsWindows())
        {
            CloseHandle(GetStdHandle(-11));
        }
        else if (OperatingSystem.IsLinux())
        {
            try
            {
                CloseLinux(1);
            }
            catch (DllNotFoundException)
            {
                // musl (e.g. Alpine) has no libc.so.6.
                CloseUnix(1);
            }
        }
        else
        {
            CloseUnix(1);
        }
    }

#pragma warning disable SYSLIB1054 // Blittable arguments: DllImport needs no generated marshalling (or unsafe code).
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int handle);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("libc.so.6", EntryPoint = "close")]
    private static extern int CloseLinux(int fd);

    [DllImport("libc", EntryPoint = "close")]
    private static extern int CloseUnix(int fd);
#pragma warning restore SYSLIB1054
}
