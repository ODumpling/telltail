using System.Buffers.Binary;
using System.Text;
using Google.Protobuf;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Trace.V1;
using TellTail.Ingest.Otlp;

namespace TellTail.Ingest.Tests;

/// <summary>
/// A request with more rows than the ingest queue holds is refused at the first row past the cap, before the rest are
/// built: what it costs is about what building the cap's rows costs, however many it sends.
/// </summary>
public sealed class IngestRowCapTests
{
    private const int Cap = 1000;
    private const int Sent = 100_000;
    private const long Megabyte = 1024 * 1024;
    private static readonly DateTimeOffset IngestedAt = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    // 100,000 tiny records are ~1 MB of protobuf (a few KB gzipped) and built ~100,000 events before the queue said 413.
    [Fact]
    public void Otlp_logs_are_refused_at_the_first_event_past_the_cap()
    {
        var over = Logs(Sent);
        var under = Logs(Cap);

        var (exception, refused) = Measure(() => Assert.Throws<TooManyRowsException>(() => OtlpLogNormalizer.Normalize(over, IngestedAt, Cap)));
        var (batch, built) = Measure(() => OtlpLogNormalizer.Normalize(under, IngestedAt, Cap));

        Assert.Equal("Too many events in one request; send at most 1000 per request.", exception.Message);
        Assert.Equal(Cap, batch.Events.Count);
        AssertBounded(refused, built);
    }

    // The normalizer counts rows as built (its cap backs up the count on the bytes, OtlpRecordsTests, which counts as sent).
    [Fact]
    public void Rejected_log_records_dont_count_toward_the_normalizers_cap()
    {
        var request = Logs(Cap);
        request.ResourceLogs[0].ScopeLogs[0].LogRecords.Add(new LogRecord { TraceId = ByteString.CopyFrom(1, 2, 3) }); // wrong length

        var batch = OtlpLogNormalizer.Normalize(request, IngestedAt, Cap);

        Assert.Equal(Cap, batch.Events.Count);
        Assert.Equal(1, batch.Rejected);
    }

    [Fact]
    public void Otlp_spans_are_refused_at_the_first_span_past_the_cap()
    {
        var over = Spans(Sent);
        var under = Spans(Cap);

        var (exception, refused) = Measure(() => Assert.Throws<TooManyRowsException>(() => OtlpSpanNormalizer.Normalize(over, IngestedAt, Cap)));
        var (batch, built) = Measure(() => OtlpSpanNormalizer.Normalize(under, IngestedAt, Cap));

        Assert.Equal("Too many spans in one request; send at most 1000 per request.", exception.Message);
        Assert.Equal(Cap, batch.Spans.Count);
        AssertBounded(refused, built);
    }

    // A span sent twice is stored once, so its repeat isn't a row.
    [Fact]
    public void Repeated_spans_dont_count_toward_the_cap()
    {
        var request = Spans(Cap);
        var spans = request.ResourceSpans[0].ScopeSpans[0].Spans;
        spans.Add(spans[0].Clone());

        Assert.Equal(Cap, OtlpSpanNormalizer.Normalize(request, IngestedAt, Cap).Spans.Count);
    }

    [Fact]
    public void Otlp_metric_points_are_refused_at_the_first_point_past_the_cap()
    {
        var over = Points(Sent);
        var under = Points(Cap);

        var (exception, refused) = Measure(() => Assert.Throws<TooManyRowsException>(() => OtlpMetricNormalizer.Normalize(over, IngestedAt, Cap)));
        var (batch, built) = Measure(() => OtlpMetricNormalizer.Normalize(under, IngestedAt, Cap));

        Assert.Equal("Too many data points in one request; send at most 1000 per request.", exception.Message);
        Assert.Equal(Cap, batch.Points.Count);
        AssertBounded(refused, built);
    }

    // The body is read line by line: refused at the first event past the cap, the rest isn't read.
    [Fact]
    public async Task Clef_is_refused_at_the_first_event_past_the_cap_without_reading_the_rest()
    {
        var line = "{\"@t\":\"2026-12-03T10:00:00Z\",\"@m\":\"x\"}\n";
        var over = new CountingStream(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(line, Sent))));
        var under = new MemoryStream(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(line, Cap)) + "not json\n"));
        var ct = TestContext.Current.CancellationToken;

        var (exception, refused) = await MeasureAsync(() => Assert.ThrowsAsync<TooManyRowsException>(() => ClefReader.ReadAsync(over, IngestedAt, Cap, ct)));
        var (batch, built) = await MeasureAsync(() => ClefReader.ReadAsync(under, IngestedAt, Cap, ct));

        Assert.Equal("Too many events in one request; send at most 1000 per request.", exception.Message);
        Assert.True(over.BytesRead < over.Length / 10, $"Read {over.BytesRead} of {over.Length} bytes.");
        Assert.Equal(Cap, batch.Events.Count);
        Assert.Equal(1, batch.Rejected); // the invalid line isn't an event
        AssertBounded(refused, built);
    }

    // Refusing costs about what building the cap's rows does (one row more), never in proportion to what was sent.
    private static void AssertBounded(long refused, long built) =>
        Assert.True(refused < (built * 2) + Megabyte, $"Refusing allocated {refused / 1024} KB; building {Cap} rows {built / 1024} KB.");

    private static ExportLogsServiceRequest Logs(int count)
    {
        var scope = new ScopeLogs();
        for (var i = 0; i < count; i++)
        {
            scope.LogRecords.Add(new LogRecord { Body = new() { StringValue = "x" } });
        }

        return new() { ResourceLogs = { new ResourceLogs { ScopeLogs = { scope } } } };
    }

    private static ExportTraceServiceRequest Spans(int count)
    {
        var trace = ByteString.CopyFrom(Convert.FromHexString("4bf92f3577b34da6a3ce929d0e0e4736"));
        var scope = new ScopeSpans();
        for (var i = 0; i < count; i++)
        {
            var id = new byte[8];
            BinaryPrimitives.WriteInt64BigEndian(id, i + 1);
            scope.Spans.Add(new Span { TraceId = trace, SpanId = ByteString.CopyFrom(id), Name = "x", StartTimeUnixNano = 1, EndTimeUnixNano = 2 });
        }

        return new() { ResourceSpans = { new ResourceSpans { ScopeSpans = { scope } } } };
    }

    private static ExportMetricsServiceRequest Points(int count)
    {
        var gauge = new Gauge();
        for (var i = 0; i < count; i++)
        {
            gauge.DataPoints.Add(new NumberDataPoint { AsDouble = i, TimeUnixNano = 1 });
        }

        var metric = new Metric { Name = "x", Gauge = gauge };
        return new() { ResourceMetrics = { new ResourceMetrics { ScopeMetrics = { new ScopeMetrics { Metrics = { metric } } } } } };
    }

    private static (T Result, long Allocated) Measure<T>(Func<T> action)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = action();
        return (result, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    // Reading a MemoryStream completes synchronously, so the work stays on this thread (checked).
    private static async Task<(T Result, long Allocated)> MeasureAsync<T>(Func<Task<T>> action)
    {
        var thread = Environment.CurrentManagedThreadId;
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = await action();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(thread, Environment.CurrentManagedThreadId);
        return (result, allocated);
    }

    // A derived MemoryStream reads through Read(byte[], int, int) whichever overload is called.
    private sealed class CountingStream(byte[] bytes) : MemoryStream(bytes)
    {
        public long BytesRead { get; private set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = base.Read(buffer, offset, count);
            BytesRead += read;
            return read;
        }
    }
}
