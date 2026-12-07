using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TellTail.Core.Events;
using TellTail.Ingest;
using TellTail.Ingest.Text;

namespace TellTail.IntegrationTests;

/// <summary>Log patterns: <c>@Pattern</c> filters and <c>GET /api/events/patterns</c>.</summary>
public abstract partial class StorageConformanceTests<TBackend>
{
    // Ingest gives each event its pattern; the events appended as they are stand for events stored before patterns: two
    // of one message template, with its event type (a plain line from then has its own type, so it groups alone).
    private static readonly Batch[] PatternData =
    [
        """
        [
          { "timestamp": "2026-12-05T10:00:00Z", "messageTemplate": "User {Id} signed in", "message": "User 1 signed in", "level": "Information" },
          { "timestamp": "2026-12-05T10:07:00Z", "message": "Connection from 10.0.0.1 closed after 52 ms", "level": "Information" },
          { "timestamp": "2026-12-05T10:31:00Z", "messageTemplate": "User {Id} signed in", "message": "User 2 signed in", "level": "Information" },
          { "timestamp": "2026-12-05T10:42:00Z", "message": "Connection from 192.168.1.20 closed after 7 ms", "level": "Warning" }
        ]
        """,
        new[]
        {
            LegacyEvent("2026-12-05T11:00:00Z", LegacyTemplate, "Legacy run 1"),
            LegacyEvent("2026-12-05T11:20:00Z", LegacyTemplate, "Legacy run 2"),
        },
        """
        [
          { "timestamp": "2026-12-05T11:05:00Z", "messageTemplate": "User {Id} signed in", "message": "User 3 signed in", "level": "Error" },
          { "timestamp": "2026-12-05T11:45:00Z", "message": "Started", "level": "Information" },
          { "timestamp": "2026-12-05T11:50:00Z", "messageTemplate": "User {Id} signed in", "message": "User 4 signed in", "level": "Information" },
          { "timestamp": "2026-12-05T11:55:00Z", "message": "Connection from 10.0.0.9 closed after 1200 ms", "level": "Information" }
        ]
        """,
    ];

    private const string PatternRange = "from=2026-12-05T10:00:00Z&to=2026-12-05T12:00:00Z";

    private const string ClosedText = "Connection from <ip> closed after <n> ms";

    private const string LegacyTemplate = "Legacy run {Run}";

    private static readonly uint LegacyType = MessageTemplates.Hash(LegacyTemplate);

    private static readonly string SignedIn = EventPatterns.Of("User {Id} signed in", "User 1 signed in").Key;
    private static readonly string Closed = EventPatterns.Of("Connection from 10.0.0.1 closed after 52 ms", "Connection from 10.0.0.1 closed after 52 ms").Key;
    private static readonly string Started = EventPatterns.Of("Started", "Started").Key;

    [Fact]
    public async Task Pattern_filters_match_the_live_tail()
    {
        var data = await Backend.DatasetAsync("patterns", PatternData);

        Assert.Equal(["User 4 signed in", "User 3 signed in", "User 2 signed in", "User 1 signed in"], await MessagesAsync(data, $"@Pattern = '{SignedIn}'"));
        Assert.Equal(3, (await MessagesAsync(data, $"@Pattern = '{Closed}'")).Length);
        Assert.Equal(["Legacy run 2", "Legacy run 1"], await MessagesAsync(data, "@Pattern = null"));
        Assert.Equal(4, (await MessagesAsync(data, $"@Pattern in ['{Closed}', '{Started}']")).Length);
        Assert.Equal(6, (await MessagesAsync(data, $"@Pattern != '{SignedIn}'")).Length);
        Assert.Equal(8, (await MessagesAsync(data, "@Pattern != null")).Length);
        Assert.Equal(["Started"], await MessagesAsync(data, $"@Pattern like '{Started[..4]}%'"));
    }

