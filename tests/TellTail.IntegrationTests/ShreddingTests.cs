using System.Globalization;
using System.Text.Json;
using DuckDB.NET.Data;
using TellTail.Core.Events;
using TellTail.Core.Storage;
using TellTail.Query;
using TellTail.Query.Sql;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>
/// Property shredding in the embedded store: which attributes a segment write turns into typed columns, that filters
/// read those columns, and old catalogs and segments. Query results on shredded data: the conformance suite.
/// </summary>
public sealed class ShreddingTests : IDisposable
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-03T10:00:00Z", CultureInfo.InvariantCulture);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-shredding-").FullName;

    public void Dispose() => Directory.Delete(_dataPath, recursive: true);

    // A: text everywhere; B: number 3x, text once; C: boolean twice; D: object; E: always null; F once.
    private static readonly string[] Rows =
    [
        """{"A":"a0","B":1,"C":true,"D":{"x":1},"E":null}""",
        """{"A":"a1","B":2.5,"C":false,"D":{"x":2},"E":null}""",
        """{"A":"a2","B":"two","D":{"x":3},"E":null,"F":1}""",
        """{"A":"a3","B":4,"D":{"x":4},"E":null}""",
    ];

    [Fact]
    public async Task Seal_shreds_the_most_frequent_top_level_attributes_as_their_most_common_type()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        store.ShreddedProperties = 3;
        await store.AppendAsync(Events(Rows), Ct);

        var segment = (await store.SealAsync(Ct))!;

        Assert.Equal(
            [new ShreddedProperty("A", SqlType.String), new ShreddedProperty("B", SqlType.Number), new ShreddedProperty("C", SqlType.Boolean)],
            segment.Shredded);
        Assert.Equal(segment.Shredded, (await store.ListSegmentsAsync(Ct)).Single().Shredded);

        // Each column is the JSON value as that type: NULL where missing, null or of another type.
        Assert.Equal(
            ["a0|1.0|true", "a1|2.5|false", "a2|-|-", "a3|4.0|-"],
            await Strings($"SELECT __shred0 || '|' || coalesce(__shred1::VARCHAR, '-') || '|' || coalesce(__shred2::VARCHAR, '-') FROM read_parquet('{File(segment)}') ORDER BY __shred0"));

        // Filters on any type of a shredded attribute match as on the JSON.
        Assert.Equal(["a1", "a3"], await Matches(store, "B > 2"));
        Assert.Equal(["a2"], await Matches(store, "B = 'two'"));
        Assert.Equal(["a0", "a1", "a3"], await Matches(store, "has(B) and B != 'two'"));
        Assert.Equal(["a2", "a3"], await Matches(store, "C = null"));
        Assert.Equal(["a0"], await Matches(store, "C = true and A like 'a%'"));
        Assert.Equal(["a2"], await Matches(store, "F = 1"));
        Assert.Equal(["a0", "a1", "a2", "a3"], await Matches(store, "E = null"));

        var sum = await store.AggregateAsync(new EventAggregation { Query = TqlParser.ParseAggregate("select sum(B), count(distinct A)") }, Ct);
        Assert.Equal((7.5, 4.0), ((double)sum.Rows.Single()[0]!, (double)sum.Rows.Single()[1]!));
    }

    [Fact]
    public async Task Filters_read_the_typed_column_where_a_segment_has_one()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        store.ShreddedProperties = 1;
        await store.AppendAsync(Events(Rows), Ct);
        var shredded = (await store.SealAsync(Ct))!;
        store.ShreddedProperties = 0;
        await store.AppendAsync(Events(Rows), Ct);
        var plain = (await store.SealAsync(Ct))!;
        Assert.Equal([new ShreddedProperty("A", SqlType.String)], shredded.Shredded);
        Assert.Empty(plain.Shredded);

        // Rewrite the shredded segment's typed column only: a filter that now matches it there read the column.
        var file = File(shredded);
        await Execute($"COPY (SELECT * REPLACE ('changed' AS __shred0) FROM read_parquet('{file}')) TO '{file}.new' (FORMAT parquet)");
        System.IO.File.Move(file + ".new", file, overwrite: true);

        Assert.Equal(4, (await Search(store, "A = 'changed'")).Count);
        Assert.Single(await Search(store, "A = 'a1'")); // from the unshredded segment's JSON
        var counts = await store.AggregateAsync(new EventAggregation { Query = TqlParser.ParseAggregate("select count(*) where A like 'chan%'") }, Ct);
        Assert.Equal(4.0, counts.Rows.Single()[0]);
    }

    [Fact]
    public async Task Compaction_shreds_the_merged_segment()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        store.ShreddedProperties = 0;
        await store.AppendAsync(Events(Rows), Ct);
        await store.SealAsync(Ct);
        await store.AppendAsync(Events(Rows), Ct);
        await store.SealAsync(Ct);

        store.ShreddedProperties = 2;
        var result = await store.CompactAsync(RetentionPolicy.KeepForever, T0.AddDays(2), 1_000_000, Ct);

        Assert.Equal(2, result.SegmentsMerged);
        var merged = (await store.ListSegmentsAsync(Ct)).Single();
        Assert.Equal([new ShreddedProperty("A", SqlType.String), new ShreddedProperty("B", SqlType.Number)], merged.Shredded);
        Assert.Equal(6, (await Search(store, "B >= 1")).Count);
    }

    [Fact]
    public async Task A_catalog_from_before_shredding_opens_and_its_segments_read_from_the_json()
    {
        SegmentInfo segment;
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            store.ShreddedProperties = 0;
            await store.AppendAsync(Events(Rows), Ct);
            segment = (await store.SealAsync(Ct))!;
        }

        await using (var hot = new DuckDBConnection($"DataSource={Path.Combine(_dataPath, DuckDbEventStore.FileName)}"))
        {
            await hot.OpenAsync(Ct);
            await using var drop = hot.CreateCommand();
            drop.CommandText = "ALTER TABLE segments DROP COLUMN shredded; ALTER TABLE span_segments DROP COLUMN shredded;";
            await drop.ExecuteNonQueryAsync(Ct);
        }

        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            Assert.Empty((await store.ListSegmentsAsync(Ct)).Single(s => s.Id == segment.Id).Shredded);
            await store.AppendAsync(Events(Rows), Ct);
            Assert.NotEmpty((await store.SealAsync(Ct))!.Shredded);
            Assert.Equal(6, (await Search(store, "B >= 1")).Count);
        }
    }

    private string File(SegmentInfo segment) => Path.Combine(_dataPath, segment.Path);

    private static LogEvent[] Events(string[] attributes) =>
    [
        .. attributes.Select((json, i) => new LogEvent
        {
            Id = Guid.CreateVersion7(),
            Timestamp = T0.AddSeconds(i),
            IngestedAt = T0,
            Level = LogLevels.Information,
            MessageTemplate = "m",
            Message = "m",
            TemplateHash = 1,
            Attributes = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!,
        }),
    ];

    private static Task<IReadOnlyList<LogEvent>> Search(DuckDbEventStore store, string filter) =>
        store.SearchAsync(new EventSearch { Filter = TqlParser.Parse(filter), Limit = EventSearch.MaxLimit }, Ct);

    private static async Task<string[]> Matches(DuckDbEventStore store, string filter) =>
        [.. (await Search(store, filter)).Select(e => e.Attributes["A"].GetString()!).Order(StringComparer.Ordinal)];

    private static async Task Execute(string sql)
    {
        await using var duck = new DuckDBConnection("DataSource=:memory:");
        await duck.OpenAsync(Ct);
        await using var command = duck.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<List<string>> Strings(string sql)
    {
        await using var duck = new DuckDBConnection("DataSource=:memory:");
        await duck.OpenAsync(Ct);
        await using var command = duck.CreateCommand();
        command.CommandText = sql;
        var values = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }
}
