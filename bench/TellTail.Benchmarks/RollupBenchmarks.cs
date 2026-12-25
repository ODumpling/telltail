using System.Globalization;
using BenchmarkDotNet.Attributes;
using TellTail.Core.Events;
using TellTail.Core.Rollups;
using TellTail.Query;
using TellTail.Query.Rollups;
using TellTail.Storage.Embedded;

namespace TellTail.Benchmarks;

/// <summary>
/// A large rollup on the embedded store (#356): reads of 30 days from sealed rollup segment files and from the hot
/// database, a read of the last (hot) day, advancing a day, a late write into a sealed day, and sealing a day. The
/// rollup's rows are generated straight into the store (one per bucket and group), and the events the writes read too.
/// Setups that seal print how much of the rows' hot footprint sealing and a checkpoint freed (acceptance: at least 80%).
/// </summary>
[MemoryDiagnoser]
[InvocationCount(1)] // The writes and seals change the store: one invocation an iteration, with its setup or cleanup.
public class RollupBenchmarks
{
    private const string Query = "select count(*), sum(Bytes) group by @Service";

    // How many days the seal benchmark leaves hot (it seals one an iteration).
    private const int HotDays = 20;

    private static readonly DateTimeOffset End = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private string _path = null!;
    private DuckDbEventStore _store = null!;
    private RollupShape _shape = null!;
    private RollupMatch _match = null!;
    private AggregateQuery _query = null!;
    private Guid _key;
    private DateTimeOffset _sealedTo;
    private long _baseline;

    /// <summary>Groups, interval, days kept.</summary>
    [Params("1000 groups, 1m, 30 d", "100 groups, 1h, 3 y")]
    public string Rollup { get; set; } = "";

    private int Groups => Rollup.StartsWith("1000", StringComparison.Ordinal) ? 1000 : 100;

    private TimeSpan Interval => Rollup.Contains("1m", StringComparison.Ordinal) ? TimeSpan.FromMinutes(1) : TimeSpan.FromHours(1);

    private int Days => Rollup.EndsWith("30 d", StringComparison.Ordinal) ? 30 : 3 * 365;

    private DateTimeOffset Start => End.AddDays(-Days);

    // A sealed day a late write goes into (an hour of it).
    private DateTimeOffset LateHour => End.AddDays(-10).AddHours(5);

    [GlobalSetup(Target = nameof(ReadAllHot))]
    public void SetupHot() => Load();

