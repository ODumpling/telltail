using System.Text.Json;
using DuckDB.NET.Data;
using TellTail.Core.Events;
using TellTail.Core.Storage;
using TellTail.Core.Traces;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>Spans: hot table, sealing into <c>segments/spans</c>, trace lookup across both, crash recovery.</summary>
public sealed class SpanSegmentTests : IDisposable
{
    private const string TraceA = "4bf92f3577b34da6a3ce929d0e0e4736";
    private const string TraceB = "0af7651916cd43dd8448eb211c80319c";
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-03T10:00:00Z");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-spans-").FullName;

    public void Dispose() => Directory.Delete(_dataPath, recursive: true);

    [Fact]
    public async Task Spans_round_trip_through_hot_with_every_field()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var span = Span(TraceA, "00f067aa0ba902b7", T0, parent: "53995c3f42cd8ad8");

        await store.AppendAsync([span], Ct);

        Assert.Equal(1, store.SpanHotRowCount);
        Assert.Equal(0, store.HotRowCount);
        Assert.Equal([span], await store.GetTraceAsync(TraceA, cancellationToken: Ct), SpanComparer.Instance);
        Assert.Empty(await store.GetTraceAsync(TraceB, cancellationToken: Ct));
    }

    [Fact]
    public async Task Seal_moves_hot_spans_into_a_cataloged_segment_sorted_by_trace_then_start()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        List<Span> spans =
        [
            Span(TraceA, "0000000000000002", T0.AddSeconds(2), "b"),
            Span(TraceB, "0000000000000003", T0.AddSeconds(3), "a"),
            Span(TraceA, "0000000000000001", T0.AddSeconds(1), "a"),
        ];
        await store.AppendAsync(spans, Ct);
        var before = await store.GetTraceAsync(TraceA, cancellationToken: Ct);

        var segment = await store.SealSpansAsync(Ct);

        Assert.NotNull(segment);
        Assert.Equal(0, store.SpanHotRowCount);
        Assert.Equal((3L, T0.AddSeconds(1), T0.AddSeconds(3)), (segment.Rows, segment.MinTimestamp, segment.MaxTimestamp));
        Assert.Equal(["a", "b"], segment.Services);
        Assert.Empty(segment.Levels);
        Assert.Matches(@"^segments/spans/\d{4}/\d{2}/\d{2}/seg-[0-9a-f-]{36}\.parquet$", segment.Path);
        Assert.Single(await store.ListSpanSegmentsAsync(Ct));
        Assert.Empty(await store.ListSegmentsAsync(Ct)); // the event catalog is separate
        Assert.Null(await store.SealAsync(Ct));
        Assert.Equal(before, await store.GetTraceAsync(TraceA, cancellationToken: Ct), SpanComparer.Instance);

        var file = Path.Combine(_dataPath, segment.Path);
        await using var duck = new DuckDBConnection("DataSource=:memory:");
        await duck.OpenAsync(Ct);
        Assert.Equal(
            ["trace_id", "span_id", "parent_span_id", "name", "kind", "start", "duration_ns", "status", "status_message",
             "attributes", "events", "links", "service", "environment", "resource", "ingested_at", "api_key_id", "error_group"],
            await Strings(duck, $"SELECT column_name FROM (DESCRIBE SELECT * FROM read_parquet('{file}'))"));
        Assert.Equal(["ZSTD"], await Strings(duck, $"SELECT DISTINCT compression FROM parquet_metadata('{file}')"));
        Assert.Equal(
            ["0000000000000003", "0000000000000001", "0000000000000002"],
            await Strings(duck, $"SELECT span_id FROM read_parquet('{file}')"));
    }

    [Fact]
    public async Task Trace_lookup_spans_segments_and_hot_ordered_by_start_with_duplicates_once()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var root = Span(TraceA, "0000000000000001", T0);
        var child = Span(TraceA, "0000000000000002", T0.AddMilliseconds(5), parent: root.SpanId);
        var late = Span(TraceA, "0000000000000003", T0.AddMilliseconds(1), parent: root.SpanId);

        await store.AppendAsync([child, Span(TraceB, "0000000000000009", T0)], Ct);
        await store.SealSpansAsync(Ct);
        await store.AppendAsync([root], Ct);
        await store.SealSpansAsync(Ct);
        await store.AppendAsync([late, child with { IngestedAt = T0.AddMinutes(1), Name = "retried" }], Ct);

        var trace = await store.GetTraceAsync(TraceA, cancellationToken: Ct);

        Assert.Equal([root, late, child], trace, SpanComparer.Instance);
        Assert.Equal([root, late], await store.GetTraceAsync(TraceA, limit: 2, Ct), SpanComparer.Instance);
        Assert.Equal(2, (await store.ListSpanSegmentsAsync(Ct)).Count);
    }

    [Fact]
    public async Task Spans_survive_a_restart_and_uncommitted_span_segment_files_are_discarded()
    {
        var spans = Enumerable.Range(1, 4).Select(i => Span(TraceA, $"000000000000000{i}", T0.AddSeconds(i))).ToList();
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync(spans[0..2], Ct);
            await store.SealSpansAsync(Ct);
            await store.AppendAsync(spans[2..4], Ct);
        }

        // What a span seal killed before its catalog commit leaves behind.
        var folder = Path.Combine(_dataPath, DuckDbEventStore.SpanSegmentsFolder, "2026", "12", "03");
        Directory.CreateDirectory(folder);
        var orphan = Path.Combine(folder, $"seg-{Guid.CreateVersion7()}.parquet");
        File.Copy(Directory.EnumerateFiles(Path.Combine(_dataPath, DuckDbEventStore.SpanSegmentsFolder), "*.parquet", SearchOption.AllDirectories).First(), orphan);
        File.WriteAllText(orphan + ".tmp", "partial");

        using var reopened = DuckDbEventStore.Open(_dataPath);

        Assert.False(File.Exists(orphan));
        Assert.False(File.Exists(orphan + ".tmp"));
        Assert.Equal(2, reopened.SpanHotRowCount);
        Assert.Equal(spans, await reopened.GetTraceAsync(TraceA, cancellationToken: Ct), SpanComparer.Instance);
    }

    [Fact]
    public async Task Retention_deletes_expired_span_segments_by_the_spans_cutoff_only()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var now = T0.AddDays(30);
        await store.AppendAsync([Span(TraceA, "0000000000000001", T0)], Ct);
        var old = (await store.SealSpansAsync(Ct))!;
        await store.AppendAsync([Span(TraceA, "0000000000000002", now.AddHours(-1))], Ct);
        var recent = (await store.SealSpansAsync(Ct))!;
        await store.AppendAsync(
        [
            new LogEvent
            {
                Id = Guid.CreateVersion7(T0), Timestamp = T0, IngestedAt = T0, Level = "Information",
                MessageTemplate = "old", Message = "old", TemplateHash = 1,
            },
        ], Ct);
        var oldEvents = (await store.SealAsync(Ct))!;

        var result = await store.ApplyRetentionAsync(new RetentionPolicy(null, TimeSpan.FromDays(7)), now, Ct);

        Assert.Equal(new RetentionResult(null, 1, 1, old.Bytes, now.AddDays(-7)) { SpansDeleted = 1 }, result);
        Assert.Equal(0, result.EventsDeleted);
        Assert.False(File.Exists(Path.Combine(_dataPath, old.Path)));
        Assert.True(File.Exists(Path.Combine(_dataPath, recent.Path)));
        Assert.Equal([recent.Id], (await store.ListSpanSegmentsAsync(Ct)).Select(s => s.Id));
        Assert.Equal([oldEvents.Id], (await store.ListSegmentsAsync(Ct)).Select(s => s.Id));
        Assert.Equal(["0000000000000002"], (await store.GetTraceAsync(TraceA, cancellationToken: Ct)).Select(s => s.SpanId));
    }

    [Fact]
    public async Task Retention_counts_deleted_events_and_spans_apart()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var now = T0.AddDays(30);
        await store.AppendAsync([Span(TraceA, "0000000000000001", T0), Span(TraceA, "0000000000000002", T0), Span(TraceB, "0000000000000003", T0)], Ct);
        await store.SealSpansAsync(Ct);
        await store.AppendAsync(
        [
            .. Enumerable.Range(0, 2).Select(i => new LogEvent
            {
                Id = Guid.CreateVersion7(T0), Timestamp = T0.AddSeconds(i), IngestedAt = T0, Level = "Information",
                MessageTemplate = "old", Message = "old", TemplateHash = 1,
            }),
        ], Ct);
        await store.SealAsync(Ct);

        var result = await store.ApplyRetentionAsync(new RetentionPolicy(TimeSpan.FromDays(7), TimeSpan.FromDays(7)), now, Ct);

        Assert.Equal((2, 5L, 2L, 3L), (result.SegmentsDeleted, result.RowsDeleted, result.EventsDeleted, result.SpansDeleted));
    }

    private static Span Span(string traceId, string spanId, DateTimeOffset start, string? service = "checkout", string? parent = null) => new()
    {
        TraceId = traceId,
        SpanId = spanId,
        ParentSpanId = parent,
        Name = $"op {spanId}",
        Kind = SpanKinds.Server,
        Start = start,
        DurationNs = 1_500_000,
        Status = SpanStatuses.Error,
        StatusMessage = "boom",
        IngestedAt = T0,
        Service = service,
        Environment = "prod",
        Attributes = new Dictionary<string, JsonElement> { ["http.route"] = JsonSerializer.SerializeToElement("/orders/{id}") },
        Events = [new SpanEvent("exception", start.AddTicks(5), new Dictionary<string, JsonElement> { ["exception.type"] = JsonSerializer.SerializeToElement("Boom") })],
        Links = [new SpanLink(TraceB, "b7ad6b7169203331", new Dictionary<string, JsonElement>())],
        Resource = new Dictionary<string, string> { ["host.name"] = "web-1" },
        ApiKeyId = 7,
    };

    private static async Task<List<string>> Strings(DuckDBConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var result = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }

    private sealed class SpanComparer : IEqualityComparer<Span>
    {
        public static readonly SpanComparer Instance = new();

        public bool Equals(Span? x, Span? y) => x is not null && y is not null && Key(x) == Key(y);

        public int GetHashCode(Span obj) => Key(obj).GetHashCode(StringComparison.Ordinal);

        private static string Key(Span s) => string.Join('|',
            s.TraceId, s.SpanId, s.ParentSpanId, s.Name, s.Kind, s.Start.UtcTicks, s.DurationNs, s.Status, s.StatusMessage,
            s.IngestedAt.UtcTicks, s.Service, s.Environment, JsonSerializer.Serialize(s.Attributes),
            JsonSerializer.Serialize(s.Events), JsonSerializer.Serialize(s.Links),
            string.Join(',', s.Resource.Select(kv => $"{kv.Key}={kv.Value}")), s.ApiKeyId);
    }
}
