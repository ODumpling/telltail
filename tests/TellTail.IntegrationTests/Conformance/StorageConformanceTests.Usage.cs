using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using TellTail.Core.Events;
using TellTail.Query.Sql;
using TellTail.Storage.ClickHouse;

namespace TellTail.IntegrationTests;

/// <summary><c>GET /api/admin/storage/usage</c>: events and estimated bytes by service, level, event type, signal and time.</summary>
public abstract partial class StorageConformanceTests<TBackend>
{
    private static readonly LogEvent[] UsageEvents =
    [
        UsageEvent("2026-12-04T10:00:00Z", "Information", "Hello {Name}", "Hello Ann", 1, """{"Name":"Ann"}""", service: "api",
            resource: new Dictionary<string, string> { ["host.name"] = "hé" }),
        UsageEvent("2026-12-04T10:20:00Z", "Error", "Failed {Code}", "Failed 42", 2, """{"Code":42,"Ok":false}""", service: "api",
            exception: "System.Exception: boom", errorGroup: "0123456789abcdef"),
        UsageEvent("2026-12-04T11:05:00Z", "Information", "Hello {Name}", "Hello Bob", 1, """{"Name":"Bob","Tags":["a","b"]}""", service: "web",
            environment: "prod"),
        UsageEvent("2026-12-04T11:30:00Z", "Warning", "Slow", "Slow", 3, "{}",
            traceId: "0123456789abcdef0123456789abcdef", spanId: "0123456789abcdef"),
        UsageEvent("2026-12-04T12:15:00Z", "Information", "Hello {Name}", "Hello Cé", 1, """{"Name":"Ce","Nested":{"X":1.5}}""", service: "web"),
    ];

    // Three batches (embedded: two segments, then hot).
    private static readonly Batch[] UsageData = [UsageEvents[..2], UsageEvents[2..4], UsageEvents[4..]];

    private const string UsageRange = "from=2026-12-04T00:00:00Z&to=2026-12-05T00:00:00Z";

