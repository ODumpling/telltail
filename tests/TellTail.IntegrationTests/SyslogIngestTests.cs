using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>A server with syslog listeners on free loopback ports: UDP, TCP (minimum level Warning, 1 KiB messages), TLS from a PFX and TLS from PEM files.</summary>
public sealed class SyslogFixture : IAsyncDisposable
{
    private const string PfxPassword = "pfx-secret";

    private readonly string _certificates = Directory.CreateTempSubdirectory("telltail-syslog-certs-").FullName;

    public SyslogFixture()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var pfx = Path.Combine(_certificates, "syslog.pfx");
        File.WriteAllBytes(pfx, certificate.Export(X509ContentType.Pfx, PfxPassword));
        var pem = Path.Combine(_certificates, "syslog.crt");
        var pemKey = Path.Combine(_certificates, "syslog.key");
        File.WriteAllText(pem, certificate.ExportCertificatePem());
        File.WriteAllText(pemKey, key.ExportPkcs8PrivateKeyPem());

        Server = TellTailFactory.With(new Dictionary<string, string>
        {
            ["Ingest:Syslog:Listeners:0:Protocol"] = "Udp",
            ["Ingest:Syslog:Listeners:0:Port"] = "0",
            ["Ingest:Syslog:Listeners:0:Address"] = "127.0.0.1",
            ["Ingest:Syslog:Listeners:0:Properties:Source"] = "udp-listener",
            ["Ingest:Syslog:Listeners:1:Protocol"] = "tcp",
            ["Ingest:Syslog:Listeners:1:Port"] = "0",
            ["Ingest:Syslog:Listeners:1:Address"] = "127.0.0.1",
            ["Ingest:Syslog:Listeners:1:MinimumLevel"] = "warn",
            ["Ingest:Syslog:Listeners:1:MaxMessageSize"] = "1024",
            ["Ingest:Syslog:Listeners:1:Properties:Source"] = "tcp-listener",
            ["Ingest:Syslog:Listeners:2:Protocol"] = "Tls",
            ["Ingest:Syslog:Listeners:2:Port"] = "0",
            ["Ingest:Syslog:Listeners:2:Address"] = "127.0.0.1",
            ["Ingest:Syslog:Listeners:2:Format"] = "5424",
            ["Ingest:Syslog:Listeners:2:Certificate:Path"] = pfx,
            ["Ingest:Syslog:Listeners:2:Certificate:Password"] = PfxPassword,
            ["Ingest:Syslog:Listeners:3:Protocol"] = "Tls",
            ["Ingest:Syslog:Listeners:3:Port"] = "0",
            ["Ingest:Syslog:Listeners:3:Address"] = "127.0.0.1",
            ["Ingest:Syslog:Listeners:3:Certificate:Path"] = pem,
            ["Ingest:Syslog:Listeners:3:Certificate:KeyPath"] = pemKey,
        });
        Client = Server.CreateAuthenticatedClient();
        EndPoints = Server.Services.GetRequiredService<SyslogListeners>().EndPoints;
    }

    public TellTailFactory Server { get; }

    public HttpClient Client { get; }

    /// <summary>UDP, TCP, TLS (PFX), TLS (PEM).</summary>
    public IReadOnlyList<IPEndPoint> EndPoints { get; }

    public async ValueTask DisposeAsync()
    {
        await Server.DisposeAsync();
        Directory.Delete(_certificates, recursive: true);
    }
}

