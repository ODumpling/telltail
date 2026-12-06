using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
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
using TellTail.Core.Events;
using TellTail.Ingest.Gelf;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// A server with GELF listeners on free loopback ports: UDP (with a property), TCP (minimum level Warning, 2 KiB
/// messages) and TLS (a self-signed PFX); <c>POST /ingest/gelf</c> takes messages of up to 4 KiB.
/// </summary>
public sealed class GelfFixture : IAsyncDisposable
{
    private const string PfxPassword = "pfx-secret";

    private readonly string _certificates = Directory.CreateTempSubdirectory("telltail-gelf-certs-").FullName;

    public GelfFixture()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(1));
        var pfx = Path.Combine(_certificates, "gelf.pfx");
        File.WriteAllBytes(pfx, certificate.Export(X509ContentType.Pfx, PfxPassword));

        Server = TellTailFactory.With(new Dictionary<string, string>
        {
            ["Ingest:Gelf:Listeners:0:Protocol"] = "Udp",
            ["Ingest:Gelf:Listeners:0:Port"] = "0",
            ["Ingest:Gelf:Listeners:0:Address"] = "127.0.0.1",
            ["Ingest:Gelf:Listeners:0:Properties:Source"] = "udp-listener",
            ["Ingest:Gelf:Listeners:1:Protocol"] = "tcp",
            ["Ingest:Gelf:Listeners:1:Port"] = "0",
            ["Ingest:Gelf:Listeners:1:Address"] = "127.0.0.1",
            ["Ingest:Gelf:Listeners:1:MinimumLevel"] = "warn",
            ["Ingest:Gelf:Listeners:1:MaxMessageSize"] = "2048",
            ["Ingest:Gelf:Listeners:1:Properties:Source"] = "tcp-listener",
            ["Ingest:Gelf:Listeners:2:Protocol"] = "Tls",
            ["Ingest:Gelf:Listeners:2:Port"] = "0",
            ["Ingest:Gelf:Listeners:2:Address"] = "127.0.0.1",
            ["Ingest:Gelf:Listeners:2:Certificate:Path"] = pfx,
            ["Ingest:Gelf:Listeners:2:Certificate:Password"] = PfxPassword,
            ["Ingest:Gelf:HttpMaxMessageSize"] = "4096",
        });
        Client = Server.CreateAuthenticatedClient();
        EndPoints = Server.Services.GetRequiredService<GelfListeners>().EndPoints;
    }

    public TellTailFactory Server { get; }

    public HttpClient Client { get; }

    /// <summary>UDP, TCP, TLS.</summary>
    public IReadOnlyList<IPEndPoint> EndPoints { get; }

    public async ValueTask DisposeAsync()
    {
        await Server.DisposeAsync();
        Directory.Delete(_certificates, recursive: true);
    }
}

