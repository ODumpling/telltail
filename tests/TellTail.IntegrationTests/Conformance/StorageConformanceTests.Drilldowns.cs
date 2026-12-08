using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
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
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected.GetProperty("drilldown").GetRawText()), WithoutNow(result.GetProperty("drilldown"))), actual);
        var rows = expected.GetProperty("rows").EnumerateArray().ToArray();

        // The rows in any order: groups of equal counts are ordered by their key's stored JSON text, which differs between
        // backends for a number of 2^64 or more (ClickHouse writes 2^64 as its digits, DuckDB as 1.8446744073709552e+19),
        // though both return the same value; so 2^64 - 1 and 2^64 (Big2) come in either order.
        var unmatched = result.GetProperty("rows").EnumerateArray().Select(r => JsonNode.Parse(r.GetRawText())).ToList();
        Assert.Equal(rows.Length, unmatched.Count);
        foreach (var row in rows)
        {
            var values = JsonNode.Parse(row.GetProperty("values").GetRawText());
            var found = unmatched.FindIndex(r => JsonNode.DeepEquals(values, r));
            Assert.True(found >= 0, actual);
            unmatched.RemoveAt(found);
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

    private static async Task<int> SignalAsync(Dataset data, string filter)
    {
        var created = await data.Client.PostAsJsonAsync("/api/signals", new { title = $"drilldown {Guid.NewGuid()}", filter }, Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
    }

    // A drilldown without its now (the instant the query ran: checked to be one), to compare with the cases'.
    internal static JsonNode WithoutNow(JsonElement drilldown)
    {
        Assert.Equal(JsonValueKind.String, drilldown.GetProperty("now").ValueKind);
        _ = drilldown.GetProperty("now").GetDateTimeOffset();
        var node = JsonNode.Parse(drilldown.GetRawText())!.AsObject();
        node.Remove("now");
        return node;
    }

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
