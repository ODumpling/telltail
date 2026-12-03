using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>Three hours of events: two sealed segments (10:xx, 11:xx) and hot (12:xx).</summary>
public sealed class AggregateFixture : IAsyncLifetime
{
    public TellTailFactory Server { get; } = new();

    public HttpClient Client { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Client = Server.CreateAuthenticatedClient();
        var store = Server.Services.GetRequiredService<DuckDbEventStore>();
        await Post(
            """
            [
              { "timestamp": "2026-12-03T10:01:00Z", "service": "api", "message": "a", "Elapsed": 100, "UserId": "u1", "Status": 200 },
              { "timestamp": "2026-12-03T10:02:00Z", "service": "api", "level": "Error", "message": "b", "Elapsed": 300, "UserId": "u2", "Status": 500 },
              { "timestamp": "2026-12-03T10:40:00Z", "service": "web", "message": "c", "Elapsed": 50, "UserId": "u1", "Status": 200 }
            ]
            """);
        await store.SealAsync(TestContext.Current.CancellationToken);
        await Post(
            """
            [{ "timestamp": "2026-12-03T11:05:00Z", "service": "api", "level": "Warning", "message": "d", "Elapsed": 200, "UserId": "u3", "Status": 200 }]
            """);
        await store.SealAsync(TestContext.Current.CancellationToken);
        await Post(
            """
            [
              { "timestamp": "2026-12-03T12:10:00Z", "service": "web", "level": "Error", "message": "e", "Elapsed": "slow", "Status": 500 },
              { "timestamp": "2026-12-03T12:20:00Z", "service": "api", "message": "f", "UserId": "u1", "Status": 404 },
              { "timestamp": "2026-12-03T12:30:00Z", "message": "g", "Elapsed": 400, "UserId": null }
            ]
            """);

        Assert.Equal(2, (await store.ListSegmentsAsync(TestContext.Current.CancellationToken)).Count);
        Assert.Equal(3, store.HotRowCount);
    }

    public async ValueTask DisposeAsync() => await Server.DisposeAsync();