public sealed class GelfIngestTests(GelfFixture fixture) : IClassFixture<GelfFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IPEndPoint Udp => fixture.EndPoints[0];

    private IPEndPoint Tcp => fixture.EndPoints[1];

    private IPEndPoint Tls => fixture.EndPoints[2];

    [Fact]
    public async Task Udp_datagram_is_stored_with_mapped_fields_and_the_listeners_properties()
    {
        var run = Run();
        await SendUdpAsync(Json($$"""
            {"version":"1.1","host":"web-host","short_message":"Request failed {{run}}","full_message":"Request failed\nat Handler",
             "timestamp":1765022400.25,"level":3,"_container_name":"web-1","_image_name":"nginx:1.27","_status":500,"_id":"skipped"}
            """));

        var e = Assert.Single(await WaitForEventsAsync(run, 1));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1765022400250), e.Timestamp);
        Assert.Equal("Error", e.Level);
        Assert.Equal($"Request failed {run}", e.Message);
        Assert.Equal("web-1", e.Service);
        Assert.Equal("web-host", e.Resource["host.name"]);
        Assert.Equal("Request failed\nat Handler", e.Attributes["full_message"].GetString());
        Assert.Equal("err", e.Attributes["severity"].GetString());
        Assert.Equal("nginx:1.27", e.Attributes["image_name"].GetString());
        Assert.Equal(500, e.Attributes["status"].GetInt32());
        Assert.False(e.Attributes.ContainsKey("id"));
        Assert.Equal("udp-listener", e.Attributes["Source"].GetString());
        Assert.Null(e.ApiKeyId);
    }

    [Fact]
    public async Task Udp_gzip_and_zlib_datagrams_are_decompressed_and_a_missing_host_is_the_sender()
    {
        var run = Run();
        await SendUdpAsync(Gzip(Json($$"""{"short_message":"gzip {{run}}"}""")));
        await SendUdpAsync(Zlib(Json($$"""{"short_message":"zlib {{run}}"}""")));

        var events = await WaitForEventsAsync(run, 2);
        Assert.Equal([$"gzip {run}", $"zlib {run}"], events.Select(e => e.Message).Order());
        Assert.All(events, e => Assert.Equal("127.0.0.1", e.Resource["host.name"]));
    }

    [Fact]
    public async Task Udp_chunked_message_is_reassembled_from_chunks_in_any_order()
    {
        var run = Run();
        var payload = Gzip(Json($$"""{"short_message":"chunked {{run}}","_padding":"{{RandomText(6000)}}"}"""));
        var chunks = Chunks(BinaryPrimitives.ReadUInt64BigEndian(RandomNumberGenerator.GetBytes(8)), payload, 4);
        foreach (var chunk in chunks.Reverse().Append(chunks[1]))
        {
            await SendUdpAsync(chunk);
        }

        var e = Assert.Single(await WaitForEventsAsync(run, 1));
        Assert.Equal($"chunked {run}", e.Message);
        Assert.Equal(6000, e.Attributes["padding"].GetString()!.Length);
    }

    [Fact]
    public async Task Udp_invalid_messages_are_dropped_and_the_listener_keeps_working()
    {
        var run = Run();
        await SendUdpAsync(Json($$"""{"host":"no short_message {{run}}"}"""));
        await SendUdpAsync(Json("not json"));
        await SendUdpAsync([0x1f, 0x8b, 0, 0, 0]);
        await SendUdpAsync(Json($$"""{"short_message":"after {{run}}"}"""));

        Assert.Equal($"after {run}", Assert.Single(await WaitForEventsAsync(run, 1)).Message);
    }

    [Fact]
    public async Task Tcp_nul_delimited_frames_are_stored_and_those_below_the_minimum_level_dropped()
    {
        var run = Run();
        await SendTcpAsync(Tcp, $$"""
            {"short_message":"error {{run}}","level":3}{{"\0"}}{"short_message":"info {{run}}","level":6}{{"\0"}}
            {"short_message":"warning {{run}}","level":4}{{"\n\0"}}
            """);

        var events = await WaitForEventsAsync(run, 2);
        Assert.Equal([$"error {run}", $"warning {run}"], events.Select(e => e.Message).Order());
        Assert.All(events, e => Assert.Equal("tcp-listener", e.Attributes["Source"].GetString()));
    }

    [Fact]
    public async Task Oversized_tcp_frame_is_dropped_and_the_connection_keeps_working()
    {
        var run = Run();
        var big = $$"""{"short_message":"big {{run}}","level":3,"_padding":"{{new string('x', 3000)}}"}""";
        await SendTcpAsync(Tcp, $$"""{"short_message":"before {{run}}","level":3}{{"\0"}}{{big}}{{"\0"}}{"short_message":"after {{run}}","level":3}{{"\0"}}""");

        var events = await WaitForEventsAsync(run, 2);
        Assert.Equal([$"after {run}", $"before {run}"], events.Select(e => e.Message).Order());
    }

    [Fact]
    public async Task Tls_listener_takes_messages_over_tls()
    {
        var run = Run();
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(Tls, Ct);
        await using var tls = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false, (_, _, _, _) => true);
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost" }, Ct);
        await tls.WriteAsync(Encoding.UTF8.GetBytes($$"""{"short_message":"over tls {{run}}","host":"tls-host","_app":"secure"}{{"\0"}}"""), Ct);
        await tls.FlushAsync(Ct);

        var e = Assert.Single(await WaitForEventsAsync(run, 1));
        Assert.Equal("secure", e.Service);
        Assert.Equal("tls-host", e.Resource["host.name"]);
    }

    [Fact]
    public async Task Default_redaction_rules_apply_to_the_message_and_fields()
    {
        var saved = await fixture.Client.PutAsJsonAsync("/api/redaction", new { rules = new[] { new { pattern = "*ssn*", action = "mask" } } }, Ct);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        var run = Run();
        await SendUdpAsync(Json($$"""{"short_message":"checked ssn 123-45-6789 for {{run}}","_ssn":"123-45-6789"}"""));

        var e = Assert.Single(await WaitForEventsAsync(run, 1));
        Assert.Equal("[REDACTED]", e.Attributes["ssn"].GetString());
        Assert.Equal($"checked ssn [REDACTED] for {run}", e.Message);
    }

    [Fact]
    public async Task Http_message_is_accepted_plain_and_compressed()
    {
        var run = Run();
        var plain = await PostAsync(Json($$"""{"version":"1.1","host":"http-host","short_message":"plain {{run}}","level":4}"""));
        var gzip = await PostAsync(Gzip(Json($$"""{"short_message":"gzip {{run}}"}""")), "gzip");
        var deflate = await PostAsync(Zlib(Json($$"""{"short_message":"deflate {{run}}"}""")), "deflate");
        var sniffed = await PostAsync(Gzip(Json($$"""{"short_message":"sniffed {{run}}"}""")));

        Assert.All([plain, gzip, deflate, sniffed], r => Assert.Equal(HttpStatusCode.Accepted, r.StatusCode));
        var events = await WaitForEventsAsync(run, 4);
        Assert.Equal([$"deflate {run}", $"gzip {run}", $"plain {run}", $"sniffed {run}"], events.Select(e => e.Message).Order());
        var e = events.Single(e => e.Message.StartsWith("plain", StringComparison.Ordinal));
        Assert.Equal("Warning", e.Level);
        Assert.Equal("http-host", e.Resource["host.name"]);
        Assert.False(e.Attributes.ContainsKey("Source"));
    }

    [Fact]
    public async Task Http_invalid_oversized_and_unsupported_messages_are_refused()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(Json("""{"host":"no message"}"""))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(Json("not json"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(Json("""{"short_message":"x"}"""), "gzip")).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge,
            (await PostAsync(Json($$"""{"short_message":"{{new string('x', 5000)}}"}"""))).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge,
            (await PostAsync(Gzip(Json($$"""{"short_message":"{{new string('x', 5000)}}"}""")), "gzip")).StatusCode);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await PostAsync(Json("""{"short_message":"x"}"""), "br")).StatusCode);
    }

    [Fact]
    public async Task Unknown_gelf_paths_are_404()
    {
        using var client = fixture.Server.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/ingest/gelf", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/ingest/gelf/extra", new StringContent("{}"), Ct)).StatusCode);
    }

    [Fact]
    public void Listeners_bind_the_configured_address()
    {
        Assert.Equal(3, fixture.EndPoints.Count);
        Assert.All(fixture.EndPoints, e => Assert.Equal(IPAddress.Loopback, e.Address));
    }

    private static string Run() => Guid.NewGuid().ToString("N");

    private static byte[] Json(string json) => Encoding.UTF8.GetBytes(json);

    private static string RandomText(int length) => Convert.ToHexString(RandomNumberGenerator.GetBytes(length / 2));

    private async Task SendUdpAsync(byte[] datagram)
    {
        using var udp = new UdpClient();
        await udp.SendAsync(datagram, Udp, Ct);
    }

    private static async Task SendTcpAsync(IPEndPoint endPoint, string payload)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(endPoint, Ct);
        await tcp.GetStream().WriteAsync(Encoding.UTF8.GetBytes(payload), Ct);
    }

    private async Task<HttpResponseMessage> PostAsync(byte[] body, string? encoding = null)
    {
        using var client = fixture.Server.CreateClient();
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        if (encoding is not null)
        {
            content.Headers.ContentEncoding.Add(encoding);
        }

        return await client.PostAsync("/ingest/gelf", content, Ct);
    }

    internal static byte[] Gzip(byte[] data)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal))
        {
            gzip.Write(data);
        }

        return output.ToArray();
    }

    internal static byte[] Zlib(byte[] data)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal))
        {
            zlib.Write(data);
        }

        return output.ToArray();
    }

    /// <summary>The payload split into <paramref name="count"/> GELF chunks.</summary>
    internal static byte[][] Chunks(ulong id, byte[] payload, int count)
    {
        var size = (payload.Length + count - 1) / count;
        return
        [
            .. Enumerable.Range(0, count).Select(i =>
            {
                var part = payload.AsSpan(i * size, Math.Min(size, payload.Length - (i * size)));
                var chunk = new byte[12 + part.Length];
                chunk[0] = 0x1e;
                chunk[1] = 0x0f;
                BinaryPrimitives.WriteUInt64BigEndian(chunk.AsSpan(2), id);
                chunk[10] = (byte)i;
                chunk[11] = (byte)count;
                part.CopyTo(chunk.AsSpan(12));
                return chunk;
            }),
        ];
    }

    /// <summary>Events whose message mentions <paramref name="run"/>, once at least <paramref name="count"/> are stored.</summary>
    private async Task<List<EventDto>> WaitForEventsAsync(string run, int count)
    {
        var filter = Uri.EscapeDataString($"@Message ci_contains '{run}'");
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

public sealed class GelfHttpKeyTests(KeyRequiredFactory factory) : IClassFixture<KeyRequiredFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly HttpClient _client = factory.CreateAuthenticatedClient();

    [Fact]
    public async Task Ingest_without_a_key_is_401()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(null, """{"short_message":"no key"}""")).StatusCode);
    }

    [Fact]
    public async Task Key_without_ingest_permission_is_403()
    {
        var token = await CreateKey(new { title = "gelf reader", permissions = new[] { "read" } });

        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(token, """{"short_message":"read only"}""")).StatusCode);
    }

    [Fact]
    public async Task Key_filters_by_minimum_level_and_applies_its_properties()
    {
        var token = await CreateKey(new { title = "gelf", minimumLevel = "Warning", appliedProperties = new { env = "prod" } });
        var run = Guid.NewGuid().ToString("N");

        var dropped = await PostAsync(token, $$"""{"short_message":"dropped {{run}}","level":6}""");
        var kept = await PostAsync(token, $$"""{"short_message":"kept {{run}}","level":4,"_env":"dev"}""");

        Assert.Equal(HttpStatusCode.Accepted, dropped.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, kept.StatusCode);
        var filter = Uri.EscapeDataString($"@Message ci_contains '{run}'");
        var page = await _client.GetFromJsonAsync<EventPageDto>($"/api/events?limit=100&filter={filter}", Ct);
        var e = Assert.Single(page!.Events);
        Assert.Equal($"kept {run}", e.Message);
        Assert.Equal("prod", e.Attributes["env"].GetString());
        Assert.NotNull(e.ApiKeyId);
    }

    private async Task<string> CreateKey(object request)
    {
        var response = await _client.PostAsJsonAsync("/api/apikeys", request, Ct);
        return (await response.Content.ReadFromJsonAsync<CreatedApiKeyDto>(Ct))!.Token;
    }

    private async Task<HttpResponseMessage> PostAsync(string? token, string body)
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/ingest/gelf") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await client.SendAsync(request, Ct);
    }
}

