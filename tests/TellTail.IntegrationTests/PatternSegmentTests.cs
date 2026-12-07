using System.Text.Json;
using DuckDB.NET.Data;
using TellTail.Core.Events;
using TellTail.Core.Storage;
using TellTail.Query;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>
/// Embedded event segments written before log patterns (format 0, before error groups too, and format 1, with
/// <c>error_group</c>: neither has a <c>pattern</c> column) next to current ones: the catalog upgrade, reads, shredded
/// reads, compaction and per-filter retention.
/// </summary>
public sealed class PatternSegmentTests : IDisposable
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-01T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
    private static readonly DateTimeOffset Now = T0.AddDays(6);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-patterns-").FullName;

    public void Dispose() => Directory.Delete(_dataPath, recursive: true);

    [Fact]
    public async Task Segments_written_before_patterns_read_a_null_pattern()
    {
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            store.WriteFormat = 0;
            await store.AppendAsync([Event(T0, "old", LogLevels.Error), Event(T0.AddMinutes(1), "old")], Ct);
            var old = await store.SealAsync(Ct);
            Assert.Equal(0, old!.Format);
            Assert.DoesNotContain("pattern", await ColumnsAsync(old.Path));
        }

        // A catalog from before formats: every segment in it is format 0.
        await using (var duck = await OpenDatabaseAsync())
        {
            await ExecuteAsync(duck, "ALTER TABLE segments DROP COLUMN format");
        }

        using var reopened = DuckDbEventStore.Open(_dataPath);
        await reopened.AppendAsync([Event(T0.AddMinutes(2), "new"), Event(T0.AddMinutes(3), "new", LogLevels.Error)], Ct);
        var current = await reopened.SealAsync(Ct);
        Assert.Equal(SegmentInfo.CurrentFormat, current!.Format);
        Assert.Contains("pattern", await ColumnsAsync(current.Path));
        await reopened.AppendAsync([Event(T0.AddMinutes(4), "hot")], Ct);
        Assert.Equal([0, SegmentInfo.CurrentFormat], (await reopened.ListSegmentsAsync(Ct)).Select(s => s.Format).Order());

        Assert.Equal(
            ["hot|p-hot", "new|p-new", "new|p-new", "old|", "old|"],
            (await reopened.SearchAsync(new EventSearch { Limit = EventSearch.MaxLimit }, Ct)).Select(e => $"{e.Service}|{e.Pattern}"));
        Assert.Equal(["old", "old"], await ServicesAsync(reopened, "@Pattern = null"));
        Assert.Equal(["new", "new"], await ServicesAsync(reopened, "@Pattern = 'p-new'"));

        // A shredded attribute read with the pattern, from segments of both formats.
        Assert.Equal(["new", "new", "old", "old"], await ServicesAsync(reopened, "Code = 500 and (@Pattern = null or @Pattern = 'p-new')"));

        var groups = await reopened.AggregateAsync(
            new EventAggregation { Query = TqlParser.ParseAggregate("select count(*) group by @Pattern"), Now = Now }, Ct);
        Assert.Equal(["p-hot|1", "p-new|2", "|2"], groups.Rows.Select(r => $"{r[0]}|{r[1]}").Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Compaction_merges_every_format_into_the_current_one()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        store.WriteFormat = 0;
        await store.AppendAsync([Event(T0, "v0"), Event(T0.AddMinutes(1), "v0")], Ct);
        await store.SealAsync(Ct);
        store.WriteFormat = 1;
        await store.AppendAsync([Event(T0.AddMinutes(2), "v1")], Ct);
        var v1 = await store.SealAsync(Ct);
        Assert.Contains("error_group", await ColumnsAsync(v1!.Path));
        Assert.DoesNotContain("pattern", await ColumnsAsync(v1.Path));
        store.WriteFormat = SegmentInfo.CurrentFormat;
        await store.AppendAsync([Event(T0.AddMinutes(3), "new")], Ct);
        await store.SealAsync(Ct);

        var result = await store.CompactAsync(RetentionPolicy.KeepForever, Now, maxRows: 1000, Ct);

        Assert.Equal(3, result.SegmentsMerged);
        var merged = Assert.Single(await store.ListSegmentsAsync(Ct));
        Assert.Equal(SegmentInfo.CurrentFormat, merged.Format);
        Assert.Contains("pattern", await ColumnsAsync(merged.Path));
        Assert.Equal(
            ["new|g-new|p-new", "v1|g-v1|", "v0||", "v0||"],
            (await store.SearchAsync(new EventSearch { Limit = EventSearch.MaxLimit }, Ct)).Select(e => $"{e.Service}|{e.ErrorGroup}|{e.Pattern}"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Retention_rules_rewrite_a_segment_written_before_patterns(int format)
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        store.WriteFormat = format;
        await store.AppendAsync([Event(T0, "old", LogLevels.Error), Event(T0.AddMinutes(1), "old")], Ct);
        await store.SealAsync(Ct);
        store.WriteFormat = SegmentInfo.CurrentFormat;

        var policy = new RetentionPolicy(TimeSpan.FromDays(30), null)
        {
            EventRules = [new(TqlParser.Parse("@Level = 'Information' and @Pattern = null"), TimeSpan.FromDays(1))],
        };
        var result = await store.ApplyRetentionAsync(policy, Now, Ct);

        Assert.Equal(1, result.SegmentsRewritten);
        Assert.Equal(1, result.RowsDeleted);
        var rewritten = Assert.Single(await store.ListSegmentsAsync(Ct));
        Assert.Equal(SegmentInfo.CurrentFormat, rewritten.Format);
        Assert.Equal(
            [$"old|{LogLevels.Error}|"],
            (await store.SearchAsync(new EventSearch { Limit = EventSearch.MaxLimit }, Ct)).Select(e => $"{e.Service}|{e.Level}|{e.Pattern}"));
    }

    private async Task<List<string>> ServicesAsync(DuckDbEventStore store, string filter) =>
        [.. (await store.SearchAsync(new EventSearch { Filter = TqlParser.Parse(filter), Limit = EventSearch.MaxLimit }, Ct)).Select(e => e.Service!).Order(StringComparer.Ordinal)];

    private async Task<DuckDBConnection> OpenDatabaseAsync()
    {
        var duck = new DuckDBConnection(new DuckDBConnectionStringBuilder { DataSource = Path.Combine(_dataPath, DuckDbEventStore.FileName) }.ConnectionString);
        await duck.OpenAsync(Ct);
        return duck;
    }

    private async Task<List<string>> ColumnsAsync(string segment)
    {
        await using var duck = new DuckDBConnection("DataSource=:memory:");
        await duck.OpenAsync(Ct);
        await using var command = duck.CreateCommand();
        command.CommandText = $"SELECT name FROM parquet_schema('{Path.Combine(_dataPath, segment).Replace("'", "''", StringComparison.Ordinal)}')";
        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    private static async Task ExecuteAsync(DuckDBConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Ct);
    }

    // Events of the old segments are given a pattern (and error group) too: a file of a format before it can't hold it, so
    // it reads back null.
    private static LogEvent Event(DateTimeOffset timestamp, string service, string level = LogLevels.Information) => new()
    {
        Id = Guid.CreateVersion7(timestamp),
        Timestamp = timestamp,
        IngestedAt = timestamp,
        Level = level,
        MessageTemplate = "Request failed with {Code}",
        Message = "Request failed with 500",
        TemplateHash = 42,
        Service = service,
        Attributes = new Dictionary<string, JsonElement> { ["Code"] = JsonSerializer.SerializeToElement(500) },
        ErrorGroup = "g-" + service,
        Pattern = "p-" + service,
    };
}
