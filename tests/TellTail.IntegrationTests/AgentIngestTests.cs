extern alias agent;

using System.Net;
using System.Net.Http.Json;
using System.Text;
using agent::TellTail.Agent;
using Microsoft.Extensions.Logging.Abstractions;

namespace TellTail.IntegrationTests;

/// <summary>
/// The log shipping agent against a real server: a file it tails arrives through CLEF or OTLP ingest with the API key,
/// enriched with the input's service, environment, properties and the host and file names.
/// </summary>
public sealed class AgentIngestTests(KeyRequiredFactory factory) : IClassFixture<KeyRequiredFactory>, IDisposable
{
    private readonly HttpClient _admin = factory.CreateAuthenticatedClient();
    private readonly string _folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "telltail-agent-it-" + Guid.NewGuid().ToString("N"))).FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Theory]
    [InlineData("otlp")]
    [InlineData("clef")]
    public async Task Tailed_lines_arrive_through_ingest(string kind)
    {
        var service = $"agent-{kind}-{Guid.NewGuid():N}";
        var created = await _admin.PostAsJsonAsync("/api/apikeys", new { title = $"agent {kind}" }, Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var token = (await created.Content.ReadFromJsonAsync<CreatedApiKeyDto>(Ct))!.Token;

        var logs = Directory.CreateDirectory(Path.Combine(_folder, "logs")).FullName;
        var file = Path.Combine(logs, "app.log");
        var options = new AgentOptions
        {
            Server = new AgentServerOptions
            {
                Url = "http://localhost",
                Kind = kind,
                ApiKey = token,
                RetryDelay = TimeSpan.FromMilliseconds(50),
                MaxRetryDelay = TimeSpan.FromMilliseconds(200),
            },
            DataPath = Path.Combine(_folder, "data"),
            HostName = "agent-host",
            Inputs =
            [
                new InputOptions
                {
                    Type = "file",
                    Paths = [Path.Combine(logs, "*.log")],
                    StartAt = "beginning",
                    Service = service,
                    Environment = "prod",
                    Properties = new Dictionary<string, string> { ["team"] = "payments", ["run"] = service },
                    PollInterval = TimeSpan.FromMilliseconds(50),
                    Multiline = new MultilineOptions { Timeout = TimeSpan.FromMilliseconds(100) },
                },
            ],
        };
        var config = AgentConfig.Load(options, AppContext.BaseDirectory, out var errors);
        Assert.True(config is not null, string.Join("; ", errors));

        await File.WriteAllTextAsync(
            file,
            "{\"@t\":\"2026-12-06T09:00:00Z\",\"@mt\":\"Order {OrderId} placed\",\"OrderId\":42}\n"
            + "2026-12-06 09:00:01Z ERROR Payment failed\nSystem.InvalidOperationException: declined\n   at Shop.Pay()\n",
            Ct);

        using var stop = new CancellationTokenSource();
        var runner = new AgentRunner(config, NullLoggerFactory.Instance, TimeProvider.System, factory.Server.CreateHandler());
        var run = Task.Run(() => runner.RunAsync(stop.Token), CancellationToken.None);
        List<EventDto> events = [];
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while ((events = await Events(service)).Count < 2)
            {
                Assert.True(DateTime.UtcNow < deadline, $"Timed out: {events.Count} of 2 events arrived.");
                await Task.Delay(50, Ct);
            }
        }
        finally
        {
            await stop.CancelAsync();
            Assert.True(await run);
        }

        var order = Assert.Single(events, e => e.Message == "Order 42 placed");
        Assert.Equal(42, order.Attributes["OrderId"].GetInt32());
        Assert.Equal(DateTimeOffset.Parse("2026-12-06T09:00:00Z", System.Globalization.CultureInfo.InvariantCulture), order.Timestamp);
        Assert.Equal("payments", order.Attributes["team"].GetString());
        Assert.Equal(file, order.Attributes["log.file.path"].GetString());
        Assert.NotNull(order.ApiKeyId);

        var failure = Assert.Single(events, e => e.Level == "Error");
        Assert.Equal("2026-12-06 09:00:01Z ERROR Payment failed\nSystem.InvalidOperationException: declined\n   at Shop.Pay()", failure.Message);
        if (kind == "otlp")
        {
            // OTLP keeps the environment and host as fields; CLEF ingest reads them as properties.
            Assert.All(events, e => Assert.Equal((service, "prod", "agent-host"), (e.Service, e.Environment, e.Resource["host.name"])));
        }
        else
        {
            Assert.Equal((service, "prod"), (failure.Attributes["Service"].GetString(), failure.Attributes["Environment"].GetString()));
            Assert.Equal("agent-host", failure.Attributes["Resource"].GetProperty("host.name").GetString());
        }
    }

    private async Task<List<EventDto>> Events(string run)
    {
        var page = await _admin.GetFromJsonAsync<EventPageDto>("/api/events?limit=1000", Ct);
        return page!.Events.Where(e => e.Attributes.TryGetValue("run", out var value) && value.GetString() == run).ToList();
    }
}