public sealed class GelfStartupTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Invalid_settings_fail_startup_with_each_problem()
    {
        var error = await StartupErrorAsync(new()
        {
            ["Ingest:Gelf:Listeners:0:Protocol"] = "Udp",
            ["Ingest:Gelf:Listeners:1:Protocol"] = "Tcp",
            ["Ingest:Gelf:Listeners:1:Port"] = "70000",
            ["Ingest:Gelf:Listeners:1:MinimumLevel"] = "loud",
            ["Ingest:Gelf:Listeners:1:MaxMessageSize"] = "100",
            ["Ingest:Gelf:Listeners:1:IdleTimeout"] = "50.00:00:00",
            ["Ingest:Gelf:Listeners:2:Protocol"] = "Tls",
            ["Ingest:Gelf:Listeners:2:Port"] = "0",
            ["Ingest:Gelf:HttpMaxMessageSize"] = "0",
            ["Ingest:Gelf:MaxBufferedBytes"] = "0",
        });

        Assert.Contains("Ingest:Gelf:Listeners:0:Port is required.", error);
        Assert.Contains("Ingest:Gelf:Listeners:1:Port must be 0 to 65535.", error);
        Assert.Contains("Ingest:Gelf:Listeners:1:MinimumLevel 'loud' is not a level", error);
        Assert.Contains("Ingest:Gelf:Listeners:1:MaxMessageSize must be 1024 to 8388608.", error);
        Assert.Contains("Ingest:Gelf:Listeners:1:IdleTimeout must be at most 49.17:02:47", error);
        Assert.Contains("Ingest:Gelf:Listeners:2:Certificate:Path is required for Tls.", error);
        Assert.Contains("Ingest:Gelf:HttpMaxMessageSize must be 1024 to 8388608.", error);
        Assert.Contains("Ingest:Gelf:MaxBufferedBytes must be positive.", error);
    }

    [Fact]
    public async Task Unknown_protocol_fails_startup()
    {
        var error = await StartupErrorAsync(new()
        {
            ["Ingest:Gelf:Listeners:0:Protocol"] = "quic",
            ["Ingest:Gelf:Listeners:0:Port"] = "0",
        });

        Assert.Contains("Ingest:Gelf:Listeners:0:Protocol", error);
    }

    [Fact]
    public async Task Byte_budget_smaller_than_one_message_fails_startup()
    {
        var error = await StartupErrorAsync(new()
        {
            ["Ingest:Gelf:Listeners:0:Protocol"] = "Udp",
            ["Ingest:Gelf:Listeners:0:Port"] = "0",
            ["Ingest:Gelf:MaxBufferedBytes"] = "1000000",
        });

        // UDP: 128 KiB unless set.
        var largest = GelfListeners.MaxEstimate(GelfListenerOptions.DefaultUdpMaxMessageSize, new Dictionary<string, string>());
        Assert.Contains(
            $"Ingest:Gelf:MaxBufferedBytes (1000000) must be at least {largest}, the most one message of Ingest:Gelf:Listeners:0:MaxMessageSize (131072 bytes)",
            error);
    }

    [Fact]
    public async Task Port_in_use_fails_startup_naming_the_listener()
    {
        using var taken = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)taken.Client.LocalEndPoint!).Port;

        var error = await StartupErrorAsync(new()
        {
            ["Ingest:Gelf:Listeners:0:Protocol"] = "Udp",
            ["Ingest:Gelf:Listeners:0:Address"] = "127.0.0.1",
            ["Ingest:Gelf:Listeners:0:Port"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture),
        });

        Assert.Contains($"Ingest:Gelf:Listeners:0: can't listen on udp 127.0.0.1:{port}", error);
    }

    [Fact]
    public async Task No_listeners_by_default()
    {
        await using var server = new TellTailFactory();

        Assert.Empty(server.Services.GetRequiredService<GelfListeners>().EndPoints);
    }

    [Fact]
    public async Task Default_settings_are_valid()
    {
        Assert.Null(await StartupErrorAsync(new()
        {
            ["Ingest:Gelf:Listeners:0:Protocol"] = "Udp",
            ["Ingest:Gelf:Listeners:0:Address"] = "127.0.0.1",
            ["Ingest:Gelf:Listeners:0:Port"] = "0",
        }));
    }

    [Fact]
    public void Udp_messages_are_smaller_by_default()
    {
        Assert.Equal(128 * 1024, new GelfListenerOptions().MaxMessageSize);
        Assert.Equal(1024 * 1024, new GelfListenerOptions { Protocol = ListenerProtocol.Tcp }.MaxMessageSize);
        Assert.Equal(1024 * 1024, new GelfListenerOptions { Protocol = ListenerProtocol.Tls }.MaxMessageSize);
        Assert.Equal(4096, new GelfListenerOptions { MaxMessageSize = 4096 }.MaxMessageSize);

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Ingest:Gelf:Listeners:0:Protocol"] = "Udp",
            ["Ingest:Gelf:Listeners:1:Protocol"] = "Tcp",
            ["Ingest:Gelf:Listeners:2:Protocol"] = "Udp",
            ["Ingest:Gelf:Listeners:2:MaxMessageSize"] = "2097152",
        }).Build();
        var listeners = configuration.GetSection("Ingest:Gelf:Listeners").GetChildren().Select(c => c.Get<GelfListenerOptions>()!);
        Assert.Equal([131072, 1048576, 2097152], listeners.Select(l => l.MaxMessageSize));
    }

    /// <summary>The error the GELF settings fail startup with (see <c>SyslogStartupTests</c>), or null when they start.</summary>
    private static async Task<string?> StartupErrorAsync(Dictionary<string, string> settings)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Testing" });
        builder.Configuration.AddInMemoryCollection(settings!);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.AddIngestPipeline();
        builder.AddGelfIngest();
        using var host = builder.Build();
        try
        {
            _ = host.Services.GetRequiredService<IOptions<GelfOptions>>().Value;
        }
        catch (Exception ex) when (ex is OptionsValidationException or InvalidOperationException)
        {
            return ex.Message;
        }

        var listeners = host.Services.GetRequiredService<GelfListeners>();
        try
        {
            await listeners.StartAsync(Ct);
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message;
        }

        await listeners.StopAsync(Ct);
        return null;
    }
}

