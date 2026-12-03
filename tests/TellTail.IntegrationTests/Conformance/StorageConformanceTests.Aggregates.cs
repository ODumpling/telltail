using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace TellTail.IntegrationTests;

/// <summary><c>POST /api/query</c>: TQL aggregates.</summary>
public abstract partial class StorageConformanceTests<TBackend>
{
    // Three hours of events in three batches (embedded: two segments, then hot).
    private static readonly Batch[] AggregateData =
    [
        """
        [
          { "timestamp": "2026-12-03T10:01:00Z", "service": "api", "message": "a", "Elapsed": 100, "UserId": "u1", "Status": 200 },
          { "timestamp": "2026-12-03T10:02:00Z", "service": "api", "level": "Error", "message": "b", "Elapsed": 300, "UserId": "u2", "Status": 500 },
          { "timestamp": "2026-12-03T10:40:00Z", "service": "web", "message": "c", "Elapsed": 50, "UserId": "u1", "Status": 200 }
        ]
        """,
        """
        [{ "timestamp": "2026-12-03T11:05:00Z", "service": "api", "level": "Warning", "message": "d", "Elapsed": 200, "UserId": "u3", "Status": 200 }]
        """,
        """
        [
          { "timestamp": "2026-12-03T12:10:00Z", "service": "web", "level": "Error", "message": "e", "Elapsed": "slow", "Status": 500 },
          { "timestamp": "2026-12-03T12:20:00Z", "service": "api", "message": "f", "UserId": "u1", "Status": 404 },
          { "timestamp": "2026-12-03T12:30:00Z", "message": "g", "Elapsed": 400, "UserId": null }
        ]
        """,
    ];

    [Fact]
    public async Task Counts_per_time_bucket()
    {
        var result = await QueryAsync(new { query = "select count(*) group by time(1h)" });

        Assert.Equal("""[{"name":"time(1h)","type":"time","kind":"group"},{"name":"count(*)","type":"number","kind":"aggregate"}]""", result.GetProperty("columns").GetRawText());
        Assert.Equal(
            """[["2026-12-03T10:00:00+00:00",3],["2026-12-03T11:00:00+00:00",1],["2026-12-03T12:00:00+00:00",3]]""",
            result.GetProperty("rows").GetRawText());
        Assert.False(result.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task Groups_by_time_and_service_ordered_by_time_then_count()
    {
        var result = await QueryAsync(new { query = "select count(*) group by time(1h), @Service" });

        Assert.Equal(
            ["10:00|api|2", "10:00|web|1", "11:00|api|1", "12:00|api|1", "12:00|web|1", "12:00|null|1"],
            Rows(result));
    }

    [Fact]
    public async Task Computes_every_aggregate_over_numeric_values_only()
    {
        // Elapsed: 100, 300, 50, 200, 400 are numbers; "slow" is skipped by numeric aggregates but counted by count(Elapsed).
        var result = await QueryAsync(new
        {
            query = "select count(*), sum(Elapsed), avg(Elapsed), min(Elapsed), max(Elapsed), percentile(Elapsed, 50), "
                + "percentile(Elapsed, 100), count(Elapsed), count(distinct UserId), count(distinct @Service)",
        });

        Assert.Equal("[[7,1050,210,50,400,200,400,6,3,2]]", result.GetProperty("rows").GetRawText());
        Assert.Equal("percentile(Elapsed, 50)", result.GetProperty("columns")[5].GetProperty("name").GetString());
    }

    [Fact]
    public async Task Interpolates_percentiles_between_values()
    {
        var result = await QueryAsync(new { query = "select percentile(Elapsed, 25), percentile(Elapsed, 90), percentile(Elapsed, 0)" });

        Assert.Equal("[[100,360,50]]", result.GetProperty("rows").GetRawText());
    }

    [Fact]
    public async Task Filters_with_where_and_groups_by_attribute_json_values()
    {
        var result = await QueryAsync(new { query = "select count(*), avg(Elapsed) where @Service = 'api' group by Status" });

        Assert.Equal("""[{"name":"Status","type":"json","kind":"group"},{"name":"count(*)","type":"number","kind":"aggregate"},{"name":"avg(Elapsed)","type":"number","kind":"aggregate"}]""", result.GetProperty("columns").GetRawText());
        Assert.Equal("[[200,2,150],[404,1,null],[500,1,300]]", result.GetProperty("rows").GetRawText());
    }

    [Fact]
    public async Task Missing_and_null_attributes_group_together_as_null()
    {
        var result = await QueryAsync(new { query = "select count(*) group by UserId" });

        Assert.Equal("""[["u1",3],[null,2],["u2",1],["u3",1]]""", result.GetProperty("rows").GetRawText());
    }

    [Fact]
    public async Task Groups_by_level_with_a_text_filter_in_five_minute_buckets()
    {
        var result = await QueryAsync(new { query = "select count(*), max(Elapsed) where @Message like '%' and has(Status) group by time(5m), @Level" });

        Assert.Equal(
            ["10:00|Error|1|300", "10:00|Information|1|100", "10:40|Information|1|50", "11:05|Warning|1|200", "12:10|Error|1|null", "12:20|Information|1|null"],
            Rows(result));
    }

    [Fact]
    public async Task Respects_the_time_range()
    {
        var result = await QueryAsync(new { query = "select count(*), max(Elapsed)", from = "2026-12-03T11:00:00Z", to = "2026-12-03T12:15:00Z" });

        Assert.Equal("[[2,200]]", result.GetProperty("rows").GetRawText());
    }

    [Fact]
    public async Task An_empty_range_still_returns_the_ungrouped_row()
    {
        var result = await QueryAsync(new { query = "select count(*), sum(Elapsed), percentile(Elapsed, 50)", from = "2030-01-01T00:00:00Z" });

        Assert.Equal("[[0,null,null]]", result.GetProperty("rows").GetRawText());
    }

    [Fact]
    public async Task Limits_rows_and_reports_truncation()
    {
        var result = await QueryAsync(new { query = "select count(*) group by time(1h)", limit = 2 });

        Assert.Equal(2, result.GetProperty("rows").GetArrayLength());
        Assert.True(result.GetProperty("truncated").GetBoolean());
        Assert.Equal("2026-12-03T10:00:00+00:00", result.GetProperty("rows")[0][0].GetString());

        var exact = await QueryAsync(new { query = "select count(*) group by time(1h)", limit = 3 });
        Assert.False(exact.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task An_overflowing_sum_is_null_not_an_error()
    {
        var data = Backend.New();
        await Backend.SeedAsync(data, """[{ "message": "a", "big": 1e308 }, { "message": "b", "big": 1e308 }]""");

        var response = await data.Client.PostAsJsonAsync("/api/query", new { query = "select sum(big), max(big)" }, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("[[null,1E+308]]", (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("rows").GetRawText());
    }

    private async Task<JsonElement> QueryAsync(object body)
    {
        var data = await Backend.DatasetAsync("aggregate", AggregateData);
        var response = await data.Client.PostAsJsonAsync("/api/query", body, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static string[] Rows(JsonElement result) =>
    [
        .. result.GetProperty("rows").EnumerateArray().Select(row => string.Join('|', row.EnumerateArray().Select(v => v.ValueKind switch
        {
            JsonValueKind.Null => "null",
            JsonValueKind.String when DateTimeOffset.TryParse(v.GetString(), out var t) => t.UtcDateTime.ToString("HH:mm"),
            _ => v.ToString(),
        }))),
    ];
}
