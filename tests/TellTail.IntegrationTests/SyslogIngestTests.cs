using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using TellTail.Ingest.Syslog;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// A server with syslog listeners on free loopback ports: UDP (Europe/Berlin time), TCP (minimum level Warning, 1 KiB
/// messages), TLS from a PFX and TLS from PEM files (twice: once with an expired certificate for the same key in the
/// bundle). The TLS certificates are issued by an intermediate CA, whose certificate is in the PFX and the PEM bundles;
/// clients trust only the root.
/// </summary>
public sealed class SyslogFixture : IAsyncDisposable
{
    private const string PfxPassword = "pfx-secret";

    private readonly string _certificates = Directory.CreateTempSubdirectory("telltail-syslog-certs-").FullName;

    public SyslogFixture()
    {
        var now = DateTimeOffset.UtcNow;
        using var rootKey = RSA.Create(2048);
        var rootRequest = CaRequest("CN=TellTail Test Root", rootKey);
        using var root = rootRequest.CreateSelfSigned(now.AddDays(-2), now.AddDays(3));
        Root = X509CertificateLoader.LoadCertificate(root.RawData);

        using var intermediateKey = RSA.Create(2048);
        var intermediateRequest = CaRequest("CN=TellTail Test Intermediate", intermediateKey);
        intermediateRequest.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(root, true, false));
        using var intermediatePublic = intermediateRequest.Create(root, now.AddDays(-1), now.AddDays(2), Serial());
        using var intermediate = intermediatePublic.CopyWithPrivateKey(intermediateKey);
        IntermediateThumbprint = intermediate.Thumbprint;

        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(intermediate, true, false));
        using var leafPublic = request.Create(intermediate, now.AddHours(-1), now.AddDays(1), Serial());
        using var leaf = leafPublic.CopyWithPrivateKey(key);

        // The PFX: the leaf with its key, and the intermediate.
        var pfx = Path.Combine(_certificates, "syslog.pfx");
        File.WriteAllBytes(pfx, new X509Certificate2Collection { leaf, intermediatePublic }.Export(X509ContentType.Pfx, PfxPassword)!);

        // The PEM bundle, intermediate first: the leaf is the one that matches the key.
        var pem = Path.Combine(_certificates, "syslog.crt");
        var pemKey = Path.Combine(_certificates, "syslog.key");
        File.WriteAllText(pem, intermediatePublic.ExportCertificatePem() + "\n" + leafPublic.ExportCertificatePem() + "\n");
        File.WriteAllText(pemKey, key.ExportPkcs8PrivateKeyPem());

        // A bundle that also holds the expired certificate the leaf renewed (same key), first: the valid one is used.
        using var expired = request.Create(intermediate, now.AddHours(-20), now.AddHours(-2), Serial());
        var renewed = Path.Combine(_certificates, "renewed.crt");
        File.WriteAllText(renewed, expired.ExportCertificatePem() + "\n" + intermediatePublic.ExportCertificatePem() + "\n" + leafPublic.ExportCertificatePem() + "\n");

        Server = TellTailFactory.With(new Dictionary<string, string>
        {
            ["Ingest:Syslog:Listeners:0:Protocol"] = "Udp",
            ["Ingest:Syslog:Listeners:0:Port"] = "0",
            ["Ingest:Syslog:Listeners:0:Address"] = "127.0.0.1",
            ["Ingest:Syslog:Listeners:0:TimeZone"] = "Europe/Berlin",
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
            ["Ingest:Syslog:Listeners:4:Protocol"] = "Tls",
            ["Ingest:Syslog:Listeners:4:Port"] = "0",
            ["Ingest:Syslog:Listeners:4:Address"] = "127.0.0.1",
            ["Ingest:Syslog:Listeners:4:Certificate:Path"] = renewed,
            ["Ingest:Syslog:Listeners:4:Certificate:KeyPath"] = pemKey,
        });
        Client = Server.CreateAuthenticatedClient();
        EndPoints = Server.Services.GetRequiredService<SyslogListeners>().EndPoints;
    }

    public TellTailFactory Server { get; }

    public HttpClient Client { get; }

    /// <summary>UDP, TCP, TLS (PFX), TLS (PEM), TLS (PEM with an expired certificate for the same key first).</summary>
    public IReadOnlyList<IPEndPoint> EndPoints { get; }

    /// <summary>The CA the TLS certificates chain to (public part).</summary>
    public X509Certificate2 Root { get; }

    public string IntermediateThumbprint { get; }

    public async ValueTask DisposeAsync()
    {
        await Server.DisposeAsync();
        Root.Dispose();
        Directory.Delete(_certificates, recursive: true);
    }

    private static CertificateRequest CaRequest(string subject, RSA key)
    {
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        return request;
    }

    private static byte[] Serial() => RandomNumberGenerator.GetBytes(8);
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
    [InlineData(4)]
    public async Task Tls_listener_sends_its_chain_and_takes_messages_over_tls(int listener)
    {
        var run = Run();
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(fixture.EndPoints[listener], Ct);

        // The client trusts only the root: the chain builds only with the intermediate the server sent.
        var sentIntermediate = false;
        var chainBuilt = false;
        await using var tls = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false, (_, certificate, chain, _) =>
        {
            var sent = chain!.ChainPolicy.ExtraStore;
            sentIntermediate = sent.Any(c => c.Thumbprint == fixture.IntermediateThumbprint);
            using var custom = new X509Chain();
            custom.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            custom.ChainPolicy.CustomTrustStore.Add(fixture.Root);
            custom.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            custom.ChainPolicy.DisableCertificateDownloads = true;
            custom.ChainPolicy.ExtraStore.AddRange(sent);
            using var leaf = X509CertificateLoader.LoadCertificate(certificate!.GetRawCertData());
            chainBuilt = custom.Build(leaf);
            return chainBuilt;
        });
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost" }, Ct);
        Assert.True(sentIntermediate, "the server did not send the intermediate certificate");
        Assert.True(chainBuilt);
        await tls.WriteAsync(Encoding.UTF8.GetBytes(Octets($"<11>1 2026-12-03T10:00:00Z tls-host secure - - [m@1 run=\"{run}\"] over tls")), Ct);
        await tls.FlushAsync(Ct);

        var e = Assert.Single(await WaitForEventsAsync(run, 1));
        Assert.Equal("over tls", e.Message);
        Assert.Equal("secure", e.Service);
        Assert.Equal("tls-host", e.Resource["host.name"]);
    }

    [Fact]
    public async Task Timestamps_without_an_offset_are_read_in_the_listeners_time_zone()
    {
        var run = Run();
        using var udp = new UdpClient();
        await udp.SendAsync(Encoding.UTF8.GetBytes($"<13>Jul 01 2026 10:00:00 host app: summer {run}"), Udp, Ct);
        await udp.SendAsync(Encoding.UTF8.GetBytes($"<13>1 2026-12-03T10:00:00 host app - - - winter {run}"), Udp, Ct);

        var events = await WaitForEventsAsync(run, 2);
        Assert.Equal(new DateTimeOffset(2026, 7, 1, 8, 0, 0, TimeSpan.Zero), events.Single(e => e.Message.StartsWith("summer", StringComparison.Ordinal)).Timestamp);
        Assert.Equal(new DateTimeOffset(2026, 12, 3, 9, 0, 0, TimeSpan.Zero), events.Single(e => e.Message.StartsWith("winter", StringComparison.Ordinal)).Timestamp);
    }

    [Fact]
    public async Task Default_redaction_rules_apply_to_the_message_and_structured_data()
    {
        var saved = await fixture.Client.PutAsJsonAsync("/api/redaction", new { rules = new[] { new { pattern = "*ssn*", action = "mask" } } }, Ct);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        var run = Run();
        using var udp = new UdpClient();
        await udp.SendAsync(Encoding.UTF8.GetBytes(
            $"<13>1 2026-12-03T10:00:00Z host app - - [person@1 ssn=\"123-45-6789\"] checked ssn 123-45-6789 for {run}"), Udp, Ct);

        var e = Assert.Single(await WaitForEventsAsync(run, 1));
        Assert.Equal("[REDACTED]", e.Attributes["person@1.ssn"].GetString());
        Assert.Equal($"checked ssn [REDACTED] for {run}", e.Message);
        Assert.DoesNotContain("123-45-6789", e.MessageTemplate, StringComparison.Ordinal);
    }

    [Fact]
    public void Listeners_bind_the_configured_address()
    {
        Assert.Equal(5, fixture.EndPoints.Count);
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
    public async Task Timeouts_too_long_for_a_timer_and_unknown_time_zones_fail_startup()
    {
        var error = await StartupErrorAsync(new()
        {
            ["Ingest:Syslog:Listeners:0:Protocol"] = "Tcp",
            ["Ingest:Syslog:Listeners:0:Port"] = "0",
            ["Ingest:Syslog:Listeners:0:IdleTimeout"] = "50.00:00:00",
            ["Ingest:Syslog:Listeners:0:FirstMessageTimeout"] = "00:00:00",
            ["Ingest:Syslog:Listeners:0:TimeZone"] = "Mars/Olympus_Mons",
            ["Ingest:Syslog:MaxBufferedBytes"] = "0",
        });

        Assert.Contains("Ingest:Syslog:Listeners:0:IdleTimeout must be at most 49.17:02:47 (about 49.7 days).", error);
        Assert.Contains("Ingest:Syslog:Listeners:0:FirstMessageTimeout must be positive.", error);
        Assert.Contains("Ingest:Syslog:Listeners:0:TimeZone 'Mars/Olympus_Mons' is not a known time zone", error);
        Assert.Contains("Ingest:Syslog:MaxBufferedBytes must be positive.", error);
    }

    [Fact]
    public async Task Byte_budget_smaller_than_one_message_fails_startup()
    {
        var error = await StartupErrorAsync(new()
        {
            ["Ingest:Syslog:Listeners:0:Protocol"] = "Udp",
            ["Ingest:Syslog:Listeners:0:Port"] = "0",
            ["Ingest:Syslog:Listeners:1:Protocol"] = "Udp",
            ["Ingest:Syslog:Listeners:1:Port"] = "0",
            ["Ingest:Syslog:Listeners:1:MaxMessageSize"] = "480",
            ["Ingest:Syslog:MaxBufferedBytes"] = "200000",
        });

        var largest = SyslogListeners.MaxEstimate(SyslogListenerOptions.DefaultMaxMessageSize, new Dictionary<string, string>());
        Assert.Contains(
            $"Ingest:Syslog:MaxBufferedBytes (200000) must be at least {largest}, the most one message of Ingest:Syslog:Listeners:0:MaxMessageSize (65536 bytes) can take",
            error);
        Assert.DoesNotContain("Listeners:1:MaxMessageSize", error);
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
            ["Ingest:Syslog:Listeners:0:IdleTimeout"] = "00:00:03",
        });
        IPEndPoint endPoint;
        using var first = new TcpClient();
        try
        {
            endPoint = Assert.Single(server.Services.GetRequiredService<SyslogListeners>().EndPoints);
            await first.ConnectAsync(endPoint, Ct);
            await first.GetStream().WriteAsync("<13>1 - - - - - - keeps the connection busy\n"u8.ToArray(), Ct);

            // The second connection is over MaxConnections: closed at once (well before the first goes idle).
            using var second = new TcpClient();
            await second.ConnectAsync(endPoint, Ct);
            Assert.Equal(0, await ReadAsync(second, TimeSpan.FromSeconds(2)));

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
    public async Task Silent_connections_are_closed_after_the_first_message_timeout_only_while_slots_are_scarce()
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string>
        {
            ["Ingest:Syslog:Listeners:0:Protocol"] = "Tcp",
            ["Ingest:Syslog:Listeners:0:Port"] = "0",
            ["Ingest:Syslog:Listeners:0:Address"] = "127.0.0.1",
            ["Ingest:Syslog:Listeners:0:MaxConnections"] = "3",
            ["Ingest:Syslog:Listeners:0:FirstMessageTimeout"] = "00:00:03",
        });
        var endPoint = Assert.Single(server.Services.GetRequiredService<SyslogListeners>().EndPoints);

        // One of three slots taken: a connection that sends nothing (an unfinished message doesn't count) stays past
        // the timeout.
        using var early = new TcpClient();
        await early.ConnectAsync(endPoint, Ct);
        await early.GetStream().WriteAsync("<13>1 - - - - - - no line feed"u8.ToArray(), Ct);
        Assert.True(await StaysOpenAsync(early, TimeSpan.FromSeconds(4)));

        // All three taken (more than half): silent ones are closed at their next check; one that sent a message stays.
        using var talking = new TcpClient();
        await talking.ConnectAsync(endPoint, Ct);
        await talking.GetStream().WriteAsync("<13>1 - - - - - - hello\n"u8.ToArray(), Ct);
        using var late = new TcpClient();
        await late.ConnectAsync(endPoint, Ct);
        Assert.Equal(0, await ReadAsync(early, TimeSpan.FromSeconds(15)));
        Assert.Equal(0, await ReadAsync(late, TimeSpan.FromSeconds(15)));
        Assert.True(await StaysOpenAsync(talking, TimeSpan.FromSeconds(2)));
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

    /// <summary>Whether the server keeps the connection open (sends and closes nothing) for <paramref name="time"/>.</summary>
    private static async Task<bool> StaysOpenAsync(TcpClient client, TimeSpan time)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cancel.CancelAfter(time);
        try
        {
            _ = await client.GetStream().ReadAsync(new byte[16], cancel.Token);
            return false;
        }
        catch (OperationCanceledException) when (!Ct.IsCancellationRequested)
        {
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task No_listeners_by_default()
    {
        await using var server = new TellTailFactory();

        Assert.Empty(server.Services.GetRequiredService<SyslogListeners>().EndPoints);
    }

    // A host can be stopped twice at once (its owner's shutdown and the app's own), and stopped after it disposed its services.
    [Fact]
    public async Task Listeners_can_be_stopped_twice_at_once_and_after_they_are_disposed()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Testing" });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Ingest:Syslog:Listeners:0:Protocol"] = "Tcp",
            ["Ingest:Syslog:Listeners:0:Port"] = "0",
            ["Ingest:Syslog:Listeners:0:Address"] = "127.0.0.1",
            ["Ingest:Syslog:Listeners:1:Protocol"] = "Udp",
            ["Ingest:Syslog:Listeners:1:Port"] = "0",
            ["Ingest:Syslog:Listeners:1:Address"] = "127.0.0.1",
        });
        builder.Services.AddSingleton(TimeProvider.System);
        builder.AddIngestPipeline();
        builder.AddSyslogIngest();
        using var host = builder.Build();
        var listeners = host.Services.GetRequiredService<SyslogListeners>();
        await listeners.StartAsync(Ct);
        using var client = new TcpClient();
        await client.ConnectAsync(listeners.EndPoints[0], Ct);

        await Task.WhenAll(listeners.StopAsync(Ct), listeners.StopAsync(Ct));
        listeners.Dispose();
        await listeners.StopAsync(Ct);
        await listeners.StopAsync(new CancellationToken(canceled: true));
        listeners.Dispose();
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