    [Fact]
    public async Task Patterns_count_each_pattern_largest_first()
    {
        var result = await PatternsAsync(PatternRange);

        Assert.Equal(10, result.GetProperty("total").GetInt64());
        Assert.Equal(4, result.GetProperty("groups").GetInt32());
        Assert.False(result.GetProperty("truncated").GetBoolean());
        Assert.Equal(
            [
                $"{SignedIn}||User {{Id}} signed in|True|4|User 4 signed in|@Pattern = '{SignedIn}'",
                $"{Closed}||{ClosedText}|False|3|Connection from 10.0.0.9 closed after 1200 ms|@Pattern = '{Closed}'",
                $"|{LegacyType}|{LegacyTemplate}|True|2|Legacy run 2|@EventType = {LegacyType} and @Pattern = null",
                $"{Started}||Started|False|1|Started|@Pattern = '{Started}'",
            ],
            result.GetProperty("patterns").EnumerateArray().Select(p => string.Join('|',
                p.GetProperty("key").GetString(), p.GetProperty("eventType").ToString(), p.GetProperty("text").GetString(),
                p.GetProperty("templated").GetBoolean(), p.GetProperty("count").GetInt64(), p.GetProperty("sample").GetString(),
                p.GetProperty("filter").GetString())));
    }

    [Fact]
    public async Task Pattern_trends_share_the_buckets_of_the_range()
    {
        var result = await PatternsAsync(PatternRange);

        // Two hours: 5-minute buckets are the narrowest that fit 40.
        Assert.Equal("5m", result.GetProperty("bucket").GetString());
        Assert.False(result.GetProperty("trendsOmitted").GetBoolean());
        var times = result.GetProperty("times").EnumerateArray().Select(t => t.GetDateTimeOffset()).ToList();
        Assert.Equal(24, times.Count);
        Assert.Equal(DateTimeOffset.Parse("2026-12-05T10:00:00Z", CultureInfo.InvariantCulture), times[0]);
        Assert.All(times.Zip(times.Skip(1)), p => Assert.Equal(TimeSpan.FromMinutes(5), p.Second - p.First));

        var trends = result.GetProperty("patterns").EnumerateArray()
            .ToDictionary(p => p.GetProperty("text").GetString()!, p => p.GetProperty("trend").EnumerateArray().Select(c => c.GetInt64()).ToArray());
        string Buckets(string text) =>
            string.Join(',', trends[text].Select((c, i) => (c, i)).Where(x => x.c > 0).Select(x => $"{times[x.i].UtcDateTime:HH:mm}={x.c}"));
        Assert.Equal("10:00=1,10:30=1,11:05=1,11:50=1", Buckets("User {Id} signed in"));
        Assert.Equal("10:05=1,10:40=1,11:55=1", Buckets(ClosedText));
        Assert.Equal("11:00=1,11:20=1", Buckets(LegacyTemplate));
        Assert.Equal("11:45=1", Buckets("Started"));
    }

    [Fact]
    public async Task Patterns_follow_the_filter_and_range()
    {
        var filtered = await PatternsAsync($"{PatternRange}&filter=" + Uri.EscapeDataString("@Level != 'Information'"));
        Assert.Equal(2, filtered.GetProperty("total").GetInt64());
        Assert.Equal([$"{ClosedText}|1", "User {Id} signed in|1"], Counts(filtered));

        // 10:31 is in (inclusive), 11:05 out (exclusive).
        var range = await PatternsAsync("from=2026-12-05T10:31:00Z&to=2026-12-05T11:05:00Z");
        Assert.Equal(3, range.GetProperty("total").GetInt64());
        Assert.Equal([$"{ClosedText}|1", $"{LegacyTemplate}|1", "User {Id} signed in|1"], Counts(range));

        static IEnumerable<string> Counts(JsonElement result) =>
            result.GetProperty("patterns").EnumerateArray()
                .Select(p => $"{p.GetProperty("text").GetString()}|{p.GetProperty("count").GetInt64()}")
                .Order(StringComparer.Ordinal);
    }

    [Fact]
    public async Task Each_pattern_filter_finds_its_events()
    {
        var data = await Backend.DatasetAsync("patterns", PatternData);
        var result = await PatternsAsync(PatternRange);

        foreach (var pattern in result.GetProperty("patterns").EnumerateArray())
        {
            var filter = pattern.GetProperty("filter").GetString()!;
            var count = pattern.GetProperty("count").GetInt64();
            Assert.Equal(count, (await FilterAsync(data, filter)).Count);
            Assert.Equal(10 - count, (await FilterAsync(data, $"not ({filter})")).Count);
        }
    }

