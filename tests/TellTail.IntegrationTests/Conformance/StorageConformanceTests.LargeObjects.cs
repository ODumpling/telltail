using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using TellTail.Core.Events;
using TellTail.Query;

namespace TellTail.IntegrationTests;

/// <summary>
/// Paths through large objects of 19-digit ids, as keys, strings and numbers, beside strings with escaped quotes and
/// backslashes: on ClickHouse an object holding a whole number of 2^64 to 1e21 is rewritten at each step of a path
/// through it (<c>ClickHouseDialect.Repair</c>, #218, #327), and one of ids alone isn't. Both match as live tail does, and
/// how long each takes is reported (the clickhouse-limits log).
/// </summary>
public abstract partial class StorageConformanceTests<TBackend>
{
    private const int LargeObjectEvents = 4000;
    private const int LargeObjectKeys = 40;

    // The key of entry j: a 19-digit id.
    private static string LargeObjectKey(int j) => (1_234_567_890_123_400_000L + j).ToString(CultureInfo.InvariantCulture);

    [Fact]
    public async Task Paths_through_large_objects_of_ids_match_with_and_without_huge_numbers()
    {
        if (Backend is not ClickHouseBackend)
        {
            Assert.Skip("Timed on ClickHouse, where objects holding huge numbers are rewritten; the filter cases cover these shapes on every store.");
        }

        var data = await Backend.DatasetAsync("large objects", [.. Enumerable.Range(0, 4).Select(b => (Batch)LargeObjectBatch(b, LargeObjectEvents / 4))]);
        var version = await ClickHouseQueryLog.VersionAsync(data, Ct);
        var key = LargeObjectKey(LargeObjectKeys / 2);
        var lines = new List<string>();
        foreach (var (shape, filter) in new[]
        {
            ("ids alone", $"Ids.`{key}`.n = {LargeObjectKeys / 2}"),
            ("ids alone, 19-digit integer", $"Ids.`{key}`.ts = {1_733_425_000_000_000_000L + (LargeObjectKeys / 2)}"),
            ("ids alone, escaped string", $"Ids.`{key}`.q = 'a\"b\\c {LargeObjectKeys / 2}'"),
            ("with a huge number", $"Huge.`{key}`.n = {LargeObjectKeys / 2}"),
            ("with a huge number, 19-digit integer", $"Huge.`{key}`.ts = {1_733_425_000_000_000_000L + (LargeObjectKeys / 2)}"),
            ("with a huge number, escaped string", $"Huge.`{key}`.q = 'a\"b\\c {LargeObjectKeys / 2}'"),
        })
        {
            var parsed = TqlParser.Parse(filter);
            var query = TqlParser.ParseAggregate("select count(*)") with { Where = parsed };
            var live = data.Committed.ToArray().Count(EventPredicate.Compile(parsed, await data.Query.CaseMappingAsync(Ct)));
            Assert.Equal(LargeObjectEvents, live);

            // The fastest of three, as the first may read from disk.
            var fastest = long.MaxValue;
            for (var run = 0; run < 3; run++)
            {
                var watch = Stopwatch.StartNew();
                var counted = await data.Query.AggregateAsync(new EventAggregation { Query = query }, Ct);
                fastest = Math.Min(fastest, watch.ElapsedMilliseconds);
                Assert.Equal((double)live, Assert.Single(counted.Rows)[0]);
            }

            lines.Add($"{shape} {fastest:N0} ms");
        }

        ClickHouseQueryLog.Note(
            $"Paths through large objects on {ClickHouseQueryLog.Backend(data)} {version} (#327)",
            $"{LargeObjectEvents:N0} events, objects of {LargeObjectKeys} ids (about {LargeObjectSize(false) / 1024.0:F1} KiB each): {string.Join(", ", lines)}");
    }

