using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using TellTail.Agent.Inputs;
using TellTail.Shipping;

namespace TellTail.Agent.Tests;

/// <summary>
/// The whole agent (<see cref="AgentRunner"/>): files read, buffered and sent to a receiver as CLEF or OTLP with the API
/// key; held in the buffer while the server is down or the agent stopped, then delivered; 413 halves batches.
/// </summary>
public sealed class PipelineTests : IDisposable
{
    private readonly TempFolder _folder = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Logs => Directory.CreateDirectory(_folder["logs"]).FullName;

    public void Dispose() => _folder.Dispose();

    [Fact]
    public async Task Clef_requests_carry_the_events_and_the_api_key()
    {
        var receiver = new FakeReceiver();
        await using (var agent = Start(receiver, o => (o.Server.Kind, o.Server.ApiKey) = ("clef", "agent-key-1")))
        {
            Append("app.log", "{\"@t\":\"2026-12-06T09:00:00Z\",\"@mt\":\"Order {OrderId} placed\",\"OrderId\":42}\nWARN Disk {almost} full\n");
            await Wait.UntilAsync(() => receiver.Accepted.Count == 2, "both events arrived");
        }

        var request = receiver.Requests.First();
        Assert.Equal("http://receiver.example:5341/ingest/clef", request.Url.ToString());
        Assert.Equal("Bearer agent-key-1", request.Headers["Authorization"]);
        Assert.StartsWith("TellTail-Agent/", request.Headers["User-Agent"], StringComparison.Ordinal);
        var events = receiver.Accepted;
        Assert.Equal(("Order 42 placed", 42), (events[0].Message, events[0].Attributes["OrderId"].GetInt32()));
        Assert.Equal(("WARN Disk {almost} full", "Warning"), (events[1].Message, events[1].Level));

        // CLEF carries the service, environment and resource as properties.
        Assert.Equal("shop", events[0].Attributes["Service"].GetString());
        Assert.Equal("payments", events[0].Attributes["team"].GetString());
        Assert.Equal(Path.Combine(Logs, "app.log"), events[0].Attributes[LineParser.FilePathAttribute].GetString());
    }

    [Fact]
    public async Task Otlp_requests_keep_the_service_and_resource()
    {
        var receiver = new FakeReceiver();
        await using (var agent = Start(receiver, o => (o.Server.ApiKey, o.Server.ApiKeyHeader) = ("otlp-key", "X-Api-Key")))
        {
            Append("app.log", "ERROR something broke\n");
            await Wait.UntilAsync(() => receiver.Accepted.Count == 1, "the event arrived");
        }

        var request = receiver.Requests.Single();
        Assert.Equal("http://receiver.example:5341/v1/logs", request.Url.ToString());
        Assert.Equal("otlp-key", request.Headers["X-Api-Key"]);
        Assert.False(request.Headers.ContainsKey("Authorization"));
        var e = request.Events.Single();
        Assert.Equal(("ERROR something broke", "Error", "shop", "prod"), (e.Message, e.Level, e.Service, e.Environment));
        Assert.Equal("agent-host", e.Resource["host.name"]);
        Assert.Equal("payments", e.Attributes["team"].GetString());
    }

    [Fact]
    public async Task Events_wait_in_the_buffer_while_the_server_is_down()
    {
        var up = false;
        var receiver = new FakeReceiver { Respond = _ => new HttpResponseMessage(up ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable) };
        await using (var agent = Start(receiver))
        {
            Append("app.log", string.Concat(Enumerable.Range(1, 50).Select(i => $"line {i}\n")));
            await Wait.UntilAsync(() => agent.Runner.Buffer?.Queue.Events == 50 && receiver.Requests.Count >= 3, "all buffered and retried");
            Assert.Empty(receiver.Accepted);
            up = true;
            await Wait.UntilAsync(() => receiver.Accepted.Count == 50, "all delivered once the server is back");
            await Wait.UntilAsync(() => agent.Runner.Buffer!.Queue.Events == 0, "the buffer emptied");
        }

        Assert.Equal(Enumerable.Range(1, 50).Select(i => $"line {i}"), receiver.Accepted.Select(e => e.Message));
    }