    [Fact]
    public async Task Patterns_past_the_limit_are_truncated()
    {
        var result = await PatternsAsync($"{PatternRange}&limit=2");

        Assert.True(result.GetProperty("truncated").GetBoolean());
        Assert.Equal(10, result.GetProperty("total").GetInt64());
        Assert.Equal(4, result.GetProperty("groups").GetInt32());
        var patterns = result.GetProperty("patterns").EnumerateArray().ToList();
        Assert.Equal([4L, 3L], patterns.Select(p => p.GetProperty("count").GetInt64()));
        Assert.All(patterns, p => Assert.Equal(p.GetProperty("count").GetInt64(), p.GetProperty("trend").EnumerateArray().Sum(c => c.GetInt64())));
    }

    [Fact]
    public async Task Patterns_without_from_trend_from_the_first_day_with_events()
    {
        var result = await PatternsAsync("to=2026-12-05T12:00:00Z");

        Assert.Equal(10, result.GetProperty("total").GetInt64());
        Assert.Equal(DateTimeOffset.Parse("2026-12-05T00:00:00Z", CultureInfo.InvariantCulture), result.GetProperty("from").GetDateTimeOffset());
        Assert.All(
            result.GetProperty("patterns").EnumerateArray(),
            p => Assert.Equal(p.GetProperty("count").GetInt64(), p.GetProperty("trend").EnumerateArray().Sum(c => c.GetInt64())));
    }