public sealed class SyslogIngestTests(SyslogFixture fixture) : IClassFixture<SyslogFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IPEndPoint Udp => fixture.EndPoints[0];

    private IPEndPoint Tcp => fixture.EndPoints[1];

    [Fact]
    public async Task Udp_datagram_is_stored_with_mapped_fields_and_the_listeners_properties()
    {
        var run = Run();
        using var udp = new UdpClient();
        await udp.SendAsync(Encoding.UTF8.GetBytes(
            $"<165>1 2026-12-03T10:00:00.5Z host-1 billing 4321 ID47 [exampleSDID@32473 iut=\"3\" run=\"{run}\"] ﻿Invoice sent"), Udp, Ct);

        var e = Assert.Single(await WaitForEventsAsync(run, 1));
        Assert.Equal(new DateTimeOffset(2026, 12, 3, 10, 0, 0, 500, TimeSpan.Zero), e.Timestamp);
        Assert.Equal("Information", e.Level);
        Assert.Equal("Invoice sent", e.Message);
        Assert.Equal("billing", e.Service);
        Assert.Equal("host-1", e.Resource["host.name"]);
        Assert.Equal("4321", e.Resource["process.pid"]);
        Assert.Equal("local4", e.Attributes["facility"].GetString());
        Assert.Equal("notice", e.Attributes["severity"].GetString());
        Assert.Equal("ID47", e.Attributes["msgid"].GetString());
        Assert.Equal("3", e.Attributes["exampleSDID@32473.iut"].GetString());
        Assert.Equal("udp-listener", e.Attributes["Source"].GetString());
        Assert.Null(e.ApiKeyId);
    }

    [Fact]
    public async Task Udp_message_without_a_host_takes_the_senders_address()
    {
        var run = Run();
        using var udp = new UdpClient();
        await udp.SendAsync(Encoding.UTF8.GetBytes($"<11>Dec  3 10:00:00 app[7]: failed {run}"), Udp, Ct);

        var e = Assert.Single(await WaitForEventsAsync(run, 1));
        Assert.Equal("127.0.0.1", e.Resource["host.name"]);
        Assert.Equal("app", e.Service);
        Assert.Equal("Error", e.Level);
    }

    [Fact]
    public async Task Tcp_octet_counted_frames_are_stored_and_those_below_the_minimum_level_dropped()
    {
        var run = Run();
        await SendTcpAsync(Tcp,
            Octets($"<11>1 - host app - - - error {run}")
            + Octets($"<14>1 - host app - - - info {run}")
            + Octets($"<12>1 - host app - - - warning\nsecond line {run}"));

        var events = await WaitForEventsAsync(run, 2);
        Assert.Equal([$"error {run}", $"warning\nsecond line {run}"], events.Select(e => e.Message).Order());
        Assert.All(events, e => Assert.Equal("tcp-listener", e.Attributes["Source"].GetString()));
    }

    [Fact]
    public async Task Tcp_line_feed_framed_messages_are_stored()
    {
        var run = Run();
        await SendTcpAsync(Tcp, $"<11>Dec  3 10:00:00 router1 kernel: one {run}\r\n<10>Dec  3 10:00:01 router1 kernel: two {run}\n<9>three {run}");

        var events = await WaitForEventsAsync(run, 3);
        Assert.Equal([$"one {run}", $"three {run}", $"two {run}"], events.Select(e => e.Message).Order());
        Assert.Equal(["Error", "Fatal", "Fatal"], events.Select(e => e.Level).Order());
    }

    [Fact]
    public async Task Oversized_frames_are_cut_and_the_connection_keeps_working()
    {
        const string Header = "<11>1 - host app - - - ";
        var run = Run();
        var counted = $"{Header}counted {run} " + new string('x', 3000);
        var delimited = $"{Header}delimited {run} " + new string('y', 3000);
        await SendTcpAsync(Tcp, Octets(counted) + delimited + "\n" + Octets($"{Header}after {run}"));

        // The listener takes messages of up to 1024 bytes, header included.
        var events = await WaitForEventsAsync(run, 3);
        Assert.Equal(counted[Header.Length..1024], events.Single(e => e.Message.StartsWith("counted", StringComparison.Ordinal)).Message);
        Assert.Equal(delimited[Header.Length..1024], events.Single(e => e.Message.StartsWith("delimited", StringComparison.Ordinal)).Message);
        Assert.Equal($"after {run}", events.Single(e => e.Message.StartsWith("after", StringComparison.Ordinal)).Message);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Tls_listener_takes_messages_over_tls(int listener)
    {
        var run = Run();
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(fixture.EndPoints[listener], Ct);
        await using var tls = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false, (_, _, _, _) => true);
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost" }, Ct);
        await tls.WriteAsync(Encoding.UTF8.GetBytes(Octets($"<11>1 2026-12-03T10:00:00Z tls-host secure - - [m@1 run=\"{run}\"] over tls")), Ct);
        await tls.FlushAsync(Ct);

        var e = Assert.Single(await WaitForEventsAsync(run, 1));
        Assert.Equal("over tls", e.Message);
        Assert.Equal("secure", e.Service);
        Assert.Equal("tls-host", e.Resource["host.name"]);
    }

    [Fact]
    public void Listeners_bind_the_configured_address()
    {
        Assert.Equal(4, fixture.EndPoints.Count);
        Assert.All(fixture.EndPoints, e => Assert.Equal(IPAddress.Loopback, e.Address));
        Assert.All(fixture.EndPoints, e => Assert.NotEqual(0, e.Port));
    }

    private static string Run() => Guid.NewGuid().ToString("N");

    private static string Octets(string message) => $"{Encoding.UTF8.GetByteCount(message)} {message}";

    private static async Task SendTcpAsync(IPEndPoint endPoint, string payload)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(endPoint, Ct);
        await tcp.GetStream().WriteAsync(Encoding.UTF8.GetBytes(payload), Ct);
    }

    /// <summary>Events mentioning <paramref name="run"/> (in the message or a property), once at least <paramref name="count"/> are stored.</summary>
    private async Task<List<EventDto>> WaitForEventsAsync(string run, int count)
    {
        var filter = Uri.EscapeDataString($"@Message ci_contains '{run}' or `exampleSDID@32473.run` = '{run}' or `m@1.run` = '{run}'");
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (true)
        {
            var page = await fixture.Client.GetFromJsonAsync<EventPageDto>($"/api/events?limit=100&filter={filter}", Ct);
            if (page!.Events.Count >= count || DateTime.UtcNow > deadline)
            {
                // A moment more, so an event that should have been dropped would show up too.
                await Task.Delay(200, Ct);
                return (await fixture.Client.GetFromJsonAsync<EventPageDto>($"/api/events?limit=100&filter={filter}", Ct))!.Events;
            }

            await Task.Delay(50, Ct);
        }
    }
}