    [Fact]
    public async Task Events_buffered_when_the_agent_stops_are_sent_after_it_starts_again_and_files_are_not_read_twice()
    {
        var down = new FakeReceiver { Respond = _ => new HttpResponseMessage(HttpStatusCode.BadGateway) };
        await using (var agent = Start(down))
        {
            Append("app.log", "first\nsecond\n");
            await Wait.UntilAsync(() => agent.Runner.Buffer?.Queue.Events == 2, "buffered");
        }

        var up = new FakeReceiver();
        await using (var agent = Start(up))
        {
            Append("app.log", "third\n");
            await Wait.UntilAsync(() => up.Accepted.Count == 3, "delivered after the restart");
            await Task.Delay(300, Ct);
        }

        Assert.Equal(["first", "second", "third"], up.Accepted.Select(e => e.Message));
    }

    [Fact]
    public async Task Too_large_requests_are_halved()
    {
        var receiver = new FakeReceiver
        {
            Respond = r => new HttpResponseMessage(r.Events.Count > 3 ? HttpStatusCode.RequestEntityTooLarge : HttpStatusCode.OK),
        };
        await using (var agent = Start(receiver))
        {
            Append("app.log", string.Concat(Enumerable.Range(1, 20).Select(i => $"line {i}\n")));
            await Wait.UntilAsync(() => receiver.Accepted.Count == 20, "all delivered in smaller requests");
        }

        Assert.All(receiver.Requests.Where(r => r.Headers.ContainsKey("x-test-accepted")), r => Assert.True(r.Events.Count <= 3));
        Assert.Equal(Enumerable.Range(1, 20).Select(i => $"line {i}"), receiver.Accepted.Select(e => e.Message));
    }

    [Fact]
    public async Task Waits_for_appends_end_on_their_timeout_or_cancellation_even_once_the_buffer_is_closed()
    {
        // On stop the shipper's wait is cancelled as the buffer closes: whichever comes first, the wait must end. Each wait
        // gets a buffer of its own, so each is the first (and only) wait pending when its buffer closes.
        using var timingOutQueue = ForwardingQueue.Open(_folder["timing-out"], 1024 * 1024);
        var timingOut = new EventBuffer(timingOutQueue, TimeProvider.System, NullLogger<EventBuffer>.Instance);
        var timesOut = timingOut.WaitForAppendAsync(TimeSpan.FromMilliseconds(100), Ct);
        await timingOut.DisposeAsync();
        Assert.False(await Wait.EndedAsync(timesOut, "the wait that times out"));

        using var cancelledQueue = ForwardingQueue.Open(_folder["cancelled"], 1024 * 1024);
        var cancelledBuffer = new EventBuffer(cancelledQueue, TimeProvider.System, NullLogger<EventBuffer>.Instance);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var cancelled = cancelledBuffer.WaitForAppendAsync(TimeSpan.FromMinutes(1), stop.Token);
        await cancelledBuffer.DisposeAsync();
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Wait.EndedAsync(cancelled, "the cancelled wait"));
    }

    private RunningAgent Start(FakeReceiver receiver, Action<AgentOptions>? configure = null)
    {
        var options = new AgentOptions
        {
            Server = new AgentServerOptions
            {
                Url = "http://receiver.example:5341",
                RetryDelay = TimeSpan.FromMilliseconds(20),
                MaxRetryDelay = TimeSpan.FromMilliseconds(100),
            },
            DataPath = _folder["data"],
            HostName = "agent-host",
            Inputs =
            [
                new InputOptions
                {
                    Type = "file",
                    Name = "app",
                    Paths = [Path.Combine(Logs, "*.log")],
                    StartAt = "beginning",
                    Service = "shop",
                    Environment = "prod",
                    Properties = new Dictionary<string, string> { ["team"] = "payments" },
                    PollInterval = TimeSpan.FromMilliseconds(50),
                    Multiline = new MultilineOptions { Timeout = TimeSpan.FromMilliseconds(100) },
                },
            ],
        };
        configure?.Invoke(options);
        var config = AgentConfig.Load(options, AppContext.BaseDirectory, out var errors);
        Assert.True(config is not null, string.Join("; ", errors));
        return new RunningAgent(new AgentRunner(config, NullLoggerFactory.Instance, TimeProvider.System, receiver));
    }

    private void Append(string name, string text)
    {
        using var stream = new FileStream(Path.Combine(Logs, name), FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        stream.Write(Encoding.UTF8.GetBytes(text));
    }

    private sealed class RunningAgent : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Task<bool> _run;

        public RunningAgent(AgentRunner runner)
        {
            Runner = runner;
            _run = Task.Run(() => runner.RunAsync(_stop.Token));
        }

        public AgentRunner Runner { get; }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            Assert.True(await Wait.EndedAsync(_run, "the agent"));
            _stop.Dispose();
        }
    }
}
