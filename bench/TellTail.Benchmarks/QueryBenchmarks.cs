using BenchmarkDotNet.Attributes;
using TellTail.Bench;
using TellTail.Core.Events;
using TellTail.Ingest;
using TellTail.Query;
using TellTail.Query.Sql;

namespace TellTail.Benchmarks;

/// <summary>TQL parse and translate per query; in-memory predicate (live tail) per event.</summary>
[MemoryDiagnoser]
public class QueryBenchmarks
{
    private const int Batch = 100;

    private const string Filter =
        "@Level = 'Error' or (StatusCode >= 500 and (Application = 'orders' or Application = 'payments') and Path like '/api/%') or 'timed out'";

    private const string Aggregate =
        "select count(*), percentile(Elapsed, 95) where StatusCode >= 400 group by time(5m), Application";

    private Predicate _filter = null!;
    private Func<LogEvent, bool> _predicate = null!;
    private LogEvent[] _events = [];

    [GlobalSetup]
    public void Setup()
    {
        _filter = TqlParser.Parse(Filter);
        _predicate = EventPredicate.Compile(_filter);
        var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        _events = [.. ClefReader.ReadAsync(new MemoryStream(SampleData.ClefBatch(new Random(42), Batch, now)), now).Result.Events];
    }

    [Benchmark(Description = "TQL parse filter")]
    public Predicate Parse() => TqlParser.Parse(Filter);

    [Benchmark(Description = "TQL translate filter (DuckDB)")]
    public SqlFilter TranslateDuckDb() => SqlTranslator.Translate(_filter, DuckDbDialect.Instance);

    [Benchmark(Description = "TQL translate filter (ClickHouse)")]
    public SqlFilter TranslateClickHouse() => SqlTranslator.Translate(_filter, ClickHouseDialect.Instance);

    [Benchmark(Description = "TQL parse + translate aggregate (DuckDB)")]
    public SqlStatement ParseAndTranslateAggregate() =>
        SqlTranslator.TranslateAggregate(TqlParser.ParseAggregate(Aggregate), DuckDbDialect.Instance, "events", [], "1000");

    [Benchmark(Description = "EventPredicate compile")]
    public Func<LogEvent, bool> Compile() => EventPredicate.Compile(_filter);

    [Benchmark(OperationsPerInvoke = Batch, Description = "EventPredicate eval (per event)")]
    public int Evaluate()
    {
        var matched = 0;
        foreach (var e in _events)
        {
            if (_predicate(e))
            {
                matched++;
            }
        }

        return matched;
    }
}