public sealed class SyslogStartupTests
{
    [Fact]
    public async Task Tls_listener_without_a_certificate_fails_startup_naming_the_setting()
    {
        var error = await StartupErrorAsync(new()
        {
            ["Ingest:Syslog:Listeners:0:Protocol"] = "Tls",
            ["Ingest:Syslog:Listeners:0:Port"] = "0",
        });

        Assert.Contains("Ingest:Syslog:Listeners:0:Certificate:Path is required for Tls.", error);
    }

    [Fact]
    public async Task Invalid_settings_fail_startup_with_each_problem()
    {
        var error = await StartupErrorAsync(new()
        {
            ["Ingest:Syslog:Listeners:0:Protocol"] = "Udp",
            ["Ingest:Syslog:Listeners:1:Protocol"] = "Tcp",
            ["Ingest:Syslog:Listeners:1:Port"] = "70000",
            ["Ingest:Syslog:Listeners:1:MinimumLevel"] = "loud",
            ["Ingest:Syslog:Listeners:1:Address"] = "example.com",
        });

        Assert.Contains("Ingest:Syslog:Listeners:0:Port is required.", error);
        Assert.Contains("Ingest:Syslog:Listeners:1:Port must be 0 to 65535.", error);
        Assert.Contains("Ingest:Syslog:Listeners:1:MinimumLevel 'loud' is not a level", error);
        Assert.Contains("Ingest:Syslog:Listeners:1:Address 'example.com' is not an IP address.", error);
    }

    [Fact]
    public async Task Unknown_protocol_fails_startup()
    {
        var error = await StartupErrorAsync(new()
        {
            ["Ingest:Syslog:Listeners:0:Protocol"] = "quic",
            ["Ingest:Syslog:Listeners:0:Port"] = "0",
        });

        Assert.Contains("Ingest:Syslog:Listeners:0:Protocol", error);
    }

