using System.Text.Json;
using BenchmarkDotNet.Attributes;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Query;
using TellTail.Storage.ClickHouse;
using TellTail.Storage.Embedded;

namespace TellTail.Benchmarks;

/// <summary>
/// A restricted caller's metric reads over a wide range (#431): the series carrying a hidden attribute left out with one
/// test of each point's set of keys (<see cref="AttributesAbsent"/>, "KeySet") against the two tests per hidden key it
/// replaced (<c>not has(key) and typeof(key) = null</c>, "PerKey"), with 1, 4 or 10 hidden keys. 500k gauge points: 500
/// series (6 attributes each, 5 of them with the first hidden key, one with the fourth as a JSON null) every 10 s for
/// about 2.8 hours. DuckDB reads them sealed (one Parquet segment); ClickHouse runs only when
/// <c>TELLTAIL_BENCH_CLICKHOUSE</c> holds a connection string without a database (one is made). The data is written
/// once and kept for later runs (a temp folder, a database of its own), since each case runs in a process of its own.
/// </summary>
[MemoryDiagnoser]
public class MetricAccessBenchmarks
{
    private const int SeriesCount = 500;
    private const int Steps = 1000;
    private const string Version = "v1";

    private static readonly DateTimeOffset T0 = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    private static readonly string[] HiddenKeys = ["email", "secret1", "secret2", "secret3", "secret4", "secret5", "secret6", "secret7", "secret8", "secret9"];

    private IMetricQuery _metrics = null!;
    private IDisposable _store = null!;
    private Predicate _where = null!;

    /// <summary>The stores to run: DuckDB, and ClickHouse when <c>TELLTAIL_BENCH_CLICKHOUSE</c> is set.</summary>
    public static IEnumerable<string> Stores =>
        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TELLTAIL_BENCH_CLICKHOUSE")) ? ["DuckDB"] : ["DuckDB", "ClickHouse"];

    [ParamsSource(nameof(Stores))]
    public string Store { get; set; } = "";

    [Params(1, 4, 10)]
    public int Hidden { get; set; }

    [Params("PerKey", "KeySet")]
    public string Form { get; set; } = "";

    [GlobalSetup]
    public void Setup()
    {
        var absent = new AttributesAbsent(HiddenKeys[..Hidden], default);
        _where = Form == "KeySet" ? absent : absent.Expanded()!;
        if (Store == "ClickHouse")
        {
            var connection = Environment.GetEnvironmentVariable("TELLTAIL_BENCH_CLICKHOUSE")!.TrimEnd(';') + $";Database=telltail_bench_metric_access_{Version}";
            var store = ClickHouseEventStore.OpenAsync(new ClickHouseOptions { ConnectionString = connection }).GetAwaiter().GetResult();
            (_store, _metrics) = (store, store);
            var count = CountAsync().GetAwaiter().GetResult();
            if (count == 0)
            {
                WriteAsync(store).GetAwaiter().GetResult();
            }
            else if (count != SeriesCount * Steps)
            {
                throw new InvalidOperationException($"Drop database telltail_bench_metric_access_{Version}: it holds other data.");
            }
        }
        else
        {
            var path = Path.Combine(Path.GetTempPath(), $"telltail-bench-metric-access-{Version}");
            var ready = File.Exists(Path.Combine(path, "ready"));
            if (!ready && Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }

            var store = DuckDbEventStore.Open(path);
            (_store, _metrics) = (store, store);
            if (!ready)
            {
                WriteAsync(store).GetAwaiter().GetResult();
                while (store.SealMetricsAsync().GetAwaiter().GetResult() is not null)
                {
                }

                File.WriteAllText(Path.Combine(path, "ready"), "");
            }
        }
    }

    [GlobalCleanup]
    public void Cleanup() => _store.Dispose();

    [Benchmark(Description = "count(cpu)")]
    public Task<AggregateResult> Count() => Query("metric count(cpu)");

    [Benchmark(Description = "avg(cpu) by time(5m), route")]
    public Task<AggregateResult> AvgByTime() => Query("metric avg(cpu) group by time(5m), route");

    private Task<AggregateResult> Query(string query) => _metrics.QueryMetricAsync(new MetricAggregation
    {
        Query = TqlParser.ParseMetric(query) with { Where = _where },
        Type = MetricType.Gauge,
        From = T0,
        To = T0.AddSeconds(Steps * 10),
        Limit = 10_000,
    });

    private async Task<long> CountAsync()
    {
        var result = await _metrics.QueryMetricAsync(new MetricAggregation
        {
            Query = TqlParser.ParseMetric("metric count(cpu)"),
            Type = MetricType.Gauge,
            From = T0,
            To = T0.AddSeconds(Steps * 10),
            Limit = 10,
        });
        return result.Rows.Count == 0 || result.Rows[0][0] is null ? 0 : Convert.ToInt64(result.Rows[0][0], System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task WriteAsync(IMetricStore store)
    {
        var attributes = Enumerable.Range(0, SeriesCount).Select(s =>
        {
            var a = new Dictionary<string, JsonElement>
            {
                ["route"] = JsonSerializer.SerializeToElement($"/api/r{s % 50}"),
                ["method"] = JsonSerializer.SerializeToElement(s % 3 == 0 ? "POST" : "GET"),
                ["status"] = JsonSerializer.SerializeToElement(200 + (s % 5)),
                ["host"] = JsonSerializer.SerializeToElement($"web-{s / 50}"),
                ["region"] = JsonSerializer.SerializeToElement(s % 2 == 0 ? "eu" : "us"),
                ["kind"] = JsonSerializer.SerializeToElement("server"),
            };
            if (s % 100 == 7)
            {
                a["email"] = JsonSerializer.SerializeToElement($"user{s}@example.com");
            }

            if (s == 42)
            {
                a["secret3"] = JsonSerializer.SerializeToElement<string?>(null);
            }

            return a;
        }).ToArray();

        var resource = new Dictionary<string, string> { ["service.name"] = "api" };
        for (var step = 0; step < Steps; step += 100)
        {
            var batch = new List<MetricPoint>(SeriesCount * 100);
            for (var i = step; i < step + 100; i++)
            {
                var at = T0.AddSeconds(i * 10);
                for (var s = 0; s < SeriesCount; s++)
                {
                    batch.Add(new MetricPoint
                    {
                        Name = "cpu",
                        Unit = "1",
                        Type = MetricType.Gauge,
                        Temporality = MetricTemporalities.Unspecified,
                        Timestamp = at,
                        StartTime = DateTimeOffset.UnixEpoch,
                        Service = "api",
                        Environment = "prod",
                        Resource = resource,
                        Attributes = attributes[s],
                        IngestedAt = at,
                        Value = (s + i) % 100,
                    });
                }
            }

            await store.AppendAsync(batch);
        }
    }
}
