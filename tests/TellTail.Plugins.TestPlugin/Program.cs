using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TellTail.Plugins;

return await PluginRunner.RunAsync(context => new TestPlugin(context));

/// <summary>Behaves as its <c>mode</c> setting says; appends what it receives to <c>recordPath</c> (one JSON object per line).</summary>
internal sealed class TestPlugin : IInputPlugin, IOutputPlugin, INotifierPlugin
{
    private readonly PluginContext _context;
    private readonly string _mode;
    private readonly string? _record;
    private readonly Lock _lock = new();
    private int _failuresLeft;

    public TestPlugin(PluginContext context)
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
        var events = Enumerable.Range(1, count).Select(n => PluginEvents.Create(
            "Test event {N} from {Instance}",
            level: n == 1 ? "Warning" : null,
            properties: [new("N", n), new("Instance", context.InstanceName), new("Secretish", "password=hunter2")])).ToList();
        events.Add(new JsonObject { ["not"] = "an event" });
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
            throw new InvalidOperationException("Failing as asked (failTimes).");
        }

        Record(new JsonObject { ["events"] = new JsonArray([.. events.Select(e => JsonNode.Parse(e.GetRawText()))]) });
    }

    public Task NotifyAsync(PluginNotification notification, CancellationToken cancellationToken)
    {
        if (Interlocked.Decrement(ref _failuresLeft) >= 0)
        {
            throw new PluginRpcException(PluginErrorCodes.Failed, "Failing as asked (failTimes).");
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
