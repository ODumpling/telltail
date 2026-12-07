using System.Globalization;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Query;
using TellTail.Storage.Embedded;

namespace TellTail.Benchmarks;

/// <summary>
/// Histogram percentiles on the embedded store (hot table): cumulative series exported every 10 s, each point with
/// a number of bucket counts (<see cref="Shape"/>), summed per group by <c>DuckDbDialect.SumArrays</c>.
/// </summary>
[MemoryDiagnoser]
public class MetricBenchmarks
{
    private const int Series = 20;

    private static readonly DateTimeOffset T0 = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    private string _path = null!;
    private DuckDbEventStore _store = null!;
    private DateTimeOffset _to;

    /// <summary>Data points × buckets per point.</summary>
    [Params("20000x160", "100000x160", "20000x1024")]
    public string Shape { get; set; } = "";

    private int Points => int.Parse(Shape.Split('x')[0], CultureInfo.InvariantCulture);

    private int Buckets => int.Parse(Shape.Split('x')[1], CultureInfo.InvariantCulture);

    [GlobalSetup]
    public void Setup()
    {
        _path = Path.Combine(Path.GetTempPath(), "telltail-bench-" + Guid.NewGuid().ToString("N"));
        _store = DuckDbEventStore.Open(_path);
        var bounds = Enumerable.Range(1, Buckets - 1).Select(b => b * 10.0).ToArray();
        var random = new Random(42);
        var counts = new long[Series][];
        var points = new List<MetricPoint>(Points);
        for (var i = 0; i < Points; i++)
        {
            var series = i % Series;
            var previous = counts[series] ?? new long[Buckets];
            var next = new long[Buckets];
            for (var b = 0; b < Buckets; b++)
            {
                next[b] = previous[b] + random.Next(0, 3);
            }

            counts[series] = next;
            var at = T0.AddSeconds((i / Series) * 10);
            points.Add(new MetricPoint
            {
                Name = "latency",
                Type = MetricType.Histogram,
                Temporality = MetricTemporalities.Cumulative,
                Timestamp = at,
                StartTime = T0.AddHours(-1),
                Count = next.Sum(),
                Sum = next.Sum() * 5.0,
                Bounds = bounds,
                BucketCounts = next,
                Attributes = new Dictionary<string, JsonElement> { ["host"] = JsonSerializer.SerializeToElement($"web-{series}") },
                IngestedAt = at,
            });
            _to = at.AddSeconds(1);
        }

        _store.AppendAsync(points).GetAwaiter().GetResult();
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _store.Dispose();
        try
        {
            Directory.Delete(_path, recursive: true);
        }
        catch (IOException)
        {
            // A temp folder left behind.
        }
    }

    [Benchmark(Description = "Histogram percentile (DuckDB)")]
    public Task<AggregateResult> Percentile() => Query("metric percentile(latency, 99)");

    [Benchmark(Description = "Histogram count (DuckDB)")]
    public Task<AggregateResult> Count() => Query("metric count(latency)");

    [Benchmark(Description = "Histogram percentile by time(1m), host (DuckDB)")]
    public Task<AggregateResult> PercentileGrouped() => Query("metric percentile(latency, 99) group by time(1m), host");

    private Task<AggregateResult> Query(string query) => _store.QueryMetricAsync(new MetricAggregation
    {
        Query = TqlParser.ParseMetric(query),
        Type = MetricType.Histogram,
        From = T0,
        To = _to,
        Limit = 10_000,
    });
}