    // Events of two objects of LargeObjectKeys entries each, one of them also holding 1e20.
    private static LogEvent[] LargeObjectBatch(int batch, int count) =>
    [
        .. Enumerable.Range(0, count).Select(i =>
        {
            using var json = JsonDocument.Parse($$"""{"Ids":{{LargeObject(false)}},"Huge":{{LargeObject(true)}}}""");
            return new LogEvent
            {
                Id = Guid.NewGuid(),
                Timestamp = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero).AddMilliseconds((batch * count) + i),
                IngestedAt = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero),
                Level = LogLevels.Information,
                Message = "large",
                MessageTemplate = "large",
                TemplateHash = 1,
                Attributes = json.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal),
                Resource = new Dictionary<string, string>(),
            };
        }),
    ];

    // An object of LargeObjectKeys entries, each a 19-digit id holding a string id, a number, a 19-digit Int64 and a string
    // with an escaped quote and backslash; with huge, 1e20 beside them.
    private static string LargeObject(bool huge)
    {
        var text = new StringBuilder("{");
        for (var j = 0; j < LargeObjectKeys; j++)
        {
            text.Append(CultureInfo.InvariantCulture, $$"""
                "{{LargeObjectKey(j)}}":{"id":"{{1_876_543_210_987_600_000L + j}}","n":{{j}},"ts":{{1_733_425_000_000_000_000L + j}},"q":"a\"b\\c {{j}}"},
                """);
        }

        return text.Append(huge ? "\"huge\":1e20}" : "\"end\":0}").ToString();
    }

    private static int LargeObjectSize(bool huge) => Encoding.UTF8.GetByteCount(LargeObject(huge));

    /// <summary>
    /// The statement the docs give for data migrated to 26.1 or later by a build from before #327 (configuration.md,
    /// Supported ClickHouse versions) rewrites a row's numbers to those ingest writes, though not always as the same text
    /// (ingest writes 2^64 as <c>1.8446744073709552E+19</c>, the statement as <c>18446744073709551616.0</c>): an integer
    /// beyond 64 bits up to the largest double gains <c>.0</c>; a number beyond it (an integer, a decimal, an exponent,
    /// zero-padded too) becomes the largest double of its sign (a number, so the row stays readable); the rest (64-bit
    /// integers, finite exponents, digits in a string) stays as it is. Afterwards its condition picks no row, so run again
    /// it changes nothing. The store then reads each number as it reads the one ingest wrote from the same value.
    /// </summary>
    [Fact]
    public async Task The_documented_update_rewrites_integers_beyond_64_bits_to_the_numbers_ingest_writes()
    {
        if (Backend is not ClickHouseBackend)
        {
            Assert.Skip("ClickHouse only: the statement is for data migrated to ClickHouse.");
        }

        const string Largest = "1.7976931348623157E+308";
        var max = new System.Numerics.BigInteger(double.MaxValue);
        var huge = "1" + new string('0', 309);
        var finite = "1" + new string('0', 300);
        string Digits(System.Numerics.BigInteger n) => n.ToString(CultureInfo.InvariantCulture);

        // Each number: as a legacy row holds it, and as the statement writes it.
        var numbers = new (string Key, string Legacy, string Rewritten)[]
        {
            ("big", "18446744073709551616", "18446744073709551616.0"),
            ("fin", finite, finite + ".0"),
            ("huge", huge, Largest),
            ("neg", "-" + huge, "-" + Largest),
            ("max", Digits(max), Digits(max) + ".0"),
            ("maxNeg", "-" + Digits(max), "-" + Digits(max) + ".0"),
            ("below", Digits(max - 1), Digits(max - 1) + ".0"),
            ("belowNeg", "-" + Digits(max - 1), "-" + Digits(max - 1) + ".0"),
            ("above", Digits(max + 1), Largest),
            ("aboveNeg", "-" + Digits(max + 1), "-" + Largest),
            ("point", huge + ".5", Largest),
            ("e", "1e400", Largest),
            ("eNeg", "-1e400", "-" + Largest),
            ("padded", "1e+0400", Largest),
            ("paddedFinite", "1e+0300", "1e+0300"),
            ("eHuge", "1e99999999999999999999", Largest), // an exponent past Int64
            ("eHugeNeg", "-1e+99999999999999999999", "-" + Largest),
            ("eLong", "1e+00000000000000000000400", Largest), // 400, after its zeros
        };
        string Json(Func<(string Key, string Legacy, string Rewritten), string> value, string rest) =>
            "{" + string.Join(",", numbers.Select(n => $"\"{n.Key}\":{value(n)}")) + rest + "}";
        const string Rest = ""","s":"a\":123456789012345678901","ok":-9223372036854775808,"n":1""";

        var data = await Backend.DatasetAsync("legacy integers",
            (Batch)("[" + Json(n => n.Legacy, ",\"timestamp\":\"2026-12-03T12:00:00Z\",\"message\":\"ingested\"") + "]"));
        using var client = new ClickHouseClient(ClickHouseQueryLog.ConnectionString(data));
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("attributes", Json(n => n.Legacy, Rest));
        await client.ExecuteNonQueryAsync(
            "INSERT INTO events (timestamp, ingested_at, id, level, message_template, message, template_hash, attributes, resource) " +
            "VALUES ('2026-12-03 12:00:00', now64(6), generateUUIDv4(), 'Information', 'legacy', 'legacy', 1, {attributes:String}, map())",
            parameters, null, Ct);

        var docs = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "docs-site", "reference", "configuration.md"));
        var start = docs.IndexOf("ALTER TABLE events UPDATE", StringComparison.Ordinal);
        var update = docs[start..docs.IndexOf('\n', start)].Trim();
        var picked = "SELECT toString(groupArray(message)) FROM events" + update[update.LastIndexOf(" WHERE ", StringComparison.Ordinal)..];
        Assert.Equal("['legacy']", (string)(await client.ExecuteScalarAsync(picked, null, null, Ct))!);
        for (var run = 0; run < 2; run++)
        {
            await client.ExecuteNonQueryAsync(update, null, new QueryOptions { CustomSettings = new Dictionary<string, object> { ["mutations_sync"] = 1 } }, Ct);
            Assert.Equal(Json(n => n.Rewritten, Rest), (string)(await client.ExecuteScalarAsync("SELECT attributes FROM events WHERE message = 'legacy'", null, null, Ct))!);
            Assert.Equal("[]", (string)(await client.ExecuteScalarAsync(picked, null, null, Ct))!); // nothing left to rewrite
        }

        // Whether this server's JSON functions take numbers beyond the double range (an earlier build copied those it takes
        // as they were): reported, for the docs.
        var taken = await client.ExecuteScalarAsync($$"""SELECT concat(toString(toFloat64OrNull('1.7976931348623157E+308')), ' ', toString(isValidJSON('{"e":1e400}')), ' ', toString(isValidJSON('{"p":{{huge}}.5}')), ' ', toString(isValidJSON('{"h":{{huge}}}')))""", null, null, Ct);
        ClickHouseQueryLog.Note("JSON numbers beyond the double range (#327)", $"toFloat64OrNull of the largest double as ingest writes it, then isValidJSON of 1e400, a 310-digit decimal, a 310-digit integer, on {await ClickHouseQueryLog.VersionAsync(data, Ct)}: {taken}");

        // Each number of the legacy row is a number, the one ingest wrote, and its other attributes are readable.
        var differ = new List<string>();
        foreach (var (key, _, _) in numbers)
        {
            var same = await client.ExecuteScalarAsync(
                $"""
                SELECT JSONType(l.attributes, '{key}') = 'Double' AND JSONExtractFloat(l.attributes, '{key}') = JSONExtractFloat(i.attributes, '{key}')
                FROM events AS l, events AS i WHERE l.message = 'legacy' AND i.message = 'ingested'
                """, null, null, Ct);
            if (!Convert.ToBoolean(same, CultureInfo.InvariantCulture))
            {
                differ.Add(key);
            }
        }

        Assert.Empty(differ);
        Assert.Equal(1L, Convert.ToInt64(await client.ExecuteScalarAsync(
            """
            SELECT count() FROM events
            WHERE message = 'legacy' AND JSONExtractInt(attributes, 'n') = 1 AND JSONExtractInt(attributes, 'ok') = -9223372036854775808
              AND JSONExtractString(attributes, 's') = 'a":123456789012345678901' AND isFinite(JSONExtractFloat(attributes, 'huge')) AND JSONExtractFloat(attributes, 'huge') > 1.79e308
            """, null, null, Ct), CultureInfo.InvariantCulture));
        foreach (var (filter, matches) in new[]
        {
            ("big = 18446744073709551616 and huge > 1e308 and neg < -1e308 and fin = 1e300 and above > 1e308 and point > 1e308 and padded > 1e308 and paddedFinite = 1e300 and eHuge > 1e308 and eHugeNeg < -1e308 and eLong > 1e308", 2),
            // A stored double compares as a double (FilterCases.Integers): 2^64 - 1 is 2^64 there, so this is equality.
            ("n = 1 and big = 18446744073709551616 and s = 'a\":123456789012345678901'", 1),
            ("typeof(big) = 'number' and typeof(huge) = 'number' and typeof(e) = 'number'", 2),
        })
        {
            var found = await data.Query.SearchAsync(new EventSearch { Filter = TqlParser.Parse(filter), Limit = EventSearch.MaxLimit }, Ct);
            if (found.Count != matches)
            {
                // Which terms miss: each one's matches alone.
                var terms = new List<string>();
                foreach (var term in filter.Split(" and "))
                {
                    var alone = await data.Query.SearchAsync(new EventSearch { Filter = TqlParser.Parse(term), Limit = EventSearch.MaxLimit }, Ct);
                    terms.Add($"{term}: {string.Join(',', alone.Select(e => e.Message))}");
                }

                Assert.Fail($"{filter}: {found.Count} found, {matches} expected. Alone: {string.Join("; ", terms)}");
            }
        }
    }
}