    [Fact]
    public async Task Usage_by_service_counts_events_and_estimated_bytes_largest_first()
    {
        var result = await UsageAsync($"by=service&{UsageRange}");

        var expected = Expected(e => e.Service).OrderByDescending(g => g.Bytes).ThenByDescending(g => g.Events).ToList();
        Assert.Equal(3, expected.Count);
        Assert.Equal(expected.Select(g => $"{g.Key}|{g.Events}|{g.Bytes}"), Groups(result));
        Assert.Equal(UsageEvents.Length, result.GetProperty("total").GetProperty("events").GetInt64());
        Assert.Equal(UsageEvents.Sum(UsageBytes), result.GetProperty("total").GetProperty("bytes").GetInt64());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("other").ValueKind);
    }

    [Fact]
    public async Task Usage_past_top_is_other()
    {
        var result = await UsageAsync($"by=service&top=1&{UsageRange}");

        var largest = Expected(e => e.Service).OrderByDescending(g => g.Bytes).First();
        Assert.Equal([$"{largest.Key}|{largest.Events}|{largest.Bytes}"], Groups(result));
        var other = result.GetProperty("other");
        Assert.Equal(2, other.GetProperty("groups").GetInt32());
        Assert.Equal(UsageEvents.Length - largest.Events, other.GetProperty("events").GetInt64());
        Assert.Equal(UsageEvents.Sum(UsageBytes) - largest.Bytes, other.GetProperty("bytes").GetInt64());
        Assert.Equal(UsageEvents.Sum(UsageBytes), result.GetProperty("total").GetProperty("bytes").GetInt64());
    }

    [Fact]
    public async Task Usage_by_level_sorted_by_events()
    {
        var result = await UsageAsync($"by=level&sort=events&{UsageRange}");

        var expected = Expected(e => e.Level).OrderByDescending(g => g.Events).ThenByDescending(g => g.Bytes).ToList();
        Assert.Equal("Information", expected[0].Key);
        Assert.Equal(expected.Select(g => $"{g.Key}|{g.Events}|{g.Bytes}"), Groups(result));
    }

    [Fact]
    public async Task Usage_by_event_type_is_labeled_with_its_template()
    {
        var result = await UsageAsync($"by=eventType&sort=events&{UsageRange}");

        var groups = result.GetProperty("groups").EnumerateArray().ToList();
        Assert.Equal([1L, 2L, 3L], groups.Select(g => g.GetProperty("key").GetInt64()));
        Assert.Equal(["Hello {Name}", "Failed {Code}", "Slow"], groups.Select(g => g.GetProperty("label").GetString()));
        Assert.Equal(UsageEvents.Where(e => e.TemplateHash == 1).Sum(UsageBytes), groups[0].GetProperty("bytes").GetInt64());
        Assert.Equal([3L, 1L, 1L], groups.Select(g => g.GetProperty("events").GetInt64()));
    }

    [Fact]
    public async Task Usage_counts_only_the_range()
    {
        var result = await UsageAsync("by=service&from=2026-12-04T10:20:00Z&to=2026-12-04T11:30:00Z");

        // 10:20 is in (inclusive), 11:30 out (exclusive).
        var inRange = UsageEvents[1..3];
        Assert.Equal(2, result.GetProperty("total").GetProperty("events").GetInt64());
        Assert.Equal(inRange.Sum(UsageBytes), result.GetProperty("total").GetProperty("bytes").GetInt64());
        Assert.Equal(
            inRange.Select(e => $"{e.Service}|1|{UsageBytes(e)}").OrderBy(s => s, StringComparer.Ordinal),
            Groups(result).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Usage_trend_buckets_the_range()
    {
        // Three hours: 2-minute buckets are the narrowest that fit 120.
        var result = await UsageAsync("by=time&from=2026-12-04T10:00:00Z&to=2026-12-04T13:00:00Z");

        Assert.Equal(120_000, result.GetProperty("bucketMs").GetInt64());
        var buckets = result.GetProperty("groups").EnumerateArray()
            .Select(g => $"{g.GetProperty("key").GetDateTimeOffset().UtcDateTime:HH:mm}|{g.GetProperty("events").GetInt64()}|{g.GetProperty("bytes").GetInt64()}")
            .ToList();
        Assert.Equal(
            ["10:00", "10:20", "11:04", "11:30", "12:14"],
            buckets.Select(b => b[..5]));
        Assert.Equal(UsageEvents.Select(e => $"|1|{UsageBytes(e)}"), buckets.Select(b => b[5..]));
        Assert.Equal(UsageEvents.Sum(UsageBytes), result.GetProperty("total").GetProperty("bytes").GetInt64());
    }

    [Fact]
    public async Task Usage_without_bytes_counts_events_only()
    {
        var services = await UsageAsync($"by=service&bytes=false&{UsageRange}");
        var trend = await UsageAsync("by=time&bytes=false&from=2026-12-04T10:00:00Z&to=2026-12-04T13:00:00Z");
        var signals = await UsageAsync($"by=signal&bytes=false&{UsageRange}");

        // Ranked by events (sort defaults to them), every byte count 0.
        Assert.Equal(
            Expected(e => e.Service).OrderByDescending(g => g.Events).ThenBy(g => g.Key ?? "￿", StringComparer.Ordinal).Select(g => $"{g.Key}|{g.Events}|0"),
            Groups(services));
        Assert.Equal(
            ["10:00|1|0", "10:20|1|0", "11:04|1|0", "11:30|1|0", "12:14|1|0"],
            trend.GetProperty("groups").EnumerateArray().Select(g =>
                $"{g.GetProperty("key").GetDateTimeOffset().UtcDateTime:HH:mm}|{g.GetProperty("events").GetInt64()}|{g.GetProperty("bytes").GetInt64()}"));
        foreach (var result in new[] { services, trend, signals })
        {
            Assert.Equal(0, result.GetProperty("total").GetProperty("bytes").GetInt64());
            Assert.All(result.GetProperty("groups").EnumerateArray(), g => Assert.Equal(0, g.GetProperty("bytes").GetInt64()));
        }

        Assert.Equal(UsageEvents.Length, services.GetProperty("total").GetProperty("events").GetInt64());
        Assert.Equal(UsageEvents.Length, trend.GetProperty("total").GetProperty("events").GetInt64());
    }

    [Fact]
    public async Task Usage_by_signal_counts_each_signal_and_they_may_overlap()
    {
        var data = await Backend.DatasetAsync("usage", UsageData);
        var definitions = new Dictionary<string, string>
        {
            ["usage web"] = "@Service = 'web'",
            ["usage hello"] = "@MessageTemplate = 'Hello {Name}'",
            ["usage attributes"] = "Name in ['Ann', 'Ce'] or Code = 42",
            ["usage none"] = "@Level = 'Fatal'",
        };
        var ids = new Dictionary<int, string>();
        foreach (var (title, filter) in definitions)
        {
            var created = await data.Client.PostAsJsonAsync("/api/signals", new { title, filter }, Ct);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            ids[(await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32()] = title;
        }

        var result = await UsageAsync($"by=signal&{UsageRange}");

        long[] Bytes(params int[] indexes) => [indexes.Length, indexes.Sum(i => UsageBytes(UsageEvents[i]))];
        var expected = new Dictionary<string, long[]>
        {
            ["usage web"] = Bytes(2, 4),
            ["usage hello"] = Bytes(0, 2, 4),
            ["usage attributes"] = Bytes(0, 1, 4),
            ["usage none"] = Bytes(),
        };
        var groups = result.GetProperty("groups").EnumerateArray().ToList();
        Assert.Equal(definitions.Count, groups.Count);
        foreach (var group in groups)
        {
            var title = ids[group.GetProperty("key").GetInt32()];
            Assert.Equal(title, group.GetProperty("label").GetString());
            Assert.Equal((expected[title][0], expected[title][1]), (group.GetProperty("events").GetInt64(), group.GetProperty("bytes").GetInt64()));
        }

        // Largest first; the signals overlap, so together they exceed the total.
        Assert.Equal(groups.Select(g => g.GetProperty("bytes").GetInt64()).OrderDescending(), groups.Select(g => g.GetProperty("bytes").GetInt64()));
        Assert.Equal(UsageEvents.Length, result.GetProperty("total").GetProperty("events").GetInt64());
        Assert.True(groups.Sum(g => g.GetProperty("events").GetInt64()) > UsageEvents.Length);
        Assert.Equal(0, result.GetProperty("skipped").GetInt32());
    }

    [Fact]
    public async Task Usage_groups_and_totals_are_the_same_whatever_the_limit_and_when_the_aggregation_spills()
    {
        string[] queries =
        [
            $"by=service&{UsageRange}", $"by=service&top=1&{UsageRange}", $"by=level&sort=events&top=2&{UsageRange}",
            $"by=eventType&{UsageRange}", $"by=eventType&sort=events&top=1&bytes=false&{UsageRange}",
            "by=time&from=2026-12-04T10:00:00Z&to=2026-12-04T13:00:00Z",
        ];
        var results = new Dictionary<string, string>();
        foreach (var query in queries)
        {
            var result = await UsageAsync(query);
            results[query] = result.GetRawText();

            // The totals count every group, those past the limit too: the groups shown plus other.
            var total = result.GetProperty("total");
            var shown = result.GetProperty("groups").EnumerateArray().ToList();
            var other = result.GetProperty("other");
            long Other(string name) => other.ValueKind == JsonValueKind.Null ? 0 : other.GetProperty(name).GetInt64();
            Assert.Equal(UsageEvents.Length, total.GetProperty("events").GetInt64());
            Assert.Equal(UsageEvents.Length, shown.Sum(g => g.GetProperty("events").GetInt64()) + Other("events"));
            Assert.Equal(total.GetProperty("bytes").GetInt64(), shown.Sum(g => g.GetProperty("bytes").GetInt64()) + Other("bytes"));
        }

        // ClickHouse: the same with the aggregation by group spilling at 1 byte, two-level from its first key (#330).
        var data = await Backend.DatasetAsync("usage", UsageData);
        if (data.Query is ClickHouseEventStore clickHouse)
        {
            var spillBytes = clickHouse.UsageSpillBytes;
            var twoLevel = clickHouse.ForceTwoLevelAggregation;
            var spilling = await ClickHouseQueryLog.NowAsync(data, Ct);
            clickHouse.UsageSpillBytes = 1;
            clickHouse.ForceTwoLevelAggregation = true;
            try
            {
                foreach (var query in queries)
                {
                    Assert.Equal(results[query], (await UsageAsync(query)).GetRawText());
                }
            }
            finally
            {
                clickHouse.UsageSpillBytes = spillBytes;
                clickHouse.ForceTwoLevelAggregation = twoLevel;
            }

            var spills = await ClickHouseQueryLog.SpillsAsync(data, spilling, spillBytes: 1, expected: queries.Length, Ct);
            Assert.Equal(queries.Length, spills.Count);
            Assert.All(spills, spill => Assert.True(spill.AggregationParts > 0, spill.ToString()));
            ClickHouseQueryLog.Note($"{ClickHouseQueryLog.Backend(data)} storage usage, aggregation by group spilling", string.Join("; ", spills));
        }
    }

    [Fact]
    public async Task Usage_of_an_empty_range_is_zero()
    {
        foreach (var by in new[] { "service", "eventType", "time", "signal" })
        {
            var result = await UsageAsync($"by={by}&from=2020-01-01T00:00:00Z&to=2020-01-02T00:00:00Z");

            Assert.Equal(0, result.GetProperty("total").GetProperty("events").GetInt64());
            Assert.Equal(0, result.GetProperty("total").GetProperty("bytes").GetInt64());
            Assert.All(result.GetProperty("groups").EnumerateArray(), g => Assert.Equal(0, g.GetProperty("events").GetInt64()));
            if (by != "signal")
            {
                Assert.Equal(0, result.GetProperty("groups").GetArrayLength());
            }
        }
    }

    /// <summary>
    /// What <see cref="SqlTranslator.EventBytes"/> counts for an event: its text as UTF-8 (attributes as the JSON every
    /// store writes for these plain values) plus the fixed-width columns.
    /// </summary>
    private static long UsageBytes(LogEvent e)
    {
        static long Utf8(string? text) => text is null ? 0 : Encoding.UTF8.GetByteCount(text);
        return SqlTranslator.FixedEventBytes + Utf8(e.Level) + Utf8(e.MessageTemplate) + Utf8(e.Message) + Utf8(e.Exception)
            + Utf8(e.Service) + Utf8(e.Environment) + Utf8(e.TraceId) + Utf8(e.SpanId) + Utf8(e.ErrorGroup) + Utf8(JsonSerializer.Serialize(e.Attributes))
            + e.Resource.Sum(p => Utf8(p.Key) + Utf8(p.Value));
    }

    private static List<(string? Key, long Events, long Bytes)> Expected(Func<LogEvent, string?> key) =>
        [.. UsageEvents.GroupBy(key).Select(g => (g.Key, (long)g.Count(), g.Sum(UsageBytes)))];

    private static string[] Groups(JsonElement result) =>
    [
        .. result.GetProperty("groups").EnumerateArray().Select(g =>
            $"{(g.GetProperty("key").ValueKind == JsonValueKind.Null ? "" : g.GetProperty("key").ToString())}|{g.GetProperty("events").GetInt64()}|{g.GetProperty("bytes").GetInt64()}"),
    ];

    private async Task<JsonElement> UsageAsync(string query)
    {
        var data = await Backend.DatasetAsync("usage", UsageData);
        var response = await data.Client.GetAsync("/api/admin/storage/usage?" + query, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static LogEvent UsageEvent(
        string timestamp, string level, string template, string message, uint templateHash, string attributes, string? service = null,
        string? environment = null, string? exception = null, string? traceId = null, string? spanId = null,
        Dictionary<string, string>? resource = null, string? errorGroup = null)
    {
        var time = DateTimeOffset.Parse(timestamp, System.Globalization.CultureInfo.InvariantCulture);
        using var json = JsonDocument.Parse(attributes);
        return new LogEvent
        {
            Id = Guid.CreateVersion7(time),
            Timestamp = time,
            IngestedAt = time,
            Level = level,
            MessageTemplate = template,
            Message = message,
            TemplateHash = templateHash,
            Exception = exception,
            Service = service,
            Environment = environment,
            TraceId = traceId,
            SpanId = spanId,
            ErrorGroup = errorGroup,
            Attributes = json.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal),
            Resource = resource ?? [],
        };
    }
}