public sealed class GelfByteBudgetTests
{
    [Theory]
    [InlineData("plain")]
    [InlineData("escaped")]
    [InlineData("numbers")]
    [InlineData("big-numbers")]
    [InlineData("nested-arrays")]
    [InlineData("objects")]
    [InlineData("many-fields")]
    [InlineData("service")]
    [InlineData("emoji")]
    [InlineData("empty-arrays")]
    [InlineData("empty-objects")]
    [InlineData("deep-arrays")]
    [InlineData("huge-level")]
    [InlineData("huge-level-text")]
    public void Estimate_of_a_parsed_message_is_within_the_most_for_its_size(string shape)
    {
        const int Size = 65536;
        var fill = Size - 100;
        var json = shape switch
        {
            "plain" => $$"""{"short_message":"{{new string('x', fill)}}"}""",
            "escaped" => $$"""{"short_message":"m","_a":"{{string.Concat(Enumerable.Repeat("\\u003c", fill / 6))}}"}""",
            "numbers" => $$"""{"short_message":"m","_a":[{{string.Join(',', Enumerable.Repeat("0", fill / 2))}}]}""",
            "big-numbers" => $$"""{"short_message":"m","_a":[{{string.Join(',', Enumerable.Repeat("1e400", fill / 12))}}],"_b":[{{string.Join(',', Enumerable.Repeat("1e19", fill / 10))}}]}""",
            "nested-arrays" => $$"""{"short_message":"m","_a":[{{string.Join(',', Enumerable.Repeat("[[]]", fill / 5))}}]}""",
            "objects" => "{\"short_message\":\"m\",\"_a\":{" + string.Join(',', Enumerable.Range(0, fill / 12).Select(i => $"\"{i:x}\":0")) + "}}",
            "many-fields" => $$"""{"short_message":"m"{{string.Concat(Enumerable.Range(0, 1500).Select(i => $",\"_{new string('n', 20)}{i}\":\"{new string('v', 8)}\""))}}}""",
            "service" => $$"""{"short_message":"m","_service":"{{new string('s', fill / 2)}}","_app":"{{new string('a', fill / 2 - 20)}}"}""",
            "empty-arrays" => $$"""{"short_message":"m","_a":[{{string.Join(',', Enumerable.Repeat("[]", fill / 3))}}]}""",
            "empty-objects" => $$"""{"short_message":"m","_a":[{{string.Join(',', Enumerable.Repeat("{}", fill / 3))}}]}""",
            "deep-arrays" => $$"""{"short_message":"m","_a":[{{string.Join(',', Enumerable.Repeat(new string('[', 14) + new string(']', 14), fill / 29))}}]}""",
            "huge-level" => $$"""{"short_message":"m","level":{{new string('9', fill)}}}""",
            "huge-level-text" => $$"""{"short_message":"m","level":"{{string.Concat(Enumerable.Repeat("\\u003c", fill / 6))}}"}""",
            _ => $$"""{"short_message":"{{string.Concat(Enumerable.Repeat("😀", fill / 8))}}","_a":"{{string.Concat(Enumerable.Repeat("😀", fill / 8))}}","_b":1e400}""",
        };
        var bytes = Encoding.UTF8.GetBytes(json);
        Assert.True(bytes.Length <= Size, $"{shape}: {bytes.Length} bytes");
        var properties = new Dictionary<string, string> { ["site"] = "dc1<" };

        Assert.True(GelfParser.TryParse(bytes, DateTimeOffset.UtcNow, out var e, out var error, "2001:db8::1"), error);
        e = e with { Attributes = new Dictionary<string, JsonElement>(e.Attributes) { ["site"] = JsonSerializer.SerializeToElement("dc1<") } };

        var estimate = ListenerByteBudget.Estimate(e);
        var most = GelfListeners.MaxEstimate(Size, properties);
        Assert.True(estimate <= most, $"{shape}: {estimate} > {most}");
    }

