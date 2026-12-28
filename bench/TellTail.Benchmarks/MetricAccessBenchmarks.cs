using System.Globalization;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using TellTail.Core.Metrics;
using TellTail.Query;
using TellTail.Storage.ClickHouse;
using TellTail.Storage.Embedded;

namespace TellTail.Benchmarks;

/// <summary>
/// A restricted caller's metric reads over a wide range (#431): the series carrying a hidden attribute left out with one
/// test of each point's set of keys (<see cref="AttributesAbsent"/>, "KeySet") against the two tests per hidden key it
/// replaced (<c>not has(key) and typeof(key) = null</c>, "PerKey"), with 1, 4 or 10 hidden keys, on points of 6 or 40
/// attributes (the key set grows with them). 500k gauge points: 500 series (5 of them with the first hidden key, one with
/// the fourth as a JSON null) every 10 s for about 2.8 hours. DuckDB reads them sealed (Parquet segments) or hot (the
/// table); ClickHouse runs only when <c>TELLTAIL_BENCH_CLICKHOUSE</c> holds a connection string without a database (one
/// is made per width). The data is written once and kept for later runs (temp folders, databases of their own), since
/// each case runs in a process of its own: bump <see cref="Version"/> when the data or a store's format changes. Two runs
/// at once never both write the data (a named mutex), but DuckDB's folder lock refuses the second while the first reads it.
/// </summary>
[MemoryDiagnoser]
public class MetricAccessBenchmarks
{
    private const int SeriesCount = 500;
    private const int Steps = 1000;
    private const string Version = "v2";

    private static readonly DateTimeOffset T0 = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    private static readonly string[] HiddenKeys = ["email", "secret1", "secret2", "secret3", "secret4", "secret5", "secret6", "secret7", "secret8", "secret9"];

    private IMetricQuery _metrics = null!;
    private IDisposable _store = null!;
    private Predicate _where = null!;

    /// <summary>The stores to run: DuckDB sealed and hot, and ClickHouse when <c>TELLTAIL_BENCH_CLICKHOUSE</c> is set.</summary>
    public static IEnumerable<string> Stores =>
        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TELLTAIL_BENCH_CLICKHOUSE"))
            ? ["DuckDB", "DuckDBHot"]
            : ["DuckDB", "DuckDBHot", "ClickHouse"];

    [ParamsSource(nameof(Stores))]
    public string Store { get; set; } = "";

    /// <summary>Attributes per point (besides a hidden one).</summary>
    [Params(6, 40)]
    public int Width { get; set; }

    [Params(1, 4, 10)]
    public int Hidden { get; set; }

    [Params("PerKey", "KeySet")]
    public string Form { get; set; } = "";

    private string Data => $"telltail_bench_metric_access_{Version}_w{Width}";

    [GlobalSetup]
    public void Setup()
    {
        var absent = new AttributesAbsent(HiddenKeys[..Hidden], default);
        _where = Form == "KeySet" ? absent : absent.Expanded();

        // One run at a time writes or checks the data, so two runs never both write it (or one delete what the other writes).
        using var writing = new Mutex(false, Data);
        try
        {
            writing.WaitOne();
        }
        catch (AbandonedMutexException)
        {
            // A run that died while writing: what it left is checked below.
        }

        try
        {
            Open();
        }
        finally
        {
            writing.ReleaseMutex();
        }

        // Both forms read the same points: all but the 5 series with an email (and, from 4 keys, the one with a null secret3).
        var allowed = CountAsync(_where).GetAwaiter().GetResult();
        var expected = (long)Steps * (SeriesCount - 5 - (Hidden >= 4 ? 1 : 0));
        if (allowed != expected)
        {
            throw new InvalidOperationException($"{Form} read {allowed} points, not {expected}.");
        }
    }

    // The store, with the data written the first time.
    private void Open()
    {
        if (Store == "ClickHouse")
        {
            var connection = Environment.GetEnvironmentVariable("TELLTAIL_BENCH_CLICKHOUSE")!.TrimEnd(';') + $";Database={Data}";
            var store = ClickHouseEventStore.OpenAsync(new ClickHouseOptions { ConnectionString = connection }).GetAwaiter().GetResult();
            (_store, _metrics) = (store, store);
            var count = CountAsync(null).GetAwaiter().GetResult();
            if (count == 0)
            {
                WriteAsync(store, Width).GetAwaiter().GetResult();
            }
            else if (count != SeriesCount * Steps)
            {
                throw new InvalidOperationException($"Drop database {Data}: it holds other data.");
            }
        }
        else
        {
            var hot = Store == "DuckDBHot";
            var path = Path.Combine(Path.GetTempPath(), Data + (hot ? "_hot" : "_sealed"));
            var ready = File.Exists(Path.Combine(path, "ready"));
            if (!ready && Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }

            var store = DuckDbEventStore.Open(path);
            (_store, _metrics) = (store, store);
            if (!ready)
            {
                WriteAsync(store, Width).GetAwaiter().GetResult();
                while (!hot && store.SealMetricsAsync().GetAwaiter().GetResult() is not null)
                {
                }

                File.WriteAllText(Path.Combine(path, "ready"), "");
            }
        }
    }

    [GlobalCleanup]
    public void Cleanup() => _store.Dispose();

    [Benchmark(Description = "count(cpu)")]
    public Task<long> Count() => CountAsync(_where);

    private async Task<long> CountAsync(Predicate? where)
    {
        var result = await _metrics.QueryMetricAsync(new MetricAggregation
        {
            Query = TqlParser.ParseMetric("metric count(cpu)") with { Where = where },
            Type = MetricType.Gauge,
            From = T0,
            To = T0.AddSeconds(Steps * 10),
            Limit = 10,
        });
        return result.Rows.Count == 0 || result.Rows[0][0] is null ? 0 : Convert.ToInt64(result.Rows[0][0], CultureInfo.InvariantCulture);
    }

    private static async Task WriteAsync(IMetricStore store, int width)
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
            for (var i = a.Count; i < width; i++)
            {
                a[$"label.{i}"] = JsonSerializer.SerializeToElement($"value-{s % 7}-{i}");
            }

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