    [GlobalSetup(Targets = [nameof(ReadSealed), nameof(LateWriteIntoSealedDay)])]
    public void SetupSealed()
    {
        Load(() => Events(LateHour, LateHour.AddHours(1)));
        var before = HotBytes();
        SealAll(new RollupSealing(TimeSpan.Zero, null), End);
        var after = HotBytes();
        var rows = before - _baseline;
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"// Hot footprint ({Rollup}): the rows took {rows / 1048576.0:F1} of {before / 1048576.0:F1} MiB hot; sealed and checkpointed, the database is {after / 1048576.0:F1} MiB: {100.0 * (before - after) / rows:F1}% of the rows' footprint freed"));
    }

    [GlobalSetup(Target = nameof(ReadLastDayHot))]
    public void SetupLastDayHot()
    {
        Load();
        SealAll(new RollupSealing(TimeSpan.FromDays(1), null), End);
    }

    [GlobalSetup(Target = nameof(AdvanceADay))]
    public void SetupAdvance()
    {
        Load();
        SealAll(new RollupSealing(TimeSpan.FromDays(1), null), End);
        Events(End, End.AddDays(1));
    }

    [GlobalSetup(Target = nameof(SealADay))]
    public void SetupSeal()
    {
        Load();
        _sealedTo = End.AddDays(-HotDays);
        SealAll(new RollupSealing(TimeSpan.Zero, null), _sealedTo);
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

    [Benchmark(Description = "Read 30 d, all hot")]
    public Task<AggregateResult> ReadAllHot() => Read(End.AddDays(-30), End);

    [Benchmark(Description = "Read 30 d, sealed")]
    public Task<AggregateResult> ReadSealed() => Read(End.AddDays(-30), End);

    [Benchmark(Description = "Read the last day, hot")]
    public Task<AggregateResult> ReadLastDayHot() => Read(End.AddDays(-1), End);

    [Benchmark(Description = "Advance a day")]
    public Task AdvanceADay() => _store.WriteRollupAsync(new RollupWrite(_key, _shape, End, End.AddDays(1), Advance: true));

    [IterationCleanup(Target = nameof(AdvanceADay))]
    public void UndoAdvance()
    {
        Sql($"DELETE FROM rollup_rows WHERE key = '{_key:D}'::UUID AND bucket >= {Timestamp(End)}");
        Sql($"UPDATE rollup_state SET watermark = {Timestamp(End)} WHERE key = '{_key:D}'::UUID");
    }

    [Benchmark(Description = "Late write into a sealed day")]
    public Task LateWriteIntoSealedDay() => _store.WriteRollupAsync(new RollupWrite(_key, _shape, LateHour, LateHour.AddHours(1), Advance: false));

    [IterationSetup(Target = nameof(LateWriteIntoSealedDay))]
    public void SealLateDayAgain() => SealAll(new RollupSealing(TimeSpan.Zero, null), End);

    [Benchmark(Description = "Seal a day (and checkpoint)")]
    public async Task SealADay()
    {
        var pass = await _store.SealRollupsAsync(_sealedTo.AddDays(1), new RollupSealing(TimeSpan.Zero, null));
        if (pass.Sealed != 1)
        {
            throw new InvalidOperationException($"Sealed {pass.Sealed} days, not 1.");
        }

        _sealedTo = _sealedTo.AddDays(1);
    }

    private Task<AggregateResult> Read(DateTimeOffset from, DateTimeOffset to) => _store.AggregateRollupAsync(new RollupAggregation
    {
        Key = _key,
        Match = _match,
        Events = new EventAggregation { Query = _query, From = from, To = to, Limit = 10_000 },
        RowsFrom = from,
        RowsTo = to,
    });

    // A new store holding whatever `before` adds (its checkpointed size then: _baseline), then the rollup's rows of
    // every bucket and group from Start to End (time-major), all hot.
    private void Load(Action? before = null)
    {
        _path = Path.Combine(Path.GetTempPath(), "telltail-bench-" + Guid.NewGuid().ToString("N"));
        _store = DuckDbEventStore.Open(_path);
        before?.Invoke();
        _baseline = HotBytes();
        _shape = RollupShape.Parse(Query, Interval);
        _query = TqlParser.ParseAggregate(Query);
        _match = RollupMatcher.Match(_query, _shape) ?? throw new InvalidOperationException("The query doesn't match its rollup.");
        _key = Guid.NewGuid();
        var buckets = (long)((End - Start) / Interval);
        var states = string.Join(", ", Enumerable.Range(1, _shape.States.Count).Select(i => string.Create(CultureInfo.InvariantCulture, $"{i}.0")));
        var texts = string.Join(", ", Enumerable.Range(0, _shape.TextKeys).Select(_ => "'service-' || g"));
        Sql(string.Create(
            CultureInfo.InvariantCulture,
            $"INSERT INTO rollup_rows SELECT '{_key:D}'::UUID, {Timestamp(Start)} + to_microseconds(b * {(long)Interval.TotalMicroseconds}), [{texts}], []::DOUBLE[], [{states}] "
            + $"FROM range({buckets}) t(b), range({Groups}) u(g)"));
        Sql($"INSERT INTO rollup_state (key, signature, watermark) VALUES ('{_key:D}'::UUID, '{_shape.Signature.Replace("'", "''", StringComparison.Ordinal)}', {Timestamp(End)})");
        Sql("CHECKPOINT");
    }

    // An event a minute for every group, from `from` to `to`.
    private void Events(DateTimeOffset from, DateTimeOffset to) => Sql(string.Create(
        CultureInfo.InvariantCulture,
        $"INSERT INTO events (timestamp, ingested_at, id, level, message_template, message, template_hash, attributes, resource, service) "
        + $"SELECT ts, ts, uuid(), 'Information', 'm', 'm', 1, '{{\"Bytes\": 3}}'::JSON, MAP([]::VARCHAR[], []::VARCHAR[]), 'service-' || g "
        + $"FROM (SELECT {Timestamp(from)} + to_minutes(m) AS ts, g FROM range({(long)(to - from).TotalMinutes}) a(m), range({Groups}) b(g))"));

    private void SealAll(RollupSealing sealing, DateTimeOffset now)
    {
        while (_store.SealRollupsAsync(now, sealing).GetAwaiter().GetResult().More)
        {
        }
    }

    // The bytes of the hot database's blocks in use, once checkpointed.
    private long HotBytes()
    {
        Sql("CHECKPOINT");
        return Convert.ToInt64(
            _store.RunSqlForBenchmarksAsync("SELECT (total_blocks - free_blocks) * block_size FROM pragma_database_size() WHERE database_name = current_database()")
                .GetAwaiter().GetResult(),
            CultureInfo.InvariantCulture);
    }

    private void Sql(string sql) => _store.RunSqlForBenchmarksAsync(sql).GetAwaiter().GetResult();

    private static string Timestamp(DateTimeOffset at) =>
        string.Create(CultureInfo.InvariantCulture, $"'{at.UtcDateTime:yyyy-MM-dd HH:mm:ss}+00'::TIMESTAMPTZ");
}