public sealed class ListenerByteBudgetTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Takes_until_the_limit_and_always_lets_one_message_in()
    {
        var budget = new ListenerByteBudget(1000);

        Assert.True(budget.TryTake(600));
        Assert.True(budget.TryTake(400));
        Assert.False(budget.TryTake(1));
        Assert.Equal(1000, budget.Used);

        budget.Release(1000);
        Assert.True(budget.TryTake(5000)); // larger than the budget, but nothing else is held
        Assert.False(budget.TryTake(1));
        budget.Release(5000);
        Assert.Equal(0, budget.Used);
    }

    [Fact]
    public async Task Reserved_room_is_adjusted_to_the_estimate_and_wakes_a_waiter()
    {
        var budget = new ListenerByteBudget(1000);
        Assert.True(budget.TryTake(900)); // reserved for a frame not parsed yet
        var waiting = budget.TakeAsync(500, Ct).AsTask();
        await Task.Delay(50, Ct);
        Assert.False(waiting.IsCompleted);

        budget.Adjust(900, 300); // parsed: its estimate is less
        await waiting.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(800, budget.Used);

        budget.Adjust(300, 400); // more than reserved (never for a correct maximum): taken without waiting
        Assert.Equal(900, budget.Used);
    }

    [Fact]
    public async Task Waiting_take_goes_on_once_room_is_released()
    {
        var budget = new ListenerByteBudget(1000);
        Assert.True(budget.TryTake(900));

        var waiting = budget.TakeAsync(500, Ct).AsTask();
        await Task.Delay(100, Ct);
        Assert.False(waiting.IsCompleted);

        budget.Release(900);
        await waiting.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(500, budget.Used);
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("escaped")]
    [InlineData("structured")]
    [InlineData("escaped-structured")]
    [InlineData("long-names")]
    [InlineData("repeated")]
    [InlineData("rfc3164")]
    public void Estimate_of_a_parsed_message_is_within_the_most_for_its_size(string shape)
    {
        const int Size = 65536;
        var header = "<13>1 2026-12-05T10:00:00Z host app 42 ID1 ";
        var name = new string('n', SyslogParser.MaxStructuredDataName - 4);
        var text = shape switch
        {
            "plain" => header + "- " + new string('x', Size),
            "escaped" => header + "- " + new string('<', Size),
            "structured" => header + "[e@1" + string.Concat(Enumerable.Range(0, 10_000).Select(i => $" p{i}=\"\"")) + "] m",
            "escaped-structured" => header + "[e@1" + string.Concat(Enumerable.Range(0, 300).Select(i => $" p{i}=\"{new string('<', 250)}\"")) + "] m",
            "long-names" => header + $"[{name}" + string.Concat(Enumerable.Range(0, 300).Select(i => $" {name}{i:D4}=\"\"")) + "] m",
            "repeated" => header + "[e@1" + string.Concat(Enumerable.Repeat(" ip=\"<<\"", 10_000)) + "] m",
            _ => "<13>Dec  5 10:00:00 host app[42]: " + new string('é', Size / 2),
        };
        var message = Encoding.UTF8.GetBytes(text).AsSpan(0, Math.Min(Size, Encoding.UTF8.GetByteCount(text))).ToArray();
        var properties = new Dictionary<string, string> { ["site"] = "dc1<" };

        var e = SyslogParser.Parse(message, DateTimeOffset.UtcNow, defaultHost: "2001:db8::1");
        e = e with { Attributes = new Dictionary<string, JsonElement>(e.Attributes) { ["site"] = JsonSerializer.SerializeToElement("dc1<") } };

        var estimate = ListenerByteBudget.Estimate(e);
        Assert.True(estimate >= 2L * e.Message.Length);
        Assert.True(estimate <= SyslogListeners.MaxEstimate(Size, properties), $"{estimate} > {SyslogListeners.MaxEstimate(Size, properties)}");
    }

    [Fact]
    public void Estimate_counts_each_property()
    {
        var plain = SyslogParser.Parse("<13>1 - - - - - - " + new string('x', 2000), DateTimeOffset.UtcNow);
        var structured = SyslogParser.Parse("<13>1 - - - - - [e@1" + string.Concat(Enumerable.Range(0, 200).Select(i => $" p{i}=\"\"")) + "] x", DateTimeOffset.UtcNow);

        // Fewer bytes on the wire, far more in memory.
        Assert.True(ListenerByteBudget.Estimate(structured) > 5 * ListenerByteBudget.Estimate(plain));
    }

    [Fact]
    public async Task Waiting_take_stops_on_cancel_without_taking()
    {
        var budget = new ListenerByteBudget(1000);
        Assert.True(budget.TryTake(1000));
        using var cancel = new CancellationTokenSource();

        var waiting = budget.TakeAsync(10, cancel.Token).AsTask();
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(1000, budget.Used);
    }
}