    [Fact]
    public async Task Port_in_use_fails_startup_naming_the_listener()
    {
        using var taken = new TcpListener(IPAddress.Loopback, 0);
        taken.Start();
        var port = ((IPEndPoint)taken.LocalEndpoint).Port;

        var error = await StartupErrorAsync(new()
        {
            ["Ingest:Syslog:Listeners:0:Protocol"] = "Tcp",
            ["Ingest:Syslog:Listeners:0:Address"] = "127.0.0.1",
            ["Ingest:Syslog:Listeners:0:Port"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture),
        });

        Assert.Contains($"Ingest:Syslog:Listeners:0: can't listen on tcp 127.0.0.1:{port}", error);
    }

    [Fact]
    public async Task Connections_over_the_limit_or_idle_are_closed_and_stopping_frees_the_port()
    {
        var server = TellTailFactory.With(new Dictionary<string, string>
        {
            ["Ingest:Syslog:Listeners:0:Protocol"] = "Tcp",
            ["Ingest:Syslog:Listeners:0:Port"] = "0",
            ["Ingest:Syslog:Listeners:0:Address"] = "127.0.0.1",
            ["Ingest:Syslog:Listeners:0:MaxConnections"] = "1",
            ["Ingest:Syslog:Listeners:0:IdleTimeout"] = "00:00:01",
        });
        IPEndPoint endPoint;
        using var first = new TcpClient();
        try
        {
            endPoint = Assert.Single(server.Services.GetRequiredService<SyslogListeners>().EndPoints);
            await first.ConnectAsync(endPoint, Ct);
            await first.GetStream().WriteAsync("<13>1 - - - - - - keeps the connection busy\n"u8.ToArray(), Ct);

            // The second connection is over MaxConnections: closed at once.
            using var second = new TcpClient();
            await second.ConnectAsync(endPoint, Ct);
            Assert.Equal(0, await ReadAsync(second, TimeSpan.FromSeconds(5)));

            // The first is closed once idle for IdleTimeout.
            Assert.Equal(0, await ReadAsync(first, TimeSpan.FromSeconds(10)));
        }
        finally
        {
            await server.DisposeAsync();
        }

        // Stopped: the port is free again.
        using var again = new TcpListener(endPoint);
        again.Start();
    }

    [Fact]
    public async Task Stopping_closes_open_connections()
    {
        var server = TellTailFactory.With(new Dictionary<string, string>
        {
            ["Ingest:Syslog:Listeners:0:Protocol"] = "Tcp",
            ["Ingest:Syslog:Listeners:0:Port"] = "0",
            ["Ingest:Syslog:Listeners:0:Address"] = "127.0.0.1",
        });
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync(Assert.Single(server.Services.GetRequiredService<SyslogListeners>().EndPoints), Ct);
            await client.GetStream().WriteAsync("<13>1 - - - - - - open\n"u8.ToArray(), Ct);
        }
        finally
        {
            await server.DisposeAsync();
        }

        Assert.Equal(0, await ReadAsync(client, TimeSpan.FromSeconds(5)));
    }

    /// <summary>Bytes read (0 when the server closed the connection; a reset counts as closed too).</summary>
    private static async Task<int> ReadAsync(TcpClient client, TimeSpan timeout)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cancel.CancelAfter(timeout);
        try
        {
            return await client.GetStream().ReadAsync(new byte[16], cancel.Token);
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task No_listeners_by_default()
    {
        await using var server = new TellTailFactory();

        Assert.Empty(server.Services.GetRequiredService<SyslogListeners>().EndPoints);
    }

    /// <summary>
    /// The error the syslog settings fail startup with: from the options (checked on start), else from starting the
    /// listeners. A host with just the ingest pipeline: when the server fails to start it exits, leaving the test
    /// factory with nothing to report but a disposed host.
    /// </summary>
    private static async Task<string> StartupErrorAsync(Dictionary<string, string> settings)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Testing" });
        builder.Configuration.AddInMemoryCollection(settings!);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.AddIngestPipeline();
        builder.AddSyslogIngest();
        using var host = builder.Build();
        try
        {
            _ = host.Services.GetRequiredService<IOptions<SyslogOptions>>().Value;
        }
        catch (Exception ex) when (ex is OptionsValidationException or InvalidOperationException)
        {
            return ex.Message;
        }

        var listeners = host.Services.GetRequiredService<SyslogListeners>();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => listeners.StartAsync(TestContext.Current.CancellationToken));
        return error.Message;
    }
}