    [Fact]
    public async Task Pattern_trends_without_to_stop_at_now_whatever_the_events_dates()
    {
        // An event dated a year ahead (ingest takes it) in a range without a to: the buckets stop at now, and the event
        // counts in the last of them.
        var data = Backend.New();
        var now = DateTimeOffset.UtcNow;
        string Event(DateTimeOffset at, int ms) =>
            $$"""{ "timestamp": "{{at.ToString("O", CultureInfo.InvariantCulture)}}", "message": "Connection from 10.0.0.1 closed after {{ms}} ms" }""";
        await Backend.SeedAsync(data, $"[{Event(now.AddMinutes(-10), 5)}, {Event(now.AddMinutes(-5), 6)}, {Event(now.AddYears(1), 7)}]");

        foreach (var query in new[] { $"from={Uri.EscapeDataString(now.AddMinutes(-15).ToString("O", CultureInfo.InvariantCulture))}", "" })
        {
            using var response = await data.Client.GetAsync("/api/events/patterns?" + query, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var result = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

            Assert.Equal(3, result.GetProperty("total").GetInt64());
            var times = result.GetProperty("times").EnumerateArray().Select(t => t.GetDateTimeOffset()).ToList();
            Assert.InRange(times.Count, 2, TellTail.Server.PatternEndpoints.MaxBuckets + 1);
            Assert.True(times[^1] <= result.GetProperty("to").GetDateTimeOffset(), query);
            var trend = result.GetProperty("patterns")[0].GetProperty("trend").EnumerateArray().Select(c => c.GetInt64()).ToList();
            Assert.Equal(times.Count, trend.Count);
            Assert.Equal(3, trend.Sum());
            Assert.True(trend[^1] >= 1, query);
        }
    }

    [Theory]
    [InlineData("from=0001-01-01T00:00:00Z&to=2026-12-07T00:00:00Z", "1970-01-01T00:00:00Z", "2026-12-07T00:00:00Z")]
    [InlineData("from=1970-01-01T00:00:00Z&to=9999-12-31T00:00:00Z", "1970-01-01T00:00:00Z", "2149-06-07T00:00:00Z")]
    [InlineData("to=9999-12-31T23:59:59Z", "2026-12-05T00:00:00Z", "2149-06-07T00:00:00Z")]
    [InlineData("from=2026-12-05T00:00:00Z&to=9999-12-31T23:59:59Z", "2026-12-05T00:00:00Z", "2149-06-07T00:00:00Z")]
    public async Task Pattern_trends_of_a_range_past_the_times_events_can_have_are_bounded(string query, string from, string to)
    {
        // The range is clamped to the times events can have (1970 to 2149-06-06), and a range longer than 40 of the widest
        // step (366d) takes whole days, as many as the buckets need.
        var result = await PatternsAsync(query);

        Assert.Equal(10, result.GetProperty("total").GetInt64());
        Assert.Equal(DateTimeOffset.Parse(from, CultureInfo.InvariantCulture), result.GetProperty("from").GetDateTimeOffset());
        Assert.Equal(DateTimeOffset.Parse(to, CultureInfo.InvariantCulture), result.GetProperty("to").GetDateTimeOffset());
        AssertTrends(result, 10);
    }

    [Fact]
    public async Task Pattern_trends_without_from_reach_back_to_an_event_from_1970_in_at_most_the_bucket_limit()
    {
        var data = Backend.New();
        var now = DateTimeOffset.UtcNow;
        string Event(DateTimeOffset at, int ms) =>
            $$"""{ "timestamp": "{{at.ToString("O", CultureInfo.InvariantCulture)}}", "message": "Connection from 10.0.0.1 closed after {{ms}} ms" }""";
        await Backend.SeedAsync(data, $"[{Event(DateTimeOffset.UnixEpoch.AddSeconds(1), 5)}, {Event(now.AddMinutes(-5), 6)}]");

        using var response = await data.Client.GetAsync("/api/events/patterns", Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

        Assert.Equal(DateTimeOffset.UnixEpoch, result.GetProperty("from").GetDateTimeOffset());
        AssertTrends(result, 2);
        var trend = result.GetProperty("patterns")[0].GetProperty("trend").EnumerateArray().Select(c => c.GetInt64()).ToList();
        Assert.Equal(1, trend[0]);
        Assert.Equal(1, trend[^1]);
    }

    [Fact]
    public async Task Patterns_from_after_now_without_to_end_at_from()
    {
        var data = await Backend.DatasetAsync("patterns", PatternData);
        var from = DateTimeOffset.UtcNow.AddYears(1);
        using var response = await data.Client.GetAsync(
            "/api/events/patterns?from=" + Uri.EscapeDataString(from.ToString("O", CultureInfo.InvariantCulture)), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

        Assert.Equal(0, result.GetProperty("total").GetInt64());
        Assert.Equal(result.GetProperty("from").GetDateTimeOffset(), result.GetProperty("to").GetDateTimeOffset());
        Assert.Equal(0, result.GetProperty("times").GetArrayLength());
    }

    [Fact]
    public async Task Patterns_leave_out_a_stored_key_tql_cant_hold()
    {
        // Ingest never gives a key with NUL in it; one stored (another writer's) is left out rather than failing the list.
        // (The embedded store cuts text at a NUL, so there the key is 'bad', listed as any other.)
        var data = Backend.New();
        var at = DateTimeOffset.Parse("2026-12-05T11:00:00Z", CultureInfo.InvariantCulture);
        await Backend.SeedAsync(data, PatternData[0], new[] { LegacyEvent(at.ToString("O"), "Odd {N}", "Odd 1") with { Pattern = "bad\0key" } });
        using var response = await data.Client.GetAsync("/api/events/patterns?" + PatternRange, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

        var keys = result.GetProperty("patterns").EnumerateArray().Select(p => p.GetProperty("key").GetString()!).ToList();
        Assert.Equal(new[] { SignedIn, Closed }.Order(StringComparer.Ordinal), keys.Take(2).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(keys, k => k.Contains('\0', StringComparison.Ordinal));
        AssertTrends(result, keys.Count == 3 ? 5 : 4);
    }

    // Trends of at most MaxBuckets buckets within the range, each pattern's summing to its count, together to total.
    private static void AssertTrends(JsonElement result, long total)
    {
        var times = result.GetProperty("times").EnumerateArray().Select(t => t.GetDateTimeOffset()).ToList();
        Assert.InRange(times.Count, 2, TellTail.Server.PatternEndpoints.MaxBuckets);
        Assert.True(times[0] <= result.GetProperty("from").GetDateTimeOffset());
        Assert.True(times[^1] < result.GetProperty("to").GetDateTimeOffset());
        Assert.All(times.Zip(times.Skip(1)), p => Assert.Equal(times[1] - times[0], p.Second - p.First));
        var patterns = result.GetProperty("patterns").EnumerateArray().ToList();
        Assert.All(patterns, p => Assert.Equal(times.Count, p.GetProperty("trend").GetArrayLength()));
        Assert.All(patterns, p => Assert.Equal(p.GetProperty("count").GetInt64(), p.GetProperty("trend").EnumerateArray().Sum(c => c.GetInt64())));
        Assert.Equal(total, patterns.Sum(p => p.GetProperty("count").GetInt64()));
    }

    [Fact]
    public async Task Patterns_are_listed_without_trends_when_max_rows_cant_hold_them()
    {
        // Four patterns, and room for 8 rows: not two buckets each plus the edges.
        var data = Backend.New(new Dictionary<string, string> { ["Query:MaxRows"] = "8" });
        await Backend.SeedAsync(data, PatternData);
        using var response = await data.Client.GetAsync("/api/events/patterns?" + PatternRange, Ct);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

        Assert.True(result.GetProperty("trendsOmitted").GetBoolean());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("bucket").ValueKind);
        Assert.Equal(
            [$"{SignedIn}|4|User 4 signed in", $"{Closed}|3|Connection from 10.0.0.9 closed after 1200 ms"],
            result.GetProperty("patterns").EnumerateArray().Take(2)
                .Select(p => $"{p.GetProperty("key").GetString()}|{p.GetProperty("count").GetInt64()}|{p.GetProperty("sample").GetString()}"));
        Assert.All(result.GetProperty("patterns").EnumerateArray(), p => Assert.Equal(JsonValueKind.Null, p.GetProperty("trend").ValueKind));
    }

    [Fact]
    public async Task Pattern_samples_are_each_patterns_latest_event_however_old()
    {
        // Many newer events of one pattern: the others' latest events are past the newest few read for samples.
        var data = Backend.New();
        var at = DateTimeOffset.Parse("2026-12-05T11:00:00Z", CultureInfo.InvariantCulture);
        var flood = Enumerable.Range(0, 300)
            .Select(i => LegacyEvent(at.AddSeconds(i).ToString("O"), "Flood {N}", $"Flood {i}") with { Pattern = "00000000000000aa" })
            .ToArray();
        await Backend.SeedAsync(data, PatternData[0], flood);
        using var response = await data.Client.GetAsync("/api/events/patterns?" + PatternRange, Ct);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

        string[] expected =
        [
            "00000000000000aa|Flood {N}|Flood 299",
            $"{SignedIn}|User {{Id}} signed in|User 2 signed in",
            $"{Closed}|{ClosedText}|Connection from 192.168.1.20 closed after 7 ms",
        ];
        Assert.Equal(
            expected.Order(StringComparer.Ordinal),
            result.GetProperty("patterns").EnumerateArray()
                .Select(p => $"{p.GetProperty("key").GetString()}|{p.GetProperty("text").GetString()}|{p.GetProperty("sample").GetString()}")
                .Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Patterns_of_an_empty_range_are_none()
    {
        var result = await PatternsAsync("from=2020-01-01T00:00:00Z&to=2020-01-02T00:00:00Z");

        Assert.Equal(0, result.GetProperty("total").GetInt64());
        Assert.Equal(0, result.GetProperty("groups").GetInt32());
        Assert.Equal(0, result.GetProperty("patterns").GetArrayLength());
        Assert.Equal(0, result.GetProperty("times").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("bucket").ValueKind);
    }

    [Fact]
    public async Task Patterns_reject_a_bad_limit_or_filter()
    {
        var data = await Backend.DatasetAsync("patterns", PatternData);

        foreach (var (query, field) in new[] { ("limit=0", "limit"), ("filter=%40Level%20%3D", "filter") })
        {
            using var response = await data.Client.GetAsync($"/api/events/patterns?{PatternRange}&{query}", Ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.True((await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").TryGetProperty(field, out _), query);
        }
    }

    private async Task<JsonElement> PatternsAsync(string query)
    {
        var data = await Backend.DatasetAsync("patterns", PatternData);
        using var response = await data.Client.GetAsync("/api/events/patterns?" + query, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static LogEvent LegacyEvent(string timestamp, string template, string message)
    {
        var time = DateTimeOffset.Parse(timestamp, CultureInfo.InvariantCulture);
        return new LogEvent
        {
            Id = Guid.CreateVersion7(time),
            Timestamp = time,
            IngestedAt = time,
            Level = "Information",
            MessageTemplate = template,
            Message = message,
            TemplateHash = MessageTemplates.Hash(template),
        };
    }
}
