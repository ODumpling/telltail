using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TellTail.IntegrationTests;

/// <summary>
/// Dashboard drilldowns end to end: each case of <c>web/src/lib/drilldown.cases.json</c> (shared with the web tests,
/// which check that <c>drillDown</c> writes each row's filter from the result) runs its panel query through
/// <c>POST /api/query</c>, which must give the case's columns, drilldown and rows; then each row's filter, over the
/// row's bounds, must count exactly the row's events (at least them, where the filter leaves keys out).
/// </summary>
public abstract partial class StorageConformanceTests<TBackend>
{
    private static JsonElement Drilldowns { get; } =
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "drilldowns.json"))).RootElement;

    public static TheoryData<int, string> DrilldownCases() =>
        new(Drilldowns.GetProperty("cases").EnumerateArray().Select((c, i) => (i, c.GetProperty("query").GetString()!)));

    [Theory]
    [MemberData(nameof(DrilldownCases))]
    public async Task Each_rows_drilldown_counts_exactly_its_events(int index, string query)
    {
        var data = await Backend.DatasetAsync("drilldowns", Drilldowns.GetProperty("events").GetRawText());
        var from = Drilldowns.GetProperty("from").GetString();
        var to = Drilldowns.GetProperty("to").GetString();
        var expected = Drilldowns.GetProperty("cases")[index];
        var result = await DrilldownQueryAsync(data, new { query, from, to });

        // The whole answer on a mismatch, to update the cases from.
        var actual = JsonSerializer.Serialize(new { columns = result.GetProperty("columns"), drilldown = result.GetProperty("drilldown"), rows = result.GetProperty("rows") });
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected.GetProperty("columns").GetRawText()), JsonNode.Parse(result.GetProperty("columns").GetRawText())), actual);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected.GetProperty("drilldown").GetRawText()), JsonNode.Parse(result.GetProperty("drilldown").GetRawText())), actual);
        var rows = expected.GetProperty("rows").EnumerateArray().ToArray();
        Assert.Equal(rows.Length, result.GetProperty("rows").GetArrayLength());
        for (var i = 0; i < rows.Length; i++)
        {
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(rows[i].GetProperty("values").GetRawText()), JsonNode.Parse(result.GetProperty("rows")[i].GetRawText())), actual);
        }

        var countColumn = expected.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("name").GetString()).ToList().IndexOf("count(*)");
        foreach (var row in rows)
        {
            var filter = row.TryGetProperty("filter", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
            var count = await DrilldownQueryAsync(data, new
            {
                query = filter is null ? "select count(*)" : $"select count(*) where {filter}",
                from = row.TryGetProperty("from", out var rowFrom) ? rowFrom.GetString() : from,
                to = row.TryGetProperty("to", out var rowTo) ? rowTo.GetString() : to,
            });
            var counted = count.GetProperty("rows")[0][0].GetDouble();
            var events = row.GetProperty("values")[countColumn].GetDouble();
            if (row.TryGetProperty("dropped", out var dropped) && dropped.GetArrayLength() > 0)
            {
                Assert.True(counted >= events, $"{filter}: {counted} < {events}");
            }
            else
            {
                Assert.True(counted == events, $"{filter}: {counted} events, the row counts {events}");
            }
        }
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
