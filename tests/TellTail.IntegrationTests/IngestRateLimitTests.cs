using System.Diagnostics.Metrics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenTelemetry.Proto.Collector.Logs.V1;
using TellTail.Core.Events;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary><c>Ingest:MaxRecordsPerSecond</c> and <c>Ingest:MaxBytesPerSecond</c> (<see cref="IngestRateLimit"/>), on a clock the test moves.</summary>
public sealed class IngestRateLimitTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Past_the_record_rate_ingest_gets_429_with_how_long_the_allowance_takes_to_come_back()
    {
        var clock = new ManualClock();
        await using var server = Server(clock, ("Ingest:MaxRecordsPerSecond", "10"));
        var client = server.CreateClient();
        using var throttled = new ThrottledCounter(server);

        // A request larger than a second's allowance gets in: the balance goes 15 below zero.
        Assert.True((await ClefAsync(client, 25)).IsSuccessStatusCode);
        var refused = await ClefAsync(client, 1);
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(2), refused.Headers.RetryAfter?.Delta);
        Assert.Equal(IngestRateLimit.Title, (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("title").GetString());

        var otlp = await client.PostAsync("/v1/logs", OtlpIngestTests.Protobuf(OtlpIngestTests.Request("otlp")), Ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, otlp.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(2), otlp.Headers.RetryAfter?.Delta);
        Assert.Equal(IngestRateLimit.Title, Google.Rpc.Status.Parser.ParseFrom(await otlp.Content.ReadAsByteArrayAsync(Ct)).Message);

        // gRPC: as for a full queue, UNAVAILABLE, which exporters retry.
        var grpc = await Assert.ThrowsAsync<RpcException>(() => ExportAsync(server, OtlpIngestTests.Request("grpc")));
        Assert.Equal((StatusCode.Unavailable, IngestRateLimit.Title), (grpc.StatusCode, grpc.Status.Detail));
        // Refused before it is read: a body that wouldn't parse gets the 429, not a 400.
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.PostAsync("/ingest/clef", new StringContent("{not clef"), Ct)).StatusCode);
        Assert.Equal(4, throttled.Records);

        // Refusals take nothing: a second later 5 are missing, half a second's worth.
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(TimeSpan.FromSeconds(1), (await ClefAsync(client, 1)).Headers.RetryAfter?.Delta);
        clock.Advance(TimeSpan.FromSeconds(0.6));
        Assert.True((await ClefAsync(client, 1)).IsSuccessStatusCode);

        // However far below zero, try again within a minute.
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.True((await ClefAsync(client, 1000)).IsSuccessStatusCode);
        Assert.Equal(TimeSpan.FromSeconds(60), (await ClefAsync(client, 1)).Headers.RetryAfter?.Delta);
        Assert.Equal(0, throttled.Bytes);
    }

    [Fact]
    public async Task Past_the_byte_rate_ingest_is_refused_before_its_body_is_read_and_bodies_count_as_sent()
    {
        var clock = new ManualClock();
        await using var server = Server(clock, ("Ingest:MaxBytesPerSecond", "1000"));
        var client = server.CreateClient();
        using var throttled = new ThrottledCounter(server);

        var body = Clef(40);
        Assert.InRange(body.Length, 3001, 3999);
        Assert.True((await client.PostAsync("/ingest/clef", new StringContent(body), Ct)).IsSuccessStatusCode);
        var refused = await ClefAsync(client, 1);
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(3), refused.Headers.RetryAfter?.Delta);
        Assert.Equal(IngestRateLimit.Title, (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("title").GetString());

        var otlp = await client.PostAsync("/v1/logs", OtlpIngestTests.Protobuf(OtlpIngestTests.Request("otlp")), Ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, otlp.StatusCode);
        Assert.Equal(8, Google.Rpc.Status.Parser.ParseFrom(await otlp.Content.ReadAsByteArrayAsync(Ct)).Code); // as for a full queue
        var grpc = await Assert.ThrowsAsync<RpcException>(() => ExportAsync(server, OtlpIngestTests.Request("grpc")));
        Assert.Equal((StatusCode.Unavailable, IngestRateLimit.Title), (grpc.StatusCode, grpc.Status.Detail));
        Assert.Equal((3, 0), (throttled.Bytes, throttled.Records));

        // Compressed: what was sent counts, not what it expands to.
        clock.Advance(TimeSpan.FromSeconds(10));
        var many = Many(500);
        var gzipped = Gzip(many.ToByteArray());
        Assert.True(gzipped.Length < 900 && many.CalculateSize() > 20_000, $"{gzipped.Length} bytes gzipped, {many.CalculateSize()} not");
        var content = new ByteArrayContent(gzipped);
        content.Headers.ContentType = new("application/x-protobuf");
        content.Headers.ContentEncoding.Add("gzip");
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/v1/logs", content, Ct)).StatusCode);
        Assert.True((await ClefAsync(client, 1)).IsSuccessStatusCode);

        // gRPC's too, with its framing.
        clock.Advance(TimeSpan.FromSeconds(10));
        await ExportAsync(server, OtlpIngestTests.Request("grpc"));
        var after = server.Services.GetRequiredService<IngestQueue>().Bytes!;
        Assert.True(after.TryAdmit());
        await ExportAsync(server, Many(20));
        Assert.False(after.TryAdmit());
    }

    [Fact]
    public void The_queue_checks_the_record_rate_after_size_and_storage_and_takes_only_what_it_accepts()
    {
        var clock = new ManualClock();
        using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var queue = new IngestQueue(
            Options.Create(new IngestOptions { QueueCapacity = 6, MaxRecordsPerSecond = 2 }),
            new IngestMetrics(meters.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>()), NullLogger<IngestQueue>.Instance, clock);

        Assert.Equal(EnqueueResult.Accepted, queue.TryEnqueue(Events(5), out _));
        Assert.Equal(EnqueueResult.TooLarge, queue.TryEnqueue(Events(7), out _));
        Assert.Equal(EnqueueResult.Throttled, queue.TryEnqueue(Events(1), out _));
        Assert.Equal(5, queue.Depth);
        Assert.Equal(TimeSpan.FromSeconds(2), queue.Records!.RetryAfter());

        // Back above zero, the full queue refuses, and that takes nothing either.
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(EnqueueResult.Full, queue.TryEnqueue(Events(2), out _));
        Assert.Equal(EnqueueResult.Accepted, queue.TryEnqueue(Events(1), out _));
        Assert.Equal(EnqueueResult.Throttled, queue.TryEnqueue(Events(1), out _));
    }

    [Fact]
    public async Task An_input_past_the_record_rate_waits_and_its_batch_lands_once_the_allowance_is_back()
    {
        var clock = new ManualClock();
        await using var server = Server(clock, ("Ingest:MaxRecordsPerSecond", "10"), ("Ingest:RetryAfter", "00:00:00.05"));
        using var throttled = new ThrottledCounter(server);
        var sink = server.Services.GetRequiredService<IInputSink>();

        // Larger than a second's allowance: in at once, 15 short.
        await sink.StoreAsync(Events(25), null, Ct);
        var waiting = sink.StoreAsync(Events(1), null, Ct);
        await Task.Delay(TimeSpan.FromMilliseconds(300), Ct);
        Assert.False(waiting.IsCompleted);
        Assert.Equal(TimeSpan.FromSeconds(2), server.Services.GetRequiredService<IngestQueue>().Records!.RetryAfter());

        // Back above zero: the next poll takes it. Waiting isn't a refusal.
        clock.Advance(TimeSpan.FromSeconds(2));
        await waiting.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal((0, 0), (throttled.Records, throttled.Bytes));
    }

    [Fact]
    public void Retry_after_is_when_the_balance_is_back_above_zero_not_at_it()
    {
        var clock = new ManualClock();
        var rate = new IngestRateLimit(10, clock);
        rate.Debit(30); // 20 short: at zero after 2 s, which still refuses

        Assert.Equal(TimeSpan.FromSeconds(3), rate.RetryAfter());
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.False(rate.TryAdmit());
        Assert.Equal(TimeSpan.FromSeconds(1), rate.RetryAfter());
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(rate.TryAdmit());
    }

    private static TellTailFactory Server(ManualClock clock, params (string Key, string Value)[] settings) =>
        TellTailFactory.With(settings.ToDictionary(s => s.Key, s => s.Value), services => services.AddSingleton(sp => new IngestQueue(
            sp.GetRequiredService<IOptions<IngestOptions>>(), sp.GetRequiredService<IngestMetrics>(), NullLogger<IngestQueue>.Instance, clock,
            sp.GetService<StorageQuota>())));

    private static Task<HttpResponseMessage> ClefAsync(HttpClient client, int events) => client.PostAsync("/ingest/clef", new StringContent(Clef(events)), Ct);

    private static string Clef(int events) =>
        string.Concat(Enumerable.Range(0, events).Select(i => $$"""{"@t":"2026-12-03T10:00:00Z","@m":"event {{i}} of a batch, padded out a little"}""" + "\n"));

    private static List<LogEvent> Events(int count) =>
        [.. Enumerable.Range(0, count).Select(i => new LogEvent
        {
            Timestamp = DateTimeOffset.UnixEpoch,
            IngestedAt = DateTimeOffset.UnixEpoch,
            Id = Guid.CreateVersion7(),
            Level = "Information",
            MessageTemplate = $"e{i}",
            TemplateHash = 0,
            Message = $"e{i}",
        })];

    private static async Task ExportAsync(TellTailFactory server, ExportLogsServiceRequest request) =>
        await OtlpGrpcTests.Invoker(server).AsyncUnaryCall(OtlpGrpc.ExportLogs, null, new(cancellationToken: Ct), request).ResponseAsync;

    // One request of the same record, many times: tiny once gzipped.
    private static ExportLogsServiceRequest Many(int records)
    {
        var request = OtlpIngestTests.Request("many");
        var logs = request.ResourceLogs[0].ScopeLogs[0].LogRecords;
        var record = logs[0];
        for (var i = 1; i < records; i++)
        {
            logs.Add(record.Clone());
        }

        return request;
    }

    private static byte[] Gzip(byte[] bytes)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal))
        {
            gzip.Write(bytes);
        }

        return output.ToArray();
    }

    internal sealed class ManualClock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    /// <summary>Counts <paramref name="server"/>'s <c>telltail.ingest.requests.throttled</c> by its <c>limit</c> tag.</summary>
    private sealed class ThrottledCounter : IDisposable
    {
        private readonly MeterListener _listener = new();
        private int _records;
        private int _bytes;

        public ThrottledCounter(TellTailFactory server)
        {
            var meters = server.Services.GetRequiredService<IMeterFactory>();
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Name == "telltail.ingest.requests.throttled" && ReferenceEquals(instrument.Meter.Scope, meters))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                foreach (var (name, limit) in tags)
                {
                    if (name == "limit" && limit as string == "bytes")
                    {
                        Interlocked.Add(ref _bytes, (int)value);
                    }
                    else if (name == "limit")
                    {
                        Interlocked.Add(ref _records, (int)value);
                    }
                }
            });
            _listener.Start();
        }

        public int Records => Volatile.Read(ref _records);

        public int Bytes => Volatile.Read(ref _bytes);

        public void Dispose() => _listener.Dispose();
    }
}