    [Fact]
    public void Huge_level_is_bounded_and_counted()
    {
        var json = Encoding.UTF8.GetBytes($$"""{"short_message":"m","level":{{new string('9', 1_000_000)}}}""");

        Assert.True(GelfParser.TryParse(json, DateTimeOffset.UtcNow, out var e, out var error), error);

        // The level is a known one, and what is kept of the sent value is short (it was a 2 MB level).
        Assert.Equal("Information", e.Level);
        Assert.Equal(GelfParser.MaxRawLevel, e.Attributes[GelfParser.LevelProperty].GetString()!.Length);
        Assert.InRange(ListenerByteBudget.Estimate(e), 1, 2048);
        Assert.True(ListenerByteBudget.Estimate(e with { Level = new string('x', 100_000) }) > 200_000);
    }

    /// <summary>
    /// A property's share of the estimate covers what its value's <see cref="JsonDocument"/> takes (as allocated by
    /// <see cref="JsonElement.Clone"/>, which is what the parser keeps), and is near it: per value, per property name and
    /// per end of an array or object, a 12-byte row. Containers that are empty or nested hold more rows than bytes.
    /// </summary>
    [Theory]
    [InlineData("empty-arrays")]
    [InlineData("empty-objects")]
    [InlineData("nested")]
    [InlineData("deep")]
    [InlineData("numbers")]
    [InlineData("objects")]
    [InlineData("text")]
    public void Estimate_covers_what_a_kept_value_takes(string shape)
    {
        const int Items = 20_000;
        var json = shape switch
        {
            "empty-arrays" => "[" + string.Join(',', Enumerable.Repeat("[]", Items)) + "]",
            "empty-objects" => "[" + string.Join(',', Enumerable.Repeat("{}", Items)) + "]",
            "nested" => "[" + string.Join(',', Enumerable.Repeat("[[]]", Items)) + "]",
            "deep" => "[" + string.Join(',', Enumerable.Repeat(new string('[', 14) + new string(']', 14), Items / 10)) + "]",
            "numbers" => "[" + string.Join(',', Enumerable.Repeat("0", Items)) + "]",
            "objects" => "{" + string.Join(',', Enumerable.Range(0, Items).Select(i => $"\"{i}\":{{}}")) + "}",
            _ => "\"" + new string('x', Items) + "\"",
        };
        using var document = JsonDocument.Parse(json);
        _ = document.RootElement.Clone();

        var before = GC.GetAllocatedBytesForCurrentThread();
        var value = document.RootElement.Clone();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        var plain = new LogEvent
        {
            Id = Guid.Empty,
            Timestamp = DateTimeOffset.UnixEpoch,
            IngestedAt = DateTimeOffset.UnixEpoch,
            Level = "Information",
            MessageTemplate = "m",
            Message = "m",
            TemplateHash = 0,
        };
        var share = ListenerByteBudget.Estimate(plain with { Attributes = new Dictionary<string, JsonElement> { ["a"] = value } })
            - ListenerByteBudget.Estimate(plain);
        Assert.InRange(share, allocated, allocated + 512);
    }
}
