using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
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
}
