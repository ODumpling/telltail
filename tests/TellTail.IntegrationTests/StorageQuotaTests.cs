using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DuckDB.NET.Data;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Server;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary><c>Storage:MaxBytes</c>, and what the embedded store may take of the machine (<c>MemoryBytes</c>, <c>Threads</c>).</summary>
public sealed class StorageQuotaTests
{
    private const long Limit = 8L * 1024 * 1024;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Past_the_limit_nothing_is_taken_until_there_is_room_again()
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string>
        {
            ["Storage:MaxBytes"] = $"{Limit}",
            ["Ingest:Syslog:Listeners:0:Protocol"] = "Udp",
            ["Ingest:Syslog:Listeners:0:Port"] = "0",
            ["Ingest:Syslog:Listeners:0:Address"] = "127.0.0.1",
        });
        var admin = server.CreateAuthenticatedClient();
        var client = server.CreateClient();
        var quota = server.Services.GetRequiredService<StorageQuota>();
        await quota.CheckAsync(Ct);
        Assert.False(quota.Reached);
        Assert.Equal(HttpStatusCode.OK, await Tenancy.IngestAsync(client, null, "before"));
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        Assert.NotNull(await store.SealAsync(Ct)); // a segment of its own: retention removes whole ones

        // Letters at random, so they take the room they look like.
        var old = DateTimeOffset.UtcNow.AddDays(-30);
        for (var i = 0; i < 12; i++)
        {
            var events = Enumerable.Range(0, 1000).Select(_ => new { message = Convert.ToBase64String(RandomNumberGenerator.GetBytes(768)), timestamp = old, level = "Debug" });
            (await client.PostAsJsonAsync("/api/ingest/json", events, Ct)).EnsureSuccessStatusCode();
        }

        await quota.CheckAsync(Ct);
        Assert.True(quota.Reached);

        // Every way in says so, each as its senders expect; what is stored can still be read.
        var json = await client.PostAsJsonAsync("/api/ingest/json", new[] { new { message = "over" } }, Ct);
        Assert.Equal(HttpStatusCode.InsufficientStorage, json.StatusCode);
        Assert.Contains("Storage:MaxBytes", await json.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.InsufficientStorage, (await client.PostAsync("/v1/metrics", OtlpMetricTests.Protobuf(OtlpMetricTests.Request("over")), Ct)).StatusCode);
        Assert.Equal(StatusCode.ResourceExhausted, await ExportAsync(server));
        await SendSyslogAsync(server, "<14>1 2026-12-18T10:00:00Z host app - - - over by syslog");
        Assert.Equal(1, await CountAsync(admin, "@Level = 'Information'"));

        // Once they are sealed (within Storage:Seal:Interval), retention makes room, though the database file keeps its size.
        var file = new FileInfo(Path.Combine(server.DataPath, DuckDbEventStore.FileName));
        (await admin.PutAsJsonAsync("/api/retention", new { eventsDays = 7, spansDays = 7 }, Ct)).EnsureSuccessStatusCode();
        Assert.NotNull(await store.SealAsync(Ct));
        await quota.CheckAsync(Ct);
        Assert.True(quota.Reached);
        (await admin.PostAsync("/api/retention/run", null, Ct)).EnsureSuccessStatusCode();
        await quota.CheckAsync(Ct);
        file.Refresh();
        Assert.True(file.Length > Limit, $"{file.Length} bytes: nothing was left to show that free room doesn't count");
        Assert.False(quota.Reached);
        Assert.Equal(HttpStatusCode.OK, await Tenancy.IngestAsync(client, null, "after"));
        Assert.Equal(["after", "before"], await Tenancy.MessagesAsync(admin));
    }

    [Fact]
    public async Task Without_a_limit_nothing_is_measured()
    {
        await using var server = new TellTailFactory();
        _ = server.Server;
        var quota = server.Services.GetRequiredService<StorageQuota>();
        await quota.CheckAsync(Ct);
        Assert.False(quota.Reached);
        Assert.True(quota.ExecuteTask!.IsCompletedSuccessfully);
    }

    [Theory]
    [InlineData("Storage:MaxBytes", "0")]
    [InlineData("Storage:Threads", "0")]
    [InlineData("Storage:MemoryBytes", "1048576")]
    public async Task Limits_that_cant_be_kept_are_refused_at_startup(string key, string value)
    {
        var (exitCode, output) = await StartupTests.RunServerAsync(new Dictionary<string, string> { [key] = value });
        Assert.Equal(1, exitCode);
        Assert.Contains("Storage: MemoryBytes must be at least", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_embedded_store_keeps_to_the_memory_and_threads_it_is_given_and_still_seals()
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string>
        {
            ["Storage:MemoryBytes"] = $"{Core.Storage.StorageOptions.MinMemoryBytes}",
            ["Storage:Threads"] = "2",
        });
        var client = server.CreateClient();
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        Assert.Equal(("640.0 MiB", "2"), Settings(server));

        Assert.Equal(HttpStatusCode.OK, await Tenancy.IngestAsync(client, null, [.. Enumerable.Range(0, 5000).Select(i => $"event {i}")]));
        Assert.Equal(5000, (await store.SealAsync(Ct))!.Rows);
        Assert.Equal(0, store.HotRowCount);
        Assert.Equal(5000, await CountAsync(server.CreateAuthenticatedClient(), "@Message like 'event%'"));
    }

    // The store's own instance: DuckDB shares one per file in a process.
    private static (string, string) Settings(TellTailFactory server)
    {
        using var connection = new DuckDBConnection(
            $"DataSource={Path.Combine(server.DataPath, DuckDbEventStore.FileName)};memory_limit={Core.Storage.StorageOptions.MinMemoryBytes}B;threads=2");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT current_setting('memory_limit'), current_setting('threads')::VARCHAR";
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        return (reader.GetString(0), reader.GetString(1));
    }

    private static async Task<long> CountAsync(HttpClient client, string filter)
    {
        var response = await client.PostAsJsonAsync("/api/query", new { query = $"select count(*) where {filter}", from = "2026-01-01T00:00:00Z" }, Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.IsSuccessStatusCode, body);
        return JsonSerializer.Deserialize<JsonElement>(body).GetProperty("rows")[0][0].GetInt64();
    }

    private static async Task<StatusCode> ExportAsync(TellTailFactory server)
    {
        using var channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions { HttpHandler = server.Server.CreateHandler() });
        var refused = await Assert.ThrowsAsync<RpcException>(async () => await channel.CreateCallInvoker().AsyncUnaryCall(
            OtlpGrpc.ExportLogs, null, new(cancellationToken: Ct), OtlpIngestTests.Request("over")));
        Assert.Equal(StorageQuota.Message, refused.Status.Detail);
        return refused.StatusCode;
    }

    /// <summary>Sends a message a listener can't refuse, and waits until it was counted as dropped.</summary>
    private static async Task SendSyslogAsync(TellTailFactory server, string message)
    {
        var dropped = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "telltail.ingest.syslog.messages.dropped")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var (name, value) in tags)
            {
                if (name == "reason")
                {
                    dropped.TrySetResult(value as string);
                }
            }
        });
        listener.Start();
        using var udp = new UdpClient();
        await udp.SendAsync(Encoding.UTF8.GetBytes(message), server.Services.GetRequiredService<SyslogListeners>().EndPoints[0], Ct);
        Assert.Equal("storage_limit", await dropped.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct));
    }
}
