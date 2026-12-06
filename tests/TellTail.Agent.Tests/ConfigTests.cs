using System.Net;
using TellTail.Shipping;

namespace TellTail.Agent.Tests;

/// <summary>Settings checks, the command line and <c>--check</c>.</summary>
public sealed class ConfigTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("otlp", "http://telltail.example:5341", "http://telltail.example:5341/v1/logs")]
    [InlineData("clef", "http://telltail.example:5341", "http://telltail.example:5341/ingest/clef")]
    [InlineData("OTLP", "https://collector.example/custom/path", "https://collector.example/custom/path")]
    public void Urls_without_a_path_get_the_kinds_path(string kind, string url, string expected)
    {
        var config = Load(o => (o.Server.Kind, o.Server.Url) = (kind, url));
        Assert.NotNull(config);
        Assert.Equal(expected, config.Target.Url);
    }

    [Fact]
    public void Defaults()
    {
        var config = Load(_ => { })!;
        Assert.Equal(ShippingKind.Otlp, config.Target.Kind);
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "data"), config.DataPath);
        Assert.Equal(Environment.MachineName, config.HostName);
        var input = config.Inputs.Single();
        Assert.Equal(("file-0", true), (input.Name, input.StartAtEnd));
        Assert.Null(Load(o => o.HostName = "")!.HostName);
    }

    [Theory]
    [InlineData("Url is required")]
    [InlineData("Kind must be otlp or clef")]
    [InlineData("absolute http")]
    [InlineData("credentials")]
    [InlineData("ApiKeyHeader")]
    [InlineData("MaxBufferBytes")]
    [InlineData("Type must be")]
    [InlineData("unique Name")]
    [InlineData("must be an absolute path")]
    [InlineData("StartPattern isn't a valid regex")]
    [InlineData("isn't a known text encoding")]
    [InlineData("MinimumLevel")]
    [InlineData("StartAt")]
    [InlineData("Format")]
    [InlineData("Channels needs")]
    [InlineData("Inputs is empty")]
    public void Invalid_settings_are_reported(string error)
    {
        Action<AgentOptions> broken = error switch
        {
            "Url is required" => o => o.Server.Url = null,
            "Kind must be otlp or clef" => o => o.Server.Kind = "gelf",
            "absolute http" => o => o.Server.Url = "ftp://x",
            "credentials" => o => o.Server.Url = "http://user:pw@x",
            "ApiKeyHeader" => o => o.Server.ApiKeyHeader = "Content-Type",
            "MaxBufferBytes" => o => o.MaxBufferBytes = 1000,
            "Type must be" => o => o.Inputs[0].Type = "socket",
            "unique Name" => o => o.Inputs.Add(new InputOptions { Type = "file", Name = "FILE-0", Paths = [Rooted("x.log")] }),
            "must be an absolute path" => o => o.Inputs[0].Paths = ["logs/*.log"],
            "StartPattern isn't a valid regex" => o => o.Inputs[0].Multiline.StartPattern = "([",
            "isn't a known text encoding" => o => o.Inputs[0].Encoding = "klingon",
            "MinimumLevel" => o => o.Inputs[0].MinimumLevel = "loud",
            "StartAt" => o => o.Inputs[0].StartAt = "middle",
            "Format" => o => o.Inputs[0].Format = "xml",
            "Channels needs" => o => o.Inputs.Add(new InputOptions { Type = "eventlog" }),
            _ => o => o.Inputs.Clear(),
        };
        Assert.Null(Load(broken, out var errors));
        Assert.Contains(errors, e => e.Contains(error, StringComparison.Ordinal));
    }

    [Fact]
    public void Inputs_for_another_platform_are_marked_not_rejected()
    {
        var config = Load(o =>
        {
            o.Inputs.Add(new InputOptions { Type = "journal", Units = ["nginx.service"] });
            o.Inputs.Add(new InputOptions { Type = "eventlog", Channels = ["Application"] });
        })!;
        Assert.Equal(OperatingSystem.IsLinux(), config.Inputs[1].Unsupported is null);
        Assert.Equal(OperatingSystem.IsWindows(), config.Inputs[2].Unsupported is null);
    }

    [Fact]
    public void The_command_line_takes_the_agents_options_and_passes_the_rest_on()
    {
        var parsed = AgentCommandLine.Parse(["--config", "/etc/agent.json", "--check", "--Agent:Server:Url=http://x"]);
        Assert.Equal(("/etc/agent.json", true, false), (parsed.ConfigFile, parsed.Check, parsed.Help));
        Assert.Equal(["--Agent:Server:Url=http://x"], parsed.HostArgs);
        Assert.Equal("a.json", AgentCommandLine.Parse(["--config=a.json"]).ConfigFile);
        Assert.NotNull(AgentCommandLine.Parse(["--config"]).Error);
        Assert.True(AgentCommandLine.Parse(["--version"]).Version);
    }

    [Fact]
    public async Task Check_passes_when_the_server_answers_and_fails_when_it_doesnt()
    {
        using var folder = new TempFolder();
        var options = Options(o => o.DataPath = folder.Path);
        var output = new StringWriter();
        using var receiver = new FakeReceiver { Respond = _ => new HttpResponseMessage(HttpStatusCode.MethodNotAllowed) };
        Assert.Equal(0, await AgentCheck.RunAsync(options, "agent.json", output, receiver, Ct));
        Assert.Contains("reachable: HTTP 405", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("Check passed.", output.ToString(), StringComparison.Ordinal);

        output = new StringWriter();
        using var down = new DownHandler();
        Assert.Equal(1, await AgentCheck.RunAsync(options, null, output, down, Ct));
        Assert.Contains("error: the server can't be reached", output.ToString(), StringComparison.Ordinal);

        output = new StringWriter();
        Assert.Equal(1, await AgentCheck.RunAsync(Options(o => o.Server.Url = null), null, output, receiver, Ct));
        Assert.Contains("error: Agent:Server:Url is required", output.ToString(), StringComparison.Ordinal);
    }

    private static string Rooted(string name) => Path.Combine(Path.GetTempPath(), name);

    private static AgentOptions Options(Action<AgentOptions> configure)
    {
        var options = new AgentOptions
        {
            Server = new AgentServerOptions { Url = "http://telltail.example:5341" },
            Inputs = [new InputOptions { Type = "file", Paths = [Rooted("logs/*.log")] }],
        };
        configure(options);
        return options;
    }

    private static AgentConfig? Load(Action<AgentOptions> configure) => Load(configure, out _);

    private static AgentConfig? Load(Action<AgentOptions> configure, out List<string> errors) =>
        AgentConfig.Load(Options(configure), AppContext.BaseDirectory, out errors);

    private sealed class DownHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("Connection refused");
    }
}