    private async Task Post(string json)
    {
        using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        (await Client.PostAsync("/api/ingest/json", content, TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();
    }
}

/// <summary><c>POST /api/query</c>: TQL aggregates end to end over sealed segments and the hot table.</summary>
public sealed class AggregateQueryTests(AggregateFixture fixture) : IClassFixture<AggregateFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Counts_per_time_bucket_across_segments_and_hot()
    {
        var result = await Query(new { query = "select count(*) group by time(1h)" });

        Assert.Equal("""[{"name":"time(1h)","type":"time","kind":"group"},{"name":"count(*)","type":"number","kind":"aggregate"}]""", result.GetProperty("columns").GetRawText());
        Assert.Equal(
            """[["2026-12-03T10:00:00+00:00",3],["2026-12-03T11:00:00+00:00",1],["2026-12-03T12:00:00+00:00",3]]""",
            result.GetProperty("rows").GetRawText());
        Assert.False(result.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task Groups_by_time_and_service_ordered_by_time_then_count()
    {
        var result = await Query(new { query = "select count(*) group by time(1h), @Service" });

        Assert.Equal(
            ["10:00|api|2", "10:00|web|1", "11:00|api|1", "12:00|api|1", "12:00|web|1", "12:00|null|1"],
            Rows(result));
    }

    [Fact]
    public async Task Computes_every_aggregate_over_numeric_values_only()
    {
        // Elapsed: 100, 300, 50, 200, 400 are numbers; "slow" is skipped by numeric aggregates but counted by count(Elapsed).
        var result = await Query(new
        {
            query = "select count(*), sum(Elapsed), avg(Elapsed), min(Elapsed), max(Elapsed), percentile(Elapsed, 50), "
                + "percentile(Elapsed, 100), count(Elapsed), count(distinct UserId), count(distinct @Service)",
        });

        Assert.Equal("[[7,1050,210,50,400,200,400,6,3,2]]", result.GetProperty("rows").GetRawText());
        Assert.Equal("percentile(Elapsed, 50)", result.GetProperty("columns")[5].GetProperty("name").GetString());
    }

    [Fact]
    public async Task Filters_with_where_and_groups_by_attribute_json_values()
    {
        var result = await Query(new { query = "select count(*), avg(Elapsed) where @Service = 'api' group by Status" });

        Assert.Equal("""[{"name":"Status","type":"json","kind":"group"},{"name":"count(*)","type":"number","kind":"aggregate"},{"name":"avg(Elapsed)","type":"number","kind":"aggregate"}]""", result.GetProperty("columns").GetRawText());
        Assert.Equal("[[200,2,150],[404,1,null],[500,1,300]]", result.GetProperty("rows").GetRawText());
    }

    [Fact]
    public async Task Missing_and_null_attributes_group_together_as_null()
    {
        var result = await Query(new { query = "select count(*) group by UserId" });

        Assert.Equal("""[["u1",3],[null,2],["u2",1],["u3",1]]""", result.GetProperty("rows").GetRawText());
    }

    [Fact]
    public async Task Respects_the_time_range()
    {
        var result = await Query(new { query = "select count(*), max(Elapsed)", from = "2026-12-03T11:00:00Z", to = "2026-12-03T12:15:00Z" });

        Assert.Equal("[[2,200]]", result.GetProperty("rows").GetRawText());
    }

    [Fact]
    public async Task An_empty_range_still_returns_the_ungrouped_row()
    {
        var result = await Query(new { query = "select count(*), sum(Elapsed)", from = "2030-01-01T00:00:00Z" });

        Assert.Equal("[[0,null]]", result.GetProperty("rows").GetRawText());
    }

    [Fact]
    public async Task Limits_rows_and_reports_truncation()
    {
        var result = await Query(new { query = "select count(*) group by time(1h)", limit = 2 });

        Assert.Equal(2, result.GetProperty("rows").GetArrayLength());
        Assert.True(result.GetProperty("truncated").GetBoolean());
        Assert.Equal("2026-12-03T10:00:00+00:00", result.GetProperty("rows")[0][0].GetString());

        var exact = await Query(new { query = "select count(*) group by time(1h)", limit = 3 });
        Assert.False(exact.GetProperty("truncated").GetBoolean());
    }

    [Theory]
    [InlineData("select count(*) group by time(5)", "bucket width", 30, 1)]
    [InlineData("@Level = 'Error'", "Aggregate queries start with select", 0, 6)]
    [InlineData("", "Enter a query", 0, 0)]
    public async Task Invalid_query_is_400_with_position(string query, string message, int position, int length)
    {
        var response = await fixture.Client.PostAsJsonAsync("/api/query", new { query }, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Contains(message, problem.GetProperty("errors").GetProperty("query")[0].GetString(), StringComparison.Ordinal);
        Assert.Equal(position, problem.GetProperty("position").GetInt32());
        Assert.Equal(length, problem.GetProperty("length").GetInt32());
    }

    [Fact]
    public async Task Events_api_rejects_a_select_as_filter()
    {
        var response = await fixture.Client.GetAsync("/api/events?filter=" + Uri.EscapeDataString("select count(*)"), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("not a filter", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Api_key_with_read_permission_can_query()
    {
        var created = await (await fixture.Client.PostAsJsonAsync("/api/apikeys", new { title = "reader", permissions = new[] { "read" } }, Ct))
            .Content.ReadFromJsonAsync<JsonElement>(Ct);
        using var client = fixture.Server.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/query") { Content = JsonContent.Create(new { query = "select count(*)" }) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", created.GetProperty("token").GetString());

        var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("[[7]]", (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("rows").GetRawText());
    }

    private async Task<JsonElement> Query(object body)
    {
        var response = await fixture.Client.PostAsJsonAsync("/api/query", body, Ct);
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

/// <summary>Aggregates only read the segments that overlap the time range.</summary>
public sealed class AggregatePruningTests : IAsyncDisposable
{
    private readonly TellTailFactory _server = new();

    public async ValueTask DisposeAsync() => await _server.DisposeAsync();

    [Fact]
    public async Task Segments_outside_the_range_are_not_read()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = _server.CreateAuthenticatedClient();
        var store = _server.Services.GetRequiredService<DuckDbEventStore>();
        var old = await Seal(client, store, "2026-12-01T10:00:00Z", ct);
        await Seal(client, store, "2026-12-03T10:00:00Z", ct);

        // Reading a segment whose file is gone fails, so a successful query proves it was skipped.
        File.Delete(Path.Combine(_server.DataPath, old.Path));
        var response = await client.PostAsJsonAsync("/api/query", new { query = "select count(*)", from = "2026-12-02T00:00:00Z" }, ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("[[1]]", (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("rows").GetRawText());
    }

    [Fact]
    public async Task An_overflowing_sum_is_null_not_an_error()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = _server.CreateAuthenticatedClient();
        (await client.PostAsJsonAsync("/api/ingest/json", new[] { new { message = "a", big = 1e308 }, new { message = "b", big = 1e308 } }, ct)).EnsureSuccessStatusCode();

        var response = await client.PostAsJsonAsync("/api/query", new { query = "select sum(big), max(big)" }, ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("[[null,1E+308]]", (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("rows").GetRawText());
    }

    private static async Task<SegmentInfo> Seal(HttpClient client, DuckDbEventStore store, string timestamp, CancellationToken ct)
    {
        (await client.PostAsJsonAsync("/api/ingest/json", new[] { new { timestamp, message = "x" } }, ct)).EnsureSuccessStatusCode();
        return (await store.SealAsync(ct))!;
    }
}
