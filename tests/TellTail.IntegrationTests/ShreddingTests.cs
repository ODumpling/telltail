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

    // A: text everywhere; B: number 3x, text once; C: boolean twice; D: object (D.x a number everywhere); E: always null; F once.
    private static readonly string[] Rows =
    [
        """{"A":"a0","B":1,"C":true,"D":{"x":1},"E":null}""",
        """{"A":"a1","B":2.5,"C":false,"D":{"x":2},"E":null}""",
        """{"A":"a2","B":"two","D":{"x":3},"E":null,"F":1}""",
        """{"A":"a3","B":4,"D":{"x":4},"E":null}""",
    ];

    [Fact]
    public async Task Seal_shreds_the_most_frequent_attribute_paths_as_their_most_common_type()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        store.ShreddedProperties = 4;
        await store.AppendAsync(Events(Rows), Ct);

        var segment = (await store.SealAsync(Ct))!;

        Assert.Equal(
            [
                new ShreddedProperty(["A"], SqlType.String), new ShreddedProperty(["B"], SqlType.Number), new ShreddedProperty(["C"], SqlType.Boolean),
                new ShreddedProperty(["D", "x"], SqlType.Number),
            ],
            segment.Shredded);
        Assert.Equal(segment.Shredded, (await store.ListSegmentsAsync(Ct)).Single().Shredded);

        // Each column is the JSON value as that type: NULL where missing, null or of another type.
        Assert.Equal(
            ["a0|1.0|true", "a1|2.5|false", "a2|-|-", "a3|4.0|-"],
            await Strings($"SELECT __shred0 || '|' || coalesce(__shred1::VARCHAR, '-') || '|' || coalesce(__shred2::VARCHAR, '-') FROM read_parquet('{File(segment)}') ORDER BY __shred0"));

        // Filters on any type of a shredded attribute match as on the JSON.
        Assert.Equal(["a1", "a3"], await Matches(store, "B > 2"));
        Assert.Equal(["a2"], await Matches(store, "B = 'two'"));
        Assert.Equal(["a2", "a3"], await Matches(store, "D.x >= 3"));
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
        Assert.Equal([new ShreddedProperty(["A"], SqlType.String)], shredded.Shredded);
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
        Assert.Equal([new ShreddedProperty(["A"], SqlType.String), new ShreddedProperty(["B"], SqlType.Number)], merged.Shredded);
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
            drop.CommandText =
                "ALTER TABLE segments DROP COLUMN shredded; ALTER TABLE span_segments DROP COLUMN shredded; " +
                string.Join(' ', new[] { "segments", "span_segments", "metric_segments", "profile_segments" }.Select(t => $"ALTER TABLE {t} DROP COLUMN shredded_paths;"));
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

    // Client.Ip (key Ip of object Client) beside the top-level key "Client.Ip"; Client.Geo.Zone.Id four keys deep,
    // Client.Geo.Zone.Deep.Level five; Tags[0].Ip inside an array.
    private static readonly string[] NestedRows =
    [
        """{"A":"r0","Client":{"Ip":"10.0.0.1","Geo":{"Zone":{"Id":7,"Deep":{"Level":"x"}}}},"Client.Ip":"dotted-0","Tags":[{"Ip":"t"}]}""",
        """{"A":"r1","Client":{"Ip":"10.0.0.2","Geo":{"Zone":{"Id":8,"Deep":{"Level":"y"}}}},"Client.Ip":"dotted-1","Tags":[{"Ip":"t"}]}""",
        """{"A":"r2","Client":{"Ip":"10.0.0.1"},"Client.Ip":"10.0.0.2","Tags":[{"Ip":"t"}]}""",
        """{"A":"r3","Client.Ip":"10.0.0.1","Tags":[{"Ip":"t"}]}""",
    ];

    [Fact]
    public async Task Seal_shreds_nested_paths_apart_from_top_level_keys_with_a_dot()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        store.ShreddedProperties = 100;
        await store.AppendAsync(Events(NestedRows), Ct);

        var segment = (await store.SealAsync(Ct))!;

        // In column order (their JSON Pointers: /A, /Client.Ip, /Client/Geo/Zone/Id, /Client/Ip); nothing five keys
        // deep, nothing inside an array, no object.
        ShreddedProperty[] expected =
        [
            new(["A"], SqlType.String),
            new(["Client.Ip"], SqlType.String),
            new(["Client", "Geo", "Zone", "Id"], SqlType.Number),
            new(["Client", "Ip"], SqlType.String),
        ];
        Assert.Equal(expected, segment.Shredded);
        Assert.Equal(expected, (await store.ListSegmentsAsync(Ct)).Single().Shredded);
        Assert.Equal(
            ["r0|dotted-0|7.0|10.0.0.1", "r1|dotted-1|8.0|10.0.0.2", "r2|10.0.0.2|-|10.0.0.1", "r3|10.0.0.1|-|-"],
            await Strings($"SELECT concat_ws('|', __shred0, __shred1, coalesce(__shred2::VARCHAR, '-'), coalesce(__shred3, '-')) FROM read_parquet('{File(segment)}') ORDER BY __shred0"));

        Assert.Equal(["r0", "r2"], await Matches(store, "Client.Ip = '10.0.0.1'"));
        Assert.Equal(["r3"], await Matches(store, "`Client.Ip` = '10.0.0.1'"));
        Assert.Equal(["r1"], await Matches(store, "Client.Ip = `Client.Ip` or Client.Geo.Zone.Id > 7"));
        Assert.Equal(["r0"], await Matches(store, "Client.Geo.Zone.Deep.Level = 'x'"));

        // Rewrite the nested path's column only: filters and aggregates on it read the column, the dotted key its own.
        var file = File(segment);
        await Execute($"COPY (SELECT * REPLACE ('changed' AS __shred3) FROM read_parquet('{file}')) TO '{file}.new' (FORMAT parquet)");
        System.IO.File.Move(file + ".new", file, overwrite: true);

        Assert.Equal(["r0", "r1", "r2", "r3"], await Matches(store, "Client.Ip = 'changed'"));
        Assert.Empty(await Matches(store, "`Client.Ip` = 'changed'"));
        Assert.Equal(["r3"], await Matches(store, "`Client.Ip` = '10.0.0.1'"));
        var counts = await store.AggregateAsync(new EventAggregation { Query = TqlParser.ParseAggregate("select count(*), sum(Client.Geo.Zone.Id) where Client.Ip like 'chan%'") }, Ct);
        Assert.Equal((4.0, 15.0), ((double)counts.Rows.Single()[0]!, (double)counts.Rows.Single()[1]!));
    }

    [Fact]
    public async Task Shredded_paths_are_the_most_frequent_scalars_at_any_depth()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        store.ShreddedProperties = 2;
        await store.AppendAsync(Events(NestedRows), Ct);

        // A and the top-level "Client.Ip" hold a scalar in all four rows; Client -> Ip in three, the rest in fewer (Tags,
        // in all four, is no scalar).
        Assert.Equal([new ShreddedProperty(["A"], SqlType.String), new ShreddedProperty(["Client.Ip"], SqlType.String)], (await store.SealAsync(Ct))!.Shredded);
    }

    [Fact]
    public async Task Segments_cataloged_by_name_read_their_columns_in_name_order()
    {
        // As written before paths: columns in name order ("A" < "Client.Ip" < "a/b" < "a~"; as JSON Pointers a~ would
        // come before a/b) and the catalog's `shredded` keyed by name. Each column holds "col:" and the value, so a match
        // on one shows which column was read.
        string[] rows =
        [
            """{"A":"r0","Client.Ip":"d0","Client":{"Ip":"n0"},"a/b":"s0","a~":"t0"}""",
            """{"A":"r1","Client.Ip":"d1","Client":{"Ip":"n1"},"a/b":"s1","a~":"t1"}""",
        ];
        SegmentInfo segment;
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            store.ShreddedProperties = 0;
            await store.AppendAsync(Events(rows), Ct);
            segment = (await store.SealAsync(Ct))!;
        }

        string[] names = ["A", "Client.Ip", "a/b", "a~"];
        await CatalogByNameAsync(segment, names, "col:");

        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            Assert.Equal(
                [.. names.Select(n => new ShreddedProperty([n], SqlType.String))],
                (await store.ListSegmentsAsync(Ct)).Single().Shredded);

            Assert.Equal(["r0"], await Matches(store, "A = 'col:r0'"));
            Assert.Equal(["r1"], await Matches(store, "`Client.Ip` = 'col:d1'"));
            Assert.Equal(["r0"], await Matches(store, "`a/b` = 'col:s0'"));
            Assert.Equal(["r1"], await Matches(store, "`a~` = 'col:t1'"));

            // The nested path Client -> Ip isn't the cataloged name "Client.Ip": it reads the JSON.
            Assert.Equal(["r1"], await Matches(store, "Client.Ip = 'n1'"));
            Assert.Empty(await Matches(store, "Client.Ip = 'col:d1'"));

            // A segment written now next to it shreds by path; both read together.
            store.ShreddedProperties = 100;
            await store.AppendAsync(Events(rows), Ct);
            Assert.Contains(new ShreddedProperty(["Client", "Ip"], SqlType.String), (await store.SealAsync(Ct))!.Shredded);
            Assert.Equal(["r1", "r1"], await Matches(store, "Client.Ip = 'n1'"));
            Assert.Equal(["r1"], await Matches(store, "`Client.Ip` = 'd1'"));
        }
    }

    [Fact]
    public async Task Compaction_merges_segments_cataloged_by_name_and_by_path_into_one_keyed_by_path()
    {
        string[] rows =
        [
            """{"A":"r0","Client.Ip":"d0","Client":{"Ip":"n0"},"a/b":"s0","a~":"t0"}""",
            """{"A":"r1","Client.Ip":"d1","Client":{"Ip":"n1"},"a/b":"s1","a~":"t1"}""",
        ];
        SegmentInfo legacy;
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            store.ShreddedProperties = 0;
            await store.AppendAsync(Events(rows), Ct);
            legacy = (await store.SealAsync(Ct))!;
        }

        await CatalogByNameAsync(legacy, ["A", "Client.Ip", "a/b", "a~"], prefix: "");

        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            store.ShreddedProperties = 100;
            await store.AppendAsync(Events(rows), Ct);
            var current = (await store.SealAsync(Ct))!;
            Assert.Contains(new ShreddedProperty(["Client", "Ip"], SqlType.String), current.Shredded);
            Assert.Contains(new ShreddedProperty(["Client.Ip"], SqlType.String), current.Shredded);

            async Task ReadsAsync()
            {
                Assert.Equal(["r1", "r1"], await Matches(store, "Client.Ip = 'n1'"));
                Assert.Equal(["r0", "r0"], await Matches(store, "`Client.Ip` = 'd0'"));
                Assert.Equal(["r0", "r0"], await Matches(store, "`a/b` = 's0' and `a~` like 't%'"));
                Assert.Empty(await Matches(store, "Client.Ip = 'd0' or `Client.Ip` = 'n0'"));
                var counts = await store.AggregateAsync(new EventAggregation { Query = TqlParser.ParseAggregate("select count(*) where Client.Ip like 'n%' and `Client.Ip` like 'd%'") }, Ct);
                Assert.Equal(4.0, counts.Rows.Single()[0]);
            }

            await ReadsAsync();

            var result = await store.CompactAsync(RetentionPolicy.KeepForever, T0.AddDays(2), 1_000_000, Ct);

            Assert.Equal(2, result.SegmentsMerged);
            var merged = (await store.ListSegmentsAsync(Ct)).Single();
            Assert.Equal(
                [.. new[] { "A", "Client.Ip", "a/b", "a~" }.Select(n => new ShreddedProperty([n], SqlType.String)).Append(new ShreddedProperty(["Client", "Ip"], SqlType.String))
                    .OrderBy(p => p.Pointer, StringComparer.Ordinal)],
                merged.Shredded);
            await ReadsAsync();
        }
    }

    [Fact]
    public async Task Where_frequencies_tie_top_level_keys_keep_their_columns()
    {
        using var store = DuckDbEventStore.Open(_dataPath);

        // Every row holds all four scalars. By key alone A.x and Client.Ip would come first; shallower paths win ties.
        string[] rows = [.. Enumerable.Range(0, 4).Select(i => $$"""{"A":{"x":{{i}}},"Client":{"Ip":"i{{i}}"},"Y":"y{{i}}","Z":{{i}}}""")];
        store.ShreddedProperties = 2;
        await store.AppendAsync(Events(rows), Ct);
        Assert.Equal([new ShreddedProperty(["Y"], SqlType.String), new ShreddedProperty(["Z"], SqlType.Number)], (await store.SealAsync(Ct))!.Shredded);

        // With a slot left after the top-level keys, the tie between nested paths goes by key.
        store.ShreddedProperties = 3;
        await store.AppendAsync(Events(rows), Ct);
        Assert.Equal(
            [new ShreddedProperty(["A", "x"], SqlType.Number), new ShreddedProperty(["Y"], SqlType.String), new ShreddedProperty(["Z"], SqlType.Number)],
            (await store.SealAsync(Ct))!.Shredded);
    }

    /// <summary>
    /// Rewrites <paramref name="segment"/>'s file and catalog row as written before paths: a column per top-level
    /// name in <paramref name="names"/> (in that order, which must be name order), holding <paramref name="prefix"/> and
    /// the string value, and the catalog's <c>shredded</c> keyed by name, <c>shredded_paths</c> NULL. The store must be closed.
    /// </summary>
    private async Task CatalogByNameAsync(SegmentInfo segment, string[] names, string prefix)
    {
        Assert.Equal(names.Order(StringComparer.Ordinal), names);
        var file = File(segment);
        await Execute(
            $"COPY (SELECT *, {string.Join(", ", names.Select((name, i) => $"'{prefix}' || json_extract_string(attributes, '{DuckDbDialect.Instance.JsonPath([name])}') AS __shred{i}"))} " +
            $"FROM read_parquet('{file}')) TO '{file}.new' (FORMAT parquet)");
        System.IO.File.Move(file + ".new", file, overwrite: true);
        await using var hot = new DuckDBConnection($"DataSource={Path.Combine(_dataPath, DuckDbEventStore.FileName)}");
        await hot.OpenAsync(Ct);
        await using var catalog = hot.CreateCommand();
        catalog.CommandText =
            $"UPDATE segments SET shredded = MAP {{{string.Join(", ", names.Select(n => $"'{n}': 'String'"))}}}, shredded_paths = NULL WHERE id = '{segment.Id}'";
        Assert.Equal(1, await catalog.ExecuteNonQueryAsync(Ct));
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
