using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using TellTail.Core.Metrics;
using TellTail.Query;

namespace TellTail.IntegrationTests;

/// <summary>
/// Dashboard drilldowns end to end: each case of <c>web/src/lib/drilldown.cases.json</c> (shared with the web tests,
/// which check that <c>drillDown</c> writes each row's filter from the result) runs its panel query through
/// <c>POST /api/query</c>, which must give the case's columns, drilldown and rows; then each row's filter, over the
/// row's bounds, must list on the Events page (<c>GET /api/events</c>) exactly the row's events, by message, as many
/// as it counts (where the filter leaves keys out or may take in adjacent values, them and the case's <c>lists</c>).
/// Events are told apart by their fixture message.
/// </summary>
public abstract partial class StorageConformanceTests<TBackend>
{
    private static JsonElement Drilldowns { get; } =
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "drilldowns.json"))).RootElement;

    public static TheoryData<int, string> DrilldownCases() =>
        new(Drilldowns.GetProperty("cases").EnumerateArray().Select((c, i) => (i, c.GetProperty("query").GetString()!)));

    [Theory]
    [MemberData(nameof(DrilldownCases))]
    public async Task Each_rows_drilldown_lists_exactly_its_events(int index, string query)
    {
        var data = await Backend.DatasetAsync("drilldowns", Drilldowns.GetProperty("events").GetRawText());
        var from = Drilldowns.GetProperty("from").GetString();
        var to = Drilldowns.GetProperty("to").GetString();
        var expected = Drilldowns.GetProperty("cases")[index];
        var result = await DrilldownQueryAsync(data, new { query, from, to });

        // The whole answer on a mismatch, to update the cases from.
        var actual = JsonSerializer.Serialize(new { columns = result.GetProperty("columns"), drilldown = result.GetProperty("drilldown"), rows = result.GetProperty("rows") });
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected.GetProperty("columns").GetRawText()), JsonNode.Parse(result.GetProperty("columns").GetRawText())), actual);
        Assert.True(
            JsonNode.DeepEquals(JsonNode.Parse(expected.GetProperty("drilldown").GetRawText()), WithoutRun(result.GetProperty("drilldown"), Instant(from), Instant(to))),
            actual);
        var rows = expected.GetProperty("rows").EnumerateArray().ToArray();

        // The rows in order, but for ties: groups of equal counts (in the same time bucket) are ordered by their key's
        // stored JSON text, which differs between backends for a number of 2^64 or more (ClickHouse writes 2^64 as its
        // digits, DuckDB as 1.8446744073709552e+19), though both return the same value; so 2^64 - 1 and 2^64 (Big2) come
        // in either order. Only rows that tie (the same time and aggregates, next to each other) may swap, so an order
        // that is wrong otherwise still fails.
        var columns = expected.GetProperty("columns").EnumerateArray().ToArray();
        string Tie(JsonNode? values) => string.Join(
            "\n", columns.Select((c, i) => c.GetProperty("kind").GetString() == "group" && c.GetProperty("type").GetString() != "time" ? "" : values![i]?.ToJsonString()));
        var returned = result.GetProperty("rows").EnumerateArray().Select(r => JsonNode.Parse(r.GetRawText())).ToList();
        Assert.Equal(rows.Length, returned.Count);
        for (var start = 0; start < rows.Length;)
        {
            var tie = Tie(JsonNode.Parse(rows[start].GetProperty("values").GetRawText()));
            var end = start + 1;
            while (end < rows.Length && Tie(JsonNode.Parse(rows[end].GetProperty("values").GetRawText())) == tie)
            {
                end++;
            }

            var unmatched = returned[start..end];
            foreach (var row in rows[start..end])
            {
                var values = JsonNode.Parse(row.GetProperty("values").GetRawText());
                var found = unmatched.FindIndex(r => JsonNode.DeepEquals(values, r));
                Assert.True(found >= 0, actual);
                unmatched.RemoveAt(found);
            }

            start = end;
        }

        var countColumn = expected.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("name").GetString()).ToList().IndexOf("count(*)");
        foreach (var row in rows)
        {
            var filter = row.TryGetProperty("filter", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
            var listed = await DrilldownEventsAsync(
                data, filter, row.TryGetProperty("from", out var rowFrom) ? rowFrom.GetString() : from, row.TryGetProperty("to", out var rowTo) ? rowTo.GetString() : to);
            var expectedEvents = row.GetProperty("events").EnumerateArray().Select(e => e.GetString()!).Order(StringComparer.Ordinal).ToList();
            Assert.Equal(expectedEvents.Count, row.GetProperty("values")[countColumn].GetDouble());
            var wider = row.TryGetProperty("dropped", out var dropped) && dropped.GetArrayLength() > 0
                || row.TryGetProperty("approximate", out var approximate) && approximate.GetArrayLength() > 0;
            if (wider)
            {
                // A filter wider than the group: its events and the others it takes in (lists), no more.
                Assert.True(expectedEvents.All(listed.Contains), $"{filter}: lists {string.Join(",", listed)}, not all of {string.Join(",", expectedEvents)}");
                Assert.Equal(row.GetProperty("lists").EnumerateArray().Select(e => e.GetString()!), listed);
            }
            else
            {
                Assert.True(expectedEvents.SequenceEqual(listed), $"{filter}: lists {string.Join(",", listed)}, the row is {string.Join(",", expectedEvents)}");
            }
        }
    }

    // A where with now() opens as it ran: the instant written in, so the drilldown means the events it counted later on.
    [Fact]
    public async Task A_drilldowns_now_is_the_instant_the_query_ran()
    {
        var data = await Backend.DatasetAsync("drilldowns", Drilldowns.GetProperty("events").GetRawText());
        var result = await DrilldownQueryAsync(data, new { query = "select count(*) where @Timestamp < now() group by @Level", from = "2026-12-03T10:00:00Z", to = "2026-12-03T10:14:00Z" });

        var where = result.GetProperty("drilldown").GetProperty("where").GetString()!;
        Assert.DoesNotContain("now()", where, StringComparison.Ordinal);
        var instant = Assert.IsType<TimestampLiteral>(Assert.IsType<Comparison>(TqlParser.Parse(where)).Value).Value;
        Assert.InRange(instant, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow);
        // The same instant is given as its now, the end of a range that has none.
        Assert.Equal(instant, result.GetProperty("drilldown").GetProperty("now").GetDateTimeOffset());
        Assert.Equal(["a", "b", "e"], await DrilldownEventsAsync(data, $"{where} and @Level = 'Error'", "2026-12-03T10:00:00Z", "2026-12-03T10:14:00Z"));
    }

    // A signal with now() is written into the where as it ran, and the row opens without it; one without opens by id.
    [Fact]
    public async Task A_signal_with_now_is_written_into_the_drilldown_as_it_ran()
    {
        var data = await Backend.DatasetAsync("drilldowns", Drilldowns.GetProperty("events").GetRawText());
        var from = Drilldowns.GetProperty("from").GetString();
        var to = Drilldowns.GetProperty("to").GetString();
        var recent = await SignalAsync(data, "@Timestamp < now() and @Level = 'Error'");
        var plain = await SignalAsync(data, "@Level = 'Error'");
        try
        {
            var result = await DrilldownQueryAsync(data, new { query = "select count(*) group by @Service", from, to, signals = new[] { recent } });
            var drilldown = result.GetProperty("drilldown");
            Assert.True(drilldown.GetProperty("signalsInWhere").GetBoolean());
            var where = drilldown.GetProperty("where").GetString()!;
            Assert.DoesNotContain("now()", where, StringComparison.Ordinal);
            Assert.Equal("[[\"api\",2],[\"web\",1]]", result.GetProperty("rows").GetRawText());
            Assert.Equal(["a", "b"], await DrilldownEventsAsync(data, $"{where} and @Service = 'api'", from, to));

            var byId = (await DrilldownQueryAsync(data, new { query = "select count(*) group by @Service", from, to, signals = new[] { plain } })).GetProperty("drilldown");
            Assert.False(byId.TryGetProperty("signalsInWhere", out _));
            Assert.Equal(JsonValueKind.Null, byId.GetProperty("where").ValueKind);
        }
        finally
        {
            await data.Client.DeleteAsync($"/api/signals/{recent}", Ct);
            await data.Client.DeleteAsync($"/api/signals/{plain}", Ct);
        }
    }

    // Grouped signals, one of them with now(), are written into the where as they ran: those of a group ORed, the
    // groups ANDed (GPT Sol r3, decision 28). Each row counts and lists exactly its events: Error or Warning (the
    // first with now()), and web or no service; in range, d (Warning, no service) and e (Error, web).
    [Fact]
    public async Task Grouped_signals_with_now_are_written_into_the_drilldown_as_they_ran()
    {
        var data = await Backend.DatasetAsync("drilldowns", Drilldowns.GetProperty("events").GetRawText());
        var from = Drilldowns.GetProperty("from").GetString();
        var to = Drilldowns.GetProperty("to").GetString();
        var group = $"drilldown {Guid.NewGuid()}";
        var other = $"drilldown {Guid.NewGuid()}";
        int[] ids =
        [
            await SignalAsync(data, "@Timestamp < now() and @Level = 'Error'", group),
            await SignalAsync(data, "@Level = 'Warning'", group),
            await SignalAsync(data, "@Service = 'web'", other),
            await SignalAsync(data, "@Service = null", other),
        ];
        try
        {
            var result = await DrilldownQueryAsync(data, new { query = "select count(*) group by @Level, @Service", from, to, signals = ids });
            var drilldown = result.GetProperty("drilldown");
            Assert.True(drilldown.GetProperty("signalsInWhere").GetBoolean());
            var where = drilldown.GetProperty("where").GetString()!;
            Assert.DoesNotContain("now()", where, StringComparison.Ordinal);
            Assert.Equal(["[\"Error\",\"web\",1]", "[\"Warning\",null,1]"], result.GetProperty("rows").EnumerateArray().Select(r => r.GetRawText()).Order(StringComparer.Ordinal));
            Assert.Equal(["e"], await DrilldownEventsAsync(data, $"{where} and @Level = 'Error' and @Service = 'web'", from, to));
            Assert.Equal(["d"], await DrilldownEventsAsync(data, $"{where} and @Level = 'Warning' and @Service = null", from, to));
            Assert.Equal(["d", "e"], await DrilldownEventsAsync(data, where, from, to));

            // The where alone counts what the signals did.
            var again = await DrilldownQueryAsync(data, new { query = $"select count(*) where {where}", from, to });
            Assert.Equal("[[2]]", again.GetProperty("rows").GetRawText());
        }
        finally
        {
            foreach (var id in ids)
            {
                await data.Client.DeleteAsync($"/api/signals/{id}", Ct);
            }
        }
    }

    // A range without an end (all time, or only a start) runs up to the instant the query ran (Opus, GPT Sol r3: it
    // counted events stamped later, which its drilldown, ending there, didn't list; a bucket after it opened backwards):
    // the count and the drilldown, over the range the result gives, hold the same events. A range given an end past now
    // counts and opens later events, its bucket after now too.
    [Fact]
    public async Task A_range_without_an_end_counts_and_opens_up_to_the_instant_it_ran()
    {
        var anchor = DateTimeOffset.UtcNow;
        string At(TimeSpan offset) => (anchor + offset).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        var data = await Backend.DatasetAsync("drilldowns-future", $$"""
            [
              { "timestamp": "{{At(TimeSpan.FromMinutes(-10))}}", "level": "Information", "message": "p1", "G": "a" },
              { "timestamp": "{{At(TimeSpan.FromMinutes(-5))}}", "level": "Information", "message": "p2", "G": "a" },
              { "timestamp": "{{At(TimeSpan.FromHours(1))}}", "level": "Information", "message": "f", "G": "a" }
            ]
            """);
        var dayBefore = At(TimeSpan.FromDays(-1));

        foreach (var start in new[] { null, dayBefore })
        {
            var result = await DrilldownQueryAsync(data, new { query = "select count(*) group by G", from = start });
            Assert.Equal("[[\"a\",2]]", result.GetProperty("rows").GetRawText());
            var drilldown = result.GetProperty("drilldown");
            WithoutRun(drilldown, Instant(start), null);
            var end = drilldown.GetProperty("to").GetString();
            Assert.Equal(["p1", "p2"], await DrilldownEventsAsync(data, "G = 'a'", start, end));

            // By the hour: no bucket after now, and each row's bucket (as the web clamps it) lists its events.
            var hourly = await DrilldownQueryAsync(data, new { query = "select count(*) group by time(1h), G", from = start });
            // (Its own cutoff: it ran a moment after the query above.)
            var hourlyEnd = hourly.GetProperty("drilldown").GetProperty("to").GetString();
            var listed = new List<string>();
            foreach (var row in hourly.GetProperty("rows").EnumerateArray())
            {
                var (low, high) = Clamped(row[0].GetDateTimeOffset(), TimeSpan.FromHours(1), Instant(start), Instant(hourlyEnd));
                Assert.True(low < high, $"{low:O} to {high:O}");
                var events = await DrilldownEventsAsync(data, "G = 'a'", low.ToString("O", System.Globalization.CultureInfo.InvariantCulture), high.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
                Assert.Equal(row[2].GetInt32(), events.Count);
                listed.AddRange(events);
            }

            Assert.Equal(["p1", "p2"], listed.Order(StringComparer.Ordinal));
        }

        // An end past now: the later event is counted and opened, in its own bucket.
        var until = At(TimeSpan.FromHours(2));
        var later = await DrilldownQueryAsync(data, new { query = "select count(*) group by time(1h), G", from = dayBefore, to = until });
        WithoutRun(later.GetProperty("drilldown"), Instant(dayBefore), Instant(until));
        var future = later.GetProperty("rows").EnumerateArray().Single(r => r[0].GetDateTimeOffset() > anchor);
        Assert.Equal(1, future[2].GetInt32());
        var (from, to) = Clamped(future[0].GetDateTimeOffset(), TimeSpan.FromHours(1), Instant(dayBefore), Instant(until));
        Assert.Equal(["f"], await DrilldownEventsAsync(data, "G = 'a'", from.ToString("O", System.Globalization.CultureInfo.InvariantCulture), to.ToString("O", System.Globalization.CultureInfo.InvariantCulture)));
    }

    // A metric query's range without an end ends at the instant it ran too: the line and the explorer it opens, over
    // the result's range, take in the same points.
    [Fact]
    public async Task A_metric_range_without_an_end_ends_at_the_instant_it_ran()
    {
        var anchor = DateTimeOffset.UtcNow;
        MetricPoint Point(TimeSpan offset, double value) => new()
        {
            Name = "drill.future",
            Unit = "1",
            Type = MetricType.Gauge,
            Timestamp = anchor + offset,
            Value = value,
            Attributes = Attributes(("host", "a")),
            IngestedAt = anchor,
        };
        var data = await Backend.DatasetAsync(
            "drilldowns-future-metrics", new MetricPoint[] { Point(TimeSpan.FromMinutes(-10), 1), Point(TimeSpan.FromMinutes(-5), 2), Point(TimeSpan.FromHours(1), 100) });
        var dayBefore = anchor.AddDays(-1);

        foreach (var start in new DateTimeOffset?[] { null, dayBefore })
        {
            var result = await DrilldownQueryAsync(data, new { query = "metric max(drill.future) group by host", from = start });
            Assert.Equal("[[\"a\",2]]", result.GetProperty("rows").GetRawText());
            var drilldown = result.GetProperty("drilldown");
            WithoutRun(drilldown, start, null);
            var end = drilldown.GetProperty("to").GetDateTimeOffset();
            var opened = await DrilldownQueryAsync(data, new { query = "metric max(drill.future) where host = 'a' group by host", from = start, to = end });
            Assert.Equal("[[\"a\",2]]", opened.GetProperty("rows").GetRawText());

            // By the hour: no bucket after the instant that query ran (its own end, not the one above).
            var hourly = await DrilldownQueryAsync(data, new { query = "metric max(drill.future) group by time(1h), host", from = start });
            var hourlyEnd = hourly.GetProperty("drilldown").GetProperty("to").GetDateTimeOffset();
            Assert.All(hourly.GetProperty("rows").EnumerateArray(), row =>
            {
                Assert.True(row[0].GetDateTimeOffset() < hourlyEnd, row.GetRawText());
                Assert.True(row[2].GetDouble() <= 2, row.GetRawText());
            });
        }

        // An end past now: the later point is in its own bucket.
        var later = await DrilldownQueryAsync(data, new { query = "metric max(drill.future) group by time(1h), host", from = dayBefore, to = anchor.AddHours(2) });
        WithoutRun(later.GetProperty("drilldown"), dayBefore, anchor.AddHours(2));
        Assert.Contains(later.GetProperty("rows").EnumerateArray(), row => row[2].GetDouble() == 100 && row[0].GetDateTimeOffset() > anchor);
    }

    // A time bucket's bounds as the web gives them (drilldown.ts bucketBounds): within the range, never ending before
    // it starts.
    private static (DateTimeOffset From, DateTimeOffset To) Clamped(DateTimeOffset start, TimeSpan width, DateTimeOffset? from, DateTimeOffset? to)
    {
        var low = from is { } f && f > start ? f : start;
        var high = to is { } t && t < start + width ? t : start + width;
        return (low, high < low ? low : high);
    }

    private static async Task<int> SignalAsync(Dataset data, string filter, string? group = null)
    {
        var created = await data.Client.PostAsJsonAsync("/api/signals", new { title = $"drilldown {Guid.NewGuid()}", filter, group }, Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
    }

    // A drilldown without its now and range, to compare with the cases': now checked to be the instant the query ran (in
    // UTC, whole milliseconds), and the range the one given, ending at now without an end.
    internal static JsonNode WithoutRun(JsonElement drilldown, DateTimeOffset? from, DateTimeOffset? to)
    {
        var text = drilldown.GetProperty("now").GetString()!;
        Assert.EndsWith("Z", text, StringComparison.Ordinal);
        var now = drilldown.GetProperty("now").GetDateTimeOffset();
        Assert.Equal(0, now.Ticks % TimeSpan.TicksPerMillisecond);
        Assert.InRange(now, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddSeconds(1));
        Assert.Equal(from, drilldown.TryGetProperty("from", out var start) ? (DateTimeOffset?)start.GetDateTimeOffset() : null);
        Assert.Equal(to ?? now, drilldown.GetProperty("to").GetDateTimeOffset());
        var node = JsonNode.Parse(drilldown.GetRawText())!.AsObject();
        node.Remove("now");
        node.Remove("from");
        node.Remove("to");
        return node;
    }

    private static DateTimeOffset? Instant(string? text) => text is null ? null : DateTimeOffset.Parse(text, System.Globalization.CultureInfo.InvariantCulture);

    // The messages of the events the Events page lists for a filter over a range, in order.
    private static async Task<List<string>> DrilldownEventsAsync(Dataset data, string? filter, string? from, string? to)
    {
        var listed = new List<string>();
        string? after = null;
        do
        {
            var url = "/api/events?limit=1000"
                + (filter is null ? "" : $"&filter={Uri.EscapeDataString(filter)}")
                + (from is null ? "" : $"&from={Uri.EscapeDataString(from)}")
                + (to is null ? "" : $"&to={Uri.EscapeDataString(to)}")
                + (after is null ? "" : $"&after={Uri.EscapeDataString(after)}");
            var response = await data.Client.GetAsync(url, Ct);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{filter}: {await response.Content.ReadAsStringAsync(Ct)}");
            var page = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
            listed.AddRange(page.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("message").GetString()!));
            after = page.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
        }
        while (after is not null);

        listed.Sort(StringComparer.Ordinal);
        return listed;
    }

    // A dashboard's variables and ad-hoc filters are in the drilldown's where, as run; an if kept on All has none.
    [Fact]
    public async Task Drilldowns_carry_variables_and_filters_as_run()
    {
        var data = await Backend.DatasetAsync("drilldowns", Drilldowns.GetProperty("events").GetRawText());
        var result = await DrilldownQueryAsync(data, new
        {
            query = "select count(*) where @Service = {{svc}} and @Level = {{lvl}} group by Status",
            variables = new Dictionary<string, string[]?> { ["svc"] = ["api", "web"], ["lvl"] = null },
            filters = new[] { new { property = "Name", @operator = "=", value = "O'Brien" } },
        });
        var where = result.GetProperty("drilldown").GetProperty("where").GetString();
        Assert.Equal("(@Service in ['api', 'web']) and (Name = 'O''Brien')", where);
        Assert.Equal("[[500,2]]", result.GetProperty("rows").GetRawText());
        var drilled = await DrilldownQueryAsync(data, new { query = $"select count(*) where {where} and Status = 500" });
        Assert.Equal("[[2]]", drilled.GetProperty("rows").GetRawText());

        var kept = await DrilldownQueryAsync(data, new
        {
            query = "select count(*) where (if @Service = {{v}} then 1 else 0) > 0 group by @Level",
            variables = new Dictionary<string, string[]?> { ["v"] = null },
        });
        Assert.False(kept.TryGetProperty("drilldown", out _));
    }

    private static async Task<JsonElement> DrilldownQueryAsync(Dataset data, object body)
    {
        var response = await data.Client.PostAsJsonAsync("/api/query", body, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }
}
